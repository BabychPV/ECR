using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal: the publishes of a methodology that hold a document - its parts, the publishes that are not divided into
/// parts yet, and what the refusal says about them.
/// </summary>
public sealed partial class SourceCascadePendingGate
{
    private const string PublishKeyStart = "version";

    /// <summary>What the last question found: the refusal asks for the details right after the reason, without reading it all again.</summary>
    private Held? _held;

    /// <inheritdoc />
    /// <remarks>One command (the name of the methodology), one more for the name of a source document; only on a refusal.</remarks>
    public async Task<PublishHold?> GetPublishHoldAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if ((_held is not { } known || known.DocumentId != documentId || known.PeriodKey != periodKey)
            && await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false) != CascadePendingReason.PublishedMethodology)
        {
            return null;
        }

        if (_held is not { } held)
        {
            return null;
        }

        var methodology = await db.Methodologies.AsNoTracking()
            .Where(m => m.Id == held.MethodologyId)
            .Select(m => new { m.Code, m.NameL10n })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var source = held.SourceDocumentId is not { } sourceId
            ? null
            : await db.Documents.AsNoTracking()
                .Where(d => d.Id == sourceId)
                .Join(db.Projects.AsNoTracking(), d => d.ProjectId, p => p.Id, (d, p) => p.Code + " / " + d.BusinessKey)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? sourceId.ToString(CultureInfo.InvariantCulture);
        var now = clock?.UtcNow ?? held.Row.AvailableAt ?? DateTime.MinValue;
        var next = held.Row.AvailableAt is { } at && at > now ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : now;
        return new PublishHold(
            held.Row.IntentId ?? 0,
            methodology is null
                ? held.MethodologyId.ToString(CultureInfo.InvariantCulture)
                : methodology.NameL10n.Get(reader?.Language ?? "en") ?? methodology.Code,
            held.Row.FailedAttempts ?? 0,
            next,
            Math.Max(1, (int)Math.Ceiling((next - now).TotalMinutes)),
            held.PeriodKeys,
            source,
            held.SourceDocumentId);
    }

    /// <summary>The waiting part of a document and year that holds the asked month; of several the one that failed most.</summary>
    /// <param name="rows">Rows of the statement.</param>
    /// <param name="documentId">The document somebody submits.</param>
    /// <param name="periodKey">Its month.</param>
    /// <param name="partDocumentId">The document of the part: the same or a source of it.</param>
    /// <param name="partYear">Year of the part.</param>
    private CascadePendingReason HeldByPart(List<GateRow> rows, long documentId, int periodKey, long partDocumentId, int partYear)
    {
        var parts = rows.Where(r => IsPartOf(r, partDocumentId, partYear)).OrderByDescending(r => r.FailedAttempts ?? 0)
            .Select(r => (Row: r, Payload: PayloadOf(r))).ToList();
        if (!parts.Exists(p => p.Payload is not null))
        {
            // A part that cannot be read never becomes a job: it holds for a limited time only, like every such intent.
            RememberUnreadable(documentId, periodKey, parts.ConvertAll(p => p.Row));
            return CascadePendingReason.None;
        }

        // A part without the methodology in its payload: held all the same, with the text of a source change.
        var (part, payload) = parts.Find(p => p.Payload is not null);
        if (payload is not { MethodologyId: { } methodologyId })
        {
            return CascadePendingReason.SourceCascade;
        }

        _held = new Held(
            documentId, periodKey, part, methodologyId, [.. payload.PeriodKeys.Except(payload.SettledPeriodKeys ?? [])],
            partDocumentId == documentId ? null : partDocumentId);
        return CascadePendingReason.PublishedMethodology;
    }

    private static PublishRecalculationPart? PayloadOf(GateRow part)
    {
        try
        {
            return part.Payload is null ? null : RecalcIntents.Read<PublishRecalculationPart>(part.Payload);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return null; // the dispatcher reports the payload
        }
    }

    /// <summary>
    /// Whether a publish that is not divided into parts yet will recalculate one of the document-years: the planner of the publish
    /// itself, read only for these documents.
    /// </summary>
    /// <remarks>
    /// ⛔ The gate reads the publishes of ALL documents, so one broken publish must not refuse everybody. The version comes from the key
    /// of the intent, the payload is not read at all. When the plan of one publish cannot be made, that publish holds the documents
    /// bound to its methodology; when not even the version is known, nobody. A failure of the database is not caught: it is not about
    /// this publish, and the transaction of the caller may be broken by it.
    /// </remarks>
    private async Task<bool> HeldByPublishAsync(
        List<GateRow> rows, long documentId, int periodKey, HashSet<(long DocumentId, int Year)> targets, CancellationToken ct)
    {
        var publishes = new Dictionary<int, GateRow>();
        foreach (var row in rows.Where(r => r.Kind == "P").OrderByDescending(r => r.FailedAttempts ?? 0))
        {
            if (VersionOf(row) is { } version)
            {
                publishes.TryAdd(version, row);
            }
            else
            {
                problems?.UnknownVersion(row.IntentId ?? 0, row.TargetKey);
            }
        }

        if (publishes.Count == 0)
        {
            return false;
        }

        long[] documents = [.. targets.Select(t => t.DocumentId).Distinct()];
        int[] versions = [.. publishes.Keys];
        var methodologies = await db.Methodologies.AsNoTracking()
            .Include(m => m.Versions)
            .Where(m => m.Versions.Any(v => versions.Contains(v.Id)))
            .ToListAsync(ct).ConfigureAwait(false);
        var bindings = new CalculationBindingStore(db);
        foreach (var (versionId, row) in publishes)
        {
            // Not found - the version is deleted: the intent will be closed without a job.
            if (methodologies.Find(m => m.Versions.Any(v => v.Id == versionId)) is not { } methodology)
            {
                continue;
            }

            var reached = await ReachedAsync(bindings, methodology, versionId, row, documents, ct).ConfigureAwait(false);
            if (targets.Where(reached.Contains).Select(t => (long?)t.DocumentId).OrderBy(id => id == documentId ? 0 : 1).FirstOrDefault()
                is { } held)
            {
                _held = new Held(documentId, periodKey, row, methodology.Id, [], held == documentId ? null : held);
                return true;
            }
        }

        return false;
    }

    private async Task<HashSet<(long DocumentId, int Year)>> ReachedAsync(
        CalculationBindingStore bindings, Methodology methodology, int versionId, GateRow row, long[] documents, CancellationToken ct)
    {
        try
        {
            var plan = await MethodologyPublishRecalculation
                .PlanAsync(bindings, methodology, methodology.Versions.First(v => v.Id == versionId), documents, ct)
                .ConfigureAwait(false);
            return [.. plan.Select(p => (p.DocumentId, p.Year))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException && !IsOfDatabase(ex))
        {
            problems?.PlanFailed(row.IntentId ?? 0, versionId, ex);
        }

        var bound = await (
                from document in db.Documents.AsNoTracking()
                where documents.Contains(document.Id)
                join period in db.Periods.AsNoTracking() on document.ProjectId equals period.ProjectId
                join instance in db.TableInstances.AsNoTracking()
                    on new { period.PeriodKeyValue, DocumentId = document.Id } equals new { instance.PeriodKeyValue, instance.DocumentId }
                where db.CalculationBindings.Any(b => b.IsActive && b.MethodologyId == methodology.Id && b.TableDefId == instance.TableDefId)
                select new { instance.DocumentId, Year = instance.PeriodKeyValue / 100 })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. bound.Select(b => (b.DocumentId, b.Year))];
    }

    private static bool IsOfDatabase(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is DbException)
            {
                return true;
            }
        }

        return false;
    }

    private static int? VersionOf(GateRow publish)
        => publish.TargetKey is { } key && key.StartsWith(PublishKeyStart, StringComparison.Ordinal)
           && int.TryParse(key.AsSpan(PublishKeyStart.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : null;

    /// <summary>The publish that holds the month of the last question.</summary>
    private sealed record Held(
        long DocumentId, int PeriodKey, GateRow Row, int MethodologyId, IReadOnlyList<int> PeriodKeys, long? SourceDocumentId);
}

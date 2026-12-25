using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>A1 handler (integ-recalc-self-heal): the coalesced project recalculation after a version migration.</summary>
public sealed class MigrationRecalcIntentHandler(
    EcrDbContext db, IBackgroundJobScheduler jobs, ILogger<MigrationRecalcIntentHandler> log) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.MigrationRecalc;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.MigrationPayload>(payloadJson);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, db.Projects.Where(x => x.Id == p.ProjectId), $"Project {p.ProjectId}", [], ct).ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        var jobId = await MigrationRecalculation
            .EnqueueOrThrowAsync(jobs, log, p.RequestedAt, p.ProjectId, p.FormulaTables, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true, jobId);
    }
}

/// <summary>A2 handler (integ-recalc-self-heal): <see cref="OpenedPeriodRecalculation.RequestOrThrowAsync"/>.</summary>
public sealed class OpenedPeriodIntentHandler(EcrDbContext db, OpenedPeriodRecalculation recalculation) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.OpenedPeriod;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.OpenedPeriodPayload>(payloadJson);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, db.Projects.Where(x => x.Id == p.ProjectId), $"Project {p.ProjectId}", p.PeriodKeys, ct)
            .ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        await recalculation.RequestOrThrowAsync(p.ProjectId, target.LivePeriods, ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }
}

/// <summary>
/// Handler of <see cref="RecalcIntents.DocumentPeriods"/> (integ-recalc-self-heal): with the queue in the database one job of the
/// project that asks for the given pairs, the same number of commands for one document and for hundreds; with another queue one
/// request per document. What may not be recalculated now (closed outside the window, fully approved, deleted document) is skipped,
/// as at the change itself.
/// </summary>
public sealed class DocumentPeriodsIntentHandler(EcrDbContext db, ICalculationTrigger trigger, IBackgroundJobScheduler jobs)
    : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.DocumentPeriods;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(payloadJson);
        var target = await RecalcIntentTarget
            .OfProjectAsync(
                db, db.Projects.Where(x => x.Id == p.ProjectId), $"Project {p.ProjectId}",
                [.. p.Documents.SelectMany(d => d.PeriodKeys).Distinct().Order()], ct)
            .ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        var live = target.LivePeriods.ToHashSet();
        List<CalculationTarget> months =
            [.. from d in p.Documents from key in d.PeriodKeys where live.Contains(key) select new CalculationTarget(d.DocumentId, new PeriodKey(key))];
        if (p.ClosedEdit == true)
        {
            var asked = 0;
            foreach (var (documentId, periodKey) in months)
            {
                asked += await trigger.RequestAfterClosedEditAsync(documentId, periodKey, null, ct).ConfigureAwait(false) is null ? 0 : 1;
            }

            return new RecalcIntentOutcome(true, asked);
        }

        var queued = jobs.EnlistsInCallerTransaction
            ? await MigrationRecalculation.EnqueueProjectMonthsAsync(jobs, p.ProjectId, months, ct).ConfigureAwait(false)
            : await MigrationRecalculation.RequestMonthsAsync(trigger, months, ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true, queued);
    }
}

/// <summary>
/// A3 handler of one document and year (<see cref="RecalcIntents.MethodologyDocument"/>): the coalesced job of the document-year, as
/// for a change of a registry. It skips months closed outside the window of the project and fully approved ones, as at the publish itself.
/// </summary>
public sealed class MethodologyDocumentIntentHandler(EcrDbContext db, ICalculationTrigger trigger) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.MethodologyDocument;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<PublishRecalculationPart>(payloadJson);
        var project = db.Documents.Where(d => d.Id == p.DocumentId).Join(db.Projects, d => d.ProjectId, x => x.Id, (_, x) => x);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, project, $"Document {p.DocumentId}", p.PeriodKeys, ct).ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        var queued = await trigger
            .RequestSourceCascadeAsync(
                p.DocumentId, p.Year, target.LivePeriods, MethodologyPublishRecalculation.SourceHop, CascadeOrigins.SettingsChanged, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true, queued.JobId);
    }
}

/// <summary>
/// The dependents of a source that is read in another state, in one year: the same job that
/// <see cref="Application.Calculations.Sources.SwitchDocumentSourceStateHandler"/> queues.
/// </summary>
public sealed class SourceStateIntentHandler(IBackgroundJobScheduler jobs) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.SourceState;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.SourceStatePayload>(payloadJson);
        await jobs.EnqueueCoalescedAsync<IRegistryImpactRecalculationJob>(p.Target, p.Request, ct, createdByUserId: p.UserId)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }
}

/// <summary>A4 handler (integ-recalc-self-heal): <see cref="SourceApprovalChangeTrigger.ApplyApprovalChangeAsync"/>.</summary>
/// <remarks>
/// ⛔ The consumers of a source document are documents of ITS project (<see cref="SourceLink.Target"/>), so an archived source
/// project has nothing left to recalculate. A deleted source document wakes its consumers itself
/// (<see cref="SourceApprovalChangeTrigger.OnSourceDocumentDeletedAsync"/>); without its project the target would be the
/// consumers of EVERY project.
/// <para>
/// ⛔ «Approved dependents too» was confirmed for certain months in a certain state, and an intent may be dispatched much later (a
/// long failure, a restored backup). The override is used only while the sheet is still approved (or reopened) as it was, the
/// approved dependents are exactly the confirmed ones and the act is not older than <see cref="OverrideHoursKey"/>. Otherwise the
/// dependents that are not approved are recalculated, the approved ones stay, and the person is told: in the job and in the
/// security journal, next to the confirmation.
/// </para>
/// </remarks>
public sealed class SourceApprovalIntentHandler(
    EcrDbContext db, SourceApprovalChangeTrigger trigger, ISourceImpactAssessor impact, IAuditWriter audit, IClock clock,
    IConfiguration configuration) : IRecalcIntentHandler
{
    /// <summary>Configuration key: hours after the confirmation in which approved dependents may still be recalculated.</summary>
    public const string OverrideHoursKey = "Jobs:RecalcOutbox:ApprovedOverrideHours";

    /// <summary>Default of <see cref="OverrideHoursKey"/>: a working day and the night after it, enough to repair a failed queue.</summary>
    public const int DefaultOverrideHours = 24;

    /// <summary>Security journal: approved dependents were asked for and not recalculated.</summary>
    public const string OverrideDroppedEventType = "SourceImpactOverrideDropped";

    /// <inheritdoc />
    public string Kind => RecalcIntents.SourceApproval;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.SourceApprovalPayload>(payloadJson);
        var project = db.Documents.Where(d => d.Id == p.DocumentId).Join(db.Projects, d => d.ProjectId, x => x.Id, (_, x) => x);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, project, $"Source document {p.DocumentId}", [p.PeriodKey], ct).ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        var dropped = p.ApprovedOverride is { } asked ? await WhyDroppedAsync(p, asked, ct).ConfigureAwait(false) : null;
        await trigger
            .ApplyApprovalChangeAsync(
                p.DocumentId, p.SheetDefId, p.PeriodKey, p.Change, p.UserId, dropped is null ? p.ApprovedOverride : null, ct,
                approvedDropped: dropped is not null)
            .ConfigureAwait(false);
        if (dropped is null)
        {
            return new RecalcIntentOutcome(true);
        }

        await audit
            .WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    OverrideDroppedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        sourceDocumentId = p.DocumentId,
                        sheetDefId = p.SheetDefId,
                        periodKey = p.PeriodKey,
                        confirmedAt = p.At,
                        impactHash = p.ApprovedOverride!.ImpactHash,
                        reason = p.ApprovedOverride.Reason,
                        why = dropped,
                    }),
                    p.ApprovedOverride.UserId,
                    CorrelationId: null),
                ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true, Note: $"Approved dependents were left as they are: {dropped}");
    }

    /// <summary>Why the confirmed override may no longer be used; <c>null</c> - it holds.</summary>
    private async Task<string?> WhyDroppedAsync(
        RecalcIntents.SourceApprovalPayload p, ApprovedRecalculationOverride asked, CancellationToken ct)
    {
        var hours = int.TryParse(configuration[OverrideHoursKey], NumberStyles.None, CultureInfo.InvariantCulture, out var set) && set > 0
            ? set
            : DefaultOverrideHours;
        if (clock.UtcNow - p.At > TimeSpan.FromHours(hours))
        {
            return string.Create(CultureInfo.InvariantCulture, $"more than {hours} hours passed after the confirmation");
        }

        var status = await db.ApprovalStates.AsNoTracking()
            .Where(s => s.DocumentId == p.DocumentId && s.SheetDefId == p.SheetDefId && s.PeriodKey == p.PeriodKey && s.SheetCopyId == null)
            .Select(s => (DocumentStatus?)s.Status)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if ((status == DocumentStatus.Approved) != (p.Change == SourceApprovalChange.Approved))
        {
            return "the source sheet was approved or reopened again after the confirmation";
        }

        var now = await impact.AssessAsync(p.DocumentId, p.SheetDefId, p.PeriodKey, p.Change, ct).ConfigureAwait(false);
        if (!string.Equals(now.Hash, asked.ImpactHash, StringComparison.Ordinal))
        {
            return "the approved dependents are no longer the ones that were confirmed";
        }

        // The fingerprint says which months are approved, not when: a month reopened, corrected and approved again looks the same.
        var approved = now.Consumers
            .Where(c => c.PolicyRelevant && c.Sheets.Any(s => s.Approved))
            .Select(c => (c.DocumentId, c.PeriodKey))
            .ToHashSet();
        if (approved.Count == 0)
        {
            return null;
        }

        var confirmedAt = asked.ConfirmedAt ?? p.At;
        long[] documents = [.. approved.Select(c => c.DocumentId).Distinct()];
        var (from, to) = (approved.Min(c => c.PeriodKey), approved.Max(c => c.PeriodKey));
        var later = await db.ApprovalStates.AsNoTracking()
            .Where(s => documents.Contains(s.DocumentId) && s.PeriodKey >= from && s.PeriodKey <= to
                        && s.Status == DocumentStatus.Approved && s.ApprovedAt > confirmedAt)
            .Select(s => new { s.DocumentId, s.PeriodKey })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return later.Exists(s => approved.Contains((s.DocumentId, s.PeriodKey)))
            ? "a dependent month was approved again after the confirmation"
            : null;
    }
}

/// <summary>
/// Whether the target of an intent can still be recalculated: archived data is never touched, a deleted target never comes
/// back, so such an intent is closed instead of being retried for ever.
/// </summary>
/// <param name="ClosedReason">Why the intent is closed; <c>null</c> — the target is live.</param>
/// <param name="LivePeriods">Periods of the intent that are not moved to the archive.</param>
internal sealed record RecalcIntentTarget(string? ClosedReason, IReadOnlyList<int> LivePeriods)
{
    /// <summary>Reads the project of the intent (one query).</summary>
    /// <param name="db">Context.</param>
    /// <param name="project">The project; no row — the target is deleted.</param>
    /// <param name="subject">What the intent points at, for the reason.</param>
    /// <param name="periodKeys">Periods of the intent; empty — the whole project.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// The project is being archived right now: the intent waits for the result (archived — closed, failed — recalculated).
    /// </exception>
    public static async Task<RecalcIntentTarget> OfProjectAsync(
        EcrDbContext db, IQueryable<Project> project, FormattableString subject, IReadOnlyList<int> periodKeys, CancellationToken ct)
    {
        var (from, to) = periodKeys.Count == 0 ? (0, -1) : (periodKeys.Min(), periodKeys.Max());
        var found = await project.AsNoTracking()
            .Select(p => new
            {
                p.Id,
                p.Status,
                p.IsArchiving,
                Runs = db.ArchiveRuns
                    .Where(r => r.ProjectId == p.Id && r.Status == "Completed" && r.FromPeriodKey <= to && r.ToPeriodKey >= from)
                    .OrderByDescending(r => r.StartedAt)
                    .Select(r => new { r.FromPeriodKey, r.ToPeriodKey, r.Direction })
                    .ToList(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (found is null)
        {
            return new($"{subject.ToString(CultureInfo.InvariantCulture)} no longer exists", []);
        }

        if (found.Status == ProjectStatus.Archived)
        {
            return new(string.Create(CultureInfo.InvariantCulture, $"Project {found.Id} is archived"), []);
        }

        if (found.IsArchiving)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Project {found.Id} is being archived; the intent waits for the result."));
        }

        // The last completed run over a period decides where it is — the same rule as RecalculationJob.EnsureNotArchivedAsync.
        var live = periodKeys
            .Where(key => found.Runs.Find(r => r.FromPeriodKey <= key && r.ToPeriodKey >= key)?.Direction != ArchiveRun.ToArchive)
            .ToList();
        return periodKeys.Count > 0 && live.Count == 0
            ? new(string.Create(CultureInfo.InvariantCulture, $"Periods {string.Join(',', periodKeys)} of project {found.Id} are archived"), [])
            : new(null, live);
    }
}

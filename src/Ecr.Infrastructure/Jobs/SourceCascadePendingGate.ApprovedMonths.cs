// src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.ApprovedMonths.cs
using System.Globalization;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// A22: a source read in approved months only, one of which stands on the open page of another month. A job of that page passes the changed number on
/// (<see cref="SourceDocumentChangeHook"/>), so until then the readers wait as they do for a source read in any state.
/// </summary>
/// <remarks>Price: the choice of the source documents and one query of their approvals, only while a document that may be a source has a live job.</remarks>
public sealed partial class SourceCascadePendingGate
{
    /// <summary>The sources with the readers of approved months, where the chosen document of the source has an approved month.</summary>
    private async Task<Upstream> WithApprovedMonthsAsync(
        Upstream upstream, GateRow self, int year, Func<Task<int>> consumerProject, CancellationToken ct)
    {
        // Only a page of a month can hold the number of another approved month; the source stands in the project of the consumer.
        var edges = upstream.Edges.Where(e => upstream.ApprovedSources.Contains(e.EdgeKey)).ToList();
        if (edges.Count == 0 || (PeriodKind)(self.ConsumerPeriodKind ?? 0) != PeriodKind.Monthly)
        {
            return upstream;
        }

        int? onlyYear = edges.Exists(e => e.Scope.Kind == PeriodScopeKind.All) ? null : year;
        var chosen = await ChosenDirectAsync(
                [.. edges.Select(e => e.EdgeKey)], await consumerProject().ConfigureAwait(false), ct, onlyYear)
            .ConfigureAwait(false);
        var documents = chosen.Values.Distinct().ToList();
        if (documents.Count == 0)
        {
            return upstream;
        }

        var approved = (await db.ApprovalStates.AsNoTracking()
                .Where(s => documents.Contains(s.DocumentId) && s.SheetCopyId == null && s.Status == DocumentStatus.Approved)
                .Select(s => new { s.DocumentId, s.PeriodKey })
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(s => s.DocumentId, s => s.PeriodKey);
        return upstream with
        {
            AutoSources = [.. upstream.AutoSources, .. chosen.Where(c => approved.Contains(c.Value)).Select(c => c.Key.Edge)],
            ApprovedMonths = approved,
        };
    }

    /// <summary>Whether a job of the document may change an approved month of it: one that is not the month of the job. For a source read in any state always.</summary>
    private static bool ReachesApprovedMonth(Upstream upstream, long document, string? target)
    {
        if (!upstream.ApprovedMonths.Contains(document) || target is null)
        {
            return true;
        }

        var own = BareTarget(target);
        var at = own.IndexOf("-p", StringComparison.Ordinal);
        return at < 0 || own.Length < at + 8
               || !int.TryParse(own.AsSpan(at + 2, 6), NumberStyles.None, CultureInfo.InvariantCulture, out var period)
               || upstream.ApprovedMonths[document].Any(m => m != period && m / 100 == period / 100);
    }
}

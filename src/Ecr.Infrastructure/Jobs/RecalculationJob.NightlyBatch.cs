// src/Ecr.Infrastructure/Jobs/RecalculationJob.NightlyBatch.cs
using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Nightly schedule: enqueue of the picked documents as template batches (integ-recalc-template-batch).</summary>
public sealed partial class RecalculationJob
{
    /// <summary>
    /// Enqueues the nightly children: documents with the same template versions in a year as ONE
    /// <see cref="ITemplateBatchRecalculationJob"/> (it splits itself into chunks of at most <c>TemplateBatch:Size</c>); a
    /// document alone in its group goes as its own per-document job with the nightly target, as before.
    /// </summary>
    /// <param name="scheduler">Queue.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="parentId">Schedule job: the batch carries it top-level, so it counts against the schedule's ceiling.</param>
    /// <param name="children">Per-document nightly requests, in schedule order.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task EnqueueNightlyAsync(
        IBackgroundJobScheduler scheduler,
        int projectId,
        string parentId,
        List<RecalculationRequest> children,
        CancellationToken ct)
    {
        if (children.Count == 0)
        {
            return;
        }

        // Batching key (DESIGN §2): the SET of template versions of the document's instances in the year. Equal sets mean one
        // structure for the set-based prefetch; a document without instances in the year stays alone (its own job).
        long[] documentIds = [.. children.Select(c => c.DocumentId).Distinct()];
        int[] years = [.. children.Select(c => c.Year!.Value).Distinct()];
        var versions = (await (
                    from i in db.TableInstances.AsNoTracking()
                    where documentIds.Contains(i.DocumentId) && years.Contains(i.PeriodKeyValue / 100)
                    join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    select new { i.DocumentId, Year = i.PeriodKeyValue / 100, s.TemplateVersionId })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(x => (x.DocumentId, x.Year))
            .ToDictionary(g => g.Key, g => g.Select(x => x.TemplateVersionId).Order().ToArray());

        foreach (var group in children
                     .Select(c => (Child: c, Versions: versions.GetValueOrDefault((c.DocumentId, c.Year!.Value))))
                     .GroupBy(x => (
                         Key: x.Versions is { Length: > 0 } set
                             ? string.Join(',', set)
                             : string.Create(CultureInfo.InvariantCulture, $"doc{x.Child.DocumentId}"),
                         Year: x.Child.Year!.Value))
                     .OrderBy(g => g.Key.Year)
                     .ThenBy(g => g.First().Child.DocumentId))
        {
            var first = group.First().Child;
            if (group.Count() == 1)
            {
                await scheduler
                    .EnqueueCoalescedAsync<IRecalculationJob>(NightlyTargetOf(first.DocumentId, group.Key.Year), first, ct)
                    .ConfigureAwait(false);
                continue;
            }

            var batch = new TemplateBatchRecalculationRequest(
                projectId,
                group.First().Versions![0],
                group.Key.Year,
                TemplateBatchModes.Nightly,
                first with { DocumentId = 0 },
                [.. group.Select(x => x.Child.DocumentId)],
                parentId);
            await scheduler
                .EnqueueCoalescedAsync<ITemplateBatchRecalculationJob>(TemplateBatchPlan.TargetOf(batch), batch, ct)
                .ConfigureAwait(false);
        }
    }
}

// src/Ecr.Infrastructure/Jobs/RecalculationJob.BatchOrder.cs
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>The documents of a project recalculation in the order "source, then its readers" (<see cref="RecalculationBatchOrder"/>).</summary>
public sealed partial class RecalculationJob
{
    /// <summary>The documents of the project with their places: two reads for any number of documents, the graph usually from its cache.</summary>
    private async Task<IReadOnlyList<BatchPlace>> BatchPlacesAsync(int projectId, CancellationToken ct)
    {
        var documents = await db.Documents
            .AsNoTracking()
            .Where(d => d.ProjectId == projectId)
            .OrderBy(d => d.Id)
            .Select(d => new BatchDocument(d.Id, d.TemplateId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var graph = dependencyGraph is null || documents.Count < 2 ? null : await dependencyGraph.GetAsync(ct).ConfigureAwait(false);
        return RecalculationBatchOrder.Plan(documents, graph);
    }

    /// <summary>
    /// Queues a document of a batch. One that reads a document queued before it gets a later start and is brought forward by the end of its
    /// sources; a source that was left out (approved, unchanged, archived) is not waited for.
    /// </summary>
    private static async Task EnqueueInOrderAsync(
        IBackgroundJobScheduler scheduler, string target, RecalculationRequest child, BatchPlace place, BatchQueued queued, CancellationToken ct)
    {
        long[] sources = [.. place.Sources.Where(queued.Documents.Contains)];
        var request = child with { BatchSource = place.IsSource, WaitsFor = sources.Length > 0 ? sources : null };
        if (sources.Length > 0)
        {
            queued.Waiting = true;
            await scheduler
                .EnqueueCoalescedDelayedAsync<IRecalculationJob>(target, request, RecalculationBatchRelease.LongestWait, ct, child.TriggeredByUserId)
                .ConfigureAwait(false);
        }
        else
        {
            await scheduler.EnqueueCoalescedAsync<IRecalculationJob>(target, request, ct, child.TriggeredByUserId).ConfigureAwait(false);
        }

        queued.Documents.Add(place.DocumentId);
    }

    /// <summary>
    /// After the last document of the batch: a source may have ended before its reader was queued, so the readers are looked at once more.
    /// </summary>
    private async Task ReleaseBatchAsync(int projectId, BatchQueued queued, CancellationToken ct)
    {
        if (!queued.Waiting)
        {
            return;
        }

        var release = new RecalculationBatchRelease(db, lease);
        await release.SayWaitingAsync(projectId, ct).ConfigureAwait(false);
        await release.ReleaseAsync(projectId, ct).ConfigureAwait(false);
    }

    /// <summary>What a batch has queued so far.</summary>
    private sealed class BatchQueued
    {
        /// <summary>Documents with a job.</summary>
        public HashSet<long> Documents { get; } = [];

        /// <summary>Some of them wait for their sources.</summary>
        public bool Waiting { get; set; }
    }
}

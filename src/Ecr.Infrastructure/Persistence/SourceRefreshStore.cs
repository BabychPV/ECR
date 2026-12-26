using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="ISourceRefreshStore"/> over the feeds of the collection and the journal of jobs.</summary>
public sealed class SourceRefreshStore(EcrDbContext db, SourceRefreshSettings settings, IClock clock) : ISourceRefreshStore
{
    /// <inheritdoc />
    public async Task<SourceFeedFacts> FeedsAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var projectId = await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (projectId is null)
        {
            return new SourceFeedFacts(false, null);
        }

        var feeds = await SourceFeeds.OfAsync(db, projectId.Value, documentId, periodKey, ct).ConfigureAwait(false);
        var points = feeds.PointSources.ToList();

        // The newest run of each source from the end of its journal, not all runs it ever had.
        var newest = points.Count == 0
            ? []
            : await db.SourceEntities.AsNoTracking()
                .Where(e => points.Contains(e.Id))
                .Select(e => db.CollectionRuns
                    .Where(r => r.SourceEntityId == e.Id && r.Status == "Succeeded")
                    .OrderByDescending(r => r.Id)
                    .Select(r => r.FinishedAt)
                    .FirstOrDefault())
                .ToListAsync(ct).ConfigureAwait(false);
        var last = newest.Max();
        return new SourceFeedFacts(feeds.Any, last is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null);
    }

    /// <inheritdoc />
    public async Task<SourceRefreshLive?> FindLiveAsync(long documentId, int periodKey, bool wholeYear, CancellationToken ct)
    {
        var row = await Live(documentId, Key(documentId, periodKey, wholeYear))
            .Select(j => new { j.JobId, j.Percent, j.Message })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return row is null ? null : new SourceRefreshLive(row.JobId, row.Percent, StepOf(row.Message), SourcesOf(row.Message));
    }

    /// <inheritdoc />
    public async Task<(SourceRefreshLive? Live, SourceRefreshFailure? Failure)> FindLiveAndLastFailureAsync(
        long documentId, int periodKey, bool failureOfYear, DateTime sinceUtc, CancellationToken ct)
    {
        var key = Key(documentId, periodKey, failureOfYear);
        var last = db.JobProgresses.AsNoTracking()
            .Where(j => j.DocumentId == documentId && j.UpdatedAt > sinceUtc && (j.State == "Succeeded" || j.State == "Failed")
                        && (j.TargetKey!.StartsWith(key) || j.JobId.StartsWith(key)))
            .OrderByDescending(j => j.UpdatedAt)
            .Select(j => new { j.JobId, j.State, j.Percent, j.UpdatedAt, j.Message })
            .Take(1);
        var rows = await Live(documentId, Key(documentId, periodKey, wholeYear: true))
            .Select(j => new { j.JobId, j.State, j.Percent, j.UpdatedAt, j.Message })
            .Take(1)
            .Concat(last)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var live = rows.Find(r => r.State is "Queued" or "Running");
        var failed = rows.Find(r => r.State == "Failed");
        return (
            live is null ? null : new SourceRefreshLive(live.JobId, live.Percent, StepOf(live.Message), SourcesOf(live.Message)),
            failed is null
                ? null
                : new SourceRefreshFailure(failed.JobId, DateTime.SpecifyKind(failed.UpdatedAt, DateTimeKind.Utc), SourcesOf(failed.Message)));
    }

    /// <summary>The refreshes of the document that wait or run, the oldest first.</summary>
    private IQueryable<Domain.Entities.Integration.JobProgress> Live(long documentId, string key)
    {
        // The same limit as at the gate: whatever became of an older job, nobody waits for it.
        var oldest = clock.UtcNow - settings.MaxHold;
        return db.JobProgresses.AsNoTracking()
            .Where(j => j.DocumentId == documentId && j.CreatedAt > oldest && (j.State == "Queued" || j.State == "Running")
                        && (j.TargetKey!.StartsWith(key) || j.JobId.StartsWith(key)))
            .OrderBy(j => j.CreatedAt);
    }

    /// <summary>How the target of the job starts; the queue in memory has it at the start of the id.</summary>
    private static string Key(long documentId, int periodKey, bool wholeYear)
    {
        var key = DbBackgroundJobScheduler.TargetKeyOf<ISourceRefreshJob>(SourceRefreshTarget.Of(documentId, periodKey));
        var month = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"-p{periodKey}");
        return wholeYear ? key[..(key.IndexOf(month, StringComparison.Ordinal) + month.Length - 2)] : key;
    }

    private static SourceRefreshStep StepOf(string? message)
        => (JobProgressMessageCodec.TryDecode(message, out var envelope) ? envelope.Key : null) switch
        {
            SourceRefreshJob.ReadingKey or SourceRefreshJob.OtherJobReadsKey => SourceRefreshStep.Reading,
            SourceRefreshJob.WritingKey => SourceRefreshStep.Writing,
            _ => SourceRefreshStep.Waiting,
        };

    private static string? SourcesOf(string? message)
        => JobProgressMessageCodec.TryDecode(message, out var envelope) ? envelope.Params?.GetValueOrDefault("sources") : null;
}

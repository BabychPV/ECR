using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Runs <see cref="ISourceRefreshJob"/>.</summary>
/// <remarks>
/// <para>
/// It keeps no state of its own: every step asks what is there already. A source is read when a collection of the month ended well after the
/// press (less <see cref="SourceRefreshSettings.Reuse"/>), whoever asked for it; otherwise the shared collection job of the source and month is
/// queued or joined, and this job goes back to the queue without holding a worker. When all sources are read, the values are written into
/// this document only, in this job; each write queues its recalculation before this job ends, so submit and approval never see a gap.
/// </para>
/// <para>
/// The common write after a collection (<see cref="CollectionJob"/>) is a job of its own that this one could not wait for by name, so this
/// document is written here.
/// </para>
/// <para>
/// What came is written even when another source did not answer; the job then ends as failed and names that source.
/// </para>
/// </remarks>
public sealed class SourceRefreshJob(
    EcrDbContext db, IBackgroundJobScheduler jobs, IRowStore rows, IMaterializeCollectedDataJob materialize, IRowWindowFetchJob windows,
    IClock clock, SourceRefreshSettings settings, IJobQueue? queue = null, IJobLeaseContext? lease = null) : ISourceRefreshJob
{
    /// <summary>Catalogue key of the progress while the sources are read.</summary>
    public const string ReadingKey = "jobs.sourceRefreshReading";

    /// <summary>Catalogue key of the progress while the values are written.</summary>
    public const string WritingKey = "jobs.sourceRefreshWriting";

    /// <summary>Catalogue key of the end.</summary>
    public const string DoneKey = "jobs.sourceRefreshDone";

    /// <summary>Catalogue key of the end when some source did not answer (<c>sources</c>).</summary>
    public const string FailedKey = "jobs.sourceRefreshFailed";

    /// <summary>Catalogue key of the refusal with the same fact.</summary>
    public const string FailedMessageKey = "err.ECR-INT-0503.sourceRefresh";

    /// <summary>Percent at which the reading ends and the writing starts.</summary>
    private const int ReadPercent = 60;

    /// <summary>The shortest pause before the job looks again.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

    /// <summary>How many waiting refreshes may look again in one second, in the whole installation.</summary>
    private const int LooksPerSecond = 20;

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var request = SourceRefreshRequest.Parse(payload);
        var period = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == request.DocumentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                join m in db.Periods.AsNoTracking() on new { ProjectId = p.Id, Key = request.PeriodKey } equals new { m.ProjectId, Key = m.PeriodKeyValue }
                select new { ProjectId = p.Id, p.TimeZoneId, m.PeriodStart, m.PeriodEnd })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (period is null)
        {
            await progress.ReportKeyAsync(100, DoneKey, ct).ConfigureAwait(false);
            return;
        }

        await rows.EnsureTableInstancesAsync(request.DocumentId, new PeriodKey(request.PeriodKey), ct).ConfigureAwait(false);
        var feeds = await SourceFeeds.OfAsync(db, period.ProjectId, request.DocumentId, request.PeriodKey, ct).ConfigureAwait(false);
        var bounds = Period.UtcBounds(period.PeriodStart, period.PeriodEnd, SiteTimeZone.Create(period.TimeZoneId).ToTimeZoneInfo());

        var reading = await ReadAsync(feeds, request, bounds, ct).ConfigureAwait(false);
        if (clock.UtcNow - request.RequestedAt > settings.MaxHold)
        {
            // Nobody waits for this refresh any more: it writes what came and names what did not.
            reading.Failed.AddRange(reading.Waiting);
            reading.Waiting.Clear();
        }

        if (reading.Waiting.Count > 0)
        {
            var all = feeds.PointSources.Count + feeds.EventSources.Count;
            await progress
                .ReportKeyAsync(
                    5 + ((ReadPercent - 5) * (all - reading.Waiting.Count) / all), ReadingKey,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["sources"] = await NamesAsync(reading.Waiting, ct).ConfigureAwait(false) }, ct)
                .ConfigureAwait(false);
            throw await LaterAsync(request, ct).ConfigureAwait(false);
        }

        await progress.ReportKeyAsync(ReadPercent, WritingKey, ct).ConfigureAwait(false);
        await WriteAsync(feeds, reading, request.PeriodKey, bounds, ct).ConfigureAwait(false);

        // A row window that the source refused ends its own job well: the refusal is only in the record of the window. The other codes there
        // are of the write into the cell, not of the source.
        var tables = feeds.WindowTables.ToList();
        var refused = tables.Count == 0
            ? []
            : await db.RowWindowValues.AsNoTracking()
                .Where(v => v.PeriodKey == request.PeriodKey && tables.Contains(v.TableInstanceId) && v.IsCurrent
                            && v.Status == RowWindowValueStatus.SourceError && v.ErrorCode != RowWindowFetchJob.WriteConflictCode
                            && v.ErrorCode != RowWindowFetchJob.NeedsConfirmationCode && v.ErrorCode != ErrorCodes.AccessDenied
                            && db.TableRows.Any(r => r.PeriodKeyValue == request.PeriodKey && r.TableInstanceId == v.TableInstanceId
                                                     && r.RowKeyValue == v.RowKey && !r.IsDeleted))
                .Select(v => v.SourceEntityId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        reading.Failed.AddRange(refused.Except(reading.Failed));

        if (reading.Failed.Count > 0)
        {
            var names = await NamesAsync(reading.Failed, ct).ConfigureAwait(false);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["sources"] = names };
            await progress.ReportKeyAsync(ReadPercent, FailedKey, parameters, ct).ConfigureAwait(false);

            // A rule, not a passing fault: the person sees it now and decides whether to ask again.
            throw new SourceRefreshFailedException(
                ErrorCodes.SourceUnavailable, $"The newest values did not come from: {names}.",
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["messageKey"] = FailedMessageKey, ["sources"] = names });
        }

        await progress.ReportKeyAsync(100, DoneKey, ct).ConfigureAwait(false);
    }

    /// <summary>What is known of the sources of the month.</summary>
    /// <param name="ReadAt">Point sources whose reading ended well, and when.</param>
    /// <param name="Waiting">Sources that are being read or wait for it.</param>
    /// <param name="Failed">Sources whose reading ended without values, or takes too long.</param>
    private sealed record Reading(Dictionary<int, DateTime> ReadAt, List<int> Waiting, List<int> Failed);

    private async Task<Reading> ReadAsync(SourceFeeds feeds, SourceRefreshRequest request, Period.UtcRange bounds, CancellationToken ct)
    {
        var since = request.RequestedAt - settings.Reuse;
        var until = bounds.EndUtc < request.RequestedAt ? bounds.EndUtc : request.RequestedAt;
        var enough = until < bounds.EndUtc ? until - settings.Reuse : until;
        var points = feeds.PointSources.ToList();
        var from = bounds.StartUtc;
        var readAt = await db.CollectionRuns.AsNoTracking()
            .Where(r => points.Contains(r.SourceEntityId) && r.Status == "Succeeded" && r.FinishedAt >= since
                        && r.RangeFrom <= from && r.RangeTo >= enough)
            .GroupBy(r => r.SourceEntityId)
            .Select(g => new { g.Key, At = g.Max(r => r.FinishedAt) })
            .ToDictionaryAsync(g => g.Key, g => g.At!.Value, ct)
            .ConfigureAwait(false);

        var reading = new Reading(readAt, [], []);
        foreach (var source in points.Where(s => !readAt.ContainsKey(s)))
        {
            // A collection that ended without a good reading of the month has failed, whatever the job says: the source may be unavailable.
            await SortAsync<ICollectionJob>(
                    source, SourceRefreshTarget.OfCollection(source, from), new CollectionJobRequest(source, from, until, Manual: true), succeeded: false)
                .ConfigureAwait(false);
        }

        foreach (var source in feeds.EventSources)
        {
            await SortAsync<ISourceEventSyncJob>(source, SourceEventSyncTarget.Of(source), new SourceEventSyncRequest(source), succeeded: true)
                .ConfigureAwait(false);
        }

        return reading;

        async Task SortAsync<TJob>(int source, string target, object work, bool succeeded)
            where TJob : IBackgroundJob
        {
            // The queue in the database keeps the target; the one in memory has it at the start of the id.
            var key = DbBackgroundJobScheduler.TargetKeyOf<TJob>(target);
            var live = await db.JobProgresses.AsNoTracking()
                .Where(j => (j.State == "Queued" || j.State == "Running") && (j.TargetKey == key || j.JobId.StartsWith(key + "~")))
                .OrderBy(j => j.State == "Running" ? 0 : 1)
                .Select(j => new { j.State, j.StartedAt })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (live is not null)
            {
                (live.State == "Running" && clock.UtcNow - live.StartedAt > settings.MaxReading ? reading.Failed : reading.Waiting).Add(source);
                return;
            }

            var ended = await db.JobProgresses.AsNoTracking()
                .Where(j => j.UpdatedAt >= since && (j.State == "Succeeded" || j.State == "Failed" || j.State == "Cancelled") && j.StartedAt >= since
                            && (j.TargetKey == key || j.JobId.StartsWith(key + "~")))
                .OrderByDescending(j => j.StartedAt)
                .Select(j => j.State)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (ended is null)
            {
                await jobs.EnqueueCoalescedAsync<TJob>(target, work, ct, createdByUserId: null).ConfigureAwait(false);
                reading.Waiting.Add(source);
            }
            else if (!succeeded || ended != "Succeeded")
            {
                reading.Failed.Add(source);
            }
        }
    }

    private async Task WriteAsync(SourceFeeds feeds, Reading reading, int periodKey, Period.UtcRange bounds, CancellationToken ct)
    {
        foreach (var target in feeds.Targets.Where(t => reading.ReadAt.ContainsKey(t.SourceEntityId)))
        {
            // The bindings of a table are folded for all documents of the project at once: somebody may have done it for this reading already.
            var fold = target.HasBindings && !await FoldedAsync(target, reading.ReadAt[target.SourceEntityId], ct).ConfigureAwait(false);
            await materialize
                .ExecuteAsync(
                    new MaterializeTask(
                        target.SourceEntityId, target.ProjectId, target.DocumentId, target.TableInstanceId, target.PeriodKey, bounds.StartUtc,
                        bounds.EndUtc, CellBindings: fold),
                    Silent.Instance, ct)
                .ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }

        foreach (var table in feeds.WindowTables)
        {
            await windows.ExecuteAsync(new RowWindowFetchRequest(table, periodKey), Silent.Instance, ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }
    }

    private async Task<bool> FoldedAsync(MaterializationTarget target, DateTime readAt, CancellationToken ct)
    {
        var folded = await (
                from v in db.CellSourceValues.AsNoTracking()
                where v.TableInstanceId == target.TableInstanceId && v.PeriodKey == target.PeriodKey
                join b in db.CellSourceBindings.AsNoTracking() on v.BindingId equals b.Id
                join m in db.EntityFieldMaps.AsNoTracking() on b.EntityFieldMapId equals m.Id
                where m.SourceEntityId == target.SourceEntityId
                select (DateTime?)v.FoldedAt)
            .MinAsync(ct)
            .ConfigureAwait(false);
        return folded is { } at && at >= readAt;
    }

    private async Task<string> NamesAsync(List<int> sources, CancellationToken ct)
        => string.Join(
            ", ",
            await db.SourceEntities.AsNoTracking().Where(e => sources.Contains(e.Id)).OrderBy(e => e.Id)
                .Select(e => e.DisplayName ?? e.Code).ToListAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Back to the queue without a worker. With the queue in the database the waiting has no limit of its own (only the reading has); the one in
    /// memory stops a job after <see cref="JobDeferral.MaxDeferral"/>.
    /// </summary>
    private async Task<Exception> LaterAsync(SourceRefreshRequest request, CancellationToken ct)
    {
        var code = typeof(ISourceRefreshJob).FullName;
        var others = await db.JobProgresses.AsNoTracking().CountAsync(j => j.State == "Queued" && j.JobCode == code, ct).ConfigureAwait(false);
        var pause = TimeSpan.FromSeconds(Math.Max(Pause.TotalSeconds, (double)others / LooksPerSecond));
        return queue is { SupportsContinuation: true } && lease?.Current is not null
            ? new JobContinuedException(request.ToJson(), pause, settleThrough: 0)
            : new JobDeferredException(
                pause, string.Create(CultureInfo.InvariantCulture, $"The sources of document {request.DocumentId} are being read."))
                { ExhaustedKey = FailedKey };
    }

    private sealed class Silent : IJobProgress
    {
        public static readonly Silent Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}

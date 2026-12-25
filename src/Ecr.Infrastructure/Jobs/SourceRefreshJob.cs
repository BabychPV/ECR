using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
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

    /// <summary>Catalogue key of the progress while the job of a table reads the time windows of its rows (<c>sources</c>).</summary>
    public const string OtherJobReadsKey = "jobs.sourceRefreshOtherJobReads";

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

    /// <summary>How many of the newest runs of a source are looked at; a good one that is older is read again, never missed.</summary>
    private const int NewestRuns = 50;

    /// <summary>How many waiting refreshes may look again in one second, in the whole installation.</summary>
    private const int LooksPerSecond = 20;

    /// <summary>One start of a reading at a time with the queue in memory.</summary>
    private static readonly SemaphoreSlim InMemory = new(1, 1);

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

        // The queue of the database is registered in the mode with the queue in memory too: only a claim tells which one runs this job.
        var lookup = new SourceJobLookup(db, inDatabase: queue is { SupportsContinuation: true } && lease?.Current is not null);
        var reading = await ReadAsync(feeds, request, bounds, lookup, ct).ConfigureAwait(false);
        request = request with { Awaited = reading.Awaited };
        var nobodyWaits = clock.UtcNow - request.RequestedAt > settings.MaxHold;
        if (nobodyWaits)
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
            throw await LaterAsync(request, lookup, ct).ConfigureAwait(false);
        }

        // The job of a table asks the source for the same windows: beside it every row would be read twice, and the older answer could be written
        // last. It is waited for like any other reading.
        if (!nobodyWaits && await TablesOfOtherJobsAsync(feeds, lookup, ct).ConfigureAwait(false) is { Count: > 0 } tables)
        {
            await progress
                .ReportKeyAsync(
                    ReadPercent, OtherJobReadsKey,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sources"] = await NamesOfTablesAsync(tables, request.PeriodKey, ct).ConfigureAwait(false),
                    },
                    ct)
                .ConfigureAwait(false);
            throw await LaterAsync(request, lookup, ct).ConfigureAwait(false);
        }

        // Row windows are read in portions, one in a step: the refresh is not over while a row has not been asked for.
        var unread = await WindowsAsync(feeds, request, ct).ConfigureAwait(false);
        if (unread.Count > 0 && !nobodyWaits)
        {
            await progress
                .ReportKeyAsync(
                    ReadPercent, ReadingKey,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["sources"] = await NamesAsync(unread, ct).ConfigureAwait(false) }, ct)
                .ConfigureAwait(false);
            throw await LaterAsync(request, lookup, ct).ConfigureAwait(false);
        }

        reading.Failed.AddRange(unread.Except(reading.Failed));
        await progress.ReportKeyAsync(ReadPercent, WritingKey, ct).ConfigureAwait(false);

        // One rule for all ways of a value into the sheet: while it meets a row that is being changed, the refresh is not over and tries again.
        // The events have it in their own job, which is queued again before it ends (ReadAsync waits for it).
        var busy = await WriteAsync(feeds, reading, bounds, ct).ConfigureAwait(false);
        var (busyWindows, refused) = await WindowErrorsAsync(feeds, request, ct).ConfigureAwait(false);
        busy.UnionWith(busyWindows);
        if (busy.Count > 0 && !nobodyWaits)
        {
            throw await LaterAsync(
                    request with { Repeat = request.Repeat + 1, BusyAt = clock.UtcNow }, lookup, ct,
                    MaterializeCollectedDataJob.ConflictRetryDelay(request.Repeat))
                .ConfigureAwait(false);
        }

        reading.Failed.AddRange(refused.Union(busy).Except(reading.Failed).ToList());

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
    /// <param name="Awaited">Jobs of the sources, for the next step.</param>
    private sealed record Reading(Dictionary<int, DateTime> ReadAt, List<int> Waiting, List<int> Failed, Dictionary<string, string> Awaited);

    private async Task<Reading> ReadAsync(
        SourceFeeds feeds, SourceRefreshRequest request, Period.UtcRange bounds, SourceJobLookup lookup, CancellationToken ct)
    {
        var since = request.RequestedAt - settings.Reuse;
        var until = bounds.EndUtc < request.RequestedAt ? bounds.EndUtc : request.RequestedAt;
        var enough = until < bounds.EndUtc ? until - settings.Reuse : until;
        var from = bounds.StartUtc;
        var reading = new Reading([], [], [], new Dictionary<string, string>(StringComparer.Ordinal));
        foreach (var source in feeds.PointSources)
        {
            var runs = await db.CollectionRuns.AsNoTracking()
                .Where(r => r.SourceEntityId == source)
                .OrderByDescending(r => r.Id)
                .Take(NewestRuns)
                .Select(r => new { r.Status, r.RangeFrom, r.RangeTo, r.StartedAt, r.FinishedAt })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var good = runs
                .Where(r => r.Status == "Succeeded" && r.FinishedAt >= since && r.RangeFrom <= from && r.RangeTo >= enough)
                .Max(r => r.FinishedAt);
            if (good is { } at)
            {
                reading.ReadAt[source] = at;
                continue;
            }

            // A collection that ended without a good reading of the month has failed, whatever the job says: the source may be unavailable.
            // But one that somebody asked for earlier may have answered well, only not up to the time of this press: that is asked again.
            await SortAsync<ICollectionJob>(
                    source, SourceRefreshTarget.OfCollection(source, from), new CollectionJobRequest(source, from, until, Manual: true),
                    job => runs.FirstOrDefault() is { Status: "Succeeded" } run && run.StartedAt >= job.StartedAt && run.RangeTo < enough
                        ? Ended.TooEarly
                        : Ended.Badly)
                .ConfigureAwait(false);
        }

        foreach (var source in feeds.EventSources)
        {
            await SortAsync<ISourceEventSyncJob>(
                    source, SourceEventSyncTarget.Of(source), new SourceEventSyncRequest(source),
                    job => job.State != "Succeeded" ? Ended.Badly : EventsOf(job) is null || Covers(job) ? Ended.Well : Ended.TooEarly, IsOfOthers)
                .ConfigureAwait(false);
        }

        return reading;

        // One run writes the events of all documents of the source, if it was asked for this month and not for the changes only. Its repeat after a
        // row that was being changed is for the documents it names: a person who edits a row there holds nobody else.
        bool IsOfOthers(SourceJobLookup.Seen job)
            => !Covers(job) || (BusyOf(job) is { Count: > 0 } busy && !busy.Any(IsMine));

        bool Covers(SourceJobLookup.Seen job) => EventsOf(job)?.Covers(from, enough) == true;

        bool IsMine(SourceEventBusyRows rows) => rows.DocumentId == request.DocumentId && rows.PeriodKey == request.PeriodKey;

        // The run went well but left the values of this document to a repeat: that one tells the end, and one that is gone has not written them.
        async Task<SourceJobLookup.Seen> LastOfAsync(SourceJobLookup.Seen job)
        {
            while (job.State == "Succeeded" && EventsOf(job)?.Left is { } left && left.Rows.Any(IsMine))
            {
                if (left.JobId == job.JobId)
                {
                    // The queue in memory puts the repeat in only after the run that asked for it: it is on its way. One that has failed is newer
                    // than this run and is found first.
                    return job with { State = clock.UtcNow - job.StartedAt > settings.MaxReading ? "Failed" : "Queued" };
                }

                var next = await lookup.ByIdAsync(left.JobId, ct).ConfigureAwait(false);
                if (next is null)
                {
                    return job with { State = "Failed" };
                }

                job = next;
            }

            return job;
        }

        async Task SortAsync<TJob>(
            int source, string target, object work, Func<SourceJobLookup.Seen, Ended> endOf, Func<SourceJobLookup.Seen, bool>? others = null)
            where TJob : IBackgroundJob
        {
            var key = DbBackgroundJobScheduler.TargetKeyOf<TJob>(target);
            var job = await lookup.FindAsync(key, request.Awaited?.GetValueOrDefault(key), ct, others).ConfigureAwait(false);
            job = job is { IsLive: false } && others is not null ? await LastOfAsync(job).ConfigureAwait(false) : job;
            if (job is { IsLive: true })
            {
                // A repeat put off before this press comes now: the person waits for it.
                reading.Awaited[key] = job.State == "Queued" && job.StartedAt < request.RequestedAt && IsRepeat(job)
                    ? await JoinOrStartAsync<TJob>(key, target, work, lookup, others, ct).ConfigureAwait(false)
                    : job.JobId;
                (job.State == "Running" && clock.UtcNow - job.StartedAt > settings.MaxReading ? reading.Failed : reading.Waiting).Add(source);
                return;
            }

            var end = job is null || job.StartedAt < since ? Ended.TooEarly : endOf(job);
            if (end == Ended.TooEarly)
            {
                reading.Awaited[key] = await JoinOrStartAsync<TJob>(key, target, work, lookup, others, ct).ConfigureAwait(false);
                reading.Waiting.Add(source);
                return;
            }

            reading.Awaited[key] = job!.JobId;
            if (end == Ended.Badly)
            {
                reading.Failed.Add(source);
            }
        }
    }

    /// <summary>
    /// Several refreshes find at the same moment that nobody reads the source. One of them starts the reading, the others look once more and
    /// join it: by then it may already run, and the queue joins only what still waits.
    /// </summary>
    private async Task<string> JoinOrStartAsync<TJob>(
        string key, string target, object work, SourceJobLookup lookup, Func<SourceJobLookup.Seen, bool>? others, CancellationToken ct)
        where TJob : IBackgroundJob
    {
        if (!lookup.InDatabase)
        {
            // Never in a transaction: this queue starts the job at once, and the job would not see its own row in the journal yet. The row would
            // stay "Queued" for good and hold every refresh of the source. All refreshes of this queue are in this process.
            await InMemory.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await LookAndQueueAsync().ConfigureAwait(false);
            }
            finally
            {
                InMemory.Release();
            }
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Nobody goes on without the lock: the number is repeated by the strategy, else the answer is "database busy, try again".
            await db.Database
                .ExecuteSqlAsync(
                    $"""
                    DECLARE @granted int;
                    EXEC @granted = sys.sp_getapplock @Resource = {"ecr.source-refresh." + key}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;
                    IF @granted < 0 THROW 51205, N'The lock of a source was not granted.', 1;
                    """,
                    ct)
                .ConfigureAwait(false);

            var job = await LookAndQueueAsync().ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return job;
        }).ConfigureAwait(false);

        // A repeat that is put off is joined through the queue: that brings it forward to now. So is a job that does not read this month: the
        // queue makes its window wider while it waits, and puts a new one behind it when it runs.
        async Task<string> LookAndQueueAsync()
            => await lookup.FindAsync(key, knownJobId: null, ct, others).ConfigureAwait(false) is { IsLive: true } live
               && (live.State == "Running" || !IsRepeat(live))
                ? live.JobId
                : await jobs.EnqueueCoalescedAsync<TJob>(target, work, ct, createdByUserId: null).ConfigureAwait(false);
    }

    /// <summary>The documents a repeat of the events of a source is for; <c>null</c> - it is not a repeat, or the queue does not tell.</summary>
    private static IReadOnlyList<SourceEventBusyRows>? BusyOf(SourceJobLookup.Seen job)
        => job.Payload is { } payload && payload.Contains("\"busy\"", StringComparison.Ordinal) ? SourceEventSyncRequest.Parse(payload).Busy : null;

    /// <summary>Whether the job is a repeat, or has taken one in: it may be put off for minutes.</summary>
    private static bool IsRepeat(SourceJobLookup.Seen job) => job.Payload?.Contains("\"repeat\"", StringComparison.Ordinal) == true;

    /// <summary>What a job of events was asked for; <c>null</c> - the queue in memory has forgotten it: that was an ordinary run of everything.</summary>
    private static SourceEventSyncRequest? EventsOf(SourceJobLookup.Seen job) => job.Payload is { } payload ? SourceEventSyncRequest.Parse(payload) : null;

    /// <summary>What an ended job of a source means for this refresh.</summary>
    private enum Ended
    {
        /// <summary>The source is read.</summary>
        Well = 0,

        /// <summary>The source did not answer.</summary>
        Badly = 1,

        /// <summary>It answered somebody who had asked earlier: ask again.</summary>
        TooEarly = 2,
    }

    /// <summary>
    /// The tables whose own job reads the windows of the rows now, or is to begin; one that takes too long is not waited for. A repeat that is put
    /// off is none of them: this refresh reads the rows sooner.
    /// </summary>
    private async Task<List<long>> TablesOfOtherJobsAsync(SourceFeeds feeds, SourceJobLookup lookup, CancellationToken ct)
    {
        if (feeds.WindowTables.Count == 0)
        {
            return [];
        }

        var tables = feeds.WindowTables.ToDictionary(t => DbBackgroundJobScheduler.TargetKeyOf<IRowWindowFetchJob>(RowWindowFetchTarget.Of(t)));
        var busy = await lookup.BusyTargetsAsync(tables.Keys, clock.UtcNow - settings.MaxReading, ct).ConfigureAwait(false);
        return [.. busy.Select(key => tables[key])];
    }

    /// <summary>Names of the sources that the rows of these tables ask.</summary>
    private async Task<string> NamesOfTablesAsync(List<long> tables, int periodKey, CancellationToken ct)
    {
        var names = await (
                from i in db.TableInstances.AsNoTracking().OriginalOnly()
                where i.PeriodKeyValue == periodKey && tables.Contains(i.Id)
                join m in db.RowWindowMaps on i.TableDefId equals m.TableDefId
                where m.IsActive
                from s in m.Sources
                join e in db.SourceEntities on s.SourceEntityId equals e.Id
                select new { e.Id, Name = e.DisplayName ?? e.Code })
            .Distinct().OrderBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
        return string.Join(", ", names.Select(n => n.Name));
    }

    /// <summary>Reads the next portion of the rows with a time window; returns the sources of the rows that are still to be read.</summary>
    private async Task<List<int>> WindowsAsync(SourceFeeds feeds, SourceRefreshRequest request, CancellationToken ct)
    {
        foreach (var table in feeds.WindowTables)
        {
            var left = await windows
                .FetchPortionAsync(new RowWindowFetchRequest(table, request.PeriodKey) { ConflictsSince = request.BusyAt }, request.RequestedAt, Silent.Instance, ct)
                .ConfigureAwait(false);
            db.ChangeTracker.Clear();
            if (left.Count > 0)
            {
                return [.. left];
            }
        }

        return [];
    }

    /// <summary>
    /// What the rows with a time window keep of this refresh: sources whose number met a row that was being changed, and sources that refused the
    /// number (its job ends well then). The other codes there are of the write into the cell, not of the source.
    /// </summary>
    private async Task<(List<int> Busy, List<int> Refused)> WindowErrorsAsync(SourceFeeds feeds, SourceRefreshRequest request, CancellationToken ct)
    {
        var tables = feeds.WindowTables.ToList();
        if (tables.Count == 0)
        {
            return ([], []);
        }

        var asked = request.RequestedAt;
        var errors = await db.RowWindowValues.AsNoTracking()
            .Where(v => v.PeriodKey == request.PeriodKey && tables.Contains(v.TableInstanceId) && v.IsCurrent
                        && v.Status == RowWindowValueStatus.SourceError
                        && v.ErrorCode != RowWindowFetchJob.NeedsConfirmationCode && v.ErrorCode != ErrorCodes.AccessDenied
                        // A conflict of this refresh: an older one that is not read again (its map is switched off) holds nobody.
                        && (v.ErrorCode != RowWindowFetchJob.WriteConflictCode || v.RetrievedAt >= asked)
                        // A source or a mapping that is switched off is not asked, so its last failure would never end.
                        && db.SourceEntities.Any(e => e.Id == v.SourceEntityId && e.IsActive)
                        && db.RowWindowMaps.Any(m => m.Id == v.RowWindowMapId && m.IsActive)
                        && db.TableRows.Any(r => r.PeriodKeyValue == request.PeriodKey && r.TableInstanceId == v.TableInstanceId
                                                 && r.RowKeyValue == v.RowKey && !r.IsDeleted))
            .Select(v => new { v.SourceEntityId, Conflict = v.ErrorCode == RowWindowFetchJob.WriteConflictCode })
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        return ([.. errors.Where(e => e.Conflict).Select(e => e.SourceEntityId)], [.. errors.Where(e => !e.Conflict).Select(e => e.SourceEntityId)]);
    }

    /// <summary>Writes the collected values; returns the sources whose value met a row that was being changed.</summary>
    private async Task<HashSet<int>> WriteAsync(SourceFeeds feeds, Reading reading, Period.UtcRange bounds, CancellationToken ct)
    {
        var busy = new HashSet<int>();
        foreach (var target in feeds.Targets.Where(t => reading.ReadAt.ContainsKey(t.SourceEntityId)))
        {
            var task = new MaterializeTask(
                target.SourceEntityId, target.ProjectId, target.DocumentId, target.TableInstanceId, target.PeriodKey, bounds.StartUtc, bounds.EndUtc,
                CellBindings: target.HasBindings)
            {
                // The bindings of a table are folded for all documents of the project at once: somebody may have done it for this reading already.
                SettledSince = reading.ReadAt[target.SourceEntityId],
            };
            if (await materialize.WriteAsync(task, Silent.Instance, ct).ConfigureAwait(false))
            {
                busy.Add(target.SourceEntityId);
            }

            db.ChangeTracker.Clear();
        }

        return busy;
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
    private async Task<Exception> LaterAsync(
        SourceRefreshRequest request, SourceJobLookup lookup, CancellationToken ct, TimeSpan atLeast = default)
    {
        var others = await lookup.WaitingRefreshesAsync(ct).ConfigureAwait(false);
        var pause = TimeSpan.FromSeconds(Math.Max(Math.Max(Pause.TotalSeconds, atLeast.TotalSeconds), (double)others / LooksPerSecond));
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

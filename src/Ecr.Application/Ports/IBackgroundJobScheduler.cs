// src/Ecr.Application/Ports/IBackgroundJobScheduler.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Background job scheduler. The port exists so that replacing the implementation
/// (Quartz ↔ Hangfire) costs a day, not a refactoring (D-09): whether the
/// LGPL license is acceptable is an open question for information security.
/// </summary>
public interface IBackgroundJobScheduler
{
    /// <summary>
    /// Whether enqueueing joins the caller's CURRENT transaction (MI-02 (c)).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>true</c> — a database queue: an enqueue inside the write transaction
    /// is rolled back with it and becomes visible to the worker only after its commit, so
    /// enqueue INSIDE, as the last statement. <c>false</c> — a queue outside the
    /// database (in-memory Quartz): the job starts before the commit and would read
    /// old data or data that will not exist after a rollback, so enqueue AFTER the
    /// commit. Default <c>false</c> — the behavior that existed before MI-02.
    /// </remarks>
    public bool EnlistsInCallerTransaction => false;

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>): whether merging recalculation enqueues for the same target COMBINES the cascade periods (payload
    /// <c>cascadePeriods</c>) and appends them to the chain that is already running (<c>cascadeAppend</c>).
    /// </summary>
    /// <remarks>
    /// <c>true</c> — a database queue (<c>DbJobQueue</c>): one cascade job per consumer document and year. <c>false</c> (default;
    /// in-memory Quartz) — the merge keeps the payload of the FIRST enqueue, and the months of later edits would be lost: the cascade goes
    /// by per-period targets, as before D-566.
    /// </remarks>
    public bool MergesCascadePeriods => false;

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): whether merging recalculation enqueues for the same target COMBINES the source edit months (payload
    /// <c>sourceMonths</c>: both with months — a union, one without — the whole year), so the months can be carried in the payload.
    /// </summary>
    /// <remarks>
    /// Database queue — yes (<c>DbJobQueue.MergePressFieldsSql</c>, together with the cascade periods); Quartz — yes since PERF-06b live
    /// (<c>QuartzSourceMonths</c>). Default — same as <see cref="MergesCascadePeriods"/> (test fakes: no).
    /// </remarks>
    public bool MergesSourceMonths => MergesCascadePeriods;

    /// <summary>
    /// ✎ integ-calc-trigger-batch: whether <see cref="EnqueueCoalescedManyAsync{TJob}"/> enqueues a batch with ONE call to the queue.
    /// </summary>
    /// <remarks>
    /// <c>true</c> — a database queue (<c>DbJobQueue.EnqueueBatchSql</c>: the same enqueue with the same merge for every row).
    /// <c>false</c> (default; in-memory Quartz, test fakes) — callers enqueue one by one, as before.
    /// </remarks>
    public bool EnqueuesInBatch => false;

    /// <summary>Enqueues a job immediately.</summary>
    /// <param name="payload">Job payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="createdByUserId">
    /// Who enqueued the job; <c>null</c> — a system job with no author
    /// (scheduled, displaced by another job). Needed so that the author can
    /// read the state of their OWN job without the <c>System.ViewHealth</c> right
    /// (Q-156) — <see cref="GetStatusAsync"/> compares this value with
    /// the current user.
    /// </param>
    public Task<string> EnqueueAsync<TJob>(object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;

    /// <summary>
    /// Enqueues a job, DISPLACING an unfinished job of the same type
    /// and the same target.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">
    /// Target: what the job works on (document and period, project). Two jobs
    /// with the same target are the same work, not two different ones.
    /// </param>
    /// <param name="payload">Job payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Identifier of the new job.</returns>
    /// <remarks>
    /// ⛔ <see cref="CancelAsync"/> exists for this method; until then it
    /// had no callers (<c>H-23c</c>): a long job — a yearly
    /// recalculation — could NOT be stopped in any way until it finished
    /// by itself. In the current system such a recalculation takes twenty minutes, and with a
    /// two-year reconciliation ours will be longer; that it cannot be stopped is discovered
    /// once, on the worst day.
    ///
    /// ⛔ Displacement is not an optimization. Two full recalculations of one document
    /// for one period write to <c>calc.CalculationResult</c> at the same time and both
    /// switch the run currency: the numbers stay plausible, and
    /// which of the two runs won nobody can say.
    ///
    /// ⚠ Cancellation is cancellation, not interruption of the thread: the job sees
    /// <c>CancellationToken</c> and closes its run with the state <c>Cancelled</c>.
    /// Killed in the middle of a batch, it would leave half of the results written
    /// with no trace of it.
    /// </remarks>
    /// <param name="createdByUserId">Who enqueued the job; <c>null</c> — system (Q-156).</param>
    public Task<string> EnqueueExclusiveAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;

    /// <summary>
    /// Enqueues a "run AFTER" job for a target WITHOUT displacement: an unfinished
    /// job of the same type and target is not interrupted, and the enqueue
    /// is merged with the one that is already waiting.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">
    /// Target — the same meaning and the same key as in
    /// <see cref="EnqueueExclusiveAsync{TJob}"/>: both methods see each other's jobs.
    /// </param>
    /// <param name="payload">Job payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="createdByUserId">Who enqueued the job; <c>null</c> — system (Q-156).</param>
    /// <returns>
    /// Identifier of the job that will do the work: an existing one (merge) or a new one.
    /// </returns>
    /// <remarks>
    /// ⛔ For automatic enqueues that come in bursts (auto-recalculation after
    /// PI materialization, HSE301 A4): three entities writing to one document
    /// give three enqueues, and with <see cref="EnqueueExclusiveAsync{TJob}"/>
    /// each would interrupt the previous recalculation — on a "hot" document it
    /// would never finish.
    /// <para>
    /// ⚠ The "after" semantics depend on the implementation: the database queue puts
    /// <c>Queued</c> BEHIND <c>Running</c> (claim does not take it while the target is busy);
    /// in-memory Quartz has no such barrier, so when a job for the target already exists —
    /// queued or running — it does not enqueue a new one now and returns the existing one; a merge
    /// with a RUNNING job marks it, and after it finishes the job is enqueued once more
    /// (once, with the payload of the last enqueue).
    /// </para>
    /// <para>
    /// ⚠ Exception — jobs with a merge array (<see cref="IFormulaRecalculationJob"/>,
    /// <see cref="FormulaRecalculationTarget.MergedArrayPath"/>): the payload is not
    /// discarded, its array is appended to the waiting job; in Quartz a job
    /// that is already running does not accept a merge — a new one is enqueued alongside.
    /// </para>
    /// </remarks>
    public Task<string> EnqueueCoalescedAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;

    /// <summary>
    /// ✎ integ-calc-trigger-batch: <see cref="EnqueueCoalescedAsync{TJob}"/> for every target of the batch, in batch order.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="items">Target and payload of every enqueue.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="createdByUserId">Author of all enqueues; <c>null</c> — system.</param>
    /// <returns><c>JobId</c> of every enqueue in the order of <paramref name="items"/>.</returns>
    /// <remarks>Default — one by one; the database queue — in one call (<see cref="EnqueuesInBatch"/>).</remarks>
    public async Task<IReadOnlyList<string>> EnqueueCoalescedManyAsync<TJob>(
        IReadOnlyList<(string TargetKey, object? Payload)> items, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
    {
        ArgumentNullException.ThrowIfNull(items);
        var jobIds = new List<string>(items.Count);
        foreach (var (targetKey, payload) in items)
        {
            jobIds.Add(await EnqueueCoalescedAsync<TJob>(targetKey, payload, ct, createdByUserId).ConfigureAwait(false));
        }

        return jobIds;
    }

    /// <summary>
    /// ✎ PSS-07 (<c>D-561</c>): the same as <see cref="EnqueueCoalescedAsync{TJob}(string, object?, CancellationToken, int?)"/>,
    /// but the job becomes available no earlier than after <paramref name="delay"/> — enqueues for the same target within this window
    /// are merged into one (cascade: dependents of a change in a source document or registry).
    /// </summary>
    /// <remarks>
    /// ⚠ A merge keeps the EARLIER availability moment (database queue: <c>AvailableAt</c> — MIN), so the window is not extended
    /// by new enqueues: the first cascade enqueue waits at most <paramref name="delay"/>. The default implementation
    /// (in-memory Quartz) has no delay — it enqueues at once.
    /// </remarks>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">Target.</param>
    /// <param name="payload">Job payload.</param>
    /// <param name="delay">Availability delay.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="createdByUserId">Who enqueued; <c>null</c> — system.</param>
    /// <returns>Identifier of the job that will do the work.</returns>
    public Task<string> EnqueueCoalescedDelayedAsync<TJob>(
        string targetKey, object? payload, TimeSpan delay, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
        => EnqueueCoalescedAsync<TJob>(targetKey, payload, ct, createdByUserId);

    /// <summary>
    /// Identifier of the job that is WAITING (has not started yet) for the target; <c>null</c> — there is none. A running one does not count.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">Target — the same key as in <see cref="EnqueueCoalescedAsync{TJob}"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ For enqueues that know: a job of ANOTHER target does the same work with a surplus (B80 N5: "dependents with approved"
    /// covers "dependents without them" for the same document and period). A queue that does not support lookup (in-memory
    /// Quartz) returns <c>null</c> — the enqueue goes as usual.
    /// <para>
    /// ⛔ The lookup is done WITHOUT a lock (unlike the enqueue merge, which holds UPDLOCK/HOLDLOCK on the waiting row and thus
    /// does not let its claim happen before the caller's commit). In the caller's UNCOMMITTED transaction the found job could start and
    /// read inputs BEFORE the commit of its change — and the change would stay without a recalculation. Therefore the database implementation in an open
    /// transaction (EF or ambient) returns <c>null</c>: there is no coverage, the enqueue goes as usual.
    /// </para>
    /// </remarks>
    public Task<string?> FindQueuedAsync<TJob>(string targetKey, CancellationToken ct) where TJob : IBackgroundJob
        => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-3): identifier of the job for a target that is WAITING or RUNNING; <c>null</c> — there is none. For manual
    /// actions where a second enqueue of the same work is a duplicate (a repeated "Synchronize" in the middle of a sync).
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">Target — the same key as in <see cref="EnqueueCoalescedAsync{TJob}"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<string?> FindActiveAsync<TJob>(string targetKey, CancellationToken ct) where TJob : IBackgroundJob
        => FindQueuedAsync<TJob>(targetKey, ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): the same as <see cref="FindQueuedAsync{TJob}"/>, for several targets in one call (enqueue
    /// of a consumer cascade over 12 periods): target → <c>JobId</c> of the waiting job; a target without such a job is absent from the result.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKeys">Targets (without the type prefix).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Target → <c>JobId</c>.</returns>
    /// <remarks>Default implementation — one target at a time (<see cref="FindQueuedAsync{TJob}"/>).</remarks>
    public async Task<IReadOnlyDictionary<string, string>> FindQueuedManyAsync<TJob>(
        IReadOnlyCollection<string> targetKeys, CancellationToken ct) where TJob : IBackgroundJob
    {
        ArgumentNullException.ThrowIfNull(targetKeys);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in targetKeys.Distinct(StringComparer.Ordinal))
        {
            if (await FindQueuedAsync<TJob>(target, ct).ConfigureAwait(false) is { Length: > 0 } jobId)
            {
                found[target] = jobId;
            }
        }

        return found;
    }

    /// <summary>
    /// Cancels the job WAITING for the target, without touching a running one.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">Target.</param>
    /// <param name="coveredByJobId">The job that covers the cancelled one (goes into the cancelled job's message; <c>null</c> — unknown).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> — cancelled; <c>false</c> — there was no waiting job (or the queue does not support it).</returns>
    public Task<bool> CancelQueuedAsync<TJob>(string targetKey, string? coveredByJobId, CancellationToken ct)
        where TJob : IBackgroundJob
        => Task.FromResult(false);

    /// <summary>Schedules a job by a cron expression.</summary>
    /// <remarks>
    /// Key of a periodic job — type plus payload; cron is NOT part of it, so
    /// a repeated call with a new cron for the same payload REPLACES the schedule and
    /// does not breed a twin. An invalid cron (<see cref="IsValidCron"/>) —
    /// <see cref="ArgumentException"/> before the scheduler is touched.
    /// </remarks>
    public Task ScheduleAsync<TJob>(string cronExpression, object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>
    /// Removes a periodic job set by <see cref="ScheduleAsync{TJob}"/>
    /// with the same type and payload.
    /// </summary>
    /// <returns><c>false</c> — there was no such job in the scheduler.</returns>
    /// <remarks>
    /// ⛔ <see cref="CancelAsync"/> does not fit here: it takes a <c>jobId</c>
    /// that a schedule does not have externally. Without this method a schedule disabled in the interface
    /// would keep collecting until the application restarts (FR-14.3).
    /// </remarks>
    public Task<bool> UnscheduleAsync<TJob>(object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>Validates a cron expression without enqueueing anything.</summary>
    /// <param name="expression">Expression.</param>
    /// <param name="error">Why the expression is not accepted; <c>null</c> when it is valid.</param>
    /// <remarks>
    /// Format — Quartz cron: 6 fields "seconds minutes hours day-of-month month
    /// day-of-week" plus an optional 7th — year; exactly one of the day fields must
    /// be <c>?</c>. Example: <c>0 15 2 * * ?</c> — daily at 02:15:00.
    /// ⚠ A five-field unix cron (<c>15 2 * * *</c>) is NOT accepted.
    /// </remarks>
    public bool IsValidCron(string expression, out string? error);

    /// <summary>
    /// SRC-5: the shortest interval between adjacent firings of a cron expression (over a sample of the nearest firings);
    /// <c>null</c> — the expression is invalid or fires at most once.
    /// </summary>
    /// <param name="expression">Quartz cron expression.</param>
    /// <remarks>
    /// ⚠ A member with no default implementation on purpose: a new scheduler implementation must answer itself, not silently
    /// "no minimum" — the lower bound of the frequency of schedules that enqueue work from external sources rests on this.
    /// </remarks>
    public TimeSpan? ShortestCronInterval(string expression);

    /// <summary>Cancels a job.</summary>
    public Task CancelAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Manually restarts a failed job (directive No. 11, T10 #40).
    /// </summary>
    /// <param name="jobId">Identifier of a job that was enqueued earlier.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// <c>false</c> — the job details are no longer in the scheduler (for example,
    /// after a process restart: the queue is held by IN-MEMORY storage, D-66).
    /// </returns>
    /// <remarks>
    /// ⚠ The job stays in the Quartz queue durable (<c>StoreDurably</c>) exactly
    /// until it exhausts its retries (<see cref="IBackgroundJob"/>) — otherwise
    /// there would be nothing to restore after a failure: without a trigger and without durable
    /// Quartz itself removes the job details right after the last run.
    /// </remarks>
    public Task<bool> RestartAsync(string jobId, CancellationToken ct);

    /// <summary>Execution state for the progress UI.</summary>
    public Task<JobStatus> GetStatusAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Who enqueued the job; <c>null</c> — a system job, or there is no such
    /// job.
    /// </summary>
    /// <remarks>
    /// ⛔ A separate method, not a field in <see cref="JobStatus"/> (Q-156):
    /// <c>JobStatus</c> is the body of the HTTP response <c>GET /jobs/{jobId}</c>, and
    /// nobody needs the author identifier there — only the
    /// <see cref="GetStatusAsync"/> call INSIDE <c>GetJobStatusHandler</c>,
    /// to compare it with the current user BEFORE the body is
    /// built at all.
    /// </remarks>
    public Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// ✎ Audit BL-4: the job payload (JSON) — what will run after a manual restart; <c>null</c> — unknown
    /// (no such job, the detail did not survive a server restart, the scheduler cannot).
    /// </summary>
    /// <param name="jobId">Job.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ A restart repeats the action with the payload on behalf of and with the reason of the FIRST author: the right to the dangerous part of the action
    /// (recalculation of approved, <c>IncludeApproved</c>) is checked for the one who repeats, against this payload. The default
    /// implementation is "unknown", and the restart then decides closed.
    /// </remarks>
    public Task<string?> GetPayloadJsonAsync(string jobId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Latest jobs, newest first — for the queue in the interface.
    /// </summary>
    /// <param name="filter">Narrowing of the list; empty — all jobs.</param>
    /// <param name="limit">How many to return.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Before this method a job could be viewed only by knowing its GUID
    /// (<c>GET /jobs/{jobId}</c>): a recalculation failure was visible somewhere, but was not
    /// FOUND until someone named the exact identifier
    /// (directive No. 09 §6.5, `S-25`; `FR-12.4`).
    /// </remarks>
    public Task<IReadOnlyList<JobSummary>> ListRecentAsync(
        JobListFilter filter, int limit, CancellationToken ct);
}

/// <summary>
/// Narrowing of the job list (BE-08).
/// </summary>
/// <param name="State">
/// Job state (<c>Queued</c>, <c>Running</c>, <c>Succeeded</c>, <c>Failed</c>,
/// <c>Cancelled</c>); <c>null</c> — any.
/// </param>
/// <param name="JobCode">Job code (type); <c>null</c> — any.</param>
/// <param name="CreatedByUserId">
/// Job author; <c>null</c> — jobs of all authors.
/// <para>
/// ⛔ The value is taken EXCLUSIVELY from <c>ICurrentUser</c> in the handler
/// (<c>ListJobsHandler</c>) and NEVER from the request. This is an access boundary, not
/// a convenience: the list of "my" jobs does not require <c>System.ViewHealth</c>, so
/// a parameter that could name SOMEONE ELSE'S identifier would be not a filter but
/// a leak — anyone could read another person's queue by naming another number.
/// </para>
/// </param>
/// <param name="HideRoutine">
/// <c>true</c> — without SUCCESSFUL cascade formula recalculations (<c>IFormulaRecalculationJob</c>).
/// <para>
/// ⛔ F4-01 (audit-9): every autosave that arrived after the start of the previous run gives a new
/// formula recalculation row. The list is cut by the ceiling BEFORE any client filter, so
/// after ~50 saves a finished export or import dropped out of the "My jobs" drawer, although
/// <c>ExportButton</c> promises that the link stays there. So the routine ones are cut off in the query, BEFORE
/// <c>TOP</c>. A failed or unfinished recalculation stays: there is something to say about it.
/// </para>
/// </param>
/// <param name="ProjectId">
/// ✎ UAT recalc-progress (08.11): only the project's jobs — document jobs of its documents and recalculations
/// of the whole project (target <c>project{id}-…</c>); <c>null</c> — any project.
/// </param>
/// <param name="ParentJobId">Only child jobs of the fan-out of this parent (<c>FanOutParentJobId</c>).</param>
/// <param name="HideChildren">
/// <c>true</c> — without the child jobs of the fan-out: "My jobs" shows a project recalculation as ONE entry
/// with counters, not as 92 document rows.
/// </param>
/// <param name="Kind">Job kind (<see cref="JobListKinds"/>); <c>null</c> — any.</param>
public sealed record JobListFilter(
    string? State = null,
    string? JobCode = null,
    int? CreatedByUserId = null,
    bool HideRoutine = false,
    int? ProjectId = null,
    string? ParentJobId = null,
    bool HideChildren = false,
    string? Kind = null)
{
    /// <summary>Empty narrowing: all jobs of all authors.</summary>
    public static readonly JobListFilter None = new();
}

/// <summary>Narrowing of the job list from the request (UAT recalc-progress, 08.11) — without the author, the handler takes it.</summary>
/// <param name="ProjectId">Project; <c>null</c> — any.</param>
/// <param name="ParentJobId">Fan-out parent; <c>null</c> — any.</param>
/// <param name="HideChildren">Without the child jobs of the fan-out.</param>
/// <param name="Kind">Kind from <see cref="JobListKinds.All"/>; <c>null</c> — any.</param>
public sealed record JobListScope(
    int? ProjectId = null, string? ParentJobId = null, bool HideChildren = false, string? Kind = null)
{
    /// <summary>No narrowing.</summary>
    public static readonly JobListScope None = new();
}

/// <summary>Job kinds for the filter <c>GET /jobs?kind=</c> (UAT recalc-progress, 08.11).</summary>
public static class JobListKinds
{
    /// <summary>Recalculation of the WHOLE project — the fan-out parent (without a document).</summary>
    public const string ProjectRecalculation = "projectRecalculation";

    /// <summary>Recalculation of one document (including the child jobs of the fan-out).</summary>
    public const string DocumentRecalculation = "documentRecalculation";

    /// <summary>All known kinds.</summary>
    public static readonly string[] All = [ProjectRecalculation, DocumentRecalculation];

    /// <summary>Full code of the recalculation marker (<c>JobProgress.JobCode</c>).</summary>
    public static readonly string RecalculationJobCode = typeof(IRecalculationJob).FullName!;

    /// <summary>
    /// Prefix of a project recalculation target: <c>IRecalculationJob~project{id}-</c>. The database queue writes it into
    /// <c>TargetKey</c>, Quartz — at the start of <c>JobId</c>.
    /// </summary>
    /// <param name="projectId">Project.</param>
    public static string ProjectTargetPrefix(int projectId)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"{nameof(IRecalculationJob)}~project{projectId}-");

    /// <summary>Project from a target key or a project recalculation job identifier; <c>null</c> — not such a key.</summary>
    /// <param name="key"><c>TargetKey</c> or <c>JobId</c>.</param>
    public static int? ProjectIdOfTarget(string? key)
    {
        const string head = nameof(IRecalculationJob) + "~project";

        if (key is null || !key.StartsWith(head, StringComparison.Ordinal))
        {
            return null;
        }

        var end = key.IndexOf('-', head.Length);

        return end > head.Length
               && int.TryParse(
                   key.AsSpan(head.Length, end - head.Length),
                   System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out var id)
            ? id
            : null;
    }
}

/// <summary>A job in the queue list — lighter than <see cref="JobStatus"/>.</summary>
/// <param name="JobId">Identifier.</param>
/// <param name="JobCode">Job code (type).</param>
/// <param name="State">State.</param>
/// <param name="Percent">Progress in percent.</param>
/// <param name="UpdatedAt">Moment of the last update in UTC.</param>
/// <param name="StartedAt">
/// Moment of enqueueing, and after the start — the moment the job STARTED in UTC
/// (<c>JobProgress.Begin</c> overwrites it). The enqueue moment is <paramref name="CreatedAt"/>.
/// </param>
/// <param name="Attempt">Attempt number from 1; <c>null</c> — not started yet (BE-08).</param>
/// <param name="CorrelationId">Correlation with the log and the enqueuing request (BE-08).</param>
/// <param name="CreatedByDisplayName">Author name; <c>null</c> — a system job (BE-08).</param>
/// <param name="Message">
/// Progress message in the reader's language (BE-08). The string catalog is loaded
/// ONCE for the whole list (<c>JobProgressMessageResolver.ResolveManyAsync</c>),
/// not for every row.
/// </param>
/// <param name="CreatedAt">First enqueue, UTC; <c>null</c> — a schedule (BE-08).</param>
/// <param name="ErrorCode">Error catalog code of the failure (BE-08).</param>
/// <param name="DocumentId">Document of the job; <c>null</c> — not a document job (BE-08).</param>
/// <param name="MaxAttempts">
/// Total attempts, as in <see cref="JobStatus.MaxAttempts"/>; a list row is always
/// from the journal, so from the store it is always a number, <c>null</c> only from other implementations.
/// </param>
/// <param name="ResultUrl">As <see cref="JobStatus.ResultUrl"/> (UX-09).</param>
/// <param name="CreatedByUserId">
/// Author Id; <c>null</c> — a system job. The visibility is the same as that of
/// <paramref name="CreatedByDisplayName"/> — the client decides whether to show "Retry".
/// </param>
/// <param name="EffectiveState">
/// Derived state for the operator (<c>SucceededWithErrors</c> — a notification digest without
/// any send, <c>JobCompletionWarning</c>); <c>null</c> — same as <c>State</c>.
/// </param>
/// <param name="ProjectId">
/// Project of the job: for a document job — the project of its document, for a project recalculation — from the target; <c>null</c> — unknown.
/// </param>
/// <param name="ProjectCode">Code of the same project; <c>null</c> — unknown.</param>
/// <param name="FanOutParentJobId">Fan-out parent if the job is a child (P4); otherwise <c>null</c>.</param>
/// <param name="FanOut">
/// Summary of the child jobs of a project recalculation (as <see cref="JobStatus.FanOut"/>); <c>null</c> — another job.
/// </param>
/// <param name="QueuePosition">✎ PERF-10: place in the recalculation queue (as <see cref="JobStatus.QueuePosition"/>).</param>
/// <param name="EstimatedStartAt">✎ PERF-10: estimated start (as <see cref="JobStatus.EstimatedStartAt"/>).</param>
/// <param name="DocumentKey">
/// ✎ AC-7: business key of the job's document (<c>doc.Document.BusinessKey</c>) — "My jobs" names the document the same way
/// as the document list, not "Document 96"; <c>null</c> — not a document job or the document was deleted.
/// </param>
/// <param name="DocumentNameL10n">✎ AC-7: human name of the same document; <c>null</c> — not set.</param>
public sealed record JobSummary(
    string JobId,
    string JobCode,
    string State,
    int Percent,
    DateTime UpdatedAt,
    DateTime StartedAt,
    int? Attempt = null,
    string? CorrelationId = null,
    string? CreatedByDisplayName = null,
    string? Message = null,
    DateTime? CreatedAt = null,
    string? ErrorCode = null,
    long? DocumentId = null,
    int? MaxAttempts = null,
    string? ResultUrl = null,
    int? CreatedByUserId = null,
    string? EffectiveState = null,
    int? ProjectId = null,
    string? ProjectCode = null,
    string? FanOutParentJobId = null,
    FanOutStatus? FanOut = null,
    int? QueuePosition = null,
    DateTime? EstimatedStartAt = null,
    string? DocumentKey = null,
    Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n = null);

/// <summary>Counters of the background job queue.</summary>
/// <param name="Running">How many jobs are running now (all, no window).</param>
/// <param name="Queued">How many jobs are in the queue (all, no window).</param>
/// <param name="Failed24h">How many jobs failed in the last day.</param>
/// <param name="Succeeded24h">How many jobs succeeded in the last day.</param>
/// <param name="AvgStartLatencyMs">
/// Average delay between enqueue and first start (ms) for jobs that started
/// on the first attempt in the last day; <c>null</c> — there are none. Retries are not counted:
/// their interval contains the retry pause, not queue waiting.
/// </param>
public sealed record JobsSummary(
    int Running, int Queued, int Failed24h, int Succeeded24h, long? AvgStartLatencyMs);
/// <summary>Background job.</summary>
public interface IBackgroundJob
{
    /// <summary>Runs the job. Must be idempotent and resumable.</summary>
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct);
}

/// <summary>Progress channel for long operations (anything longer than ~5 s goes to the background).</summary>
public interface IJobProgress
{
    public Task ReportAsync(int percent, string? message, CancellationToken ct);
}

/// <summary>State of a background job.</summary>
/// <param name="JobId">Identifier.</param>
/// <param name="State">State.</param>
/// <param name="Percent">Progress in percent.</param>
/// <param name="Message">Progress message.</param>
/// <param name="Error">Failure text.</param>
/// <param name="Attempt">Attempt number from 1; <c>null</c> — not started yet (BE-08).</param>
/// <param name="CorrelationId">Correlation with the log and the enqueuing request (BE-08).</param>
/// <param name="MaxAttempts">
/// How many attempts the job has in total: the first + automatic retries (BE-08);
/// <c>null</c> — the state is not from the journal (<c>Unknown</c>/<c>Unavailable</c>).
/// </param>
/// <param name="CreatedAt">First enqueue, UTC; <c>null</c> — a schedule (BE-08).</param>
/// <param name="ErrorCode">Error catalog code of the failure (BE-08).</param>
/// <param name="DocumentId">Document of the job; <c>null</c> — not a document job (BE-08).</param>
/// <param name="ResultUrl">
/// Relative API path to the result file (export workbook) — only for
/// <c>Succeeded</c> with a file and a reader with <c>Document.Export</c>; otherwise <c>null</c> (UX-09).
/// </param>
/// <param name="CreatedByUserId">
/// Author Id; <c>null</c> — a system job. Filled in by <c>GetJobStatusHandler</c>:
/// the body is seen only by the author or an owner of <c>System.ViewHealth</c>.
/// </param>
/// <param name="FanOut">
/// Summary of the child jobs fanned out by this one (P4); <c>null</c> — no children.
/// Filled in by <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="EffectiveState">
/// Derived state for the operator: <c>FannedOut</c> / <c>Succeeded</c> /
/// <c>SucceededWithErrors</c>; <c>null</c> — same as <see cref="State"/>.
/// </param>
/// <param name="WrittenCount">
/// How many cells a <c>Succeeded</c> formula recalculation wrote after an edit (<c>0</c> — nothing,
/// the client does not re-read slices); <c>null</c> — another job, not finished yet, or the number is unknown
/// (AN-108 / P2-02, <c>FormulaRecalcOutcome</c>). Filled in by <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="WrittenPeriods">
/// L3: periods (<c>yyyyMM</c>, ascending) where a <c>Succeeded</c> formula recalculation of the document really wrote
/// cells (there is one formula job per document, L2). <c>null</c> — unknown (old envelope, another job, nothing
/// written): the client re-reads the edited period, as before. Filled in by <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="EventRemovalBlocked">
/// D-464: a <c>Succeeded</c> event sync did NOT delete events that disappeared from PI, because there are more of them than the "full reconciliation" limit — how many
/// and what the limit is; the client shows "Confirm deletion". <c>null</c> — another job, not finished, or without the block
/// (<c>SourceEventSyncOutcome</c>). Filled in by <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="QueuePosition">
/// ✎ PERF-10 (D-564c): a <c>Queued</c> job of the recalculation lane (database queue) — how many jobs will be taken earlier, plus one;
/// <c>null</c> — another state, lane or Quartz mode. Filled in by <c>GetJobStatusHandler</c> (<see cref="IJobQueuePosition"/>).
/// </param>
/// <param name="EstimatedStartAt">
/// ✎ PERF-10: ESTIMATED start (UTC) — median step over a day × steps ahead ÷ slots; <c>null</c> — nothing to estimate from.
/// </param>
public sealed record JobStatus(
    string JobId,
    string State,
    int Percent,
    string? Message,
    string? Error,
    int? Attempt = null,
    string? CorrelationId = null,
    int? MaxAttempts = null,
    DateTime? CreatedAt = null,
    string? ErrorCode = null,
    long? DocumentId = null,
    string? ResultUrl = null,
    int? CreatedByUserId = null,
    FanOutStatus? FanOut = null,
    string? EffectiveState = null,
    int? WrittenCount = null,
    IReadOnlyList<int>? WrittenPeriods = null,
    Integration.SourceEvents.SourceEventRemovalBlock? EventRemovalBlocked = null,
    int? QueuePosition = null,
    DateTime? EstimatedStartAt = null);

/// <summary>Identifier of the current job; carried by the worker's progress channel.</summary>
/// <remarks>Needed by a job that fans work out into child jobs, to mark them with its <c>JobId</c>.</remarks>
public interface IJobIdentity
{
    /// <summary>Identifier of the running job.</summary>
    public string JobId { get; }
}

/// <summary>
/// Summary of the child jobs of a fan-out (P4 FR-9.8): how many were fanned out and what is happening to them now.
/// </summary>
/// <param name="Total">How many child jobs are marked with this parent.</param>
/// <param name="Queued">Queued.</param>
/// <param name="Running">Running.</param>
/// <param name="Succeeded">Succeeded.</param>
/// <param name="Failed">Failed or cancelled.</param>
/// <param name="SkippedSheets">
/// ✎ UAT recalc-progress: how many approved sheets the child jobs skipped (sum of <c>skipped</c> in their
/// <c>jobs.recalcSheetLog</c> summaries); the numbers of those sheets are unchanged.
/// </param>
/// <remarks>
/// ⛔ The parent job finishes when the children are only FANNED OUT — that is not
/// "computed". The derived state is computed on read (there is no schema): the parent's
/// stored state stays <c>Succeeded</c> and does not occupy a pool slot.
/// </remarks>
public sealed record FanOutStatus(int Total, int Queued, int Running, int Succeeded, int Failed, int SkippedSheets = 0)
{
    /// <summary>Fanned out, children not finished yet.</summary>
    public const string StateFannedOut = "FannedOut";

    /// <summary>All children succeeded.</summary>
    public const string StateSucceeded = "Succeeded";

    /// <summary>All children finished, but some with errors.</summary>
    public const string StateSucceededWithErrors = "SucceededWithErrors";

    /// <summary>Derived state of the parent from its stored state.</summary>
    /// <param name="parentState">Stored state of the parent.</param>
    public string EffectiveStateOf(string parentState)
    {
        if (!string.Equals(parentState, "Succeeded", StringComparison.Ordinal))
        {
            return parentState;
        }

        if (Queued + Running > 0 || Succeeded + Failed < Total)
        {
            return StateFannedOut;
        }

        return Failed > 0 ? StateSucceededWithErrors : StateSucceeded;
    }
}

/// <summary>
/// Marker of a recalculation job.
/// </summary>
/// <remarks>
/// ⚠ Needed because <see cref="IBackgroundJobScheduler.EnqueueAsync{TJob}"/>
/// is constrained by <c>where TJob : IBackgroundJob</c>, while the concrete jobs live in
/// <c>Ecr.Infrastructure</c>, which <c>Ecr.Application</c> does not see and should not
/// see. The marker lets a use case name the job without knowing its implementation.
/// </remarks>
public interface IRecalculationJob : IBackgroundJob;

/// <summary>
/// Marker of the cascade recalculation job of TEMPLATE FORMULAS.
/// </summary>
/// <remarks>
/// ⛔ A separate marker, not the same as for methodologies. Template formula results
/// live in <c>doc.CellValue</c> with <c>IsCalculated = 1</c>, methodology results
/// — in <c>calc.CalculationResult</c> (<c>D-69</c>). Before this
/// marker a cell edit enqueued a METHODOLOGY job with a body that
/// it does not understand: parsing gave zeros, and the job did nothing (<c>A7-63</c>).
/// <para>
/// ⛔ O1 (I2 FR-9.8): enqueued through <see cref="IBackgroundJobScheduler.EnqueueCoalescedAsync{TJob}"/>
/// for the target <see cref="FormulaRecalculationTarget.Of"/>, and the merge of this job is
/// SPECIAL: the <c>cells</c> array of the new enqueue's payload is APPENDED to the waiting job
/// (<see cref="FormulaRecalculationTarget.MergedArrayPath"/>), not
/// discarded. Changed cells are the cascade seeds; a lost cell would mean
/// an uncomputed formula.
/// </para>
/// </remarks>
public interface IFormulaRecalculationJob : IBackgroundJob;

/// <summary>Merge target of incremental formula jobs (O1, I2 FR-9.8).</summary>
public static class FormulaRecalculationTarget
{
    /// <summary>Payload array that the merge combines rather than discards.</summary>
    public const string MergedArrayPath = "$.cells";

    /// <summary>Target "document × period × author".</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="createdByUserId">Author of the enqueue; <c>null</c> — system (import).</param>
    /// <returns>Target key.</returns>
    /// <remarks>
    /// ⚠ The prefix is the same as in <c>RecalculateDocumentHandler.TargetOf</c>
    /// (<c>doc{id}-p{period}</c>), with the suffix <c>-formula</c>: the job type likewise
    /// goes into <c>TargetKey</c>, the suffix only makes the target readable in the journal.
    /// <para>
    /// ⛔ The author is in the target, and this is an access boundary, not cosmetics. PATCH returns the client
    /// the <c>JobId</c> of the job that it polls; the state of SOMEONE ELSE'S job
    /// <c>GetJobStatusHandler</c> does not show without <c>System.ViewHealth</c> (Q-156).
    /// Merging the edits of two people into one job would give the second a <c>403</c> on their own
    /// save. Two editors of one document-period — two jobs, and the document
    /// lock serializes them the same way as before.
    /// </para>
    /// <para>
    /// ✎ L2 (recalc-latency): the target is now "document × author" (<c>doc{id}-formula[-u{user}]</c>) — ONE formula
    /// job per document, which walks all affected periods under one lock. <paramref name="periodKey"/>
    /// is left in the signature so as not to touch all enqueuers, but it no longer goes into the key: the period is carried by
    /// each cell of the <c>cells</c> array (<c>RecalculationSeed.PeriodKey</c>), and the job body has only a fallback
    /// period for cells without a mark.
    /// </para>
    /// </remarks>
    public static string Of(long documentId, int periodKey, int? createdByUserId)
        => OfDocument(documentId, createdByUserId);

    /// <summary>Target "document × author": <c>doc{id}-formula[-u{user}]</c>.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="createdByUserId">Author of the enqueue; <c>null</c> — system.</param>
    public static string OfDocument(long documentId, int? createdByUserId)
        => createdByUserId is { } user
            ? string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-formula-u{user}")
            : string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-formula");
}

/// <summary>Marker of the document export job to <c>.xlsx</c>.</summary>
/// <remarks>
/// The same technique as <see cref="IRecalculationJob"/>: a use case names the
/// job without knowing that its implementation lives in <c>Ecr.Infrastructure</c> and
/// relies on the Excel adapter.
/// </remarks>
public interface IExcelExportJob : IBackgroundJob;

/// <summary>
/// Marker of the job that applies a LARGE import from <c>.xlsx</c> (directive No. 11,
/// T10 #45).
/// </summary>
/// <remarks>
/// ⚠ Separate from <see cref="IExcelExportJob"/>, although both are Excel: applying
/// an import reads the diff built EARLIER (<c>previewToken</c>) and writes through the
/// ordinary <c>PatchCellsHandler</c> path, whereas the export only reads and
/// builds a workbook. A shared marker would force the job to parse payloads of two
/// different shapes.
/// </remarks>
public interface IExcelImportJob : IBackgroundJob;

/// <summary>
/// Marker of the job that moves a project to a new template version in the background (FR-7.5, D-2 RC15B).
/// </summary>
/// <remarks>
/// ⚠ The same technique as <see cref="IExcelImportJob"/>: a use case names the job,
/// without knowing that its implementation lives in <c>Ecr.Infrastructure</c>. Moving a large
/// project (millions of values) takes tens of minutes — a synchronous HTTP request of such
/// duration is cut off by proxies and the browser, and the execution stays opaque.
/// </remarks>
public interface IMigrateDocumentVersionJob : IBackgroundJob;

/// <summary>
/// Marker of the job that moves collected points into cells (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⚠ Needed for the same reason as the other markers: the scheduler
/// accepts a TYPE, and the application layer does not see implementations from infrastructure.
/// </remarks>
public interface IMaterializeCollectedDataJob : IBackgroundJob;

/// <summary>Marker of the job that collects from an external source.</summary>
public interface ICollectionJob : IBackgroundJob;

/// <summary>
/// Marker of the nightly consistency check — so that it can be run ON
/// DEMAND (<c>BE-30</c>, "Run check now").
/// </summary>
/// <remarks>
/// ⚠ Needed for the same reason as the other markers: the implementation lives in
/// <c>Ecr.Infrastructure</c>, which the application layer does not see.
/// <para>
/// ⚠ The schedule (<c>RecurringScheduleService</c>) enqueues THE SAME job by
/// the concrete type, not by this marker, and <c>JobCode</c> in
/// <c>itg.JobProgress</c> is the full name of the type the job was enqueued with. So
/// there are TWO names in the queue, and whoever looks for the check among unfinished jobs must
/// recognize both (<c>RunConsistencyCheckHandler.IsConsistencyCheckCode</c>).
/// </para>
/// </remarks>
public interface IConsistencyCheckJob : IBackgroundJob;

/// <summary>
/// Marker of the orphaned-rows scan — so that it can be enqueued ONCE
/// after a manual period reopen (<c>ReopenPeriodHandler</c>).
/// </summary>
/// <remarks>
/// ⚠ The implementation (<c>OrphanScanJob</c>) lives in <c>Ecr.Infrastructure</c>, which the
/// application layer does not see. The nightly schedule and the system Reopen in
/// <c>PeriodStateJob</c> enqueue THE SAME job by the concrete type.
/// </remarks>
public interface IOrphanScanJob : IBackgroundJob;

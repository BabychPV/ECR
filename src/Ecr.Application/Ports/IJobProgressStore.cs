// src/Ecr.Application/Ports/IJobProgressStore.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Background job progress store (<c>itg.JobProgress</c>).
/// </summary>
/// <remarks>
/// ⚠ Progress lives in the DATABASE, not in the scheduler's memory. There are several
/// application instances, and a client polling the job state does not necessarily hit the one
/// that runs it: state in memory would answer "no such job" — and the progress
/// screen would show an error on a perfectly successful job.
/// </remarks>
public interface IJobProgressStore
{
    /// <summary>
    /// After how much silence a job is considered abandoned.
    /// </summary>
    /// <remarks>
    /// ⚠ A judgement, not a fact from a document. Five minutes is ten missed
    /// beats in a row (<see cref="HeartbeatInterval"/> = 30 s): a one-off delay
    /// under load or a GC pause is covered with a large margin, while the operator
    /// still learns about a truly abandoned job within minutes, not
    /// months, as it was before the predicate existed at all.
    ///
    /// ⛔ The bound must be MUCH larger than the beat interval. Bringing them closer would
    /// return the same defect in a softer form: live jobs would fail not
    /// at every restart, but from time to time, and the cause would be hunted for years.
    /// </remarks>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>How often the owning process confirms that the job is alive.</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Limit of the <c>itg.JobProgress.Error</c> column — <c>nvarchar(2000)</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Unlike <c>Message</c>, the text goes here WITHOUT encoding, so the
    /// limit is directly visible. But the source is the same — an <c>ex.Message</c> of arbitrary
    /// length — and the trap is the same: a failure whose message lists a hundred
    /// entities would turn the failure record into a second exception.
    /// </remarks>
    public const int MaxErrorLength = 2000;

    /// <summary>Registers the start of a job.</summary>
    /// <summary>
    /// Records the QUEUING of a job.
    /// </summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="jobCode">Job code.</param>
    /// <param name="utcNow">Moment of queuing in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ A separate step from <see cref="StartAsync"/>, and not out of pedantry. Between
    /// the <c>202</c> response with <c>jobId</c> and the job start, time passes; without
    /// this record a client that polls the state immediately gets <c>404</c> for
    /// a job that has just been accepted — and thinks it was lost.
    /// </remarks>
    /// <param name="createdByUserId">Who queued the job; <c>null</c> — a system one (Q-156).</param>
    /// <param name="correlationId">Correlation of the queuing request (BE-08).</param>
    /// <param name="documentId">Job document; <c>null</c> — not a document job (BE-08).</param>
    /// <param name="fanOutParentJobId">
    /// ✎ UAT recalc-progress (08.11): parent of a child job scheduled by Quartz. The database queue writes it from the payload
    /// itself; the Quartz mirror row had no payload, and a project recalculation 1 s after scheduling was read as
    /// "finished" (<c>GetFanOutAsync</c> saw no children). <c>null</c> — not a child.
    /// </param>
    public Task QueueAsync(
        string jobId, string jobCode, DateTime utcNow, CancellationToken ct, int? createdByUserId = null,
        string? correlationId = null, long? documentId = null, string? fanOutParentJobId = null);

    /// <summary>Registers the start of a run.</summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="jobCode">Job code.</param>
    /// <param name="utcNow">Moment of start in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="attempt">Attempt number from 1 (BE-08).</param>
    /// <param name="correlationId">Correlation of the run (BE-08); <c>null</c> — keep the existing one.</param>
    public Task StartAsync(
        string jobId, string jobCode, DateTime utcNow, CancellationToken ct, int attempt = 1,
        string? correlationId = null);

    /// <summary>Updates progress.</summary>
    public Task ReportAsync(string jobId, int percent, string? message, DateTime utcNow, CancellationToken ct);

    /// <summary>Records completion; <paramref name="errorCode"/> — the catalog code on failure (BE-08).</summary>
    public Task FinishAsync(
        string jobId, string state, string? errorMessage, DateTime utcNow, CancellationToken ct,
        string? errorCode = null);

    /// <summary>
    /// Returns a previously failed job to the "queued" state (D-134, No. 11 T10 #40).
    /// </summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="utcNow">Moment of the manual restart in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> — there is no progress record (the job never existed).</returns>
    /// <remarks>
    /// ⚠ Without <c>jobCode</c>: the record already exists (this is precisely a RE-start), and a repeated
    /// <see cref="QueueAsync"/> here would mean fetching the job code with a separate
    /// query for a value that already lies in the same row.
    /// </remarks>
    public Task<bool> RestartAsync(string jobId, DateTime utcNow, CancellationToken ct);

    /// <summary>Job state; <c>null</c> — there is no such job.</summary>
    public Task<JobStatus?> FindAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Summary of the child jobs scheduled by this parent; <c>null</c> — no children.
    /// </summary>
    /// <param name="parentJobId">Parent job identifier.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<FanOutStatus?> GetFanOutAsync(string parentJobId, CancellationToken ct);

    /// <summary>Who queued the job; <c>null</c> — a system one, or there is no such job (Q-156).</summary>
    public Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct);

    /// <summary>Latest jobs, newest first.</summary>
    /// <param name="filter">
    /// Narrowing of the list (BE-08). <see cref="JobListFilter.CreatedByUserId"/>
    /// comes only from <c>ICurrentUser</c> — see the note in the type itself.
    /// </param>
    /// <param name="limit">How many to return.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ The filter is applied in the QUERY, not after it. Filtering in memory
    /// would mean "read the 50 latest jobs of the system and keep your own": the owner
    /// of a single job would see an empty list precisely when the system
    /// is busy — that is, when they are looking.
    /// </remarks>
    public Task<IReadOnlyList<JobSummary>> ListRecentAsync(
        JobListFilter filter, int limit, CancellationToken ct);

    /// <summary>
    /// Queue counters for the "Jobs" screen metrics strip: active ones and the summary for the last day.
    /// </summary>
    /// <param name="createdByUserId">
    /// Author; <c>null</c> — jobs of all authors. Taken only from <c>ICurrentUser</c>
    /// in the handler (see <see cref="JobListFilter.CreatedByUserId"/>).
    /// </param>
    /// <param name="utcNow">Reference moment for "for the last day" in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ One aggregate in the query, without reading rows: the "latest 50" list does not
    /// honestly give these numbers.
    /// </remarks>
    public Task<JobsSummary> SummarizeAsync(int? createdByUserId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Confirms that the job is still being run by this process.
    /// </summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="utcNow">Moment of the beat in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Beaten by the OWNER process (<c>QuartzJobAdapter</c>) while the job runs.
    /// Without this, a long import that does not report percentages for an hour would look
    /// abandoned to <see cref="FailStaleAsync"/> — and fixing the cleanup defect
    /// would simply replace one false failure with another.
    ///
    /// ⚠ A beat is NOT progress: <c>Percent</c>, <c>Message</c> and
    /// <c>UpdatedAt</c> stay untouched.
    ///
    /// ⚠ Returns <c>false</c> when the row is no longer active (not
    /// <c>Running</c>/<c>Queued</c>): it was closed from outside — by a cancellation from
    /// another instance (<see cref="CancelActiveAsync"/>) or by cleanup. The owner
    /// uses this answer to check whether it was asked to stop.
    /// </remarks>
    public Task<bool> HeartbeatAsync(string jobId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Beat for jobs that this process HOLDS in the queue but does not run yet.
    /// </summary>
    /// <param name="jobIds">Job identifiers from the local scheduler.</param>
    /// <param name="utcNow">Moment of the beat in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many active rows were confirmed.</returns>
    /// <remarks>
    /// ⛔ Without this, the periodic cleanup (<see cref="FailStaleAsync"/>) would fail
    /// LIVE jobs that simply stand in the queue for a long time (the Quartz pool is busy
    /// with collection) or wait for a retry: nobody beats in the queue except queuing.
    /// The queue is in-memory, so a row that no process confirms is really
    /// abandoned — its queue burned down together with the process.
    /// </remarks>
    public Task<int> KeepAliveAsync(IReadOnlyCollection<string> jobIds, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Marks a job <c>Cancelled</c> if it is still active (U3).
    /// </summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="utcNow">Moment of cancellation in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>true</c> — the row was <c>Running</c>/<c>Queued</c> and became <c>Cancelled</c>.</returns>
    /// <remarks>
    /// ⚠ A conditional write: a finished job (<c>Succeeded</c>/<c>Failed</c>) keeps its
    /// state — the cancellation came late, and the truth follows the result.
    /// This same write is a signal to another instance: its beat
    /// (<see cref="HeartbeatAsync"/>) sees an inactive row and cancels
    /// the job locally, and the queued item does not start at all.
    /// </remarks>
    public Task<bool> CancelActiveAsync(string jobId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// How many active jobs have had no beat for longer than <see cref="StaleAfter"/> (U16).
    /// </summary>
    /// <param name="utcNow">Current moment in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<StaleJobsSummary> SummarizeStaleAsync(DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// How many jobs were closed <c>Failed</c> with the <paramref name="messageKey"/> envelope since
    /// <paramref name="sinceUtc"/> (D-2 of review O1: the postponement ceiling is exhausted).
    /// </summary>
    /// <param name="messageKey">Catalog key in the <c>Message</c> envelope.</param>
    /// <param name="sinceUtc">Lower bound of <c>UpdatedAt</c> (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<int> CountFailedWithMessageKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// How many jobs were closed <c>Succeeded</c> with the <paramref name="messageKey"/> envelope since
    /// <paramref name="sinceUtc"/> (PRD-13: the recalculation exceeded its budget, but finished).
    /// </summary>
    /// <param name="messageKey">Catalog key in the <c>Message</c> envelope.</param>
    /// <param name="sinceUtc">Lower bound of <c>UpdatedAt</c> (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<int> CountSucceededWithMessageKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// <c>Message</c> envelope of the LATEST job closed <c>Succeeded</c> with the
    /// <paramref name="messageKey"/> envelope since <paramref name="sinceUtc"/>; <c>null</c> — there is none
    /// (CL-5: whether the latest <c>NotificationJob</c> summary reached anyone at all).
    /// </summary>
    /// <param name="messageKey">Catalog key in the <c>Message</c> envelope.</param>
    /// <param name="sinceUtc">Lower bound of <c>UpdatedAt</c> (UTC).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string?> LatestSucceededMessageWithKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// Deletes COMPLETED records older than <paramref name="olderThan"/> (audit P2).
    /// </summary>
    /// <param name="olderThan">Bound: those completed before this moment are deleted.</param>
    /// <param name="batch">How many rows per call.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many were deleted.</returns>
    public Task<int> PurgeFinishedAsync(DateTime olderThan, int batch, CancellationToken ct);

    /// <summary>
    /// Deletes ROUTINE successful jobs (formula recalculation after a cell edit) older than <paramref name="olderThan"/>.
    /// </summary>
    /// <param name="olderThan">Bound: routine closed <c>Succeeded</c> before this moment is deleted.</param>
    /// <param name="batch">How many rows per call.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many were deleted.</returns>
    /// <remarks>
    /// ✎ PERF-15 (audit 21.11): the "My tasks" feed hides routine BEFORE <c>Take(limit)</c>, so every poll walks along
    /// the author index through all its rows that lie between the fresh ones (the editor accumulates thousands of them over the 30-day retention).
    /// Successful routine is needed by nobody after a day; failures and cancellations stay for the general
    /// <see cref="RetainFinishedFor"/>.
    /// </remarks>
    public Task<int> PurgeRoutineSucceededAsync(DateTime olderThan, int batch, CancellationToken ct);

    /// <summary>How long to keep successful routine jobs (PERF-15): a day — nobody looks at them longer.</summary>
    public static readonly TimeSpan RetainRoutineSucceededFor = TimeSpan.FromHours(24);

    /// <summary>
    /// How long to keep completed progress records (audit P2).
    /// </summary>
    /// <remarks>
    /// ⚠ A judgement, not a requirement: 30 days cover the reporting month and the analysis of
    /// an incident within it. The <c>/jobs</c> feed is polled every 3–30 s, and every
    /// cell edit queues a recalculation job — without a bound the table grows
    /// by the number of edits per day forever.
    /// </remarks>
    public static readonly TimeSpan RetainFinishedFor = TimeSpan.FromDays(30);

    /// <summary>
    /// Marks ABANDONED <c>Running</c>/<c>Queued</c> jobs as <c>Failed</c>.
    /// </summary>
    /// <param name="reason">Reason that goes into <c>Error</c>.</param>
    /// <param name="utcNow">Moment of marking in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many records were marked.</returns>
    /// <remarks>
    /// ⛔ Called at application START and PERIODICALLY (U4, cleanup in
    /// <c>RecurringScheduleService</c>). A job that a process
    /// was running at the moment of a crash stays `Running` in the database forever — the process
    /// that was supposed to mark it `Failed` no longer exists. Without this method
    /// such a record shows the operator a job that has been "running" for months.
    /// Only at start is not enough: a restart shorter than <see cref="StaleAfter"/>
    /// left abandoned rows alive until the NEXT long restart.
    ///
    /// ⛔ The previous version had NO staleness predicate at all: it
    /// failed every `Running`/`Queued` row it saw. There are several instances in the
    /// deployment (the target is 100 simultaneous users), so a
    /// restart of instance B killed the recalculations, exports and imports that
    /// instance A was running at that moment, and the user saw the failure of a job that
    /// actually finished successfully. Now a job is considered abandoned only if
    /// its beat (<see cref="HeartbeatAsync"/>) has been frozen for longer than
    /// <see cref="StaleAfter"/>.
    ///
    /// ⛔ Database queue rows (<c>Lane IS NOT NULL</c>) are outside this method (P3,
    /// queue contract §1): they are closed only by an expired lease.
    /// </remarks>
    public Task<int> FailStaleAsync(string reason, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Marks <c>Failed</c> the active jobs of PREVIOUS processes of this machine and of
    /// THIS SAME ROLE — regardless of beat freshness.
    /// </summary>
    /// <param name="machineName">
    /// FULL name of this machine: from it the implementation builds both the short name of the
    /// <c>InstanceId</c> prefix and the name of old-format rows.
    /// </param>
    /// <param name="role">
    /// Process role (<c>api</c>, <c>wrk</c>; P3). Rows of another role on the same machine
    /// are not touched: the Api and the worker on one host do not close each other's
    /// jobs. The <c>api</c> role also closes rows of the old format
    /// <c>{machine}/{GUID}</c> — only the Api wrote them.
    /// </param>
    /// <param name="currentInstanceId">Identifier of the current process — its rows are not touched.</param>
    /// <param name="reason">Reason that goes into <c>Error</c>.</param>
    /// <param name="utcNow">Moment of marking in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many records were marked.</returns>
    /// <remarks>
    /// ⛔ Only at START. A restart shorter than <see cref="StaleAfter"/>
    /// would otherwise leave the previous process's rows "alive" for another ~6 minutes. Rows of other
    /// machines and rows without <c>InstanceId</c> are outside this method
    /// (<see cref="FailStaleAsync"/>). Database queue rows (<c>Lane IS NOT NULL</c>)
    /// are outside it too: they are closed only by an expired lease.
    /// </remarks>
    public Task<int> FailPreviousInstanceAsync(
        string machineName, string role, string currentInstanceId, string reason, DateTime utcNow,
        CancellationToken ct);
}

/// <summary>Active jobs without a beat for longer than <see cref="IJobProgressStore.StaleAfter"/>.</summary>
/// <param name="Count">How many.</param>
/// <param name="OldestHeartbeatAt">Oldest beat; <c>null</c> — there are none or there has never been a beat.</param>
public sealed record StaleJobsSummary(int Count, DateTime? OldestHeartbeatAt);

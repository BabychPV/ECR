namespace Ecr.Application.Ports;

/// <summary>State of a request to restore a year from the archive (<c>itg.ArchiveTransferRequest.Status</c>).</summary>
public static class ArchiveRestoreStatus
{
    /// <summary>Waiting for the nightly conductor.</summary>
    public const string Pending = "Pending";

    /// <summary>The year is restored, the project is in work.</summary>
    public const string Done = "Done";

    /// <summary>
    /// The procedure or the final transaction failed; the archive is unchanged or the data is already hot (see the maintenance journal).
    /// ✎ restore-retry: final only after <see cref="ArchiveRestoreRetry.MaxAttempts"/> failures in a row; before that the request
    /// returns to <see cref="Pending"/> (<see cref="IArchiveRestoreQueue.RetryAsync"/>).
    /// </summary>
    public const string Failed = "Failed";

    /// <summary>The procedure's safeguard refused before any write.</summary>
    public const string Refused = "Refused";

    /// <summary>✎ archive-tails: cancelled by a person before the night began; the conductor does not take such a request.</summary>
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// ✎ restore-retry (owner decision 16.12): automatic retry of the nightly restore after a TECHNICAL failure.
/// </summary>
/// <remarks>
/// <para>
/// Only a failure is retried (<see cref="ArchiveRestoreStatus.Failed"/>): the request returns to
/// <see cref="ArchiveRestoreStatus.Pending"/> with an increased <c>Attempts</c> and the last error in <c>Error</c>; the next night
/// the conductor takes it again; the rest of that night is, as before, not done. After the <see cref="MaxAttempts"/>-th failure — a final
/// <see cref="ArchiveRestoreStatus.Failed"/> and the <c>RestoreFailed</c> mail.
/// </para>
/// <para>
/// ⛔ A safeguard refusal (<see cref="ArchiveRestoreStatus.Refused"/>, 50015 — data or checksum, a person is needed) and
/// cancellation (<see cref="ArchiveRestoreStatus.Cancelled"/>) are NOT retried.
/// </para>
/// </remarks>
public static class ArchiveRestoreRetry
{
    /// <summary>How many times in total (first attempt plus retries) the conductor tries to restore a year before giving up.</summary>
    public const int MaxAttempts = 3;

    /// <summary>Whether the request will be retried after this night's failure.</summary>
    /// <param name="status">How the night ended (<see cref="ArchiveRestoreStatus.Failed"/> or <see cref="ArchiveRestoreStatus.Refused"/>).</param>
    /// <param name="attemptsBefore">Failed attempts before this night (<see cref="ArchiveRestoreRequest.Attempts"/>).</param>
    public static bool WillRetry(string status, int attemptsBefore)
        => status == ArchiveRestoreStatus.Failed && attemptsBefore + 1 < MaxAttempts;
}

/// <summary>Request to restore a project's year from the archive.</summary>
/// <param name="Id">Request.</param>
/// <param name="Year">Year (the partition is shared: restored for all projects of the year).</param>
/// <param name="ProjectId">Project being returned to work.</param>
/// <param name="RequestedBy">Who asked (the author in the journal after the nightly run too).</param>
/// <param name="Reason">Reason (≤ 400).</param>
/// <param name="WindowOffsetDays">New own window offset; <c>null</c> = "as in the system".</param>
/// <param name="CreatedAt">When requested (UTC).</param>
/// <param name="Attempts">✎ restore-retry: failed (technical failure) nightly attempts so far; 0 = not tried yet or did not fail.</param>
public sealed record ArchiveRestoreRequest(
    long Id, int Year, int ProjectId, int RequestedBy, string Reason, int? WindowOffsetDays, DateTime CreatedAt, int Attempts = 0);

/// <summary>
/// ✎ project-window (stage 7, portion 2, P8a, §10.5): queue of year restores from the archive — <c>itg.ArchiveTransferRequest</c> (outside
/// the EF model, <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⛔ Writes use raw SQL in the caller's transaction, without its own commit: the queue row is committed together with the action journal, and
/// completion together with returning the project to work. The queue neither reads nor writes <c>arc.*</c>.
/// </remarks>
public interface IArchiveRestoreQueue
{
    /// <summary>The project's waiting request (under <c>UPDLOCK, HOLDLOCK</c>); <c>null</c> = none.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<ArchiveRestoreRequest?> FindPendingAsync(int projectId, CancellationToken ct);

    /// <summary>All waiting requests, oldest first.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<ArchiveRestoreRequest>> ListPendingAsync(CancellationToken ct);

    /// <summary>Enqueues a request; returns its Id.</summary>
    /// <param name="request">Request (<see cref="ArchiveRestoreRequest.Id"/> is ignored).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<long> EnqueueAsync(ArchiveRestoreRequest request, CancellationToken ct);

    /// <summary>
    /// Closes a waiting request with state <paramref name="status"/>; <c>false</c> = the request is no longer waiting. ✎ restore-retry:
    /// <see cref="ArchiveRestoreStatus.Failed"/> adds an attempt to <c>Attempts</c>; <paramref name="errorCode"/> <c>null</c>
    /// keeps the previous error (retry history).
    /// </summary>
    /// <param name="id">Request.</param>
    /// <param name="status"><see cref="ArchiveRestoreStatus"/>.</param>
    /// <param name="at">When (UTC).</param>
    /// <param name="errorCode">Error number or exception type; no text.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> CompleteAsync(long id, string status, DateTime at, string? errorCode, CancellationToken ct);

    /// <summary>
    /// ✎ restore-retry: a technical failure, but attempts remain — the request stays <see cref="ArchiveRestoreStatus.Pending"/>,
    /// <c>Attempts</c> + 1, <c>Error</c> is the last error. <c>false</c> = the request is no longer waiting (cancelled).
    /// </summary>
    /// <param name="id">Request.</param>
    /// <param name="errorCode">Error number or exception type; no text.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> RetryAsync(long id, string errorCode, CancellationToken ct);
}

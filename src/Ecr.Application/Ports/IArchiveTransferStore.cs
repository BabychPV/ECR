using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window (stage 7, portion 2, P7a, §10.3): facts for the planner of the nightly year transfer to the archive — read only.
/// </summary>
public interface IArchiveTransferStore
{
    /// <summary>Projects with periods (WITHOUT tracking: the readiness assessment shifts period states in memory, they must not be saved).</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<Project>> ListProjectsWithPeriodsAsync(CancellationToken ct);

    /// <summary>Existing <c>pf_ByPeriodKey</c> boundaries in the range (inclusive) — the same source read by <c>PartitionCheckJob</c>.</summary>
    /// <param name="fromKey">From.</param>
    /// <param name="toKey">To (inclusive).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> PartitionBoundsAsync(int fromKey, int toKey, CancellationToken ct);
}

/// <summary>
/// ✎ integ-archive-test-trigger: marker of the nightly transfer conductor — so that a manual run FOR TEST STANDS ONLY
/// (<see cref="Projects.Archive.ArchiveTransferManualRunHandler"/>) can enqueue it without seeing the implementation from
/// <c>Ecr.Infrastructure</c>. The schedule enqueues the same job by the concrete class.
/// </summary>
public interface IArchiveTransferJob : IBackgroundJob;

/// <summary>Nightly transfer mail.</summary>
public enum ArchiveTransferMail
{
    /// <summary>03:45 — announced: at 04:00 background jobs will pause, the year will move to the archive.</summary>
    Announced = 1,

    /// <summary>Year transferred.</summary>
    Done = 2,

    /// <summary>Postponed to the next night (jobs did not finish by 04:30); nothing changed.</summary>
    Deferred = 3,

    /// <summary>The procedure refused or failed; the data is in place.</summary>
    Failed = 4,

    /// <summary>✎ P8a: the project was returned from the archive to work (immediately or after the nightly year restore).</summary>
    Unarchived = 5,

    /// <summary>✎ P8a: the nightly year restore from the archive refused or failed; the project stays in the archive.</summary>
    RestoreFailed = 6,

    /// <summary>✎ restore-tails: 03:45 — announced: at 04:00 the year restore from the archive starts, editing is paused.</summary>
    RestoreAnnounced = 7,

    /// <summary>✎ restore-tails: restore postponed (jobs did not finish by 04:30); the request stays in the queue for the next night.</summary>
    RestoreDeferred = 8,

    /// <summary>
    /// ✎ restore-tails: the same as <see cref="Unarchived"/>, but the nightly restore extended the window to the restore date + 7 days
    /// (P9): the requested window would already have ended earlier for that night.
    /// </summary>
    UnarchivedWindowExtended = 9,

    /// <summary>
    /// ✎ restore-retry: the nightly restore failed technically, but attempts remain — the request stays in the queue, the next night tries again
    /// (attempt <c>{attempt}</c> of <c>{maxAttempts}</c>); sent to the requester and the project owner.
    /// </summary>
    RestoreRetrying = 10,
}

/// <summary>
/// ✎ project-window (stage 7, portion 2, P7a): nightly transfer mails to the owners (without them — to roles with management) of the year's projects.
/// Implementation — <see cref="Projects.Archive.ArchiveReadinessMailNotifier"/>; the queue has no own <c>SaveChanges</c>.
/// </summary>
public interface IArchiveTransferNotifier
{
    /// <summary>Puts a mail into the queue.</summary>
    /// <param name="kind">Mail kind.</param>
    /// <param name="projectIds">Projects of the year (recipients — their owners or roles with management, without repeats).</param>
    /// <param name="args">Substitutions: <c>year</c>, <c>projects</c>, <c>startsAt</c>, <c>duration</c>, <c>rowsMoved</c>, <c>reason</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task TransferAsync(
        ArchiveTransferMail kind, IReadOnlyList<int> projectIds, IReadOnlyDictionary<string, string> args, CancellationToken ct);

    /// <summary>
    /// ✎ restore-tails: mail about the nightly restore from the archive (<see cref="ArchiveTransferMail.RestoreAnnounced"/>,
    /// <see cref="ArchiveTransferMail.RestoreDeferred"/>, ✎ restore-retry — <see cref="ArchiveTransferMail.RestoreRetrying"/>) — to the requester and the project owner (without them — to roles with
    /// management), without repeats. The queue has no own <c>SaveChanges</c>.
    /// </summary>
    /// <param name="kind">Mail kind.</param>
    /// <param name="projectId">Project being restored.</param>
    /// <param name="requestedBy">Who requested the restore.</param>
    /// <param name="args">Substitutions: <c>year</c>, <c>projects</c>, <c>startsAt</c>, <c>reason</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task RestoreAsync(
        ArchiveTransferMail kind, int projectId, int requestedBy, IReadOnlyDictionary<string, string> args, CancellationToken ct);
}

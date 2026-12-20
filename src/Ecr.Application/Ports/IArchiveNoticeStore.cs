namespace Ecr.Application.Ports;

/// <summary>Kind of archive mail for which the last send is remembered.</summary>
public enum ArchiveNoticeKind : byte
{
    /// <summary>"Window closed, year not ready for the archive".</summary>
    NotReady = 1,
}

/// <summary>Last mail of a kind sent: fingerprint of the blockers and the moment.</summary>
/// <param name="BlockersHash">SHA-256 of the blockers list (<c>ArchiveReadinessMailNotifier.BlockersHash</c>).</param>
/// <param name="SentAt">When queued (UTC).</param>
public sealed record ArchiveNotice(byte[] BlockersHash, DateTime SentAt);

/// <summary>
/// ✎ project-window (stage 7, portion 2, P2): throttling of repeated archive mails — <c>sys_ecr.ArchiveNotice</c> (outside the EF model,
/// <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⛔ Reads and writes use raw SQL in the caller's transaction (archive mark, <c>IUnitOfWork.ExecuteInTransactionAsync</c>), without
/// its own commit: the blockers fingerprint and the mail queue row are committed together or not at all. <c>arc.*</c> is not touched.
/// </remarks>
public interface IArchiveNoticeStore
{
    /// <summary>Last mail of a kind for a project (under <c>UPDLOCK, HOLDLOCK</c>: two runs will not send two mails); <c>null</c> = none yet.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="kind">Kind.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<ArchiveNotice?> FindAsync(int projectId, ArchiveNoticeKind kind, CancellationToken ct);

    /// <summary>Remembers a sent mail (insert or replace).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="kind">Kind.</param>
    /// <param name="notice">Fingerprint and moment.</param>
    /// <param name="ct">Cancellation.</param>
    public Task SaveAsync(int projectId, ArchiveNoticeKind kind, ArchiveNotice notice, CancellationToken ct);

    /// <summary>Forgets all mails of a project (project archived: the next unreadiness starts again from the first mail).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    public Task ClearAsync(int projectId, CancellationToken ct);
}

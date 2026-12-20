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
    /// <summary>Останній лист виду для проєкту (під <c>UPDLOCK, HOLDLOCK</c>: два прогони не надішлють двох листів); <c>null</c> — не було.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="kind">Вид.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ArchiveNotice?> FindAsync(int projectId, ArchiveNoticeKind kind, CancellationToken ct);

    /// <summary>Запам'ятовує надісланий лист (вставка або заміна).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="kind">Вид.</param>
    /// <param name="notice">Відбиток і момент.</param>
    /// <param name="ct">Скасування.</param>
    public Task SaveAsync(int projectId, ArchiveNoticeKind kind, ArchiveNotice notice, CancellationToken ct);

    /// <summary>Забуває всі листи проєкту (проєкт заархівовано: наступна неготовність — знову з першого листа).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task ClearAsync(int projectId, CancellationToken ct);
}

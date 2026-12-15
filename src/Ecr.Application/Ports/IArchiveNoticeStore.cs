namespace Ecr.Application.Ports;

/// <summary>Вид листа про архів, для якого пам'ятається останнє надсилання.</summary>
public enum ArchiveNoticeKind : byte
{
    /// <summary>«Вікно закрите, рік не готовий до архіву».</summary>
    NotReady = 1,
}

/// <summary>Останній надісланий лист виду: відбиток причин і момент.</summary>
/// <param name="BlockersHash">SHA-256 переліку причин (<c>ArchiveReadinessMailNotifier.BlockersHash</c>).</param>
/// <param name="SentAt">Коли поставлено в чергу (UTC).</param>
public sealed record ArchiveNotice(byte[] BlockersHash, DateTime SentAt);

/// <summary>
/// ✎ project-window (етап 7, порція 2, P2): приборкання повторів листів про архів — <c>sys_ecr.ArchiveNotice</c> (поза моделлю EF,
/// <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⛔ Читання й запис — сирим SQL у транзакції викликача (позначка архіву, <c>IUnitOfWork.ExecuteInTransactionAsync</c>), без
/// власного коміту: відбиток причин і рядок черги листа комітяться разом або жоден. <c>arc.*</c> не чіпається.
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

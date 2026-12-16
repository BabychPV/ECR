namespace Ecr.Application.Ports;

/// <summary>Стан запиту повернення року з архіву (<c>itg.ArchiveTransferRequest.Status</c>).</summary>
public static class ArchiveRestoreStatus
{
    /// <summary>Чекає нічного диригента.</summary>
    public const string Pending = "Pending";

    /// <summary>Рік повернуто, проєкт у роботі.</summary>
    public const string Done = "Done";

    /// <summary>Процедура чи завершальна транзакція впала; архів не змінено або дані вже гарячі (див. журнал обслуговування).</summary>
    public const string Failed = "Failed";

    /// <summary>Запобіжник процедури відмовив до будь-якого запису.</summary>
    public const string Refused = "Refused";

    /// <summary>✎ archive-tails: скасовано людиною до початку ночі; диригент такого запиту не бере.</summary>
    public const string Cancelled = "Cancelled";
}

/// <summary>Запит повернення року проєкту з архіву.</summary>
/// <param name="Id">Запит.</param>
/// <param name="Year">Рік (партиція спільна: повертається всім проєктам року).</param>
/// <param name="ProjectId">Проєкт, який повертають у роботу.</param>
/// <param name="RequestedBy">Хто попросив (автор у журналі й після нічного виконання).</param>
/// <param name="Reason">Причина (≤ 400).</param>
/// <param name="WindowOffsetDays">Нове власне зміщення вікна; <c>null</c> — «як у системі».</param>
/// <param name="CreatedAt">Коли попросили (UTC).</param>
public sealed record ArchiveRestoreRequest(
    long Id, int Year, int ProjectId, int RequestedBy, string Reason, int? WindowOffsetDays, DateTime CreatedAt);

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8a, §10.5): черга повернень року з архіву — <c>itg.ArchiveTransferRequest</c> (поза
/// моделлю EF, <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⛔ Запис — сирим SQL у транзакції викликача, без власного коміту: рядок черги комітиться разом із журналом дії, а
/// завершення — разом із поверненням проєкту в роботу. <c>arc.*</c> черга не читає й не пише.
/// </remarks>
public interface IArchiveRestoreQueue
{
    /// <summary>Чекаючий запит проєкту (під <c>UPDLOCK, HOLDLOCK</c>); <c>null</c> — немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ArchiveRestoreRequest?> FindPendingAsync(int projectId, CancellationToken ct);

    /// <summary>Усі чекаючі запити, найстаріші першими.</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ArchiveRestoreRequest>> ListPendingAsync(CancellationToken ct);

    /// <summary>Ставить запит у чергу; повертає його Id.</summary>
    /// <param name="request">Запит (<see cref="ArchiveRestoreRequest.Id"/> ігнорується).</param>
    /// <param name="ct">Скасування.</param>
    public Task<long> EnqueueAsync(ArchiveRestoreRequest request, CancellationToken ct);

    /// <summary>Закриває чекаючий запит станом <paramref name="status"/>; <c>false</c> — запит уже не чекає.</summary>
    /// <param name="id">Запит.</param>
    /// <param name="status"><see cref="ArchiveRestoreStatus"/>.</param>
    /// <param name="at">Коли (UTC).</param>
    /// <param name="errorCode">Номер помилки чи тип винятку; без тексту.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> CompleteAsync(long id, string status, DateTime at, string? errorCode, CancellationToken ct);
}

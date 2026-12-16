namespace Ecr.Application.Ports;

/// <summary>Стан запиту повернення року з архіву (<c>itg.ArchiveTransferRequest.Status</c>).</summary>
public static class ArchiveRestoreStatus
{
    /// <summary>Чекає нічного диригента.</summary>
    public const string Pending = "Pending";

    /// <summary>Рік повернуто, проєкт у роботі.</summary>
    public const string Done = "Done";

    /// <summary>
    /// Процедура чи завершальна транзакція впала; архів не змінено або дані вже гарячі (див. журнал обслуговування).
    /// ✎ restore-retry: остаточно — лише після <see cref="ArchiveRestoreRetry.MaxAttempts"/> збоїв поспіль; до того запит
    /// повертається в <see cref="Pending"/> (<see cref="IArchiveRestoreQueue.RetryAsync"/>).
    /// </summary>
    public const string Failed = "Failed";

    /// <summary>Запобіжник процедури відмовив до будь-якого запису.</summary>
    public const string Refused = "Refused";

    /// <summary>✎ archive-tails: скасовано людиною до початку ночі; диригент такого запиту не бере.</summary>
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// ✎ restore-retry (рішення власника 16.12): автоматичний повтор нічного повернення після ТЕХНІЧНОГО збою.
/// </summary>
/// <remarks>
/// <para>
/// Повторюється лише збій (<see cref="ArchiveRestoreStatus.Failed"/>): запит повертається в
/// <see cref="ArchiveRestoreStatus.Pending"/> зі збільшеним <c>Attempts</c> і останньою помилкою в <c>Error</c>, наступної ночі
/// диригент бере його знову; решта тієї ночі, як і раніше, не робиться. Після <see cref="MaxAttempts"/>-го збою — остаточний
/// <see cref="ArchiveRestoreStatus.Failed"/> і лист <c>RestoreFailed</c>.
/// </para>
/// <para>
/// ⛔ Відмова запобіжника (<see cref="ArchiveRestoreStatus.Refused"/>, 50015 — дані чи контрольна сума, потрібна людина) і
/// скасування (<see cref="ArchiveRestoreStatus.Cancelled"/>) НЕ повторюються.
/// </para>
/// </remarks>
public static class ArchiveRestoreRetry
{
    /// <summary>Скільки разів усього (перша спроба плюс повтори) диригент пробує повернути рік, перш ніж здатися.</summary>
    public const int MaxAttempts = 3;

    /// <summary>Чи піде запит на повтор після збою цієї ночі.</summary>
    /// <param name="status">Чим закінчилась ніч (<see cref="ArchiveRestoreStatus.Failed"/> чи <see cref="ArchiveRestoreStatus.Refused"/>).</param>
    /// <param name="attemptsBefore">Невдалих спроб до цієї ночі (<see cref="ArchiveRestoreRequest.Attempts"/>).</param>
    public static bool WillRetry(string status, int attemptsBefore)
        => status == ArchiveRestoreStatus.Failed && attemptsBefore + 1 < MaxAttempts;
}

/// <summary>Запит повернення року проєкту з архіву.</summary>
/// <param name="Id">Запит.</param>
/// <param name="Year">Рік (партиція спільна: повертається всім проєктам року).</param>
/// <param name="ProjectId">Проєкт, який повертають у роботу.</param>
/// <param name="RequestedBy">Хто попросив (автор у журналі й після нічного виконання).</param>
/// <param name="Reason">Причина (≤ 400).</param>
/// <param name="WindowOffsetDays">Нове власне зміщення вікна; <c>null</c> — «як у системі».</param>
/// <param name="CreatedAt">Коли попросили (UTC).</param>
/// <param name="Attempts">✎ restore-retry: невдалих (технічний збій) нічних спроб досі; 0 — ще не пробували чи не падало.</param>
public sealed record ArchiveRestoreRequest(
    long Id, int Year, int ProjectId, int RequestedBy, string Reason, int? WindowOffsetDays, DateTime CreatedAt, int Attempts = 0);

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

    /// <summary>
    /// Закриває чекаючий запит станом <paramref name="status"/>; <c>false</c> — запит уже не чекає. ✎ restore-retry:
    /// <see cref="ArchiveRestoreStatus.Failed"/> додає спробу до <c>Attempts</c>; <paramref name="errorCode"/> <c>null</c>
    /// лишає попередню помилку (історія повторів).
    /// </summary>
    /// <param name="id">Запит.</param>
    /// <param name="status"><see cref="ArchiveRestoreStatus"/>.</param>
    /// <param name="at">Коли (UTC).</param>
    /// <param name="errorCode">Номер помилки чи тип винятку; без тексту.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> CompleteAsync(long id, string status, DateTime at, string? errorCode, CancellationToken ct);

    /// <summary>
    /// ✎ restore-retry: технічний збій, але спроби ще є — запит лишається <see cref="ArchiveRestoreStatus.Pending"/>,
    /// <c>Attempts</c> + 1, <c>Error</c> — остання помилка. <c>false</c> — запит уже не чекає (скасовано).
    /// </summary>
    /// <param name="id">Запит.</param>
    /// <param name="errorCode">Номер помилки чи тип винятку; без тексту.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> RetryAsync(long id, string errorCode, CancellationToken ct);
}

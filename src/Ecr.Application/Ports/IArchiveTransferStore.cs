using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a, §10.3): факти для планувальника нічного перенесення року в архів — лише читання.
/// </summary>
public interface IArchiveTransferStore
{
    /// <summary>Проєкти з періодами (БЕЗ відстеження: оцінка готовності зсуває стани періодів у пам'яті, зберігати їх не можна).</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<Project>> ListProjectsWithPeriodsAsync(CancellationToken ct);

    /// <summary>Наявні межі <c>pf_ByPeriodKey</c> у діапазоні (включно) — те саме джерело, що читає <c>PartitionCheckJob</c>.</summary>
    /// <param name="fromKey">Від.</param>
    /// <param name="toKey">До (включно).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<int>> PartitionBoundsAsync(int fromKey, int toKey, CancellationToken ct);
}

/// <summary>Лист нічного перенесення.</summary>
public enum ArchiveTransferMail
{
    /// <summary>03:45 — оголошено: о 04:00 фонові задачі стануть на паузу, рік переїде в архів.</summary>
    Announced = 1,

    /// <summary>Рік перенесено.</summary>
    Done = 2,

    /// <summary>Відкладено до наступної ночі (задачі не завершились до 04:30); нічого не змінено.</summary>
    Deferred = 3,

    /// <summary>Процедура відмовила чи впала; дані на місці.</summary>
    Failed = 4,

    /// <summary>✎ P8a: проєкт повернуто з архіву в роботу (одразу чи після нічного повернення року).</summary>
    Unarchived = 5,

    /// <summary>✎ P8a: нічне повернення року з архіву відмовило чи впало; проєкт лишається в архіві.</summary>
    RestoreFailed = 6,
}

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a): листи нічного перенесення власникам (без них — ролям з керуванням) проєктів року.
/// Реалізація — <see cref="Projects.Archive.ArchiveReadinessMailNotifier"/>; черга без власного <c>SaveChanges</c>.
/// </summary>
public interface IArchiveTransferNotifier
{
    /// <summary>Кладе лист у чергу.</summary>
    /// <param name="kind">Вид листа.</param>
    /// <param name="projectIds">Проєкти року (адресати — їхні власники чи ролі з керуванням, без повторів).</param>
    /// <param name="args">Підстановки: <c>year</c>, <c>projects</c>, <c>startsAt</c>, <c>duration</c>, <c>rowsMoved</c>, <c>reason</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task TransferAsync(
        ArchiveTransferMail kind, IReadOnlyList<int> projectIds, IReadOnlyDictionary<string, string> args, CancellationToken ct);
}

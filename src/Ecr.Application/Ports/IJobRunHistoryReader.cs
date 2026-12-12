using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання історії завершених запусків (<c>itg.JobRunHistory</c>) для статистики продуктивності.
/// </summary>
/// <remarks>
/// ⚠ Окремий порт, а не метод <see cref="IJobProgressStore"/>: той має десятки тестових реалізацій, і новий метод
/// ламав би їх без зв'язку з предметом. Тут — лише читання; пишуть історію <c>JobProgressStore.FinishAsync</c> і
/// <c>DbJobQueue</c> у момент завершення запуску.
/// </remarks>
public interface IJobRunHistoryReader
{
    /// <summary>Запуски, що ЗАВЕРШИЛИСЯ у вікні <c>[fromUtc, toUtc)</c>, найновіші першими.</summary>
    /// <param name="fromUtc">Початок вікна, UTC (включно).</param>
    /// <param name="toUtc">Кінець вікна, UTC (не включно).</param>
    /// <param name="createdByUserId">Лише запуски цього автора; <c>null</c> — усі.</param>
    /// <param name="maxRows">Стеля рядків; більше — <see cref="JobRunWindow.Truncated"/>.</param>
    /// <param name="ct">Скасування.</param>
    public Task<JobRunWindow> ReadAsync(
        DateTime fromUtc, DateTime toUtc, int? createdByUserId, int maxRows, CancellationToken ct);

    /// <summary>Назви для показаних груп: коди проєктів, ключі й назви документів, імена авторів.</summary>
    /// <param name="projectIds">Проєкти.</param>
    /// <param name="documentIds">Документи.</param>
    /// <param name="userIds">Автори.</param>
    /// <param name="ct">Скасування.</param>
    public Task<JobRunNames> ResolveNamesAsync(
        IReadOnlyCollection<int> projectIds, IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> userIds,
        CancellationToken ct);
}

/// <summary>Один завершений запуск — рівно те, що потрібно лічбі.</summary>
/// <param name="JobId">Ідентифікатор задачі в журналі.</param>
/// <param name="JobCode">Код задачі (тип).</param>
/// <param name="State">Кінцевий стан.</param>
/// <param name="StartedAt">Старт, UTC.</param>
/// <param name="FinishedAt">Завершення, UTC.</param>
/// <param name="CreatedAt">Постановка в чергу, UTC; <c>null</c> — за розкладом.</param>
/// <param name="Attempt">Номер спроби; <c>null</c> — невідомо.</param>
/// <param name="UserId">Автор; <c>null</c> — системна.</param>
/// <param name="DocumentId">Документ; <c>null</c> — не документна.</param>
/// <param name="ProjectId">Проєкт документа або цілі перерахунку; <c>null</c> — без проєкту.</param>
public readonly record struct JobRun(
    string JobId, string JobCode, string State, DateTime StartedAt, DateTime FinishedAt, DateTime? CreatedAt,
    int? Attempt, int? UserId, long? DocumentId, int? ProjectId);

/// <summary>Запуски вікна.</summary>
/// <param name="Runs">Рядки, найновіші першими.</param>
/// <param name="Truncated">Вікно містить більше рядків, ніж стеля: найстаріші не прочитані.</param>
public sealed record JobRunWindow(IReadOnlyList<JobRun> Runs, bool Truncated);

/// <summary>Назви сутностей для груп статистики.</summary>
/// <param name="ProjectCodes">Код проєкту за ідентифікатором.</param>
/// <param name="Documents">Бізнес-ключ і назва документа за ідентифікатором.</param>
/// <param name="UserNames">Ім'я користувача за ідентифікатором.</param>
public sealed record JobRunNames(
    IReadOnlyDictionary<int, string> ProjectCodes,
    IReadOnlyDictionary<long, (string Key, LocalizedText? Name)> Documents,
    IReadOnlyDictionary<int, string> UserNames);

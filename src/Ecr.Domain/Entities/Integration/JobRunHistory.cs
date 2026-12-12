namespace Ecr.Domain.Entities.Integration;

/// <summary>
/// Один ЗАВЕРШЕНИЙ запуск фонової задачі — рядок для статистики продуктивності (екран «Jobs», вкладка «Statistics»).
/// </summary>
/// <remarks>
/// ⛔ Окрема таблиця, а не читання журналу <see cref="JobProgress"/>: журнал тримає ОДИН рядок на <c>JobId</c>, і
/// планова задача (сталий ідентифікатор Quartz) перезаписує його кожним запуском; успішна рутина зникає за добу
/// (PERF-15), решта — за 30 діб. Тиждень і місяць із журналу були б неповні, а «найчастіша» задача — неправдива.
///
/// ⚠ Рядок пишеться в момент завершення запуску, що ВИКОНУВАВСЯ (<c>Running</c> → <c>Succeeded</c>/<c>Failed</c>/
/// <c>Cancelled</c>): <c>JobProgressStore.FinishAsync</c> (Quartz) і <c>DbJobQueue.CompleteAsync</c>/<c>FailAsync</c>
/// (черга в базі). Задачі, закриті без виконання (скасовані в черзі, поглинуті, покинуті процесом), сюди не
/// потрапляють — тривалості в них немає.
///
/// ⚠ Лише те, що потрібно лічбі: ні повідомлення, ні тексту провалу, ні payload. Строк зберігання — як у технічних
/// журналів (<c>Retention.TechnicalLogDays</c>).
/// </remarks>
public sealed class JobRunHistory
{
    private JobRunHistory() { }

    /// <summary>Створює запис завершеного запуску.</summary>
    /// <param name="jobId">Ідентифікатор задачі в журналі (не унікальний: планова задача має сталий).</param>
    /// <param name="jobCode">Код задачі (тип).</param>
    /// <param name="state">Кінцевий стан: <c>Succeeded</c>, <c>Failed</c> або <c>Cancelled</c>.</param>
    /// <param name="startedAt">Старт запуску, UTC.</param>
    /// <param name="finishedAt">Завершення, UTC.</param>
    /// <param name="createdAt">Постановка в чергу, UTC; <c>null</c> — задача за розкладом.</param>
    /// <param name="attempt">Номер спроби від 1; <c>null</c> — невідомо.</param>
    /// <param name="createdByUserId">Автор; <c>null</c> — системна задача.</param>
    /// <param name="documentId">Документ; <c>null</c> — задача не документна.</param>
    /// <param name="targetKey">Ціль черги (з неї читається проєкт перерахунку); <c>null</c> — немає.</param>
    public JobRunHistory(
        string jobId, string jobCode, string state, DateTime startedAt, DateTime finishedAt, DateTime? createdAt,
        int? attempt, int? createdByUserId, long? documentId, string? targetKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(state);

        JobId = jobId;
        JobCode = jobCode;
        State = state;
        StartedAt = startedAt;
        FinishedAt = finishedAt;
        CreatedAt = createdAt;
        Attempt = attempt;
        CreatedByUserId = createdByUserId;
        DocumentId = documentId;
        TargetKey = targetKey;
    }

    /// <summary>Стани, з якими запуск потрапляє в історію.</summary>
    public static readonly IReadOnlyList<string> RecordedStates = ["Succeeded", "Failed", "Cancelled"];

    /// <summary>Чи записувати перехід: рядок журналу ВИКОНУВАВСЯ і закривається кінцевим станом.</summary>
    /// <param name="stateBefore">Стан рядка журналу до завершення.</param>
    /// <param name="stateAfter">Стан, яким він закривається.</param>
    public static bool Records(string stateBefore, string stateAfter)
        => string.Equals(stateBefore, "Running", StringComparison.Ordinal) && RecordedStates.Contains(stateAfter);

    public long Id { get; private set; }
    public string JobId { get; private set; } = null!;
    public string JobCode { get; private set; } = null!;
    public string State { get; private set; } = null!;
    public DateTime StartedAt { get; private set; }
    public DateTime FinishedAt { get; private set; }
    public DateTime? CreatedAt { get; private set; }
    public int? Attempt { get; private set; }
    public int? CreatedByUserId { get; private set; }
    public long? DocumentId { get; private set; }
    public string? TargetKey { get; private set; }
}

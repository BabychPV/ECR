// src/Ecr.Application/Ports/ICalcSubjectStore.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Сховище суб'єктів розрахунку — розрахунків без документа (DESIGN-pi-composition-methodology §4, людина 09.12 Q4).
/// </summary>
/// <remarks>
/// ⛔ Погоджений період незмінний (B69, AC-3): <see cref="CompleteRunAsync"/> перевіряє стан під блокуванням рядка періоду в
/// транзакції запису і не пише нічого, якщо період погоджено, — навіть коли перевірка до прогону його ще бачила відкритим.
/// </remarks>
public interface ICalcSubjectStore
{
    /// <summary>Усі суб'єкти (активні й вимкнені) з кодом методології і транспортом джерела.</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectInfo>> ListAsync(CancellationToken ct);

    /// <summary>Суб'єкт; <c>null</c> — немає.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectInfo?> FindAsync(int id, CancellationToken ct);

    /// <summary>Періоди суб'єкта, що вже рахувались чи погоджені, від нових до старих.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectPeriodInfo>> ListPeriodsAsync(int subjectId, CancellationToken ct);

    /// <summary>Стан періоду; <c>null</c> — ще не рахувався.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectPeriodInfo?> FindPeriodAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>Створює прогін суб'єкта в стані <c>Running</c>.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="userId">Хто запустив; <c>null</c> — автоматично.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Id прогону.</returns>
    public Task<long> StartRunAsync(int subjectId, int periodKey, int? userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Однією транзакцією: блокує рядок періоду, перевіряє, що він не погоджений, пише результати прогону (без документа),
    /// знімає актуальність із попереднього прогону суб'єкта × періоду і робить актуальним цей, фіксує стан періоду.
    /// </summary>
    /// <param name="runId">Прогін (<see cref="StartRunAsync"/>).</param>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="outputs">Результати рядків.</param>
    /// <param name="sourceRows">Рядків джерела.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>
    /// <see cref="CalcSubjectCompleteOutcome.Written"/> — записано; інакше нічого не записано, прогін позначено <c>Failed</c>.
    /// ✎ fx-calc-subject-followups AC-1: повтор стратегії EF після вже зафіксованої транзакції не пише вдруге — повертає
    /// те, що зафіксовано.
    /// </returns>
    /// <param name="rejections">✎ AC-7: відхилені рядки — рядки <c>calc.CalculationIssue</c> прогону (перші <see cref="MaxIssues"/>).</param>
    /// <param name="summaryJson">✎ integ-flert-methodologies: підсумок прогону (відхилені рядки) — у профіль прогону.</param>
    public Task<CalcSubjectCompleteOutcome> CompleteRunAsync(
        long runId, int subjectId, int periodKey, IReadOnlyList<CalculationOutput> outputs, int sourceRows,
        IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, DateTime utcNow, CancellationToken ct);

    /// <summary>Позначає прогін невдалим (результатів у нього немає); незавершений — лише раз (повтор нічого не змінює).</summary>
    /// <param name="runId">Прогін.</param>
    /// <param name="message">Причина.</param>
    /// <param name="rejections">✎ AC-7: відхилені рядки — рядки <c>calc.CalculationIssue</c> прогону.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="summaryJson">✎ integ-flert-methodologies: підсумок прогону (відхилені рядки) — у профіль прогону.</param>
    public Task FailRunAsync(
        long runId, string message, IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, DateTime utcNow,
        CancellationToken ct);

    /// <summary>Стеля рядків <c>calc.CalculationIssue</c> одного прогону суб'єкта (решта — лише лічильник у підсумку).</summary>
    public const int MaxIssues = 1000;

    /// <summary>Погоджує період суб'єкта.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="userId">Хто.</param>
    /// <param name="utcNow">Коли.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Результат дії.</returns>
    public Task<CalcSubjectApproveOutcome> ApproveAsync(int subjectId, int periodKey, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>Результати актуального прогону суб'єкта за період (для екрана й перевірок).</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="maxRows">Стеля рядків.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectResultRow>> ReadResultsAsync(int subjectId, int periodKey, int maxRows, CancellationToken ct);
}

/// <summary>Суб'єкт розрахунку для прогону й екрана.</summary>
/// <param name="Id">Суб'єкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва.</param>
/// <param name="DataSourceId">Джерело.</param>
/// <param name="DataSourceCode">Код джерела.</param>
/// <param name="Transport">Транспорт джерела.</param>
/// <param name="SourceQuery">Запит рядків періоду.</param>
/// <param name="KeyColumns">Колонки ключа рядка.</param>
/// <param name="DateColumn">Колонка дати рядка; <c>null</c> — кінець періоду.</param>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="MethodologyCode">Код методології.</param>
/// <param name="Grain">Зернистість.</param>
/// <param name="SourceProjectId">Проєкт документів-джерел <c>DOCVALUE</c>.</param>
/// <param name="IsActive">Активний.</param>
public sealed record CalcSubjectInfo(
    int Id,
    string Code,
    string Name,
    int DataSourceId,
    string DataSourceCode,
    ExternalTransport Transport,
    string SourceQuery,
    IReadOnlyList<string> KeyColumns,
    string? DateColumn,
    int MethodologyId,
    string MethodologyCode,
    CalcSubjectGrain Grain,
    int? SourceProjectId,
    bool IsActive);

/// <summary>Стан суб'єкта за період.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Status">Стан.</param>
/// <param name="LastRunId">Останній прогін.</param>
/// <param name="SourceRows">Рядків джерела.</param>
/// <param name="ResultRows">Результатів.</param>
/// <param name="CalculatedAt">Коли пораховано.</param>
/// <param name="ApprovedAt">Коли погоджено.</param>
/// <param name="ApprovedByUserId">Хто погодив.</param>
/// <param name="CompositionStamp">Штамп складу.</param>
public sealed record CalcSubjectPeriodInfo(
    int PeriodKey,
    CalcSubjectPeriodStatus Status,
    long? LastRunId,
    int SourceRows,
    int ResultRows,
    DateTime? CalculatedAt,
    DateTime? ApprovedAt,
    int? ApprovedByUserId,
    string? CompositionStamp);

/// <summary>Один результат суб'єкта.</summary>
/// <param name="SourceRowKey">Ключ рядка джерела.</param>
/// <param name="OutputCode">Вихід.</param>
/// <param name="Value">Значення.</param>
/// <param name="UnitId">Одиниця.</param>
/// <param name="MethodologyVersionId">Версія.</param>
public sealed record CalcSubjectResultRow(
    string? SourceRowKey, string OutputCode, decimal Value, int UnitId, int MethodologyVersionId);

/// <summary>✎ fx-calc-subject-followups: чим закінчився запис прогону суб'єкта.</summary>
public enum CalcSubjectCompleteOutcome
{
    /// <summary>Результати записано, прогін актуальний.</summary>
    Written,

    /// <summary>Період погоджено: нічого не записано, прогін <c>Failed</c>.</summary>
    PeriodApproved,

    /// <summary>
    /// AC-3: актуальним уже є прогін, що стартував пізніше (більший Id): старіший не перезаписує новіших чисел, прогін
    /// <c>Failed</c>.
    /// </summary>
    NewerRunCurrent,
}

/// <summary>Результат погодження періоду.</summary>
public enum CalcSubjectApproveOutcome
{
    /// <summary>Погоджено.</summary>
    Approved,

    /// <summary>Період ще не рахувався.</summary>
    NotCalculated,

    /// <summary>Уже погоджено.</summary>
    AlreadyApproved,
}

/// <summary>
/// Обчислення рядків суб'єкта розрахунку методологією без документа (реалізація — <c>Ecr.Calculations</c>).
/// </summary>
public interface ICalcSubjectEvaluator
{
    /// <summary>Рахує рядки: версія — чинна на дату рядка; модуль — скрипт.</summary>
    /// <param name="request">Що рахувати.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectEvaluation> EvaluateAsync(CalcSubjectEvaluationRequest request, CancellationToken ct);
}

/// <summary>Запит обчислення рядків суб'єкта.</summary>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Bounds">Межі періоду (включно).</param>
/// <param name="SourceProjectId">Проєкт документів-джерел <c>DOCVALUE</c>.</param>
/// <param name="Rows">Рядки джерела.</param>
public sealed record CalcSubjectEvaluationRequest(
    int MethodologyId,
    int PeriodKey,
    PeriodBounds Bounds,
    int? SourceProjectId,
    IReadOnlyList<CalcSubjectRow> Rows);

/// <summary>Рядок джерела суб'єкта.</summary>
/// <param name="Key">Ключ рядка.</param>
/// <param name="Date">Дата рядка; <c>null</c> — кінець періоду.</param>
/// <param name="Arguments">Аргументи (колонки джерела).</param>
public sealed record CalcSubjectRow(string Key, DateOnly? Date, IReadOnlyList<CalculationArgument> Arguments);

/// <summary>Підсумок обчислення.</summary>
/// <param name="Outputs">Результати рядків (DocumentId = 0: власник — суб'єкт).</param>
/// <param name="RowsWithoutVersion">Рядків, для дати яких немає опублікованої версії.</param>
/// <param name="RowsWithErrors">Рядків, де хоч один вихід не порахувався.</param>
public sealed record CalcSubjectEvaluation(
    IReadOnlyList<CalculationOutput> Outputs, int RowsWithoutVersion, int RowsWithErrors)
{
    /// <summary>
    /// ✎ integ-flert-methodologies: рядки, відхилені скриптом (<c>reject when</c>, дата <c>registry as of</c> порожня чи поза
    /// періодом) — без результату, як рядок документа з проблемою <c>CategoryRuleRejected</c>; прогін не зупиняється.
    /// </summary>
    public IReadOnlyList<CalcSubjectRejection> Rejections { get; init; } = [];

    /// <summary>Рядків, відхилених скриптом.</summary>
    public int RowsRejected => Rejections.Count;
}

/// <summary>✎ integ-flert-methodologies: відхилений рядок суб'єкта (проблема виду <c>CategoryRuleRejected</c>).</summary>
/// <param name="RowKey">Ключ рядка джерела.</param>
/// <param name="Reason">Причина: умова <c>reject when</c> або причина <c>registry as of</c>.</param>
/// <param name="RowNumber">✎ AC-7: номер рядка в результаті запиту джерела, з 1; 0 — невідомо.</param>
public sealed record CalcSubjectRejection(string RowKey, string Reason, int RowNumber = 0);

// src/Ecr.Domain/Entities/Calculations/CalculationIssue.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Поточна проблема розрахунку (<c>calc.CalculationIssue</c>, AN-69): рядок таблиці, якому не підійшло жодне правило,
/// або рядок, відхилений правилом категорії.
/// </summary>
/// <remarks>
/// ⛔ Таблиця тримає ЛИШЕ поточні проблеми (рішення людини 28.10: лише останній результат): прохід
/// (документ × період × таблиця × копія) видаляє свої попередні рядки й вставляє поточні в одній транзакції з
/// результатами. Значень комірок тут немає навмисно — лише адреса рядка.
/// </remarks>
public sealed class CalculationIssue : Entity<long>
{
    /// <summary>Вид: рядок без правила методології.</summary>
    public const string NoMatchingRuleKind = "NoMatchingRule";

    /// <summary>
    /// Вид: правило методології рядок закрило, але правило категорії версії не дало ключа (L2-6) — рядок відхилено.
    /// Правило й порожні колонки виводить читання (<c>CalculationRejectionReasons</c>), у рядку їх немає (без міграції).
    /// </summary>
    public const string CategoryRuleRejectedKind = "CategoryRuleRejected";

    /// <summary>
    /// Вид (AN-164): правило методології рядок закрило, але формулам бракує аргументів — жодного результату. Колонки, які
    /// треба заповнити, виводить читання (<c>CalculationRejectionReasons</c>), у рядку їх немає (без міграції).
    /// </summary>
    public const string MissingInputsKind = "MissingInputs";

    /// <summary>
    /// Вид (B66): вихід методики рядка лишився без результату через помилку формули (<c>#VALUE</c>, <c>#ARG</c>,
    /// <c>#DIV/0</c>…). ОДНА проблема на рядок — перший такий вихід (<see cref="StepCode"/>, <see cref="ErrorCode"/>) і скільки
    /// різних виходів рядка без результату (<see cref="AffectedCount"/>); <c>#NULL</c> («немає значення») сюди не йде — це
    /// <see cref="MissingInputsKind"/>. Помилка формули, що до виходу не дійшла (невикористана формула бібліотеки, гілка IF),
    /// проблеми не дає.
    /// </summary>
    public const string StepErrorKind = "StepError";

    /// <summary>
    /// Вид (B66): рядки таблиці, відсіяні фільтром активності методики (D-425, «лише Running»). ОДИН підсумок на таблицю —
    /// перший такий рядок (<see cref="RowKey"/>, <see cref="RowNumber"/>) і кількість (<see cref="AffectedCount"/>): у Land
    /// неактивні рядки — виключення за задумом, тож поштучно список не засмічують.
    /// </summary>
    public const string RowInactiveKind = "RowInactive";

    /// <summary>
    /// ✎ integ-calc-pi-1 (B69): рядок потоку змінився, зʼявився чи зник у джерелі ПІСЛЯ погодження періоду — числа періоду не
    /// змінюються, лише проблема до чинного прогону періоду.
    /// </summary>
    public const string SourceChangedAfterApprovalKind = "SourceChangedAfterApproval";

    /// <summary>
    /// fx-year-result-approved-month: a methodology result that belongs to the whole year was not renewed, because an approved month shows
    /// it. One entry per column in the first month of the year: the column (<see cref="StepCode"/>), the approved months as twelve digits,
    /// January first (<see cref="ErrorCode"/>), the first row and how many rows would get another number (<see cref="AffectedCount"/>).
    /// </summary>
    public const string YearResultHeldKind = "YearResultHeld";

    /// <summary>
    /// The table was calculated with a gas composition that does not add up to 100 %. One entry per composition: its entry in the registry of
    /// cases (<see cref="StepCode"/>; <see cref="OtherCompositions"/> - the ones that are only counted), the sum as it was calculated with
    /// (<see cref="ErrorCode"/>), the first row that read it and how many compositions the entry stands for (<see cref="AffectedCount"/>).
    /// </summary>
    public const string CompositionSumKind = "CompositionSum";

    /// <summary>
    /// F400: rows whose number was given although the owner of the rows it sums (a permit, a variant of a composition) is hidden, not chosen or
    /// has no such row. One entry per table and cause: the cause (<see cref="StepCode"/>), the first row and how many rows
    /// (<see cref="AffectedCount"/>).
    /// </summary>
    public const string RegistryNoteKind = "RegistryNote";

    /// <summary>Stands in <see cref="StepCode"/> of a <see cref="CompositionSumKind"/> for the compositions above the limit of a table.</summary>
    public const string OtherCompositions = "*";

    /// <summary>Стеля колонки <see cref="RowKey"/>.</summary>
    public const int MaxRowKeyLength = 100;

    /// <summary>Стеля колонки <see cref="StepCode"/> (код формули методики).</summary>
    public const int MaxStepCodeLength = 100;

    /// <summary>Стеля колонки <see cref="Reason"/>.</summary>
    public const int MaxReasonLength = 400;

    /// <summary>Стеля колонки <see cref="ErrorCode"/> (<c>#VALUE</c>, <c>#DIV/0</c>…).</summary>
    public const int MaxErrorCodeLength = 16;

    private CalculationIssue() { }

    /// <summary>Створює проблему «рядок без правила».</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="tableDefId">Таблиця шаблону.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="rowNumber">Номер рядка, з 1.</param>
    /// <param name="methodologyId">Методологія прив'язки; <c>null</c> — невідома.</param>
    /// <param name="calculationRunId">Прогін, що виявив проблему.</param>
    /// <param name="detectedAt">Момент виявлення (UTC).</param>
    /// <param name="kind">Вид; <c>null</c> — <see cref="NoMatchingRuleKind"/>.</param>
    /// <param name="stepCode">B66: перший вихід без результату (<see cref="StepErrorKind"/>); інакше <c>null</c>.</param>
    /// <param name="errorCode">B66: його код помилки (<see cref="StepErrorKind"/>); інакше <c>null</c>.</param>
    /// <param name="affectedCount">
    /// B66: <see cref="StepErrorKind"/> — скільки різних виходів рядка без результату; <see cref="RowInactiveKind"/> — скільки
    /// рядків таблиці відсіяно; інакше <c>null</c>.
    /// </param>
    public CalculationIssue(
        long documentId,
        int periodKey,
        int tableDefId,
        long? sheetCopyId,
        string rowKey,
        int rowNumber,
        int? methodologyId,
        long calculationRunId,
        DateTime detectedAt,
        string? kind = null,
        string? stepCode = null,
        string? errorCode = null,
        int? affectedCount = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(rowKey);

        DocumentId = documentId;
        PeriodKey = periodKey;
        TableDefId = tableDefId;
        SheetCopyId = sheetCopyId;
        RowKey = rowKey;
        RowNumber = rowNumber;
        Kind = string.IsNullOrEmpty(kind) ? NoMatchingRuleKind : kind;
        MethodologyId = methodologyId;
        CalculationRunId = calculationRunId;
        DetectedAt = detectedAt;
        StepCode = Truncate(stepCode, MaxStepCodeLength);
        ErrorCode = Truncate(errorCode, MaxErrorCodeLength);
        AffectedCount = affectedCount;
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-7: відхилений рядок суб'єкта розрахунку (без документа й таблиці) — проблема прогону
    /// суб'єкта з причиною. Власник — <see cref="CalcSubjectId"/> (CHECK <c>CK_CIssue_Owner</c>: рівно один власник).
    /// </summary>
    /// <param name="calcSubjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="rowKey">Ключ рядка джерела (обрізається до <see cref="MaxRowKeyLength"/>).</param>
    /// <param name="rowNumber">Номер рядка джерела, з 1.</param>
    /// <param name="methodologyId">Методологія суб'єкта.</param>
    /// <param name="calculationRunId">Прогін.</param>
    /// <param name="detectedAt">Момент (UTC).</param>
    /// <param name="kind">Вид (<see cref="CategoryRuleRejectedKind"/>).</param>
    /// <param name="reason">Причина (обрізається до <see cref="MaxReasonLength"/>).</param>
    /// <param name="stepCode">✎ sync-months-outside-project: the source template whose value was missing; <c>null</c> — none.</param>
    /// <param name="errorCode">✎ sync-months-outside-project: the marker of a missing source value; <c>null</c> — none.</param>
    public static CalculationIssue ForSubject(
        int calcSubjectId, int periodKey, string rowKey, int rowNumber, int? methodologyId, long calculationRunId,
        DateTime detectedAt, string kind, string? reason, string? stepCode = null, string? errorCode = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(rowKey);
        ArgumentException.ThrowIfNullOrEmpty(kind);
        return new CalculationIssue
        {
            CalcSubjectId = calcSubjectId,
            PeriodKey = periodKey,
            RowKey = Truncate(rowKey, MaxRowKeyLength)!,
            RowNumber = rowNumber,
            Kind = kind,
            MethodologyId = methodologyId,
            CalculationRunId = calculationRunId,
            DetectedAt = detectedAt,
            Reason = Truncate(reason, MaxReasonLength),
            StepCode = Truncate(stepCode, MaxStepCodeLength),
            ErrorCode = Truncate(errorCode, MaxErrorCodeLength),
        };
    }

    private static string? Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? null : value.Length <= max ? value : value[..max];

    /// <summary>Документ; <c>null</c> — проблема суб'єкта розрахунку (<see cref="CalcSubjectId"/>).</summary>
    public long? DocumentId { get; private set; }

    public int PeriodKey { get; private set; }

    /// <summary>Таблиця шаблону; <c>null</c> — проблема суб'єкта розрахунку.</summary>
    public int? TableDefId { get; private set; }

    /// <summary>✎ fx-calc-subject-followups AC-7: суб'єкт розрахунку; <c>null</c> — проблема документа.</summary>
    public int? CalcSubjectId { get; private set; }

    /// <summary>✎ AC-7: причина відхилення рядка суб'єкта (текст скрипту); у документа — <c>null</c> (причину виводить читання).</summary>
    public string? Reason { get; private set; }

    /// <summary>Копія аркуша (<c>doc.TableInstance.SheetCopyId</c>); <c>null</c> — оригінал.</summary>
    public long? SheetCopyId { get; private set; }

    public string RowKey { get; private set; } = null!;
    public int RowNumber { get; private set; }
    public string Kind { get; private set; } = null!;
    /// <summary>Методологія (не версія) прив'язки таблиці; <c>null</c> — невідома.</summary>
    public int? MethodologyId { get; private set; }
    public long CalculationRunId { get; private set; }
    public DateTime DetectedAt { get; private set; }

    /// <summary>B66: перший вихід рядка без результату (<see cref="StepErrorKind"/>); <c>null</c> — інший вид.</summary>
    public string? StepCode { get; private set; }

    /// <summary>B66: код помилки кроку <see cref="StepCode"/>; <c>null</c> — інший вид.</summary>
    public string? ErrorCode { get; private set; }

    /// <summary>B66: кількість — виходів рядка без результату або відсіяних рядків таблиці; <c>null</c> — інший вид.</summary>
    public int? AffectedCount { get; private set; }
}

// src/Ecr.Application/Ports/ICalculationIssueStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Current calculation issues (<c>calc.CalculationIssue</c>, AN-69): written when a run completes and read for the sheet.
/// </summary>
/// <remarks>
/// ⛔ ONLY the current issues are stored (human decision 28.10: only the latest result): a pass
/// (document × period × table × copy) replaces its previous rows rather than adding to them.
/// </remarks>
public interface ICalculationIssueStore
{
    /// <summary>Issue kind "row without a methodology rule".</summary>
    public const string NoMatchingRule = "NoMatchingRule";

    /// <summary>Issue kind "row rejected by a category rule" (L2-6): the rule closed the row, but there is no category key.</summary>
    public const string CategoryRuleRejected = "CategoryRuleRejected";

    /// <summary>
    /// Issue kind "row without a value" (AN-164): the rule closed the row, but the formulas lack arguments (the cell is missing
    /// or empty) — no result at all. The columns that need to be filled are derived by the read.
    /// </summary>
    public const string MissingInputs = "MissingInputs";

    /// <summary>
    /// A <see cref="MissingInputs"/> that nobody can fill: the methodology asks for one value, the table keeps one for each month, and the period has
    /// several months (a quarter, a year). The columns are those months, filled or not. Never stored: worked out by the read.
    /// </summary>
    public const string InputsByMonth = "InputsByMonth";

    /// <summary>
    /// Вид проблеми «вихід методики без результату через помилку» (B66: <c>#VALUE</c>, <c>#ARG</c>…): одна проблема на
    /// рядок — перший такий вихід і код, кількість різних виходів рядка без результату.
    /// </summary>
    public const string StepError = "StepError";

    /// <summary>
    /// Issue kind "rows filtered out by the activity filter" (B66, D-425): one summary per table with the row count.
    /// </summary>
    public const string RowInactive = "RowInactive";

    /// <summary>
    /// A result of the whole year was kept, because an approved month shows it: one entry per column
    /// (<see cref="Domain.Entities.Calculations.CalculationIssue.YearResultHeldKind"/>).
    /// </summary>
    public const string YearResultHeld = Domain.Entities.Calculations.CalculationIssue.YearResultHeldKind;

    /// <summary>
    /// The table was calculated with a gas composition that does not add up to 100 %: one entry per composition
    /// (<see cref="Domain.Entities.Calculations.CalculationIssue.CompositionSumKind"/>).
    /// </summary>
    public const string CompositionSum = Domain.Entities.Calculations.CalculationIssue.CompositionSumKind;

    /// <summary>
    /// F400: a note about a number that was given all the same (<see cref="Domain.Entities.Calculations.CalculationIssue.RegistryNoteKind"/>). Not
    /// a problem of a row and not counted as one.
    /// </summary>
    public const string RegistryNote = Domain.Entities.Calculations.CalculationIssue.RegistryNoteKind;

    /// <summary>
    /// A result of the whole year does not exist for some rows: the month it is worked out in was approved before they were added. One entry
    /// per column, with the fields of <see cref="YearResultHeld"/>. Never stored: read from the approval and the rows.
    /// </summary>
    public const string YearResultMissing = "YearResultMissing";

    /// <summary>
    /// A result of the whole year stays, because the month it is worked out in is approved, and what its sheet reads in another month was
    /// changed since; nobody has compared the numbers. One entry per column, with the fields of <see cref="YearResultHeld"/>. Never
    /// stored: read from the approval and the mark "out of date".
    /// </summary>
    public const string YearResultOutdated = "YearResultOutdated";

    /// <summary>
    /// How many issues per table a single pass stores; the rest are cut off. The <see cref="RowInactive"/> summary (one per
    /// table) does not count toward the ceiling and is not cut off (B66).
    /// </summary>
    public const int MaxPerTable = 1000;

    /// <summary>
    /// Замінює проблеми таблиць, які прохід прогону <paramref name="calculationRunId"/> перерахував.
    /// </summary>
    /// <param name="calculationRunId">Run; its period is the pass key.</param>
    /// <param name="evaluatedTableInstanceIds">Table instances whose rows were matched against rules (even without issues).</param>
    /// <param name="issues">Rows without a rule; their tables are included in <paramref name="evaluatedTableInstanceIds"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many issues were cut off by the <see cref="MaxPerTable"/> ceiling.</returns>
    /// <remarks>
    /// Runs in the caller's transaction (together with switching the run's currency): a rollback leaves no half-replacement.
    /// Old rows are deleted immediately; new ones are only added to the context — the caller saves them with its own <c>SaveChanges</c>.
    /// </remarks>
    public Task<int> ReplaceAsync(
        long calculationRunId,
        IReadOnlyCollection<long> evaluatedTableInstanceIds,
        IReadOnlyCollection<CalculationIssueInput> issues,
        CancellationToken ct);

    /// <summary>
    /// Deletes the current issues of tables that have no active methodology binding (AN-160).
    /// </summary>
    /// <param name="documentId">Only this document; <c>null</c> - all.</param>
    /// <param name="periodKey">Only this period; <c>null</c> - all.</param>
    /// <param name="tableDefIds">Only these template tables; <c>null</c> - all; an empty set - nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many rows were deleted.</returns>
    /// <remarks>
    /// Idempotent and set-based; runs immediately, in the caller's transaction. Rows of tables that have at least one active
    /// binding are not touched.
    /// </remarks>
    public Task<int> DeleteForUnboundTablesAsync(
        long? documentId, int? periodKey, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct);

    /// <summary>
    /// ✎ P-1124: issues that run <paramref name="calculationRunId"/> did NOT recalculate (carried-over area sheets, skipped
    /// submitted/approved ones) move to it from the runs that the switch has just made non-current.
    /// </summary>
    /// <param name="calculationRunId">The new current run.</param>
    /// <param name="supersededRunIds">Runs that the switch made non-current.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many issues were carried over.</returns>
    /// <remarks>
    /// ⛔ Проблема живе не довше за свій прогін (<c>FK_CIssue_Run</c>; прибирання прогону видаляє і його проблеми), а знятий
    /// з актуальності прогін прибирається одразу після коміту (D-560). Без переносу поточна проблема неперерахованої таблиці
    /// зникла б разом зі старим прогоном.
    /// Переноситься лише проблема таблиці, екземпляр якої в документі є (документ × таблиця × період × копія): таблиця, якої
    /// вже немає (зміна версії шаблону, перебудова Land), лишається на старому прогоні й зникає з ним. Виконується одразу,
    /// у транзакції перемикання, ПІСЛЯ <see cref="ReplaceAsync"/>.
    /// </remarks>
    public Task<int> CarryOverAsync(
        long calculationRunId, IReadOnlyCollection<long> supersededRunIds, CancellationToken ct);

    /// <summary>Читає поточні проблеми документа за період і копію аркуша — ОДНИМ запитом.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Усі таблиці (видимість застосовує обробник), за таблицею й номером рядка.</returns>
    public Task<IReadOnlyList<CalculationIssueRow>> ListAsync(
        long documentId, int periodKey, long? sheetCopyId, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: issues of several periods in ONE query (the "by year" response: previously one query per month). For each
    /// requested period — the same list and order as <see cref="ListAsync"/>; a period without issues — an empty list.
    /// </summary>
    /// <remarks>The default implementation issues one query per period (test doubles).</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<CalculationIssueRow>>> ListForPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, long? sheetCopyId, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<CalculationIssueRow>>();
        foreach (var periodKey in periodKeys.Distinct())
        {
            result[periodKey] = await ListAsync(documentId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        }

        return result;
    }
}

/// <summary>Проблема для запису: рядок екземпляра таблиці без правила.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="RowNumber">Номер рядка, з 1.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="MethodologyId">Методологія прив'язки; <c>null</c> — невідома.</param>
/// <param name="Kind">Вид проблеми; <c>null</c> — <see cref="ICalculationIssueStore.NoMatchingRule"/>.</param>
/// <param name="StepCode">B66: перший невдалий крок (<see cref="ICalculationIssueStore.StepError"/>).</param>
/// <param name="ErrorCode">B66: код помилки цього кроку.</param>
/// <param name="AffectedCount">B66: невдалих кроків рядка (StepError) або відсіяних рядків таблиці (RowInactive).</param>
public sealed record CalculationIssueInput(
    long TableInstanceId,
    int RowNumber,
    string RowKey,
    int? MethodologyId,
    string? Kind = null,
    string? StepCode = null,
    string? ErrorCode = null,
    int? AffectedCount = null);

/// <summary>Збережена проблема для читання.</summary>
/// <param name="TableDefId">Таблиця шаблону (для видимості).</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="RowNumber">Номер рядка, з 1.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Kind">Вид проблеми.</param>
/// <param name="MethodologyCode">Код методології (з <c>cfg.Methodology</c>, не мітка версії); <c>null</c> — невідома.</param>
/// <param name="DetectedAt">Коли виявлено (UTC).</param>
/// <param name="MethodologyId">Методологія (не версія); <c>null</c> — невідома. Потрібна причині відхилення.</param>
/// <param name="StepCode">B66: перший невдалий крок (StepError).</param>
/// <param name="ErrorCode">B66: код помилки кроку (StepError).</param>
/// <param name="AffectedCount">B66: невдалих кроків рядка (StepError) або відсіяних рядків таблиці (RowInactive).</param>
/// <param name="CalculationRunId">✎ D-565: прогін, що записав проблему — за ним читається факт «чиї кроки записано».</param>
public sealed record CalculationIssueRow(
    int TableDefId,
    string TableCode,
    long? SheetCopyId,
    int RowNumber,
    string RowKey,
    string Kind,
    string? MethodologyCode,
    DateTime DetectedAt,
    int? MethodologyId = null,
    string? StepCode = null,
    string? ErrorCode = null,
    int? AffectedCount = null,
    long? CalculationRunId = null)
{
    /// <summary>
    /// The column of a <see cref="ICalculationIssueStore.YearResultHeld"/> (also <see cref="ICalculationIssueStore.YearResultMissing"/>, <see cref="ICalculationIssueStore.YearResultOutdated"/>) entry; <c>null</c> - another kind, or no such column now.
    /// </summary>
    public CalculationIssueColumn? HeldColumn { get; init; }

    /// <summary>All rows of a <see cref="ICalculationIssueStore.YearResultMissing"/> that have no number; <c>null</c> - not such an entry.</summary>
    public IReadOnlyList<string>? RowKeys { get; init; }
}

/// <summary>A column named by an entry.</summary>
/// <param name="ColumnDefId">Column.</param>
/// <param name="Code">Code.</param>
/// <param name="Name">Header.</param>
public sealed record CalculationIssueColumn(int ColumnDefId, string Code, LocalizedText Name);

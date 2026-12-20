// src/Ecr.Application/Ports/ICalculationIssueStore.cs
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
    /// Issue kind "methodology output without a result because of an error" (B66: <c>#VALUE</c>, <c>#ARG</c>…): one issue per
    /// row — the first such output and its code, plus the number of distinct outputs of the row without a result.
    /// </summary>
    public const string StepError = "StepError";

    /// <summary>
    /// Issue kind "rows filtered out by the activity filter" (B66, D-425): one summary per table with the row count.
    /// </summary>
    public const string RowInactive = "RowInactive";

    /// <summary>
    /// How many issues per table a single pass stores; the rest are cut off. The <see cref="RowInactive"/> summary (one per
    /// table) does not count toward the ceiling and is not cut off (B66).
    /// </summary>
    public const int MaxPerTable = 1000;

    /// <summary>
    /// Replaces the issues of the tables that the pass of run <paramref name="calculationRunId"/> recalculated.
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
    /// ⛔ An issue lives no longer than its run (<c>FK_CIssue_Run</c>; purging a run deletes its issues too), and a run made
    /// non-current is purged right after the commit (D-560). Without the carry-over, the current issue of a table that was not
    /// recalculated would disappear together with the old run.
    /// Only the issue of a table whose instance exists in the document is carried over (document × table × period × copy): a table that
    /// no longer exists (template version change, Land rebuild) stays on the old run and disappears with it. Runs immediately,
    /// in the switch transaction, AFTER <see cref="ReplaceAsync"/>.
    /// </remarks>
    public Task<int> CarryOverAsync(
        long calculationRunId, IReadOnlyCollection<long> supersededRunIds, CancellationToken ct);

    /// <summary>Reads the document's current issues for a period and sheet copy — in ONE query.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sheetCopyId">Sheet copy; <c>null</c> — the original.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>All tables (visibility is applied by the handler), ordered by table and row number.</returns>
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

/// <summary>Issue to write: a table instance row without a rule.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowNumber">Row number, from 1.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="MethodologyId">Methodology of the binding; <c>null</c> — unknown.</param>
/// <param name="Kind">Issue kind; <c>null</c> — <see cref="ICalculationIssueStore.NoMatchingRule"/>.</param>
/// <param name="StepCode">B66: the first failed step (<see cref="ICalculationIssueStore.StepError"/>).</param>
/// <param name="ErrorCode">B66: error code of that step.</param>
/// <param name="AffectedCount">B66: failed steps of the row (StepError) or filtered-out rows of the table (RowInactive).</param>
public sealed record CalculationIssueInput(
    long TableInstanceId,
    int RowNumber,
    string RowKey,
    int? MethodologyId,
    string? Kind = null,
    string? StepCode = null,
    string? ErrorCode = null,
    int? AffectedCount = null);

/// <summary>Stored issue for reading.</summary>
/// <param name="TableDefId">Template table (for visibility).</param>
/// <param name="TableCode">Table code.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> — the original.</param>
/// <param name="RowNumber">Row number, from 1.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="Kind">Issue kind.</param>
/// <param name="MethodologyCode">Methodology code (from <c>cfg.Methodology</c>, not the version label); <c>null</c> — unknown.</param>
/// <param name="DetectedAt">When detected (UTC).</param>
/// <param name="MethodologyId">Methodology (not the version); <c>null</c> — unknown. Needed for the rejection reason.</param>
/// <param name="StepCode">B66: the first failed step (StepError).</param>
/// <param name="ErrorCode">B66: error code of the step (StepError).</param>
/// <param name="AffectedCount">B66: failed steps of the row (StepError) or filtered-out rows of the table (RowInactive).</param>
/// <param name="CalculationRunId">✎ D-565: the run that wrote the issue — it is used to read the fact "whose steps were written".</param>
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
    long? CalculationRunId = null);

// src/Ecr.Application/Ports/ICalculationRowStatusStore.cs
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-8, AC-9): stored per-run outcome of each row of each evaluated table per methodology
/// (<c>calc.CalculationRowStatus</c>) — the one source of «counted by / not counted by» (inspector), «Calculation status»
/// (export) and <c>rpt.v_CalculationRowStatus</c> (SSRS).
/// </summary>
public interface ICalculationRowStatusStore
{
    /// <summary>
    /// Writes the rows of a run in one bulk operation (in the caller's transaction, the one that switches the run current),
    /// and re-points the rows of the superseded runs for table instances this run did not evaluate (approved sheets, B79;
    /// carried-over sheets), like <c>ICalculationIssueStore.CarryOverAsync</c> — only methodologies still bound to the table.
    /// </summary>
    /// <param name="calculationRunId">Run (already current in this transaction).</param>
    /// <param name="rows">Rows of the run.</param>
    /// <param name="evaluatedTableInstanceIds">Table instances whose rows this run matched; their old rows are not carried.</param>
    /// <param name="supersededRunIds">Runs this switch made non-current.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Rows written and rows carried.</returns>
    public Task<(int Written, int Carried)> WriteAsync(
        long calculationRunId,
        IReadOnlyCollection<RowStatusInput> rows,
        IReadOnlyCollection<long> evaluatedTableInstanceIds,
        IReadOnlyCollection<long> supersededRunIds,
        CancellationToken ct);

    /// <summary>
    /// Removes the stored outcomes of a methodology for a table that has no active binding of it left (current runs); called
    /// when a binding is switched off, like <c>ICalculationIssueStore.DeleteForUnboundTablesAsync</c>.
    /// </summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Rows removed.</returns>
    public Task<int> DeleteUnboundAsync(int tableDefId, int methodologyId, CancellationToken ct);

    /// <summary>
    /// Rows of the current run(s) of a document period (the document's own current run wins over the project run, as for
    /// results); optionally one table instance and one row.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="tableInstanceId">Table instance of ANY period of the document (a year document shows its anchor); its instance in <paramref name="periodKey"/> is read; <c>null</c> — all.</param>
    /// <param name="rowKey">Row key; <c>null</c> — all rows.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<RowStatusRow>> ReadCurrentAsync(
        long documentId, int periodKey, long? tableInstanceId, string? rowKey, CancellationToken ct);

    /// <summary>
    /// All stored rows of the current runs of the document for every month of a year (export «Calculation status», AC-9),
    /// with the sheet and table of each row; inactive rows included.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<RowStatusYearLine>> ReadYearAsync(long documentId, int year, CancellationToken ct);
}

/// <summary>Stored row outcome of one month with its table (export, AC-9).</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> — original.</param>
/// <param name="SheetCode">Sheet code.</param>
/// <param name="TableCode">Table code.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="MethodologyCode">Methodology code.</param>
/// <param name="Reason">Counted / excluded and why.</param>
/// <param name="TemplateVersionId">Template version of the table (reader narrowing).</param>
/// <param name="SheetDefId">Sheet (export filter).</param>
public sealed record RowStatusYearLine(
    int PeriodKey, int TableDefId, long? SheetCopyId, string SheetCode, string TableCode, string RowKey, string MethodologyCode,
    RowCalculationReason Reason, int TemplateVersionId = 0, int SheetDefId = 0);

/// <summary>Row outcome of a run for one methodology (written by the run).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="MethodologyId">Methodology (not version).</param>
/// <param name="Reason">Counted / excluded and why.</param>
public sealed record RowStatusInput(long DocumentId, long TableInstanceId, string RowKey, int MethodologyId, RowCalculationReason Reason);

/// <summary>Stored row outcome (read side).</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="MethodologyCode">Methodology code.</param>
/// <param name="Reason">Counted / excluded and why.</param>
/// <param name="CalculationRunId">Run that stored (or carried) it.</param>
public sealed record RowStatusRow(
    long TableInstanceId, string RowKey, int MethodologyId, string MethodologyCode, RowCalculationReason Reason, long CalculationRunId);

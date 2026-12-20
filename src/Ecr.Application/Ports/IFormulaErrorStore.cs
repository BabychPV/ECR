// src/Ecr.Application/Ports/IFormulaErrorStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>✎ C-1 / D-475: current state of formula errors (<c>calc.FormulaError</c>).</summary>
public interface IFormulaErrorStore
{
    /// <summary>State of cells of the instances of one period — in ONE query; an empty set — no query.</summary>
    /// <param name="tableInstanceIds">Table instances.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<FormulaErrorRow>> ReadInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Replaces the state of cells: <paramref name="upserts"/> are written (the previous row of the same cell is deleted),
    /// <paramref name="deletes"/> are deleted. Deletion — immediately, in the caller's transaction; new rows — into the context
    /// (the caller saves them with its own <c>SaveChanges</c>, like <c>ICalculationIssueStore.ReplaceAsync</c>).
    /// </summary>
    /// <param name="upserts">New cell states.</param>
    /// <param name="deletes">Addresses of cells whose state is cleared.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ApplyAsync(
        IReadOnlyCollection<FormulaErrorRow> upserts, IReadOnlyCollection<CellAddress> deletes, CancellationToken ct);

    /// <summary>State of a document for a period and copy (issues panel, "Check") — in ONE query, live rows only.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sheetCopyId">Sheet copy; <c>null</c> — originals.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<FormulaErrorView>> ListAsync(
        long documentId, int periodKey, long? sheetCopyId, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: state of several periods in ONE query (the "per year" answer). For each period — the same list and
    /// order as <see cref="ListAsync"/>; a period without errors — an empty list.
    /// </summary>
    /// <remarks>The default implementation is one query per period (test doubles).</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<FormulaErrorView>>> ListForPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, long? sheetCopyId, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<FormulaErrorView>>();
        foreach (var periodKey in periodKeys.Distinct())
        {
            result[periodKey] = await ListAsync(documentId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// ✎ B78: names of reference entries for the error inputs that are values of reference columns ("Diesel", not "37") —
    /// in ONE query. A pair not from a reference column or an unknown entry — absent from the response.
    /// </summary>
    /// <param name="refs">Pairs (input column, reference entry Id).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default implementation (test doubles) — without names: the panel shows the value as is.</remarks>
    public Task<IReadOnlyDictionary<(int ColumnDefId, long EntryId), LocalizedText>> LookupNamesAsync(
        IReadOnlyCollection<(int ColumnDefId, long EntryId)> refs, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<(int ColumnDefId, long EntryId), LocalizedText>>(
            new Dictionary<(int ColumnDefId, long EntryId), LocalizedText>());
}

/// <summary>✎ C-1: formula error state row (for reading and writing).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="TableDefId">Template table.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> — original.</param>
/// <param name="TableRowId">Row.</param>
/// <param name="RowKey">Row key.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="FormulaDefId">Cell formula.</param>
/// <param name="Kind"><c>Error</c> or <c>Blocked</c>.</param>
/// <param name="ErrorCode">Error code (for Blocked — the source code).</param>
/// <param name="InputsJson">Error input values (JSON); for Error only.</param>
/// <param name="SourcePeriodKey">Source period (Blocked).</param>
/// <param name="SourceTableDefId">Source table (Blocked).</param>
/// <param name="SourceRowKey">Source row (Blocked).</param>
/// <param name="SourceColumnDefId">Source column (Blocked).</param>
/// <param name="Since">Since when (UTC).</param>
public sealed record FormulaErrorRow(
    long DocumentId, int PeriodKey, long TableInstanceId, int TableDefId, long? SheetCopyId,
    long TableRowId, string RowKey, int ColumnDefId, int FormulaDefId, string Kind, string ErrorCode,
    string? InputsJson, int? SourcePeriodKey, int? SourceTableDefId, string? SourceRowKey, int? SourceColumnDefId,
    DateTime Since)
{
    /// <summary>Адреса комірки.</summary>
    public CellAddress Address => new(new PeriodKey(PeriodKey), TableRowId, ColumnDefId);
}

/// <summary>✎ C-1: state row with codes for display (a join with cfg.* and the live doc.TableRow).</summary>
/// <param name="Row">State.</param>
/// <param name="TableCode">Table code.</param>
/// <param name="ColumnCode">Column code.</param>
/// <param name="ColumnHeaderL10n">Column header.</param>
/// <param name="RowOrdinal">
/// Row number as the grid sees it: a position from 1 in slice order (Ordinal of the template row descriptor, then
/// <c>TableRow.Id</c>). ✎ B78: not <c>doc.TableRow.Ordinal</c> — in dynamic tables it is the same (0) for all rows.
/// </param>
/// <param name="Formula">Formula expression; <c>null</c> — the formula no longer exists.</param>
/// <param name="SourceTableCode">Source table code (Blocked).</param>
/// <param name="SourceColumnCode">Source column code (Blocked).</param>
/// <param name="RowLabelL10n">Name of the template's fixed row; <c>null</c> — a dynamic row.</param>
/// <param name="SourceTemplateCode">
/// ✎ no-hardcode-templates PR9d: code of the template whose document the formula reads directly (a DOCVALUE edge of
/// <c>cfg.FormulaDependency</c>, kind 6; several — the smallest template Id); <c>null</c> — the formula does not read a source document.
/// </param>
public sealed record FormulaErrorView(
    FormulaErrorRow Row, string TableCode, string ColumnCode, LocalizedText ColumnHeaderL10n,
    int RowOrdinal, string? Formula, string? SourceTableCode, string? SourceColumnCode,
    LocalizedText? RowLabelL10n = null, string? SourceTemplateCode = null);

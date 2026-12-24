// src/Ecr.Application/Audit/CellsChangedSinceSubmission.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Audit;

/// <summary>A cell of a submitted sheet that isn't the submitted one any more.</summary>
/// <param name="PeriodKey">Month the cell belongs to.</param>
/// <param name="TableCode">Table.</param>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="SubmittedValue">The submitted value in the storage format; <c>null</c> — the cell was empty.</param>
/// <param name="ChangedAt">When the present value came, UTC.</param>
/// <param name="Source">Code of the source the present value came from; <c>null</c> — it was calculated.</param>
/// <param name="IsResult">A result of a methodology.</param>
public sealed record ChangedCellDto(
    int PeriodKey, string TableCode, string RowKey, string ColumnCode, string? SubmittedValue, DateTime ChangedAt, string? Source, bool IsResult);

/// <summary>The cells of a sheet to frame in the table.</summary>
/// <param name="Cells">In the order of the sheet: table, row, column.</param>
/// <param name="MoreCells">Only the newest changes have been looked at: older ones have no frame.</param>
/// <param name="ResultsNotCompared">
/// Results of methodologies calculated again after the submission whose submitted numbers aren't kept: whether they differ isn't known.
/// </param>
public sealed record ChangedCellsDto(IReadOnlyList<ChangedCellDto> Cells, bool MoreCells, int ResultsNotCompared);

/// <summary>
/// The cells of the opened sheet whose value isn't the submitted one any more, for the frame in the table
/// (fx-source-changed-cells-in-grid). Reads only.
/// </summary>
/// <remarks>
/// A cell is compared with the submission of the month it belongs to, whatever month is opened: a year sheet shows the cells of all its
/// months, and a column kept once a year belongs to the month it is kept in. A month that isn't submitted gives nothing. The bounds of
/// reading are those of the list of the approval (<see cref="SheetChangesSinceSubmission.ScopeAsync"/>).
/// </remarks>
public sealed class CellsChangedSinceSubmission(
    SheetChangesSinceSubmission changes, IWorkflowStore workflow, IChangedCellMarkStore store)
{
    /// <summary>The right to read the marks, that of the list; <see cref="SheetChangesSinceSubmission.ScopeAsync"/> requires it.</summary>
    public const string Permission = ListDocumentsHandler.Permission;

    /// <summary>
    /// How many records of the journal one read looks at. Measured on a month with 6,700 records after the submission: 2,000 records
    /// cost 0.17 s of processor time and 30,000 pages; a month with a few changes and 576 results cost 0.05 s. It is paid again after a
    /// change in the document and month, on any sheet, once for all who ask at the same moment; every other opening costs the mark, about
    /// 40 pages for a month and 170 for eleven, and 86 more on a sheet with a rule in a binding. Not limited to the opened table: the screen counts the cells of the sheet and goes
    /// through them. The index of the journal by month doesn't have the column, so another sheet's change can't be told apart cheaply.
    /// </summary>
    public const int RecordsPerRead = 2000;

    private static readonly ChangedCellsDto Nothing = new([], false, 0);

    /// <summary>The marks of the opened sheet.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Opened period.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ChangedCellsDto> HandleAsync(
        long documentId, int sheetDefId, int periodKey, long? sheetCopyId, CancellationToken ct)
    {
        // A column of another month closed to the reader isn't a column of the opened month: a result with the same output would be taken for it.
        var foreign = new HashSet<int>();
        var scope = await changes
            .ScopeAsync(documentId, sheetDefId, PeriodKey.Parse(periodKey), sheetCopyId, ct, foreign).ConfigureAwait(false);

        // A copy keeps every column in the month it was opened in; only the original shares them out among the months.
        var owners = sheetCopyId is null ? scope.SharedColumns ?? [] : [];
        if (sheetCopyId is not null)
        {
            foreign.Clear();
        }

        foreign.UnionWith(owners.SelectMany(o => o.ColumnDefIds));
        var columns = owners
            .GroupBy(o => o.PeriodKey)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<int>)[.. g.SelectMany(o => o.ColumnDefIds).Distinct()]);
        columns[periodKey] = [.. scope.ColumnDefIds.Where(c => !foreign.Contains(c))];

        var states = await workflow.GetSheetsForPeriodsAsync(documentId, [.. columns.Keys], ct).ConfigureAwait(false);
        var months = new List<SubmittedMonthColumns>();
        foreach (var (period, ids) in columns.OrderBy(c => c.Key))
        {
            var state = states.GetValueOrDefault(period)?.FirstOrDefault(s => s.SheetDefId == sheetDefId && s.SheetCopyId == sheetCopyId);
            if (state is { Status: DocumentStatus.Submitted, SubmittedAt: { } submittedAt } && ids.Count > 0)
            {
                months.Add(new SubmittedMonthColumns(period, submittedAt, ids));
            }
        }

        if (months.Count == 0)
        {
            return Nothing;
        }

        var read = await store.ReadChangedCellsAsync(documentId, sheetCopyId, months, RecordsPerRead, ct).ConfigureAwait(false);
        var cells = read.Stored
            .Select(c => (c.Order, Cell: new ChangedCellDto(
                c.PeriodKey, c.TableCode, c.RowKey, c.ColumnCode, c.SubmittedValue, c.ChangedAt, c.Source, IsResult: false)))
            .Concat(ChangedResults(read))
            .OrderBy(c => c.Order.Table).ThenBy(c => c.Order.Row).ThenBy(c => c.Order.Column)
            .ThenBy(c => c.Cell.TableCode, StringComparer.Ordinal).ThenBy(c => c.Cell.RowKey, StringComparer.Ordinal)
            .Select(c => c.Cell)
            .DistinctBy(c => (c.TableCode, c.RowKey, c.ColumnCode));
        var notCompared = (read.ResultsToCheck ?? [])
            .GroupBy(r => (r.TableRowId, r.ColumnDefId))
            .Count(cell => cell.Any(r => Meets(read, r.TableRowId, r.MatchJson)));
        return new ChangedCellsDto([.. cells], read.MoreStored, read.ResultsNotCompared + notCompared);
    }

    /// <summary>Whether the row meets the rule of a binding.</summary>
    private static bool Meets(ChangedCells read, long tableRowId, string matchJson)
        => CalculatedResultMatching.IsCatchAll(matchJson)
           || (read.RowTexts.TryGetValue(tableRowId, out var texts)
               && Domain.Entities.Calculations.MethodologyRuleMatcher.Matches(matchJson, texts));

    /// <summary>
    /// The number the grid shows for a cell is the one of the newest binding that has a number and whose rule the row meets
    /// (<see cref="CalculatedCellOverlay"/>); the submitted and the present number are chosen by it alike. Numbers of that binding that
    /// disagree show nothing: no older binding steps in.
    /// </summary>
    private static IEnumerable<((int Table, int Row, int Column) Order, ChangedCellDto Cell)> ChangedResults(ChangedCells read)
    {
        foreach (var cell in read.Results.GroupBy(r => (r.TableRowId, r.ColumnCode)))
        {
            var first = cell.First();
            var shown = cell
                .Where(r => Meets(read, r.TableRowId, r.MatchJson))
                .OrderByDescending(r => r.BindingId)
                .ToList();
            var submitted = Shown([.. shown.Select(r => (r.BindingId, r.Submitted, r.SubmittedUnclear))]);
            var present = Shown([.. shown.Select(r => (r.BindingId, r.Present, r.PresentUnclear))]);
            if (submitted != present)
            {
                yield return (first.Order, new ChangedCellDto(
                    first.PeriodKey, first.TableCode, first.RowKey, first.ColumnCode,
                    submitted?.ToString(CultureInfo.InvariantCulture), first.ChangedAt, Source: null, IsResult: true));
            }
        }
    }

    /// <summary>
    /// The number of the first binding that has one. A month column has no binding of its own (<c>BindingId</c> 0): there the numbers of all
    /// methodologies of the table must agree (<see cref="MonthRowResultOverlay"/>).
    /// </summary>
    private static decimal? Shown((int BindingId, decimal? Value, bool Unclear)[] candidates)
    {
        var numbers = candidates.Where(c => c.Unclear || c.Value is not null).ToList();
        if (numbers.Count == 0 || numbers[0].Unclear)
        {
            return null;
        }

        return numbers[0].BindingId == 0 && numbers.Exists(n => n.Unclear || n.Value != numbers[0].Value) ? null : numbers[0].Value;
    }
}

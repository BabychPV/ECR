// src/Ecr.Application/Permits/History/ImportSplitCells.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Permits.Validity;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.History;

/// <summary>A cell an import would write: its table, sheet copy, row and column.</summary>
/// <param name="TableDefId">Table.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> — a sheet without copies.</param>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnDefId">Column.</param>
public readonly record struct ImportCellAddress(int TableDefId, long? SheetCopyId, string RowKey, int ColumnDefId);

/// <summary>
/// fx-import-split-month: which of the cells an import would write are divided between permits, and their parts.
/// </summary>
/// <remarks>
/// Two cases, by the rules of the cell write itself: a stored value that already has parts (a workbook would replace them), and one
/// number for a month, quarter or year that two permits share (<see cref="SharedMonthRule"/>: the write would refuse the whole workbook).
/// The number of reads does not depend on the number of tables, rows and cells.
/// </remarks>
public sealed class ImportSplitCells(
    IPermitHistoryStore permitHistory,
    IRegistryStore registries,
    ICurrentUser currentUser,
    IPeriodStore periods,
    IPermitRegistryIndex permitTargets,
    IDocumentHeaderStore headers,
    IColumnPathMapper? columnMapper = null)
{
    /// <summary>Finds the divided cells.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period of the workbook.</param>
    /// <param name="snapshot">Template version of the period: the history may have the ids of a newer one.</param>
    /// <param name="tables">Tables the cells belong to.</param>
    /// <param name="writes">Cells the import would write; <c>true</c> — with a number, <c>false</c> — empty.</param>
    /// <param name="rowPermitOf">The permit stored in a permit cell of a row; <c>null</c> — none.</param>
    /// <param name="canReadColumn">Whether the person sees a column.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="storedOf">What a cell holds now; <c>null</c> - nothing.</param>
    /// <returns>
    /// Divided cells with their parts in date order; a part without a value is not entered yet. <c>null</c> instead of the parts: the
    /// person may not see the permit column of the table, and the permit history hides such rows as well.
    /// </returns>
    public async Task<IReadOnlyDictionary<ImportCellAddress, IReadOnlyList<ImportSplitPart>?>> FindAsync(
        long documentId,
        PeriodKey period,
        TemplateVersionSnapshot snapshot,
        IReadOnlyCollection<TableDef> tables,
        IReadOnlyDictionary<ImportCellAddress, bool> writes,
        Func<ImportCellAddress, long?> rowPermitOf,
        Func<int, bool> canReadColumn,
        CancellationToken ct,
        Func<ImportCellAddress, CellValueData?>? storedOf = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(canReadColumn);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(writes);
        ArgumentNullException.ThrowIfNull(rowPermitOf);

        // C-10: the parts of a month column are kept under its month, those of any other column under the period of the cell. F05: a year sheet shows a
        // number it keeps once in the workbook of every month; its parts are under the month of its row, as the write that follows takes them.
        var byId = tables.DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var monthOf = byId.Values
            .SelectMany(PermitMonthCoverage.MonthColumns)
            .ToDictionary(c => c.Id, c => (int)c.MonthNumber!.Value);

        // A number over a calculated one is written whole, as on the page: the parts of the calculated number are no parts of the new one.
        var candidates = writes
            .Where(w => CanBeDivided(byId[w.Key.TableDefId], monthOf, w.Key.ColumnDefId)
                        && !(w.Value && SharedMonthRule.IsCalculated(storedOf?.Invoke(w.Key))))
            .ToDictionary(w => w.Key, w => w.Value);
        if (candidates.Count == 0)
        {
            return new Dictionary<ImportCellAddress, IReadOnlyList<ImportSplitPart>?>();
        }

        PeriodBounds? bounds = null;
        YearNumbers? yearNumbers = null;
        if (snapshot.YearLayout && candidates.Keys.Any(c => !monthOf.ContainsKey(c.ColumnDefId)))
        {
            bounds = await periods.FindPeriodBoundsAsync(documentId, period.Value, ct).ConfigureAwait(false);
            yearNumbers = await YearNumbers.ReadAsync(periods, snapshot, documentId, period, bounds, ct).ConfigureAwait(false);
        }

        int PartKeyOf(ImportCellAddress cell) => monthOf.TryGetValue(cell.ColumnDefId, out var month)
            ? (period.Year * 100) + month
            : yearNumbers?.MonthOf(byId[cell.TableDefId], cell.SheetCopyId, cell.RowKey) ?? period.Value;

        var isPermitTarget = await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);
        var permitColumns = byId.ToDictionary(
            t => t.Key,
            t => t.Value.Columns.Where(c => !c.IsDeleted && c.LookupRegistryDefId is { } r && isPermitTarget(r)).Select(c => c.Id).ToList());

        var keys = candidates.Keys.Select(PartKeyOf).Distinct().ToList();
        var stored = (await permitHistory.PartsAsync(documentId, keys, ct).ConfigureAwait(false))
            .GroupBy(p => (Cell: new ImportCellAddress(p.TableDefId, p.SheetCopyId, p.RowKey, p.ColumnDefId), p.PeriodKeyValue))
            .Where(g => candidates.ContainsKey(g.Key.Cell) && g.Key.PeriodKeyValue == PartKeyOf(g.Key.Cell))
            .ToDictionary(g => g.Key.Cell, g => g.OrderBy(p => p.PartNo).ToList());

        // A cell whose parts are all empty is not divided yet: clearing it takes nothing away.
        var divided = stored
            .Where(s => s.Value.Any(p => p.ValueNumeric is not null))
            .ToDictionary(s => s.Key, s => s.Value.ConvertAll(Part.Of));
        await AddSharedAsync(
                documentId, period, snapshot, bounds, PartKeyOf, permitColumns, monthOf, candidates,
                byId.Values.SelectMany(t => t.Columns).ToDictionary(c => c.Id), storedOf, rowPermitOf, divided, ct)
            .ConfigureAwait(false);
        if (divided.Count == 0)
        {
            return new Dictionary<ImportCellAddress, IReadOnlyList<ImportSplitPart>?>();
        }

        var hidden = permitColumns.Where(t => t.Value.Exists(c => !canReadColumn(c))).Select(t => t.Key).ToHashSet();
        var shown = divided.Where(d => !hidden.Contains(d.Key.TableDefId)).SelectMany(d => d.Value).Select(p => p.EntryId).Distinct().ToList();

        var permits = (shown.Count == 0 ? [] : await registries.FindEntriesByIdsAsync(shown, ct).ConfigureAwait(false))
            .ToDictionary(e => e.Id, e => PatchCellsHandler.PermitName(e, currentUser.Language));

        return divided.ToDictionary(
            c => c.Key,
            c => hidden.Contains(c.Key.TableDefId)
                ? null
                : (IReadOnlyList<ImportSplitPart>)
                [.. c.Value.Select(p => new ImportSplitPart(p.No, permits.GetValueOrDefault(p.EntryId), p.From, p.To, p.Value))]);
    }

    private static bool CanBeDivided(TableDef table, Dictionary<int, int> monthOf, int columnDefId)
        => table.Columns.Any(c => monthOf.ContainsKey(c.Id))
            ? monthOf.ContainsKey(columnDefId)
            : table.Columns.Any(c => c.Id == columnDefId && (c.DataType is CellDataType.Decimal or CellDataType.Int));

    /// <summary>Adds the cells that get one number while two permits share their month, quarter or year.</summary>
    private async Task AddSharedAsync(
        long documentId,
        PeriodKey period,
        TemplateVersionSnapshot snapshot,
        PeriodBounds? bounds,
        Func<ImportCellAddress, int> partKeyOf,
        Dictionary<int, List<int>> permitColumns,
        Dictionary<int, int> monthOf,
        Dictionary<ImportCellAddress, bool> candidates,
        Dictionary<int, ColumnDef> columnOf,
        Func<ImportCellAddress, CellValueData?>? storedOf,
        Func<ImportCellAddress, long?> rowPermitOf,
        Dictionary<ImportCellAddress, List<Part>> divided,
        CancellationToken ct)
    {
        var numbers = candidates
            .Where(c => c.Value && !divided.ContainsKey(c.Key)
                        && SharedMonthRule.AsksForParts(columnOf[c.Key.ColumnDefId], storedOf?.Invoke(c.Key)))
            .Select(c => c.Key)
            .ToList();
        if (numbers.Count == 0)
        {
            return;
        }

        var segments = (await permitHistory.ListAsync(documentId, ct).ConfigureAwait(false)).Select(r => r.Segment).ToList();
        if (segments.Count == 0)
        {
            return;
        }

        // After a move «from a month» the segments of an older month have the ids of the current version.
        var rowSegments = segments.Where(s => s.RowKey is not null).ToList();
        var translate = await SegmentTranslation.ForRowsAsync(rowSegments, snapshot, columnMapper, ct).ConfigureAwait(false);
        var ofRow = rowSegments
            .Where(s => translate.Table(s) is not null && translate.Column(s) is not null)
            .GroupBy(s => new ImportCellAddress(translate.Table(s)!.Value, s.SheetCopyId, s.RowKey!, 0))
            .ToDictionary(g => g.Key, g => g.GroupBy(s => translate.Column(s)!.Value).ToList());

        // Ship 2: a table without its own permit column relies on the permit of the header.
        var ofHeader = segments
            .Where(s => s.HeaderFieldDefId is not null)
            .GroupBy(s => s.HeaderFieldDefId!.Value)
            .OrderBy(g => g.Key)
            .FirstOrDefault();
        var relying = ofHeader is null
            ? []
            : numbers.Select(n => n.TableDefId).Distinct().Where(id => permitColumns[id].Count == 0).ToHashSet();
        var headerPermit = relying.Count == 0
            ? 0
            : (await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false))
                .GetValueOrDefault(ofHeader!.Key)?.ValueRegistryEntryId ?? 0;
        var headerSpans = relying.Count == 0 ? null : PermitHistoryCoverage.SpansOf(headerPermit, ofHeader!);

        if (bounds is null && numbers.Any(n => !monthOf.ContainsKey(n.ColumnDefId)))
        {
            bounds = await periods.FindPeriodBoundsAsync(documentId, period.Value, ct).ConfigureAwait(false);
        }

        foreach (var cell in numbers)
        {
            var partKey = partKeyOf(cell);
            var unit = monthOf.ContainsKey(cell.ColumnDefId) || partKey != period.Value
                ? PermitSplitUnit.Month(new DateOnly(period.Year, partKey % 100, 1))
                : bounds is not null
                    ? PermitSplitUnit.OfPeriod(period, bounds)
                    : PermitSplitUnit.Month(new DateOnly(period.Year, period.Sequence, 1));
            var histories = ofRow.TryGetValue(cell with { ColumnDefId = 0 }, out var own)
                ? own.Select(g => PermitHistoryCoverage.SpansOf(rowPermitOf(cell with { ColumnDefId = g.Key }) ?? 0, g))
                : relying.Contains(cell.TableDefId) ? [headerSpans!] : [];
            if (histories.FirstOrDefault(s => PermitTimeline.IsShared(s, unit)) is { } spans)
            {
                divided[cell] = [.. PermitTimeline.InUnit(spans, unit).Select((s, i) => new Part(
                    i + 1, s.EntryId,
                    s.From is { } from && from > unit.First ? from : unit.First,
                    s.Until is { } until && until < unit.Last ? until : unit.Last,
                    null))];
            }
        }
    }

    private sealed record Part(int No, long EntryId, DateOnly From, DateOnly To, decimal? Value)
    {
        public static Part Of(CellPermitPart part)
            => new(part.PartNo, part.RegistryEntryId, part.DayFrom, part.DayTo, part.ValueNumeric);
    }
}

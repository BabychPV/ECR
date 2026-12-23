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
/// number for a month, quarter or year that two permits share (<c>EnsureSharedMonthsAreSplitAsync</c> would refuse the whole workbook).
/// The number of reads does not depend on the number of tables, rows and cells.
/// </remarks>
public sealed class ImportSplitCells(
    IPermitHistoryStore permitHistory,
    IRegistryStore registries,
    ICurrentUser currentUser,
    IPeriodStore periods,
    IPermitRegistryIndex permitTargets,
    IDocumentHeaderStore headers)
{
    /// <summary>Finds the divided cells.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period of the workbook.</param>
    /// <param name="tables">Tables the cells belong to.</param>
    /// <param name="writes">Cells the import would write; <c>true</c> — with a number, <c>false</c> — empty.</param>
    /// <param name="rowPermitOf">The permit stored in a permit cell of a row; <c>null</c> — none.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Divided cells with their parts in date order; a part without a value is not entered yet.</returns>
    public async Task<IReadOnlyDictionary<ImportCellAddress, IReadOnlyList<ImportSplitPart>>> FindAsync(
        long documentId,
        PeriodKey period,
        IReadOnlyCollection<TableDef> tables,
        IReadOnlyDictionary<ImportCellAddress, bool> writes,
        Func<ImportCellAddress, long?> rowPermitOf,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(writes);
        ArgumentNullException.ThrowIfNull(rowPermitOf);

        // C-10: the parts of a month column are kept under its month, those of any other column under the period of the cell.
        var byId = tables.DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var monthOf = byId.Values
            .SelectMany(PermitMonthCoverage.MonthColumns)
            .ToDictionary(c => c.Id, c => (int)c.MonthNumber!.Value);
        int PartKeyOf(int columnDefId) => monthOf.TryGetValue(columnDefId, out var month) ? (period.Year * 100) + month : period.Value;

        var candidates = writes
            .Where(w => CanBeDivided(byId[w.Key.TableDefId], monthOf, w.Key.ColumnDefId))
            .ToDictionary(w => w.Key, w => w.Value);
        if (candidates.Count == 0)
        {
            return new Dictionary<ImportCellAddress, IReadOnlyList<ImportSplitPart>>();
        }

        var keys = candidates.Keys.Select(c => PartKeyOf(c.ColumnDefId)).Distinct().ToList();
        var stored = (await permitHistory.PartsAsync(documentId, keys, ct).ConfigureAwait(false))
            .GroupBy(p => (Cell: new ImportCellAddress(p.TableDefId, p.SheetCopyId, p.RowKey, p.ColumnDefId), p.PeriodKeyValue))
            .Where(g => candidates.ContainsKey(g.Key.Cell) && g.Key.PeriodKeyValue == PartKeyOf(g.Key.Cell.ColumnDefId))
            .ToDictionary(g => g.Key.Cell, g => g.OrderBy(p => p.PartNo).ToList());

        // A cell whose parts are all empty is not divided yet: clearing it takes nothing away.
        var divided = stored
            .Where(s => s.Value.Any(p => p.ValueNumeric is not null))
            .ToDictionary(s => s.Key, s => s.Value.ConvertAll(Part.Of));
        await AddSharedAsync(documentId, period, byId, monthOf, candidates, rowPermitOf, divided, ct).ConfigureAwait(false);
        if (divided.Count == 0)
        {
            return new Dictionary<ImportCellAddress, IReadOnlyList<ImportSplitPart>>();
        }

        var permits = (await registries
                .FindEntriesByIdsAsync([.. divided.Values.SelectMany(p => p).Select(p => p.EntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(e => e.Id, e => PatchCellsHandler.PermitName(e, currentUser.Language));

        return divided.ToDictionary(
            c => c.Key,
            c => (IReadOnlyList<ImportSplitPart>)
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
        Dictionary<int, TableDef> tables,
        Dictionary<int, int> monthOf,
        Dictionary<ImportCellAddress, bool> candidates,
        Func<ImportCellAddress, long?> rowPermitOf,
        Dictionary<ImportCellAddress, List<Part>> divided,
        CancellationToken ct)
    {
        var numbers = candidates.Where(c => c.Value && !divided.ContainsKey(c.Key)).Select(c => c.Key).ToList();
        if (numbers.Count == 0)
        {
            return;
        }

        var segments = (await permitHistory.ListAsync(documentId, ct).ConfigureAwait(false)).Select(r => r.Segment).ToList();
        if (segments.Count == 0)
        {
            return;
        }

        var ofRow = segments
            .Where(s => s.RowKey is not null)
            .GroupBy(s => new ImportCellAddress(s.TableDefId!.Value, s.SheetCopyId, s.RowKey!, 0))
            .ToDictionary(g => g.Key, g => g.GroupBy(s => s.ColumnDefId!.Value).ToList());

        // Ship 2: a table without its own permit column relies on the permit of the header.
        var ofHeader = segments
            .Where(s => s.HeaderFieldDefId is not null)
            .GroupBy(s => s.HeaderFieldDefId!.Value)
            .OrderBy(g => g.Key)
            .FirstOrDefault();
        var isPermitTarget = await PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);
        var relying = ofHeader is null
            ? []
            : numbers.Select(n => n.TableDefId).Distinct()
                .Where(id => !tables[id].Columns.Any(c => !c.IsDeleted && c.LookupRegistryDefId is { } t && isPermitTarget(t)))
                .ToHashSet();
        var headerPermit = relying.Count == 0
            ? 0
            : (await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false))
                .GetValueOrDefault(ofHeader!.Key)?.ValueRegistryEntryId ?? 0;
        var headerSpans = relying.Count == 0 ? null : PermitHistoryCoverage.SpansOf(headerPermit, ofHeader!);

        var bounds = numbers.Any(n => !monthOf.ContainsKey(n.ColumnDefId))
            ? await periods.FindPeriodBoundsAsync(documentId, period.Value, ct).ConfigureAwait(false)
            : null;

        foreach (var cell in numbers)
        {
            var unit = monthOf.TryGetValue(cell.ColumnDefId, out var month)
                ? PermitSplitUnit.Month(new DateOnly(period.Year, month, 1))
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

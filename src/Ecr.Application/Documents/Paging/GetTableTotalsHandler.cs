using System.Buffers.Binary;
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Documents.TableQuery;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Documents.Paging;

/// <summary>
/// doc-server-paging (§4): the totals row of a table without the client holding the whole slice
/// (<c>GET …/tables/{id}/totals</c>).
/// </summary>
/// <remarks>
/// <para>
/// The value of a cell is the one the grid shows (<c>gridTotals.ts</c>): cell, else row default, else column default (a cell left empty
/// on purpose has none, D-491); summed
/// columns are the same four types; an empty or non-numeric value is not an addend; a column without addends is absent. Ordinary
/// rows only (<see cref="TableQueryEngine.IsDataRow(string)"/>, client <c>isDataRow</c>): a balance or a group row holds a sum of
/// other rows already; <see cref="TableTotalsDto.TotalRows"/> still counts every row. Read
/// rights and masking are those of the slice (<see cref="GetTableSliceHandler.OpenAsync"/>): a masked cell takes no part.
/// </para>
/// <para>
/// <b>Watermark.</b> The highest row version READ would be false: my edit V of a row already read, then somebody's V+1 of a
/// row read later, gives V+1 without my edit; an open transaction holds a version below a committed one. So: take a mark no
/// open transaction can get under (<see cref="ITableTotalsReader.MarkAsync"/>), read everything, then look at the versions of
/// ALL rows, deleted ones too. None above the mark - everything up to it is in the sums and nothing newer is; that mark is
/// the watermark. Otherwise read again, at most <see cref="Attempts"/> times, and then answer without a watermark (not
/// settled) instead of claiming what is not known. A PATCH touches the rows of the viewed instance in the transaction of
/// its values, also when month routing stores the value in another period, so checking this instance is enough for own
/// edits. A physically deleted row leaves no version: the live row count must match too.
/// </para>
/// <para>
/// <b>Cost.</b> A small constant number of commands, never the slice pipeline. Columns whose shown value IS the stored cell are
/// summed by the database in one statement. Only the others are read, by one projected read
/// (<see cref="LogicalColumnReader"/>): methodology numbers, month columns owned by another period or holding calculation
/// rows, columns with row defaults. Rows with units of their own (E06) are grouped by unit in the database too: one statement for all
/// unit columns (F11), and one more if an unfilled cell has a number by default.
/// </para>
/// </remarks>
/// <param name="slices">The slice pipeline.</param>
/// <param name="reader">Version mark and SQL sums.</param>
/// <param name="rows">Row order.</param>
/// <param name="columnReader">Columns that need an overlay.</param>
/// <param name="monthRouter">Month routing; <c>null</c> - only tests that build the handler by hand.</param>
public sealed class GetTableTotalsHandler(
    GetTableSliceHandler slices, ITableTotalsReader reader, IRowStore rows, LogicalColumnReader columnReader,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>How many times a changing table is read before the answer is "not settled".</summary>
    public const int Attempts = 3;

    /// <summary>Totals of the summed visible columns of the whole table.</summary>
    /// <returns>Sum and addend count per column code, the watermark, the row count and the rowsetToken.</returns>
    public async Task<TableTotalsDto> HandleAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, CancellationToken ct)
    {
        var open = await slices.OpenAsync(documentId, tableInstanceId, profile, ct).ConfigureAwait(false);
        var period = new PeriodKey(open.Instance.PeriodKey);
        var (read, watermark) = await SettleAsync(
            tableInstanceId, period,
            async token =>
            {
                var page = await LateRows
                    .OfPageAsync(rows, monthRouter, open.Table, open.Instance, open.Snapshot.YearLayout, token).ConfigureAwait(false);
                var columns = await SumAsync(documentId, open, page, only: null, token).ConfigureAwait(false);
                var rowsetToken = TableRowOrder.Token(TableRowOrder.Of(page.Shown, open.Table));
                return (new TableTotalsDto(columns, null, page.Shown.Count, rowsetToken), page.Live);
            },
            ct).ConfigureAwait(false);
        return read with { Watermark = watermark };
    }

    /// <summary>
    /// Runs <paramref name="read"/> between the version mark and the version check (see the watermark remark of the class):
    /// everything the answer is made of must be read inside. PR 4: a filtered view runs its filter here too, so its rows and
    /// its sums belong to one watermark.
    /// </summary>
    /// <typeparam name="T">What was read.</typeparam>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="period">Its period.</param>
    /// <param name="read">Reads the table once; also returns the number of live rows it saw. Called again if the table changed.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The last reading and its watermark (base64), <c>null</c> - not settled.</returns>
    internal async Task<(T Read, string? Watermark)> SettleAsync<T>(
        long tableInstanceId, PeriodKey period, Func<CancellationToken, Task<(T Read, int LiveRows)>> read, CancellationToken ct)
    {
        var mark = await reader.MarkAsync(ct).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            var (result, liveRows) = await read(ct).ConfigureAwait(false);
            var state = await reader.StateAsync(tableInstanceId, period, ct).ConfigureAwait(false);

            // No row at all in the live table while the slice has rows: an archived period, nothing can be edited there.
            if (state.Highest <= mark && (state.LiveRows == liveRows || state.Rows == 0))
            {
                return (result, VersionText(mark));
            }

            // Still a version above the NEW mark: a transaction older than that edit is open. Reading again cannot settle.
            mark = await reader.MarkAsync(ct).ConfigureAwait(false);
            if (attempt == Attempts || state.Highest > mark)
            {
                return (result, null);
            }
        }
    }

    /// <summary>Row version as text, like <c>RowDto.RowVersion</c>.</summary>
    private static string VersionText(ulong version)
    {
        var bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, version);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Sums the visible summed columns once over the ordinary rows of the table, or over some of them.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="open">The table with the reader's rights.</param>
    /// <param name="page">Rows the page shows (<see cref="LateRows.OfPageAsync"/>).</param>
    /// <param name="only">PR 4: the ordinary rows of a filtered view, a part of <paramref name="page"/>; <c>null</c> - all of them.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Sum and addend count by column code; a column without addends is absent.</returns>
    internal async Task<IReadOnlyDictionary<string, ColumnTotalDto>> SumAsync(
        long documentId, GetTableSliceHandler.OpenedTable open, PageRows page,
        IReadOnlyDictionary<string, long>? only, CancellationToken ct)
    {
        var all = await SumRowsAsync(documentId, open, page, only, ct).ConfigureAwait(false);
        var late = page.NotCounted.Count == 0
            ? []
            : (only ?? page.Shown).Where(r => page.NotCounted.Contains(r.Value)).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
        if (late.Count == 0)
        {
            return all;
        }

        // F13: the page of a year shows a row its approved first month does not have. It counts in the other months, so not a row but some of
        // its cells are left out: summed once more over those rows and taken away.
        var ofLate = await SumRowsAsync(documentId, open, page, late, ct).ConfigureAwait(false);
        var result = new Dictionary<string, ColumnTotalDto>(all, StringComparer.Ordinal);
        foreach (var column in open.Table.Columns.Where(c => !c.IsDeleted && LateRows.AreLeftOutOf(c, open.Instance.PeriodKey)))
        {
            if (!ofLate.TryGetValue(column.Code, out var minus) || !result.TryGetValue(column.Code, out var total))
            {
                continue;
            }

            if (total.Count == minus.Count)
            {
                result.Remove(column.Code);
            }
            else
            {
                result[column.Code] = new ColumnTotalDto(total.Sum - minus.Sum, total.Count - minus.Count, Without(total, minus));
            }
        }

        return result;
    }

    /// <summary>E06 with F13: the totals by unit without those of the late rows; a unit only late rows have is gone.</summary>
    private static List<UnitTotalDto>? Without(ColumnTotalDto total, ColumnTotalDto late)
    {
        if (total.Units is not { } units)
        {
            return null;
        }

        var minus = late.Units ?? [new UnitTotalDto(null, late.Sum, late.Count)];
        var left = units
            .Select(u => minus.FirstOrDefault(m => m.UnitId == u.UnitId) is { } m
                ? u with { Sum = CompactTableSliceDto.Normalize(u.Sum - m.Sum), Count = u.Count - m.Count }
                : u)
            .Where(u => u.Count > 0)
            .ToList();
        return left.Exists(u => u.UnitId is not null) ? left : null;
    }

    private async Task<IReadOnlyDictionary<string, ColumnTotalDto>> SumRowsAsync(
        long documentId, GetTableSliceHandler.OpenedTable open, PageRows page,
        IReadOnlyDictionary<string, long>? only, CancellationToken ct)
    {
        var ids = page.Shown;
        var (table, instance, tableInstanceId) = (open.Table, open.Instance, open.Instance.TableInstanceId);
        var period = new PeriodKey(instance.PeriodKey);
        var pass = new Pass();
        var structure = StructureOf(table, ids);
        var ordinary = ids.Count - structure.Count;
        if (only is { Count: 0 } || ordinary == 0)
        {
            return pass.Columns();
        }

        // A view of every ordinary row (a sort alone) is the whole table: the database is given the few others, not all of these.
        var part = only is not null && only.Count < ordinary ? only : null;
        ids = part ?? (structure.Count == 0
            ? ids
            : ids.Where(r => !structure.Contains(r.Value)).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal));
        var chosen = part is null && structure.Count == 0 && page.Late.Count == 0 ? null : ids.Values.ToHashSet();
        IReadOnlyCollection<long> except = page.Late.Count == 0 ? structure : [.. structure, .. page.Late];
        var visible = table.Columns
            .Where(c => !c.IsDeleted && !c.IsHidden && IsSummed(c.DataType) && open.Readable.CanReadColumn(c.Id)
                        && !page.Columns.LeftOut.Contains(c.Id)) // empty in every row: neither a value nor a default to add
            .ToList();
        var rowDefaults = RowDefaults(table, ids, [.. visible.Select(c => c.Code)]);

        // Q-17: cells of a column owned by a period outside the reader's scope are masked in the slice; only defaults are left.
        var masked = await MonthOwnerReadScope
            .BlockedColumnsAsync(monthRouter, documentId, table, instance.PeriodKey, open.AnyPeriod, ct).ConfigureAwait(false);
        var foreign = await columnReader.ForeignColumnsAsync(documentId, instance, table, ct).ConfigureAwait(false);
        var overlaidMonths = MonthColumnCalculatedRows.KeysOf(table).Count == 0
            ? []
            : MonthRowResultOverlay.MonthColumns(table).Values.ToHashSet();
        var readable = visible.Where(c => !masked.Contains(c.Id)).ToList();
        var emptyInRows = page.Columns.EmptyInRows.ToHashSet();

        // E06: rows with units of their own are not added across them. Without such rows nothing below changes.
        var rowUnits = table.Rows.Where(r => !r.IsDeleted && r.UnitId is not null && ids.ContainsKey(r.RowKeyValue))
            .DistinctBy(r => r.RowKeyValue)
            .ToDictionary(r => ids[r.RowKeyValue], r => r.UnitId!.Value);
        var unitColumns = visible
            .Select(c => (Amount: c.Id, Unit: RowUnits.UnitColumnOf(table, c, open.Readable.CanReadColumn)))
            .Where(c => c.Unit is not null)
            .ToDictionary(c => c.Amount, c => c.Unit!);
        var byUnit = visible.Where(c => c.UnitId is null && (rowUnits.Count > 0 || unitColumns.ContainsKey(c.Id)))
            .Select(c => c.Id).ToHashSet();
        var unitDefaults = RowDefaults(table, ids, [.. unitColumns.Values.Select(c => c.Code)]);
        var inCells = readable
            .Where(c => c.DataType != CellDataType.Calculated && !foreign.Contains(c.Id) && !overlaidMonths.Contains(c.Id)
                        && !rowDefaults.ContainsKey(c.Code) && !emptyInRows.Contains(c.Id))
            .ToList();
        var stored = inCells.Where(c => !byUnit.Contains(c.Id)).ToList();

        var groups = stored.Count == 0
            ? []
            : await reader
                .GroupsAsync(tableInstanceId, period, [.. stored.Select(c => c.Id)], part is null ? null : chosen, except, ct)
                .ConfigureAwait(false);
        if (groups is null || (groups.Count == 0 && ids.Count > 0))
        {
            stored = []; // the archive (or nothing filled): the projected read knows where the cells are
        }

        var byColumn = (groups ?? []).ToLookup(g => g.ColumnDefId);
        foreach (var column in stored)
        {
            var shown = 0;
            foreach (var group in byColumn[column.Id])
            {
                // One rule for what a cell value is, shared with the grid. A cell left empty on purpose is no addend and has no default.
                shown += group.Cells;
                if (group.Value.ValueNumeric is { } sum)
                {
                    pass.Add(column.Code, sum, group.Cells);
                }
                else
                {
                    pass.Add(column.Code, CellValueMapping.ToRuleValue(group.Value), group.Cells);
                }
            }

            pass.Add(column.Code, column.DefaultValue, ids.Count - shown);
        }

        var grouped = groups is null
            ? []
            : await SumByUnitAsync(
                inCells.Where(c => byUnit.Contains(c.Id)
                                   && (!unitColumns.TryGetValue(c.Id, out var unit) || IsInCells(unit))),
                c => unitColumns.GetValueOrDefault(c.Id), pass, open, part is null ? null : chosen, except, ct).ConfigureAwait(false);
        bool IsInCells(ColumnDef unit)
            => !masked.Contains(unit.Id) && !foreign.Contains(unit.Id) && !unitDefaults.ContainsKey(unit.Code)
               && !emptyInRows.Contains(unit.Id) && !page.Columns.LeftOut.Contains(unit.Id);

        var projected = readable.Except(stored).Where(c => !grouped.Contains(c.Id)).ToList();
        var seen = table.Columns
            .Where(c => !c.IsDeleted && !c.IsHidden && open.Readable.CanReadColumn(c.Id) && !masked.Contains(c.Id))
            .Select(c => c.Id).ToHashSet();
        var usedUnits = unitColumns.Where(c => !grouped.Contains(c.Key)).Select(c => c.Value).DistinctBy(c => c.Id).ToList();
        var cells = await columnReader
            .ReadAsync(
                documentId, instance, table, ids, [.. projected, .. usedUnits.Where(c => !masked.Contains(c.Id))], seen.Contains, foreign, ct)
            .ConfigureAwait(false);
        var shownCells = page.Columns.Empty(cells, ids)
            .Where(c => chosen is null || chosen.Contains(c.Address.TableRowId)) // the projected read is by column, not by row
            .ToList();
        var unitsOf = usedUnits.ToDictionary(
            c => c.Id,
            c => UnitsByRow(
                c, shownCells.Where(cell => cell.Address.ColumnDefId == c.Id), unitDefaults.GetValueOrDefault(c.Code), ids.Values));
        var order = byUnit.All(grouped.Contains) ? [] : TableRowOrder.Of(ids, table);
        var values = shownCells
            .Select(c => (c.Address.ColumnDefId, c.Address.TableRowId, Value: CellValueMapping.ToRuleValue(c.Value)))
            .ToLookup(c => c.ColumnDefId);
        foreach (var column in projected.Concat(visible.Where(c => masked.Contains(c.Id))))
        {
            if (byUnit.Contains(column.Id))
            {
                var beside = unitColumns.TryGetValue(column.Id, out var unitColumn) ? unitsOf[unitColumn.Id] : null;
                var filledCells = values[column.Id].ToDictionary(c => c.TableRowId, c => c.Value);
                var defaults = (rowDefaults.GetValueOrDefault(column.Code) ?? []).DistinctBy(d => d.RowId).ToDictionary(d => d.RowId, d => d.Value);
                foreach (var row in order)
                {
                    var value = filledCells.TryGetValue(row.Id, out var cell) ? cell : defaults.GetValueOrDefault(row.Id) ?? column.DefaultValue;
                    int? unit = beside is not null && beside.TryGetValue(row.Id, out var chosenUnit) ? chosenUnit
                        : rowUnits.TryGetValue(row.Id, out var ofRow) ? ofRow : (int?)null;
                    pass.AddOfUnit(column.Code, value, unit);
                }

                continue;
            }

            var filled = new HashSet<long>();
            foreach (var cell in values[column.Id])
            {
                filled.Add(cell.TableRowId);
                pass.Add(column.Code, cell.Value, 1);
            }

            var own = rowDefaults.GetValueOrDefault(column.Code);
            foreach (var (rowId, value) in own ?? [])
            {
                if (filled.Add(rowId))
                {
                    pass.Add(column.Code, value, 1);
                }
            }

            pass.Add(column.Code, column.DefaultValue, ids.Count - filled.Count);
        }

        return pass.Columns();
    }

    /// <summary>E06: adds up the columns by the unit of the rows, in the database.</summary>
    /// <returns>The columns that are done; the others are read cell by cell: the archive, or text where a number should be.</returns>
    private async Task<HashSet<int>> SumByUnitAsync(
        IEnumerable<ColumnDef> columns, Func<ColumnDef, ColumnDef?> unitColumnOf, Pass pass, GetTableSliceHandler.OpenedTable open,
        IReadOnlyCollection<long>? only, IReadOnlyCollection<long> except, CancellationToken ct)
    {
        var done = new HashSet<int>();
        var asked = columns
            .Select(c => (Column: c, Unit: unitColumnOf(c)))
            .Select(c => (c.Column, Of: new UnitOfColumn(
                c.Column.Id, c.Unit?.Id, UnitOf(c.Unit?.DefaultValue), WithRows: AddendOf(c.Column.DefaultValue) is not null)))
            .ToList();
        if (asked.Count == 0)
        {
            return done;
        }

        // F11: all of them in one question, whatever the number of unit columns.
        var groups = await reader
            .UnitGroupsAsync(
                open.Instance.TableInstanceId, new PeriodKey(open.Instance.PeriodKey), open.Table.Id, [.. asked.Select(c => c.Of)], only, except, ct)
            .ConfigureAwait(false);
        if (groups is null)
        {
            return done; // the archive, as for the other columns
        }

        var byColumn = groups.Where(g => g.ColumnDefId is not null).ToLookup(g => g.ColumnDefId);
        var rowsByUnitColumn = groups.Where(g => g.ColumnDefId is null).ToLookup(g => g.UnitColumnDefId);
        foreach (var place in asked.GroupBy(c => c.Of.UnitColumnDefId, c => c.Column))
        {
            if (!place.Any(c => byColumn.Contains(c.Id)))
            {
                continue; // nothing filled, as for the other columns
            }

            var rowsOfUnits = rowsByUnitColumn[place.Key].ToList();
            foreach (var column in place.Where(c => byColumn[c.Id].All(g => g.Cells == g.Numbers + g.Empty)))
            {
                done.Add(column.Id);
                if (AddendOf(column.DefaultValue) is not { } unfilled)
                {
                    foreach (var group in byColumn[column.Id])
                    {
                        pass.AddOfUnit(column.Code, group.Sum, group.Numbers, group.UnitId);
                    }

                    continue;
                }

                var cells = byColumn[column.Id].ToList();
                foreach (var ofUnit in rowsOfUnits)
                {
                    var filled = cells.Find(g => g.UnitId == ofUnit.UnitId);
                    var missing = ofUnit.Cells - (filled?.Cells ?? 0);
                    pass.AddOfUnit(column.Code, (filled?.Sum ?? 0) + (unfilled * missing), (filled?.Numbers ?? 0) + missing, ofUnit.UnitId);
                }
            }
        }

        return done;
    }

    /// <summary>Ids of the live rows that are no ordinary rows: their numbers are no addends.</summary>
    private static HashSet<long> StructureOf(TableDef table, IReadOnlyDictionary<string, long> ids)
    {
        var result = new HashSet<long>();
        foreach (var row in table.Rows.Where(r => !r.IsDeleted && !TableQueryEngine.IsDataRow(r.RowKind.ToString())))
        {
            if (ids.TryGetValue(row.RowKeyValue, out var rowId))
            {
                result.Add(rowId);
            }
        }

        return result;
    }

    /// <summary>E06: the unit each row shows in a unit column: the cell, else the row default, else that of the column.</summary>
    private static Dictionary<long, int> UnitsByRow(
        ColumnDef column, IEnumerable<CellRecord> cells, List<(long RowId, string Value)>? defaults, IEnumerable<long> rowIds)
    {
        var shown = cells.ToDictionary(c => c.Address.TableRowId, c => c.Value.ValueUnitId);
        foreach (var (rowId, value) in defaults ?? [])
        {
            shown.TryAdd(rowId, UnitOf(value));
        }

        if (UnitOf(column.DefaultValue) is { } common)
        {
            foreach (var rowId in rowIds)
            {
                shown.TryAdd(rowId, common);
            }
        }

        return shown.Where(u => u.Value is not null).ToDictionary(u => u.Key, u => u.Value!.Value);
    }

    private static int? UnitOf(string? text)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    /// <summary>B175: row defaults of the given columns, by column code: live row id to value.</summary>
    private static Dictionary<string, List<(long RowId, string Value)>> RowDefaults(
        TableDef table, IReadOnlyDictionary<string, long> ids, HashSet<string> codes)
    {
        var result = new Dictionary<string, List<(long RowId, string Value)>>(StringComparer.Ordinal);
        foreach (var row in table.Rows.Where(r => !r.IsDeleted && r.CellDefaults.Count > 0))
        {
            if (!ids.TryGetValue(row.RowKeyValue, out var rowId))
            {
                continue;
            }

            foreach (var (code, value) in row.CellDefaults.Where(d => codes.Contains(d.Key)))
            {
                (result.TryGetValue(code, out var list) ? list : result[code] = []).Add((rowId, value));
            }
        }

        return result;
    }

    private static bool IsSummed(CellDataType type)
        => type is CellDataType.Decimal or CellDataType.Int or CellDataType.Formula or CellDataType.Calculated;

    private static decimal? AddendOf(object? value) => value switch
    {
        decimal d => d,
        int i => i,
        long l => l,
        double x => (decimal)x,
        string s => NumberText.Read(s),
        _ => null,
    };

    /// <summary>One reading of the rows.</summary>
    private sealed class Pass
    {
        private readonly Dictionary<string, ColumnTotalDto> _columns = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<UnitTotalDto>> _units = new(StringComparer.Ordinal);

        /// <summary>One cell of a row with a unit of its own; <c>null</c> - its unit is not known.</summary>
        public void AddOfUnit(string code, object? value, int? unitId)
        {
            if (AddendOf(value) is { } addend)
            {
                AddOfUnit(code, addend, 1, unitId);
            }
        }

        /// <summary>A sum of <paramref name="cells"/> addends of one unit.</summary>
        public void AddOfUnit(string code, decimal sum, int cells, int? unitId)
        {
            if (cells == 0)
            {
                return;
            }

            Add(code, sum, cells);
            var units = _units.TryGetValue(code, out var known) ? known : _units[code] = [];
            var at = units.FindIndex(u => u.UnitId == unitId);
            if (at < 0)
            {
                units.Add(new UnitTotalDto(unitId, sum, cells));
            }
            else
            {
                units[at] = units[at] with { Sum = units[at].Sum + sum, Count = units[at].Count + cells };
            }
        }

        /// <summary><paramref name="cells"/> cells that show <paramref name="value"/>; only a number is an addend.</summary>
        public void Add(string code, object? value, int cells)
        {
            if (cells > 0 && AddendOf(value) is { } addend)
            {
                Add(code, addend * cells, cells);
            }
        }

        /// <summary>A sum of <paramref name="cells"/> addends.</summary>
        public void Add(string code, decimal sum, int cells)
        {
            var known = _columns.GetValueOrDefault(code);
            _columns[code] = new ColumnTotalDto((known?.Sum ?? 0) + sum, (known?.Count ?? 0) + cells);
        }

        /// <summary>The sums, without trailing zeros.</summary>
        public Dictionary<string, ColumnTotalDto> Columns()
            => _columns.ToDictionary(
                c => c.Key,
                c => c.Value with
                {
                    Sum = CompactTableSliceDto.Normalize(c.Value.Sum),
                    Units = _units.TryGetValue(c.Key, out var units) && units.Any(u => u.UnitId is not null)
                        ? [.. units.Select(u => u with { Sum = CompactTableSliceDto.Normalize(u.Sum) })]
                        : null,
                },
                StringComparer.Ordinal);
    }
}

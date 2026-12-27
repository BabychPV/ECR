using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Ecr.Application.Documents.Paging;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.TableQuery;

/// <summary>
/// The manual cells of one table as its reader sees them, in grid order (rows, then columns): the filter «only rows with manual
/// values», its counter and the ‹ › steps of a table longer than one page.
/// </summary>
/// <remarks>
/// ⛔ ONE rule for «manual»: the table can hold manual values at all (<see cref="CanHoldManualValues"/>), the cell has a mark
/// (<c>doc.CellFormulaOverride</c>) and the reader sees the cell (<see cref="SliceCellMask"/>). The slice's <c>manualCells</c> are
/// made by the same two methods, and the client's <c>manualIndexOf</c> reads those; <c>tests/fixtures/manual-cells.json</c> holds the
/// order to one result on both ends.
/// </remarks>
internal sealed class ManualCellIndex
{
    private ManualCellIndex(List<ManualCellDto> cells, Dictionary<string, int> rowAt, Dictionary<string, int> columnAt, string token)
        => (Cells, _rowAt, _columnAt, Token) = (cells, rowAt, columnAt, token);

    private readonly Dictionary<string, int> _rowAt;
    private readonly Dictionary<string, int> _columnAt;

    /// <summary>The cells in grid order.</summary>
    public IReadOnlyList<ManualCellDto> Cells { get; }

    /// <summary>Opaque id of the set: another value under a mark leaves it, a mark set or taken away changes it.</summary>
    public string Token { get; }

    /// <summary>Whether a cell of the table can be manual: it has formulas, computed columns or cells fed from PI.</summary>
    /// <param name="policy">Formulas of the table.</param>
    /// <param name="hasBindings">The table has cells bound to PI.</param>
    public static bool CanHoldManualValues(FormulaOverride.FormulaOverridePolicy policy, bool hasBindings) => policy.CanHoldTyped || hasBindings;

    /// <summary>Builds the index.</summary>
    /// <param name="rowKeys">Live rows in grid order.</param>
    /// <param name="mask">What the reader sees.</param>
    /// <param name="columnIds">Columns in grid order.</param>
    /// <param name="marks">Marks of the instance: row and column.</param>
    public static ManualCellIndex Of(
        IReadOnlyList<string> rowKeys, SliceCellMask mask, IReadOnlyList<int> columnIds, IEnumerable<(string? RowKey, int ColumnId)> marks)
    {
        var rowAt = new Dictionary<string, int>(rowKeys.Count, StringComparer.Ordinal);
        for (var i = 0; i < rowKeys.Count; i++)
        {
            rowAt[rowKeys[i]] = i;
        }

        var columnAt = new Dictionary<string, int>(columnIds.Count, StringComparer.Ordinal);
        var ordinalById = new Dictionary<int, int>(columnIds.Count);
        foreach (var id in columnIds.Where(mask.Sees))
        {
            ordinalById[id] = columnAt[mask.CodeById[id]] = ordinalById.Count;
        }

        var found = new List<(int Row, int Column, int ColumnId)>();
        foreach (var (rowKey, columnId) in marks)
        {
            if (rowKey is not null && mask.Sees(columnId) && rowAt.TryGetValue(rowKey, out var row))
            {
                found.Add((row, ordinalById[columnId], columnId));
            }
        }

        found.Sort((a, b) => a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.Column.CompareTo(b.Column));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[sizeof(int)];
        var cells = new List<ManualCellDto>(found.Count);
        for (var i = 0; i < found.Count; i++)
        {
            // The key of the row and not its id: a mark kept in another month has the row id of that month.
            var rowKey = rowKeys[found[i].Row];
            BinaryPrimitives.WriteInt32LittleEndian(number, rowKey.Length);
            hash.AppendData(number);
            hash.AppendData(MemoryMarshal.AsBytes(rowKey.AsSpan()));
            BinaryPrimitives.WriteInt32LittleEndian(number, found[i].ColumnId);
            hash.AppendData(number);
            cells.Add(new ManualCellDto(rowKey, mask.CodeById[found[i].ColumnId], found[i].Row, i));
        }

        var token = Convert.ToBase64String(hash.GetHashAndReset(), 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new ManualCellIndex(cells, rowAt, columnAt, token);
    }

    /// <summary>
    /// The next (<paramref name="step"/> &gt; 0) or the previous manual cell, round the end. From the PLACE of the cell the reader
    /// stands on, so it need not be manual any more; when its row is gone, from its number in the earlier set. Never an empty jump
    /// while there is a manual cell.
    /// </summary>
    /// <param name="step">Direction; 0 - no cell is asked for.</param>
    /// <param name="rowKey">Row the reader stands on; <c>null</c> - the first step.</param>
    /// <param name="columnCode">Its column.</param>
    /// <param name="index">The number that cell had among the manual ones.</param>
    public ManualCellDto? Step(int step, string? rowKey, string? columnCode, int? index)
    {
        if (step == 0 || Cells.Count == 0)
        {
            return null;
        }

        int next;
        if (rowKey is null)
        {
            next = step > 0 ? 0 : Cells.Count - 1;
        }
        else if (_rowAt.TryGetValue(rowKey, out var row))
        {
            // Where the place would stand among the cells, and whether a manual cell is on it.
            var column = columnCode is not null && _columnAt.TryGetValue(columnCode, out var c) ? c : -1;
            var at = LowerBound(row, column);
            var on = at < Cells.Count && Cells[at].Position == row && _columnAt[Cells[at].ColumnCode] == column;
            next = step > 0 ? (on ? at + 1 : at) : at - 1;
        }
        else
        {
            // The row is gone: what stood after it has its number now.
            next = step > 0 ? index ?? 0 : (index ?? 0) - 1;
        }

        return Cells[next < 0 ? Cells.Count - 1 : next >= Cells.Count ? 0 : next];
    }

    private int LowerBound(int row, int column)
    {
        var (low, high) = (0, Cells.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            var cell = Cells[middle];
            if (cell.Position < row || (cell.Position == row && _columnAt[cell.ColumnCode] < column))
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }
}

/// <summary>Reads the <see cref="ManualCellIndex"/> of a table: at most ONE SQL command, answered from the index of the marks alone.</summary>
/// <param name="slices">The slice's read checks.</param>
/// <param name="rowStore">Rows.</param>
/// <param name="marks">Marks of manual values.</param>
/// <param name="bindings">Cells fed from PI (cached per template version).</param>
/// <param name="monthRouter">Q-17 month routing; <c>null</c> only in tests.</param>
public sealed class ManualCellsHandler(
    GetTableSliceHandler slices, IRowStore rowStore, IFormulaOverrideStore marks, ICellSourceCatalog bindings, IMonthColumnRouter? monthRouter = null)
{
    /// <summary>How many manual cells the reader sees and, with a step, the next or the previous one.</summary>
    /// <param name="documentId">Document of the route.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="step">1 - next, -1 - previous, 0 - only the count.</param>
    /// <param name="rowKey">Row of the cell the reader stands on.</param>
    /// <param name="columnCode">Its column.</param>
    /// <param name="index">Its number among the manual cells, as the last answer gave it.</param>
    /// <param name="profile">Reader.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The count, the id of the set and the cell.</returns>
    public async Task<ManualCellsDto> HandleAsync(
        long documentId, long tableInstanceId, int step, string? rowKey, string? columnCode, int? index, AccessProfile profile, CancellationToken ct)
    {
        var open = await slices.OpenAsync(documentId, tableInstanceId, profile, ct).ConfigureAwait(false);
        var columns = VisibleColumns(open);
        var ownerBlocked = await MonthOwnerReadScope
            .BlockedColumnsAsync(monthRouter, documentId, open.Table, open.Instance.PeriodKey, open.AnyPeriod, ct).ConfigureAwait(false);
        var page = await LateRows
            .OfPageAsync(rowStore, monthRouter, open.Table, open.Instance, open.Snapshot.YearLayout, ct).ConfigureAwait(false);
        var found = await ReadAsync(open, columns, ownerBlocked, page, ct).ConfigureAwait(false);
        return new ManualCellsDto(found.Cells.Count, found.Token, found.Step(step, rowKey, columnCode, index));
    }

    /// <summary>Columns the slice returns, in grid order: not deleted, not hidden, readable in the instance's period (S6, V-14).</summary>
    internal static List<ColumnDef> VisibleColumns(GetTableSliceHandler.OpenedTable open)
        => [.. open.Table.Columns
            .Where(c => !c.IsDeleted && !c.IsHidden && open.Readable.CanReadColumn(c.Id))
            .OrderBy(c => c.Ordinal)];

    /// <summary>The index over rows and columns already read by the caller.</summary>
    internal async Task<ManualCellIndex> ReadAsync(
        GetTableSliceHandler.OpenedTable open, IReadOnlyList<ColumnDef> columns, IReadOnlySet<int> ownerBlocked,
        PageRows page, CancellationToken ct)
    {
        var rowIds = page.Shown;
        var mask = new SliceCellMask(
            rowIds.ToDictionary(r => r.Value, r => r.Key), columns.Select(c => (c.Id, c.Code)), ownerBlocked, page.Columns);
        var ordered = TableRowOrder.Of(rowIds, open.Table).ConvertAll(r => r.RowKey);
        var bound = (await bindings.ForVersionAsync(open.Instance.TemplateVersionId, ct).ConfigureAwait(false)).ForTable(open.Table.Id);
        var possible = ManualCellIndex.CanHoldManualValues(FormulaOverride.FormulaOverridePolicy.For(open.Table), bound is { Count: > 0 });
        var cells = possible ? await MarksAsync(open, mask, [.. bound.Values.Select(b => b.ColumnDefId)], ct).ConfigureAwait(false) : [];
        return ManualCellIndex.Of(ordered, mask, [.. columns.Select(c => c.Id)], cells);
    }

    /// <summary>
    /// The marks the slice shows, as it looks for them: a column kept in another month, calculated or bound to PI, has its marks there, and
    /// a copy of a sheet keeps its own.
    /// </summary>
    private async Task<IEnumerable<(string? RowKey, int ColumnId)>> MarksAsync(
        GetTableSliceHandler.OpenedTable open, SliceCellMask mask, HashSet<int> boundColumns, CancellationToken ct)
    {
        var instance = open.Instance;
        var period = new PeriodKey(instance.PeriodKey);
        var owners = instance.SheetCopyId is null
            ? await FormulaOverride.ComputedColumnOwners
                .ForAsync(monthRouter, open.AnyPeriod.ProjectId, open.Table, period, ct, boundColumns).ConfigureAwait(false)
            : null;
        return owners is { Count: > 0 }
            ? (await marks.ReadRoutedInstanceCellsAsync(instance.TableInstanceId, instance.DocumentId, open.Table.Id, period, owners, ct)
                .ConfigureAwait(false)).Select(m => ((string?)m.RowKey, m.ColumnId))
            : (await marks.ReadInstanceCellsAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false))
                .Select(m => (mask.RowKeyOf(m.RowId), m.ColumnId));
    }
}

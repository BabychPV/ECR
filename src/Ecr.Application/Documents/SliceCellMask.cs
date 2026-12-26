namespace Ecr.Application.Documents;

/// <summary>
/// The cells of one slice whose contents its reader may see: a live row of the answer and a column that is in the answer and
/// whose owner month (Q-17, <see cref="MonthOwnerReadScope"/>) is in the reader's scope.
/// </summary>
/// <remarks>
/// ⛔ Every part of <see cref="Dto.TableSliceDto"/> that says something about a cell takes its address from <see cref="KeyOf(long, int)"/>
/// (or asks <see cref="Sees"/> about the column), so that no part can follow a rule of its own. The access maps (what may be
/// edited and why not) are no such part: the grid needs them to grey the cell out.
/// </remarks>
internal sealed class SliceCellMask
{
    private readonly IReadOnlyDictionary<long, string> _rowKeyById;
    private readonly Dictionary<int, string> _codeById;
    private HashSet<string>? _rowKeys;

    /// <summary>Builds the mask.</summary>
    /// <param name="rowKeyById">Rows of the answer.</param>
    /// <param name="columns">Columns of the answer (not deleted, not hidden, readable): id and code.</param>
    /// <param name="ownerBlocked">Columns whose owner month is outside the reader's scope.</param>
    /// <param name="late">Columns added after the approval of the month: their marks and colours are as little of the month as their values.</param>
    public SliceCellMask(
        IReadOnlyDictionary<long, string> rowKeyById, IEnumerable<(int Id, string Code)> columns, IReadOnlySet<int> ownerBlocked,
        Security.LateCells? late = null)
    {
        _rowKeyById = rowKeyById;
        _codeById = columns.Where(c => !ownerBlocked.Contains(c.Id) && late?.LeftOut.Contains(c.Id) is not true).ToDictionary(c => c.Id, c => c.Code);
    }

    /// <summary>Codes of the columns whose cells the reader may see, by column id.</summary>
    public IReadOnlyDictionary<int, string> CodeById => _codeById;

    /// <summary>Built only when a part asks by row key: most slices have no manual mark.</summary>
    private HashSet<string> RowKeys => _rowKeys ??= _rowKeyById.Values.ToHashSet(StringComparer.Ordinal);

    /// <summary>The reader may see the cells of the column.</summary>
    /// <param name="columnId">Column.</param>
    public bool Sees(int columnId) => _codeById.ContainsKey(columnId);

    /// <summary>Key of a row of the answer; <c>null</c> - not in it.</summary>
    /// <param name="rowId">Row.</param>
    public string? RowKeyOf(long rowId) => _rowKeyById.GetValueOrDefault(rowId);

    /// <summary>Address <c>rowKey:columnCode</c> of a cell; <c>null</c> - the reader may not see it or it is not in the answer.</summary>
    /// <param name="rowId">Row.</param>
    /// <param name="columnId">Column.</param>
    public string? KeyOf(long rowId, int columnId)
        => _codeById.TryGetValue(columnId, out var code) && _rowKeyById.TryGetValue(rowId, out var rowKey) ? $"{rowKey}:{code}" : null;

    /// <summary>The same address by the key of the row: a mark kept in another month has the row id of that month.</summary>
    /// <param name="rowKey">Key of the row; <c>null</c> - not a row of the answer.</param>
    /// <param name="columnId">Column.</param>
    public string? KeyOf(string? rowKey, int columnId)
        => rowKey is not null && _codeById.TryGetValue(columnId, out var code) && RowKeys.Contains(rowKey) ? $"{rowKey}:{code}" : null;
}

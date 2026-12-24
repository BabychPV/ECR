// src/Ecr.Application/Security/LateCells.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// The cells of ONE table that are empty where it is read, because their column came after an approval (<see cref="LateColumnRule"/>):
/// the whole column, or in a year sheet with its months in rows the rows of the approved months.
/// </summary>
public sealed class LateCells
{
    private static readonly Dictionary<string, byte> NoMonths = new(StringComparer.Ordinal);

    private readonly PeriodKey _period;
    private readonly int _tableDefId;
    private readonly HashSet<int> _leftOut;
    private readonly Dictionary<int, HashSet<int>> _monthsOf;
    private readonly Dictionary<string, byte> _monthOfRow;

    private LateCells(PeriodKey period, int tableDefId, IReadOnlyList<LateColumn> columns, Dictionary<string, byte> monthOfRow)
    {
        _period = period;
        _tableDefId = tableDefId;
        Columns = columns;
        _leftOut = [.. columns.Where(c => c.IsLeftOut).Select(c => c.ColumnDefId)];
        _monthOfRow = monthOfRow;
        _monthsOf = monthOfRow.Count == 0
            ? []
            : columns.Where(c => !c.IsLeftOut).ToDictionary(c => c.ColumnDefId, c => c.Months.ToHashSet());
    }

    /// <summary>The late columns of the table, those that keep their value included.</summary>
    public IReadOnlyList<LateColumn> Columns { get; }

    /// <summary>Columns that are empty in every row.</summary>
    public IReadOnlySet<int> LeftOut => _leftOut;

    /// <summary>Columns that are empty in some rows only.</summary>
    public IEnumerable<int> EmptyInRows => _monthsOf.Keys;

    /// <summary>The empty cells of a table.</summary>
    /// <param name="table">Its structure; <c>null</c> - not at hand, then only whole columns are empty.</param>
    /// <param name="period">Month of the instance.</param>
    /// <param name="columns">Late columns of the instance.</param>
    public static LateCells Of(TableDef? table, PeriodKey period, IReadOnlyList<LateColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);

        // Only the page of a year keeps a late column with its value, so nothing else needs the months of the rows.
        var months = table is not null && columns.Any(c => !c.IsLeftOut) && RowMonths.Has(table)
            ? RowMonths.Resolve(table.Rows).ToDictionary(r => r.Key.RowKey, r => r.Value, StringComparer.Ordinal)
            : NoMonths;
        return new LateCells(period, columns.Count == 0 ? 0 : columns[0].TableDefId, columns, months);
    }

    /// <summary>Whether the cell is empty here.</summary>
    /// <param name="rowKey">Row.</param>
    /// <param name="columnDefId">Column.</param>
    public bool IsEmpty(string rowKey, int columnDefId)
        => _leftOut.Contains(columnDefId)
           || (_monthsOf.TryGetValue(columnDefId, out var months)
               && _monthOfRow.TryGetValue(rowKey, out var month)
               && months.Contains((_period.Year * 100) + month));

    /// <summary>The cells with the late ones empty.</summary>
    /// <param name="cells">Cells.</param>
    /// <param name="rowIds">Rows that are read: key to id.</param>
    /// <remarks>An explicit emptiness and not a missing cell: a missing one takes the default of the column or of the row.</remarks>
    public IReadOnlyList<CellRecord> Empty(IReadOnlyList<CellRecord> cells, IReadOnlyDictionary<string, long> rowIds)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(rowIds);

        if (_leftOut.Count == 0 && _monthsOf.Count == 0)
        {
            return cells;
        }

        int[] columns = [.. _leftOut, .. _monthsOf.Keys];
        var empty = rowIds.SelectMany(row => columns.Where(c => IsEmpty(row.Key, c)).Select(c => (Row: row.Value, Column: c))).ToHashSet();
        return
        [
            .. cells.Where(c => !_leftOut.Contains(c.Address.ColumnDefId) && !empty.Contains((c.Address.TableRowId, c.Address.ColumnDefId))),
            .. empty.Select(e => new CellRecord(new CellAddress(_period, e.Row, e.Column), _tableDefId, CellValueData.Empty)),
        ];
    }
}

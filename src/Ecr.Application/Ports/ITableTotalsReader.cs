using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// doc-server-paging §4: what <c>GET …/tables/{id}/totals</c> reads besides the slice - the version mark that makes the
/// watermark true, and column sums computed by the database.
/// </summary>
public interface ITableTotalsReader
{
    /// <summary>
    /// The highest row version V such that no transaction, committed later or still open, can add a version at or below V
    /// (<c>MIN_ACTIVE_ROWVERSION() - 1</c>): whatever is read AFTER this call contains every edit with a version up to V.
    /// </summary>
    public Task<ulong> MarkAsync(CancellationToken ct);

    /// <summary>Highest row version (deleted rows included) and the row counts of the instance, now.</summary>
    public Task<TableVersionState> StateAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Stored cells of live rows by column, summed by the database, those left empty on purpose as a group of their own; <c>null</c> - the source of the period is the archive, use
    /// the slice.
    /// </summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Its period.</param>
    /// <param name="columnDefIds">Columns.</param>
    /// <param name="rowIds">Only these rows (a filtered view); <c>null</c> - every live row but <paramref name="exceptRowIds"/>.</param>
    /// <param name="exceptRowIds">Rows that take no part (balance, group rows): a few of a template, so named instead of all the others.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<ColumnCellGroup>?> GroupsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<int> columnDefIds, IReadOnlyCollection<long>? rowIds,
        IReadOnlyCollection<long> exceptRowIds, CancellationToken ct);

    /// <summary>
    /// E06: the same cells by column and by the unit of the row, each column with the place of its own unit; in the order the units first appear
    /// on the page. The number of statements does not depend on the columns (F11). <c>null</c> - the archive, as above.
    /// </summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Its period.</param>
    /// <param name="tableDefId">Table of the template: its rows have units too.</param>
    /// <param name="columns">Which columns, and where the unit of each is.</param>
    /// <param name="rowIds">Only these rows; <c>null</c> - every live row but <paramref name="exceptRowIds"/>.</param>
    /// <param name="exceptRowIds">Rows that take no part.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<UnitCellGroup>?> UnitGroupsAsync(
        long tableInstanceId, PeriodKey periodKey, int tableDefId, IReadOnlyCollection<UnitOfColumn> columns,
        IReadOnlyCollection<long>? rowIds, IReadOnlyCollection<long> exceptRowIds, CancellationToken ct);
}

/// <summary>Where the unit of the numbers of a column is: in the cell of the unit column, else in the template row.</summary>
/// <param name="ColumnDefId">Column with the numbers.</param>
/// <param name="UnitColumnDefId">Unit column; <c>null</c> - only the template row says it.</param>
/// <param name="DefaultUnitId">Unit of a cell of that column that nobody filled.</param>
/// <param name="WithRows">Also how many rows there are of each unit: a group with no column, for the cells nobody filled.</param>
public sealed record UnitOfColumn(int ColumnDefId, int? UnitColumnDefId, int? DefaultUnitId, bool WithRows);

/// <summary>Cells of one column in the rows of one unit.</summary>
/// <param name="ColumnDefId">Column; <c>null</c> - the rows themselves, counted in <paramref name="Cells"/>.</param>
/// <param name="UnitId">Unit; <c>null</c> - not known.</param>
/// <param name="Sum">Sum of the numbers.</param>
/// <param name="Numbers">How many cells hold a number.</param>
/// <param name="Cells">How many cells there are, the empty ones and those with something else included.</param>
/// <param name="Empty">How many were left empty on purpose.</param>
/// <param name="UnitColumnDefId">For the rows themselves: by which unit column they are counted; <c>null</c> - by the template row.</param>
public sealed record UnitCellGroup(
    int? ColumnDefId, int? UnitId, decimal Sum, int Numbers, int Cells, int Empty, int? UnitColumnDefId = null);

/// <summary>Version state of a table instance.</summary>
/// <param name="Highest">Highest row version, deleted rows included; 0 - no rows.</param>
/// <param name="LiveRows">Rows that are not deleted.</param>
/// <param name="Rows">All rows; 0 - the period is in the archive or the table is empty.</param>
public sealed record TableVersionState(ulong Highest, int LiveRows, int Rows);

/// <summary>Cells of one column: all numeric ones as one group, all empty ones as one, each other one by itself.</summary>
/// <param name="ColumnDefId">Column.</param>
/// <param name="Value">Value of the group; for the numeric group <c>ValueNumeric</c> is the SUM.</param>
/// <param name="Cells">How many cells.</param>
public sealed record ColumnCellGroup(int ColumnDefId, CellValueData Value, int Cells);

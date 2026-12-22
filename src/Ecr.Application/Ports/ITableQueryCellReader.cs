using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// doc-server-paging §8: cells of a few columns of one table instance - the columns a server filter / sort / distinct
/// needs, not the whole slice. One set-based query on the clustered key, no per-row reads.
/// </summary>
/// <remarks>
/// ⛔ The reader knows no rights. The caller passes only columns its user may see: not hidden, not denied, and (Q-17) not
/// owned by a period outside the user's scope (<c>MonthOwnerReadScope.BlockedColumnsAsync</c>) - what is not asked for is
/// never returned, neither stored nor from the owner.
/// </remarks>
public interface ITableQueryCellReader
{
    /// <summary>Cells of <paramref name="columnDefIds"/> of the instance's live rows, from the hot schema.</summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Its period.</param>
    /// <param name="columnDefIds">Columns to read.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// The cells, an empty list when nobody has filled these columns; <c>null</c> only when the hot schema is not the source
    /// of truth (the year is in the archive): then the caller reads the slice through <see cref="ICellStore"/>.
    /// </returns>
    public Task<IReadOnlyList<CellRecord>?> ReadColumnsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<int> columnDefIds, CancellationToken ct);

    /// <summary>
    /// Q-17: the logical cells of columns some of which are owned by another period - the slice's own shadowing and overlay,
    /// restricted to these columns. Needed only when an asked column has a foreign owner.
    /// </summary>
    /// <param name="tableInstanceId">View instance.</param>
    /// <param name="periodKey">Its period.</param>
    /// <param name="stored">Result of <see cref="ReadColumnsAsync"/> for the same columns.</param>
    /// <param name="columnDefIds">The columns.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Logical cells of the columns.</returns>
    public Task<IReadOnlyList<CellRecord>> OverlayOwnersAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyList<CellRecord> stored, IReadOnlyCollection<int> columnDefIds,
        CancellationToken ct);
}

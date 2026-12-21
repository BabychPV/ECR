using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// doc-server-paging §8: cells of a few columns of one table instance - the columns a server filter / sort / distinct
/// needs, not the whole slice. One set-based query on the clustered key, no per-row reads.
/// </summary>
public interface ITableQueryCellReader
{
    /// <summary>Cells of <paramref name="columnDefIds"/> of the instance's live rows, from the hot schema.</summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Its period.</param>
    /// <param name="columnDefIds">Columns to read.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// The cells; <c>null</c> when the hot selection is not the source of truth (nothing hot, or the year is in the
    /// archive): then the caller reads the whole slice through <see cref="ICellStore"/>, which knows the archive.
    /// </returns>
    public Task<IReadOnlyList<CellRecord>?> ReadColumnsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
}

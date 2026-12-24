using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// doc-server-paging (PR 1): version and orphan flag of the rows of ONE page, by id: a seek on the clustered key
/// <c>(PeriodKey, Id)</c>, so a page never reads the state of the whole instance.
/// </summary>
public interface ITableRowStateReader
{
    /// <summary>Live hot rows of the instance among <paramref name="rowIds"/>; rows not found are absent.</summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Period (the partition key).</param>
    /// <param name="rowIds">Row ids of the page.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The state of the rows found (archived periods return none: the caller falls back).</returns>
    public Task<IReadOnlyList<RowState>> ReadAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);
}

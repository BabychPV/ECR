using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>doc-server-paging (PR 1): row state of one page by id (<see cref="ITableRowStateReader"/>).</summary>
/// <remarks>
/// One command: <c>PeriodKey = @p AND TableInstanceId = @t AND IsDeleted = 0 AND Id IN (ids)</c>, a seek on the
/// clustered key <c>(PeriodKey, Id)</c> per page row. Hot partition only: an archived period has no hot rows, and
/// the caller then uses <c>IRowStore.GetRowsAsync</c> with its archive fallback.
/// </remarks>
public sealed class TableRowStateReader(EcrDbContext db) : ITableRowStateReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<RowState>> ReadAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        if (rowIds.Count == 0)
        {
            return [];
        }

        long[] ids = [.. rowIds];
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey.Value
                        && r.TableInstanceId == tableInstanceId
                        && !r.IsDeleted
                        && ids.Contains(r.Id))
            .Select(r => new { r.RowKeyValue, r.Id, r.RowVersion, r.IsOrphaned })
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. rows.Select(r => new RowState(r.RowKeyValue, r.Id, Convert.ToBase64String(r.RowVersion), r.IsOrphaned))];
    }
}

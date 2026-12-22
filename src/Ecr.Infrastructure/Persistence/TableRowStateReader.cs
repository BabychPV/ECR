using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>doc-server-paging (PR 1): row state of one page by id (<see cref="ITableRowStateReader"/>).</summary>
/// <remarks>
/// One command with one plan: the ids go as one JSON parameter (the same text for a page of any size) and each is a seek on
/// the clustered key <c>(PeriodKey, Id)</c>. Pinned by hints, because the optimizer's own choice depends on the statistics
/// of the moment: with a list of parameters it could read every row of the instance, or of the period once per id. Hot
/// partition only: an archived period has no hot rows, and the caller then uses <c>IRowStore.GetRowsAsync</c> with its
/// archive fallback.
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

        var ids = JsonSerializer.Serialize(rowIds);
        var rows = await db.Database
            .SqlQuery<StateRow>($"""
                SELECT r.RowKey, r.Id, r.RowVersion, r.IsOrphaned
                  FROM OPENJSON({ids}) WITH (Id bigint '$') AS j
                 INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (PK_TableRow (PeriodKey, Id)))
                    ON r.PeriodKey = {periodKey.Value} AND r.Id = j.Id
                 WHERE r.TableInstanceId = {tableInstanceId} AND r.IsDeleted = 0
                """)
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. rows.Select(r => new RowState(r.RowKey, r.Id, Convert.ToBase64String(r.RowVersion), r.IsOrphaned))];
    }

    private sealed record StateRow(string RowKey, long Id, byte[] RowVersion, bool IsOrphaned);
}

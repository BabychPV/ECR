using System.Data;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>doc-server-paging: stored cells of one page of live rows, with ONE plan whatever the statistics say.</summary>
/// <remarks>
/// ⛔ <c>NormalizedCellStore.ReadSliceOfRowsAsync</c> asks <c>CellValue.TableRowId IN (@1 … @100)</c> joined to the rows, and the
/// optimizer had two plans for it: rows first (424 + 77 reads), or cells first and then a seek of the row FOR EVERY CELL -
/// about 13 000 reads for the same 100 rows x 60 columns. Which one was cached depended on the first page after the
/// statistics changed. Here the order is fixed: the ids (one JSON parameter, one text for a page of any size), a seek per
/// row on <c>PK_TableRow</c>, a seek per row on <c>PK_CellValue</c>.
/// </remarks>
public sealed class PageCellReader(EcrDbContext db, ArchiveAwareCellReader? archive = null)
{
    private const string Sql = """
        SELECT c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
               c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
          FROM OPENJSON(@ids) WITH (Id bigint '$') AS j
         INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (PK_TableRow (PeriodKey, Id)))
            ON r.PeriodKey = @period AND r.Id = j.Id
         INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
            ON c.PeriodKey = @period AND c.TableRowId = r.Id
         WHERE r.TableInstanceId = @instance AND r.IsDeleted = 0;
        """;

    /// <summary>
    /// Cells of the rows; <c>null</c> - nothing live, or the archive is the source of the period: the caller asks the full
    /// store, which knows the archive (the rule of the slice, F-13 and V8-02).
    /// </summary>
    public async Task<IReadOnlyList<CellRecord>?> ReadAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        var cells = await LiveAsync(tableInstanceId, periodKey, rowIds, ct).ConfigureAwait(false);
        return cells.Count == 0
               || (archive is not null
                   && (await archive.ArchivedOfHotInstancesAsync([tableInstanceId], [periodKey.Value], ct).ConfigureAwait(false)).Count > 0)
            ? null
            : cells;
    }

    private async Task<List<CellRecord>> LiveAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = Sql;
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction() as SqlTransaction;
            command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(rowIds);
            command.Parameters.Add("@period", SqlDbType.Int).Value = periodKey.Value;
            command.Parameters.Add("@instance", SqlDbType.BigInt).Value = tableInstanceId;

            var cells = new List<CellRecord>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                cells.Add(new CellRecord(
                    new CellAddress(periodKey, reader.GetInt64(0), reader.GetInt32(1)),
                    reader.GetInt32(2),
                    new CellValueData
                    {
                        ValueString = reader.IsDBNull(3) ? null : reader.GetString(3),
                        ValueNumeric = reader.IsDBNull(4) ? null : reader.GetDecimal(4),
                        ValueDate = reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                        ValueBool = reader.IsDBNull(6) ? null : reader.GetBoolean(6),
                        ValueRegistryEntryId = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                        ValueUnitId = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                        IsCalculated = reader.GetBoolean(9),
                        IsEmpty = reader.GetBoolean(10),
                    }));
            }

            return cells;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}

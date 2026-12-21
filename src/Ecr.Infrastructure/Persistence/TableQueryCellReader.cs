using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// doc-server-paging §8: the projected reader of a server filter / sort / distinct - live rows of the instance
/// (<c>IX_TableRow_Live</c>) and, under each, a seek per asked column on the clustered <c>PK_CellValue</c>
/// <c>(PeriodKey, TableRowId, ColumnDefId)</c>; one command. The archive rule is the slice's (F-13, V8-02): nothing hot, or the year is archived, gives <c>null</c>
/// and the caller reads through <see cref="ICellStore"/>.
/// </summary>
/// <remarks>
/// ⚠ Seek hints as in <c>CalculationResultStore</c> (CRY01). Measured on the test database, 10 000 x 60 table, 3 columns:
/// the LINQ join (<c>Contains</c> as OPENJSON, or an OR of parameters) let the optimizer scan the period's cells - 0.9-4.7 s
/// per Apply, growing with every other document of the period.
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="archive">Archive reader; <c>null</c> - no archive (tests).</param>
public sealed class TableQueryCellReader(EcrDbContext db, ArchiveAwareCellReader? archive = null) : ITableQueryCellReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<CellRecord>?> ReadColumnsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        if (columnDefIds.Count == 0)
        {
            return [];
        }

        // Column ids come from the metadata snapshot (server-side integers), so the list goes as text: one plan per
        // column set, and the IN becomes one seek per asked column under each row.
        var columns = string.Join(",", columnDefIds.Distinct().Order().Select(id => id.ToString(CultureInfo.InvariantCulture)));
        var sql = $"""
            SELECT c.PeriodKey AS PeriodKeyValue, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric,
                   c.ValueDate, c.ValueBool, c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
              FROM doc.TableRow AS row WITH (FORCESEEK, INDEX(IX_TableRow_Live))
             INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK, INDEX(PK_CellValue))
                ON c.PeriodKey = row.PeriodKey AND c.TableRowId = row.Id AND c.ColumnDefId IN ({columns})
             WHERE row.PeriodKey = @periodKey AND row.TableInstanceId = @tableInstanceId AND row.IsDeleted = 0
            """;
        var rows = await db.Database
            .SqlQueryRaw<CellRow>(
                sql,
                new SqlParameter("@periodKey", periodKey.Value),
                new SqlParameter("@tableInstanceId", tableInstanceId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return null;
        }

        if (archive is not null
            && (await archive.ArchivedOfHotInstancesAsync([tableInstanceId], [periodKey.Value], ct).ConfigureAwait(false))
                .Contains(tableInstanceId))
        {
            return null;
        }

        return [.. rows.Select(r => new CellRecord(
            new CellAddress(new PeriodKey(r.PeriodKeyValue), r.TableRowId, r.ColumnDefId),
            r.TableDefId,
            new CellValueData
            {
                ValueString = r.ValueString,
                ValueNumeric = r.ValueNumeric,
                ValueDate = r.ValueDate,
                ValueBool = r.ValueBool,
                ValueRegistryEntryId = r.ValueRegistryEntryId,
                ValueUnitId = r.ValueUnitId,
                IsCalculated = r.IsCalculated,
                IsEmpty = r.IsEmpty,
            }))];
    }

    /// <summary>One cell as the query returns it.</summary>
    private sealed record CellRow(
        int PeriodKeyValue,
        long TableRowId,
        int ColumnDefId,
        int TableDefId,
        string? ValueString,
        decimal? ValueNumeric,
        DateTime? ValueDate,
        bool? ValueBool,
        long? ValueRegistryEntryId,
        int? ValueUnitId,
        bool IsCalculated,
        bool IsEmpty);
}

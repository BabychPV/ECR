// src/Ecr.Infrastructure/Persistence/ArchivedOwnerCells.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// archived-year-owner-month: what <see cref="MonthRoutedCellStore"/> needs to show a year that lies in the archive by the same rule as a live
/// one: the rows of the opened month and the cells of the months that own its columns.
/// </summary>
/// <remarks>
/// Raw SQL, because <c>arc.*</c> is not in the EF model (see <see cref="ArchiveAwareCellReader"/>). The tables are columnstores, so a whole
/// table is read without naming an index or an order: a seek per row costs five times as much there. A page is the opposite: its few rows
/// are sought one by one, and the size of the archive does not matter. The range of periods stands in the text for the elimination of
/// the other years.
/// </remarks>
internal static class ArchivedOwnerCells
{
    private const string RowsSql = """
        SELECT r.TableInstanceId, r.Id, r.RowKey
          FROM arc.TableRow AS r
         WHERE r.PeriodKey BETWEEN @from AND @to AND r.IsDeleted = 0
           AND r.TableInstanceId IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON(@instances) AS j)
        """;

    private const string Columns = """
        SELECT c.PeriodKey AS [OwnerPeriodKey], r.Id AS RowId, r.RowKey, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric,
               c.ValueDate, c.ValueBool, CAST(c.ValueRegistryEntryId AS bigint) AS ValueRegistryEntryId, c.ValueUnitId, c.IsEmpty, c.IsCalculated

        """;

    // The order of the joins is free: the wanted columns belong to one version, so few cells of the year remain after them.
    private const string CellsSql = Columns + """
          FROM OPENJSON(@columns) WITH (p int '$.p', c int '$.c') AS k
          JOIN arc.CellValue AS c ON c.PeriodKey = k.p AND c.ColumnDefId = k.c
          JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
          JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
         WHERE c.PeriodKey BETWEEN @from AND @to AND r.PeriodKey BETWEEN @from AND @to AND i.PeriodKey BETWEEN @from AND @to
           AND i.DocumentId = @documentId AND i.SheetCopyId IS NULL
        """;

    // The hints of the joins hold the order: the rows of the page in every owner month first, then a seek per row and column.
    private const string CellsOfRowsSql = Columns + """
          FROM arc.TableInstance AS i
         INNER HASH JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
           AND r.RowKey IN (SELECT CAST(j.[value] AS nvarchar(100)) COLLATE DATABASE_DEFAULT FROM OPENJSON(@rowKeys) AS j)
         INNER HASH JOIN (SELECT p, c FROM OPENJSON(@columns) WITH (p int '$.p', c int '$.c')) AS k ON k.p = r.PeriodKey
         INNER LOOP JOIN arc.CellValue AS c WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId, ColumnDefId)))
            ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ColumnDefId = k.c
         WHERE i.PeriodKey BETWEEN @from AND @to AND r.PeriodKey BETWEEN @from AND @to
           AND i.DocumentId = @documentId AND i.SheetCopyId IS NULL
        """;

    /// <summary>Live rows (not deleted) of archived instances.</summary>
    public static Task<List<OwnerViewRow>> RowsAsync(
        EcrDbContext db, IReadOnlyCollection<MonthRoutingInstance> instances, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<OwnerViewRow>(
                RowsSql,
                [
                    .. Range(instances.Select(i => i.PeriodKey)),
                    Json("@instances", instances.Select(i => i.TableInstanceId).Distinct()),
                ])
            .ToListAsync(ct);

    /// <summary>The archived cells of the given columns, each in the month that owns it.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document of the owners.</param>
    /// <param name="columns">Columns with their owner months, at least one.</param>
    /// <param name="rowKeys">Only the rows with these keys (a page); <c>null</c> - every row.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<List<MonthOwnerCellRow>> CellsAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<ForeignColumn> columns, IReadOnlyCollection<string>? rowKeys, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<MonthOwnerCellRow>(
                rowKeys is null ? CellsSql : CellsOfRowsSql,
                [
                    .. Range(columns.Select(f => f.OwnerPeriod)),
                    new SqlParameter("@documentId", documentId),
                    Json("@columns", columns.Select(f => new { p = f.OwnerPeriod.Value, c = f.Column.Id }).Distinct()),
                    .. rowKeys is null ? Array.Empty<SqlParameter>() : [Json("@rowKeys", rowKeys)],
                ])
            .ToListAsync(ct);

    private static SqlParameter[] Range(IEnumerable<PeriodKey> periods)
    {
        var keys = periods.Select(p => p.Value).ToList();
        return [new("@from", keys.Min()), new("@to", keys.Max())];
    }

    private static SqlParameter Json<T>(string name, IEnumerable<T> values)
        => new(name, SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(values) };
}

/// <summary>A row of the opened month: its key finds the owner row.</summary>
internal sealed record OwnerViewRow(long TableInstanceId, long Id, string RowKey);

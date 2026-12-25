// src/Ecr.Infrastructure/Jobs/EmptiedWindowCells.cs
using System.Data;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F145: cells of row windows that a person emptied after their window was read. The next load asks the source for them again, once: the new
/// record is younger than the clearing.
/// </summary>
/// <remarks>
/// The journal decides, not the empty cell: a number typed again is the newest entry, and a cell nobody touched is left alone. Only entries
/// of people younger than the records are read, so the price grows with the edits and not with the rows. In a year table the cell lies in the month
/// that owns the column, so the same row is looked at in every month of the year; in another table this can only cost one more question to the
/// source. A month that is approved or not open is left out: nothing is written there, and the record would never become younger.
/// </remarks>
internal static class EmptiedWindowCells
{
    // The months each table may keep its cells in. State: 1 Open, 2 Grace (PeriodState). Status of wf.ApprovalState: 2 Approved (DocumentStatus).
    private const string Months = """
        )
            SELECT w.PeriodKey, w.TableInstanceId, w.Since, w.DocumentId, w.TableDefId, o.PeriodKey AS KeptIn, o.Id AS KeptInstanceId
              INTO #months
              FROM tables AS w
              JOIN doc.TableInstance AS o
                ON o.PeriodKey BETWEEN w.PeriodKey / 100 * 100 + 1 AND w.PeriodKey / 100 * 100 + 99
               AND o.DocumentId = w.DocumentId AND o.TableDefId = w.TableDefId AND o.SheetCopyId IS NULL
              JOIN doc.Document AS d ON d.Id = w.DocumentId
              JOIN cfg.TableDef AS t ON t.Id = w.TableDefId
             WHERE EXISTS (SELECT 1 FROM doc.Period AS p WHERE p.ProjectId = d.ProjectId AND p.PeriodKey = w.PeriodKey AND p.State IN (1, 2))
               AND EXISTS (SELECT 1 FROM doc.Period AS p WHERE p.ProjectId = d.ProjectId AND p.PeriodKey = o.PeriodKey AND p.State IN (1, 2))
               AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                                WHERE a.DocumentId = w.DocumentId AND a.SheetDefId = t.SheetDefId AND a.SheetCopyId IS NULL
                                  AND a.PeriodKey IN (w.PeriodKey, o.PeriodKey) AND a.Status = 2);
        """;

    // Records that are asked for once: a window that is not valid or has no source is judged anew at every run.
    private const string Asked = $"""
        v.IsCurrent = 1
               AND v.Status IN (N'{nameof(RowWindowValueStatus.Fetched)}', N'{nameof(RowWindowValueStatus.Partial)}',
                                N'{nameof(RowWindowValueStatus.KeptManual)}', N'{nameof(RowWindowValueStatus.NoData)}',
                                N'{nameof(RowWindowValueStatus.SourceError)}')
               AND EXISTS (SELECT 1 FROM ext.RowWindowMap AS m WHERE m.Id = v.RowWindowMapId AND m.IsActive = 1)
               AND EXISTS (SELECT 1 FROM ext.SourceEntity AS s WHERE s.Id = v.SourceEntityId AND s.IsActive = 1)
        """;

    // In steps, or the server asks for the last entry of every row first: the entries of people since the oldest record of the table, by document
    // and month; then the last word of the cell, for the empty ones only.
    private const string Emptied = $"""
        SELECT w.PeriodKey, w.TableInstanceId, w.TableDefId, w.KeptInstanceId, c.DocumentId, c.PeriodKey AS KeptIn, c.TableRowId, c.ColumnDefId,
               c.ChangedAt, c.Id
          INTO #emptied
          FROM #months AS w
          JOIN aud.CellChange AS c WITH (FORCESEEK, INDEX(IX_CellChange_DocPeriodChanged))
            ON c.DocumentId = w.DocumentId AND c.PeriodKey = w.KeptIn AND c.ChangedAt > w.Since
         WHERE c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND ISNULL(DATALENGTH(c.NewValue), 0) = 0;
        """;

    private const string Waiting = $"""
          FROM #emptied AS c
          JOIN doc.TableRow AS r
            ON r.PeriodKey = c.KeptIn AND r.Id = c.TableRowId AND r.TableInstanceId = c.KeptInstanceId AND r.IsDeleted = 0
          JOIN cfg.ColumnDef AS tc ON tc.Id = c.ColumnDefId AND tc.TableDefId = c.TableDefId
          JOIN ext.RowWindowValue AS v
            ON v.PeriodKey = c.PeriodKey AND v.TableInstanceId = c.TableInstanceId AND v.RowKey = r.RowKey AND v.RetrievedAt < c.ChangedAt
          JOIN cfg.ColumnDef AS vc ON vc.Id = v.ColumnDefId AND vc.Code = tc.Code
         WHERE {Asked}
           AND NOT EXISTS (SELECT 1 FROM aud.CellChange AS later
                            WHERE later.DocumentId = c.DocumentId AND later.TableRowId = c.TableRowId AND later.ColumnDefId = c.ColumnDefId
                              AND later.ChangedAt >= c.ChangedAt AND later.PeriodKey = c.KeptIn
                              AND (later.ChangedAt > c.ChangedAt OR later.Id > c.Id))
        """;

    private const string Tables = $"""
        WITH tables AS (
            SELECT v.PeriodKey, v.TableInstanceId, i.DocumentId, i.TableDefId, MIN(v.RetrievedAt) AS Since
              FROM ext.RowWindowValue AS v
              JOIN doc.TableInstance AS i ON i.PeriodKey = v.PeriodKey AND i.Id = v.TableInstanceId AND i.SheetCopyId IS NULL
             WHERE {Asked}
        """;

    private const string PerTable = """
             GROUP BY v.PeriodKey, v.TableInstanceId, i.DocumentId, i.TableDefId
        """;

    /// <summary>Records of one table and month whose cell a person emptied since.</summary>
    internal const string OfTableSql = $"""
        SET NOCOUNT ON;
        {Tables}
               AND v.PeriodKey = @period AND v.TableInstanceId = @instance
        {PerTable}
        {Months}
        {Emptied}
        SELECT DISTINCT v.Id AS Value
        {Waiting};
        """;

    /// <summary>Tables that hold such a cell.</summary>
    internal const string TablesSql = $"""
        SET NOCOUNT ON;
        {Tables}
        {PerTable}
        {Months}
        {Emptied}
        SELECT DISTINCT TOP (@take) c.TableInstanceId, c.PeriodKey
        {Waiting}
         ORDER BY c.TableInstanceId, c.PeriodKey;
        """;

    /// <summary>A table to be asked for again.</summary>
    internal sealed record Table(long TableInstanceId, int PeriodKey);

    /// <summary>Records of one table and month whose cell a person emptied since. One command.</summary>
    internal static async Task<HashSet<long>> OfTableAsync(EcrDbContext db, long tableInstanceId, int periodKey, CancellationToken ct)
        => [.. await db.Database
            .SqlQueryRaw<long>(
                OfTableSql,
                new SqlParameter("@period", SqlDbType.Int) { Value = periodKey },
                new SqlParameter("@instance", SqlDbType.BigInt) { Value = tableInstanceId })
            .ToListAsync(ct)
            .ConfigureAwait(false)];

    /// <summary>Tables that hold such a cell, at most <paramref name="take"/>. One command.</summary>
    internal static Task<List<Table>> TablesAsync(EcrDbContext db, int take, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<Table>(TablesSql, new SqlParameter("@take", SqlDbType.Int) { Value = take })
            .ToListAsync(ct);
}

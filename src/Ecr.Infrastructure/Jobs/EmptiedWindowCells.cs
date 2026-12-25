// src/Ecr.Infrastructure/Jobs/EmptiedWindowCells.cs
using System.Data;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F145: cells of row windows that a person emptied after their window was read. The next load asks the source for them again until it has
/// answered: the new record is younger than the clearing. An answer of a source that failed is none.
/// </summary>
/// <remarks>
/// <para>
/// The journal decides, not the empty cell: a number typed again is the newest entry, and a cell nobody touched is left alone. The cell of a
/// row lies in its own month; only a table kept once a year may have it in any month of the year.
/// </para>
/// <para>
/// In steps, each from the few to the many: the tables with records, the months that may keep their cells (a month once, however many tables
/// look at it), the entries of people that empty a cell there. All the rest is asked for these entries only, so an hour without a clearing costs
/// one pass over the records and one seek per document and month.
/// </para>
/// <para>
/// Left out is what no load can settle, or the hourly run would come back for it for ever: a month that is approved or not open, a mapping or
/// source that is switched off, a mapping whose columns this version of the table has not.
/// </para>
/// </remarks>
internal static class EmptiedWindowCells
{
    // Records that are asked for once: a window that is not valid or has no source is judged anew at every run.
    private const string Asked = $"""
        v.IsCurrent = 1
               AND v.Status IN (N'{nameof(RowWindowValueStatus.Fetched)}', N'{nameof(RowWindowValueStatus.Partial)}',
                                N'{nameof(RowWindowValueStatus.KeptManual)}', N'{nameof(RowWindowValueStatus.NoData)}',
                                N'{nameof(RowWindowValueStatus.SourceError)}')
        """;

    // The source has not answered. The other codes of such a record are of the write into the cell: its own job or a person decides there.
    private const string Failed = $"v.Status = N'{nameof(RowWindowValueStatus.SourceError)}' AND v.ErrorCode LIKE N'ECR-INT-%'";

    // The tables and the oldest record of each. Of a failure only the start of the window is known to lie before the clearing.
    private const string Tables = $"""
        SELECT v.PeriodKey, v.TableInstanceId, i.DocumentId, i.TableDefId, d.ProjectId, t.SheetDefId,
               CASE WHEN o.Layout = @yearLayout OR (@allYearTables = 1 AND t.LayoutKind = @monthsInColumns) THEN 1 ELSE 0 END AS IsYear,
               v.Since
          INTO #tables
          FROM (SELECT v.PeriodKey, v.TableInstanceId, MIN(CASE WHEN {Failed} THEN v.FromUtc ELSE v.RetrievedAt END) AS Since
                  FROM ext.RowWindowValue AS v
                 WHERE {Asked}
        """;

    private const string Months = """
                 GROUP BY v.PeriodKey, v.TableInstanceId) AS v
          JOIN doc.TableInstance AS i ON i.PeriodKey = v.PeriodKey AND i.Id = v.TableInstanceId AND i.SheetCopyId IS NULL
          JOIN doc.Document AS d ON d.Id = i.DocumentId
          JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS o ON o.Id = s.TemplateVersionId
          JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = v.PeriodKey AND p.State IN (@open, @grace);

        SELECT m.DocumentId, m.PeriodKey, MIN(m.Since) AS Since
          INTO #months
          FROM (SELECT w.DocumentId, w.PeriodKey, w.Since FROM #tables AS w WHERE w.IsYear = 0
                 UNION ALL
                SELECT w.DocumentId, p.PeriodKey, w.Since
                  FROM #tables AS w
                  JOIN doc.Period AS p ON p.ProjectId = w.ProjectId AND p.PeriodKey / 100 = w.PeriodKey / 100 AND p.State IN (@open, @grace)
                 WHERE w.IsYear = 1) AS m
         GROUP BY m.DocumentId, m.PeriodKey;
        """;

    private const string Emptied = $"""
        SELECT c.DocumentId, c.PeriodKey, c.TableRowId, c.ColumnDefId, c.ChangedAt, c.Id
          INTO #emptied
          FROM #months AS m
         INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK, INDEX(IX_CellChange_DocPeriodChanged))
            ON c.DocumentId = m.DocumentId AND c.PeriodKey = m.PeriodKey AND c.ChangedAt > m.Since
         WHERE c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND ISNULL(DATALENGTH(c.NewValue), 0) = 0;
        """;

    private const string Waiting = $"""
          FROM #emptied AS c
          JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
          JOIN doc.TableInstance AS k ON k.PeriodKey = r.PeriodKey AND k.Id = r.TableInstanceId AND k.SheetCopyId IS NULL
          JOIN cfg.ColumnDef AS tc ON tc.Id = c.ColumnDefId AND tc.TableDefId = k.TableDefId
          JOIN #tables AS w
            ON w.DocumentId = c.DocumentId AND w.TableDefId = k.TableDefId
           AND (w.PeriodKey = c.PeriodKey OR (w.IsYear = 1 AND w.PeriodKey / 100 = c.PeriodKey / 100))
          JOIN ext.RowWindowValue AS v
            ON v.PeriodKey = w.PeriodKey AND v.TableInstanceId = w.TableInstanceId AND v.RowKey = r.RowKey
           AND (v.RetrievedAt < c.ChangedAt OR ({Failed}))
          JOIN cfg.ColumnDef AS vc ON vc.Id = v.ColumnDefId AND vc.Code = tc.Code
          JOIN ext.RowWindowMap AS m ON m.Id = v.RowWindowMapId AND m.IsActive = 1
         WHERE {Asked}
           AND EXISTS (SELECT 1 FROM ext.SourceEntity AS s WHERE s.Id = v.SourceEntityId AND s.IsActive = 1)
           AND EXISTS (SELECT 1 FROM ext.RowWindowSource AS rs JOIN ext.SourceEntity AS s ON s.Id = rs.SourceEntityId
                        WHERE rs.RowWindowMapId = m.Id AND s.IsActive = 1)
           AND NOT EXISTS (SELECT 1
                             FROM cfg.ColumnDef AS need
                            WHERE need.Id IN (m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, m.SelectorColumnDefId)
                              AND need.TableDefId <> w.TableDefId
                              AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS own
                                               WHERE own.TableDefId = w.TableDefId AND own.Code = need.Code AND own.IsDeleted = 0))
           AND NOT EXISTS (SELECT 1 FROM aud.CellChange AS later
                            WHERE later.DocumentId = c.DocumentId AND later.TableRowId = c.TableRowId AND later.ColumnDefId = c.ColumnDefId
                              AND later.PeriodKey = c.PeriodKey AND later.Id > c.Id)
           AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                            WHERE a.DocumentId = w.DocumentId AND a.SheetDefId = w.SheetDefId AND a.SheetCopyId IS NULL
                              AND a.PeriodKey IN (w.PeriodKey, c.PeriodKey) AND a.Status = @approved)
        """;

    /// <summary>Records of one table and month whose cell a person emptied since.</summary>
    internal const string OfTableSql = $"""
        SET NOCOUNT ON;
        {Tables}
                   AND v.PeriodKey = @period AND v.TableInstanceId = @instance
        {Months}
        {Emptied}
        SELECT DISTINCT v.Id AS Value
        {Waiting};
        """;

    /// <summary>Tables that hold such a cell. In no order: of more than the limit every one has its turn, also behind a source that keeps failing.</summary>
    internal const string TablesSql = $"""
        SET NOCOUNT ON;
        {Tables}
        {Months}
        {Emptied}
        SELECT TOP (@take) w.TableInstanceId, w.PeriodKey
        {Waiting}
         GROUP BY w.TableInstanceId, w.PeriodKey
         ORDER BY NEWID();
        """;

    /// <summary>A table to be asked for again.</summary>
    internal sealed record Table(long TableInstanceId, int PeriodKey);

    /// <summary>Records of one table and month whose cell a person emptied since. One command.</summary>
    /// <param name="db">Context.</param>
    /// <param name="allYearTables">The installation keeps every table with months in columns once a year (<see cref="IMonthColumnRouter.AllVersions"/>).</param>
    /// <param name="tableInstanceId">Table.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<HashSet<long>> OfTableAsync(
        EcrDbContext db, bool allYearTables, long tableInstanceId, int periodKey, CancellationToken ct)
        => [.. await db.Database
            .SqlQueryRaw<long>(
                OfTableSql,
                [
                    .. Shared(allYearTables),
                    new SqlParameter("@period", SqlDbType.Int) { Value = periodKey },
                    new SqlParameter("@instance", SqlDbType.BigInt) { Value = tableInstanceId },
                ])
            .ToListAsync(ct)
            .ConfigureAwait(false)];

    /// <summary>Tables that hold such a cell, at most <paramref name="take"/>. One command.</summary>
    /// <param name="db">Context.</param>
    /// <param name="allYearTables">The installation keeps every table with months in columns once a year (<see cref="IMonthColumnRouter.AllVersions"/>).</param>
    /// <param name="take">Limit.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<List<Table>> TablesAsync(EcrDbContext db, bool allYearTables, int take, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<Table>(TablesSql, [.. Shared(allYearTables), new SqlParameter("@take", SqlDbType.Int) { Value = take }])
            .ToListAsync(ct);

    private static object[] Shared(bool allYearTables) =>
    [
        new SqlParameter("@allYearTables", SqlDbType.Bit) { Value = allYearTables },
        new SqlParameter("@yearLayout", SqlDbType.TinyInt) { Value = (byte)TemplateLayout.YearWithMonthColumns },
        new SqlParameter("@monthsInColumns", SqlDbType.TinyInt) { Value = (byte)TableLayoutKind.MonthsInColumns },
        new SqlParameter("@open", SqlDbType.TinyInt) { Value = (byte)PeriodState.Open },
        new SqlParameter("@grace", SqlDbType.TinyInt) { Value = (byte)PeriodState.Grace },
        new SqlParameter("@approved", SqlDbType.TinyInt) { Value = (byte)DocumentStatus.Approved },
    ];
}

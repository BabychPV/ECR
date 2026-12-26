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
/// The newest entry in the journal of the cell decides: a person emptied it. An empty cell nobody touched is left alone. The cell of a row lies in
/// its own month; in a table kept once a year in the month of its column or in the first one (<see cref="MonthColumnRouter"/>).
/// </para>
/// <para>
/// It begins with the records whose cell is EMPTY and asks the journal for these cells only, one seek each: what people enter in the other cells
/// and tables costs nothing. Entries without a value can't be looked for in the journal, no index holds the value.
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

    // Step by step, each with its rows counted: in one statement the server takes a wrong guess and reads all records anew for every table.
    private const string Tables = $"""
        SELECT DISTINCT v.PeriodKey, v.TableInstanceId
          INTO #asked
          FROM ext.RowWindowValue AS v
         WHERE {Asked}
        """;

    private const string EmptyCells = $"""
        SELECT v.PeriodKey, v.TableInstanceId, i.DocumentId, i.TableDefId, d.ProjectId, t.SheetDefId, y.IsYear,
               CASE WHEN y.IsYear = 1
                    THEN (SELECT MIN(f.PeriodKey) FROM doc.Period AS f WHERE f.ProjectId = d.ProjectId AND f.PeriodKey / 100 = v.PeriodKey / 100)
                    ELSE v.PeriodKey END AS FirstKey
          INTO #tables
          FROM #asked AS v
          JOIN doc.TableInstance AS i ON i.PeriodKey = v.PeriodKey AND i.Id = v.TableInstanceId AND i.SheetCopyId IS NULL
          JOIN doc.Document AS d ON d.Id = i.DocumentId
          JOIN doc.Project AS j ON j.Id = d.ProjectId
          JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS o ON o.Id = s.TemplateVersionId
          JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = v.PeriodKey AND p.State IN (@open, @grace)
         CROSS APPLY (SELECT CASE WHEN j.PeriodKind = @monthly
                                        AND ((o.Layout = @yearLayout AND t.LayoutKind IN (@monthsInColumns, @perPeriod)) -- AnnualPeriodRule.IsKeptOnce
                                             OR (@allYearTables = 1 AND t.LayoutKind = @monthsInColumns))
                                  THEN 1 ELSE 0 END AS IsYear) AS y
         WHERE NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                            WHERE a.DocumentId = i.DocumentId AND a.SheetDefId = t.SheetDefId AND a.SheetCopyId IS NULL
                              AND a.PeriodKey = v.PeriodKey AND a.Status = @approved);
        CREATE UNIQUE CLUSTERED INDEX IX_tables ON #tables (PeriodKey, TableInstanceId);

        -- The month that keeps the cell of each record. Of a failure only the start of the window is known to lie before the clearing.
        SELECT v.Id, v.RowWindowMapId, w.PeriodKey, w.TableInstanceId, w.TableDefId, w.DocumentId, w.ProjectId, w.SheetDefId, v.RowKey,
               tc.Id AS ColumnDefId, v.ColumnDefId AS RecordColumnId,
               CASE WHEN tc.IsMonthColumn = 1 THEN ISNULL(month.PeriodKey, w.PeriodKey) ELSE w.FirstKey END AS CellPeriod,
               CASE WHEN {Failed} THEN v.FromUtc ELSE v.RetrievedAt END AS Since
          INTO #records
          FROM #tables AS w
          JOIN ext.RowWindowValue AS v ON v.PeriodKey = w.PeriodKey AND v.TableInstanceId = w.TableInstanceId
          JOIN ext.RowWindowMap AS m ON m.Id = v.RowWindowMapId AND m.IsActive = 1
          JOIN cfg.ColumnDef AS vc ON vc.Id = v.ColumnDefId
          JOIN cfg.ColumnDef AS tc ON tc.TableDefId = w.TableDefId AND tc.Code = vc.Code AND tc.IsDeleted = 0
          LEFT JOIN doc.Period AS month ON w.IsYear = 1 AND tc.IsMonthColumn = 1 AND month.ProjectId = w.ProjectId
                                       AND month.PeriodKey = w.PeriodKey / 100 * 100 + tc.MonthNumber
         WHERE {Asked}
           AND EXISTS (SELECT 1 FROM ext.SourceEntity AS s WHERE s.Id = v.SourceEntityId AND s.IsActive = 1);

        -- Those whose cell holds nothing. The row has to live in the month of the record as well: it is read there.
        SELECT w.Id, w.RowWindowMapId, w.PeriodKey, w.TableInstanceId, w.TableDefId, w.DocumentId, w.SheetDefId, w.CellPeriod, w.ColumnDefId, w.RecordColumnId, w.Since,
               r.Id AS TableRowId
          INTO #empty
          FROM #records AS w
          JOIN doc.Period AS p ON p.ProjectId = w.ProjectId AND p.PeriodKey = w.CellPeriod AND p.State IN (@open, @grace)
          JOIN doc.TableInstance AS k ON k.PeriodKey = w.CellPeriod AND k.DocumentId = w.DocumentId AND k.TableDefId = w.TableDefId
                                     AND k.SheetCopyId IS NULL
          JOIN doc.TableRow AS r ON r.PeriodKey = w.CellPeriod AND r.TableInstanceId = k.Id AND r.RowKey = w.RowKey AND r.IsDeleted = 0
          JOIN doc.TableRow AS own ON own.PeriodKey = w.PeriodKey AND own.TableInstanceId = w.TableInstanceId AND own.RowKey = w.RowKey
                                  AND own.IsDeleted = 0
          LEFT JOIN doc.CellValue AS x ON x.PeriodKey = w.CellPeriod AND x.TableRowId = r.Id AND x.ColumnDefId = w.ColumnDefId AND x.IsEmpty = 0
         WHERE x.TableRowId IS NULL;

        -- The columns its entries may stand under: that of today, that of the record, and with this path those of the versions between them. A move to
        -- another version leaves the entries where they are.
        SELECT k.RecordColumnId, k.ColumnDefId, e.Id AS EntryColumnId
          INTO #names
          FROM (SELECT DISTINCT w.RecordColumnId, w.ColumnDefId FROM #empty AS w) AS k
         CROSS APPLY (SELECT k.ColumnDefId AS Id
                      UNION
                      SELECT k.RecordColumnId
                      UNION
                      SELECT c.Id
                        FROM cfg.ColumnDef AS nc
                        JOIN cfg.TableDef AS nt ON nt.Id = nc.TableDefId
                        JOIN cfg.SheetDef AS ns ON ns.Id = nt.SheetDefId
                        JOIN cfg.TemplateVersion AS nv ON nv.Id = ns.TemplateVersionId
                        JOIN cfg.ColumnDef AS oc ON oc.Id = k.RecordColumnId
                        JOIN cfg.TableDef AS ot ON ot.Id = oc.TableDefId
                        JOIN cfg.SheetDef AS os ON os.Id = ot.SheetDefId
                        JOIN cfg.TemplateVersion AS v ON v.TemplateId = nv.TemplateId
                                                     AND (v.Id BETWEEN os.TemplateVersionId AND nv.Id OR v.Id BETWEEN nv.Id AND os.TemplateVersionId)
                        JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id AND s.Code = ns.Code
                        JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = nt.Code
                        JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id AND c.Code = nc.Code
                       WHERE nc.Id = k.ColumnDefId AND k.RecordColumnId <> k.ColumnDefId) AS e;
        CREATE UNIQUE CLUSTERED INDEX IX_names ON #names (RecordColumnId, ColumnDefId, EntryColumnId);
        """;

    private const string Waiting = $"""
          FROM #empty AS w
         INNER LOOP JOIN #names AS n ON n.RecordColumnId = w.RecordColumnId AND n.ColumnDefId = w.ColumnDefId
         INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK, INDEX(IX_CellChange_Cell))
            ON c.DocumentId = w.DocumentId AND c.TableRowId = w.TableRowId AND c.ColumnDefId = n.EntryColumnId AND c.ChangedAt > w.Since
          JOIN ext.RowWindowMap AS m ON m.Id = w.RowWindowMapId
         WHERE c.PeriodKey = w.CellPeriod
           AND c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND ISNULL(DATALENGTH(c.NewValue), 0) = 0
           AND EXISTS (SELECT 1 FROM ext.RowWindowSource AS rs JOIN ext.SourceEntity AS s ON s.Id = rs.SourceEntityId
                        WHERE rs.RowWindowMapId = m.Id AND s.IsActive = 1)
           AND NOT EXISTS (SELECT 1
                             FROM cfg.ColumnDef AS need
                            WHERE need.Id IN (m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, m.SelectorColumnDefId)
                              AND need.TableDefId <> w.TableDefId
                              AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS own
                                               WHERE own.TableDefId = w.TableDefId AND own.Code = need.Code AND own.IsDeleted = 0))
           AND NOT EXISTS (SELECT 1 FROM #names AS name
                             JOIN aud.CellChange AS later ON later.ColumnDefId = name.EntryColumnId
                            WHERE name.RecordColumnId = w.RecordColumnId AND name.ColumnDefId = w.ColumnDefId
                              AND later.DocumentId = c.DocumentId AND later.TableRowId = c.TableRowId
                              AND later.PeriodKey = c.PeriodKey AND later.Id > c.Id)
           AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                            WHERE a.DocumentId = w.DocumentId AND a.SheetDefId = w.SheetDefId AND a.SheetCopyId IS NULL
                              AND a.PeriodKey = w.CellPeriod AND a.Status = @approved)
        """;

    /// <summary>Records of one table and month whose cell a person emptied since.</summary>
    internal const string OfTableSql = $"""
        SET NOCOUNT ON;
        {Tables}
                   AND v.PeriodKey = @period AND v.TableInstanceId = @instance;
        {EmptyCells}
        SELECT DISTINCT w.Id AS Value
        {Waiting};
        """;

    /// <summary>Tables that hold such a cell. In no order: of more than the limit every one has its turn, also behind a source that keeps failing.</summary>
    internal const string TablesSql = $"""
        SET NOCOUNT ON;
        {Tables};
        {EmptyCells}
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
        new SqlParameter("@perPeriod", SqlDbType.TinyInt) { Value = (byte)TableLayoutKind.PerPeriodInstance },
        new SqlParameter("@monthly", SqlDbType.TinyInt) { Value = (byte)PeriodKind.Monthly },
        new SqlParameter("@open", SqlDbType.TinyInt) { Value = (byte)PeriodState.Open },
        new SqlParameter("@grace", SqlDbType.TinyInt) { Value = (byte)PeriodState.Grace },
        new SqlParameter("@approved", SqlDbType.TinyInt) { Value = (byte)DocumentStatus.Approved },
    ];
}

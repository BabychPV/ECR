// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStateScanTests.MonthCopies.Price.cs
using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F244: the price of the part of the month copies, and that its values are those of the statement it replaced.</summary>
public sealed partial class DocumentSourceStateScanTests
{
    /// <summary>The part as it was before F244. Runs keep its values: never edit it together with the product.</summary>
    private const string OldMonthCopiesSql =
        """
        UNION ALL
        SELECT s.D, s.P, CONCAT(N'|N:', ISNULL(m.Cnt, 0), N':', m.H)
          FROM s
          JOIN (SELECT DISTINCT y.D, y.Y
                  FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                  JOIN doc.Document AS d ON d.Id = y.D
                  JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = 0
                 WHERE EXISTS (SELECT 1 FROM t WHERE t.D = y.D AND EXISTS (SELECT 1
          FROM cfg.ColumnDef AS mc WITH (FORCESEEK)
         WHERE mc.TableDefId = t.T AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0 AND mc.MonthNumber IS NOT NULL))) AS routed
               ON routed.D = s.D AND routed.Y = s.P / 100
          LEFT HASH JOIN
               (SELECT x.D, x.Y, x.MonthNumber, COUNT_BIG(*) AS Cnt,
                       SUM(CAST(CAST(SUBSTRING(HASHBYTES('SHA2_256', CAST(x.Page AS binary(4)) + CAST(x.ColumnDefId AS binary(4))
                                                                     + CAST(x.Number AS binary(20)) + CAST(x.RowKey AS varbinary(400))), 1, 8)
                                     AS bigint) AS decimal(38, 0))) AS H
                  FROM (SELECT v.D, v.Y, v.PeriodKey AS Page, v.RowKey, v.ColumnDefId, cd.MonthNumber, v.ValueNumeric AS Number
                          FROM (SELECT mc.Id, mc.MonthNumber
                                  FROM (SELECT DISTINCT t.T FROM t) AS mt
                                 INNER LOOP JOIN cfg.ColumnDef AS mc WITH (FORCESEEK) ON mc.TableDefId = mt.T
                                 WHERE mc.IsMonthColumn = 1 AND mc.IsDeleted = 0 AND mc.MonthNumber IS NOT NULL) AS cd
                         INNER HASH JOIN
                               (SELECT y.D, y.Y, t.T, l.Routed, a.PeriodKey, r.RowKey, c.ColumnDefId, c.ValueNumeric
                                  FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                                 INNER LOOP JOIN doc.Document AS d ON d.Id = y.D
                                 INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = 0
                                 INNER LOOP JOIN t ON t.D = y.D AND EXISTS (SELECT 1
          FROM cfg.ColumnDef AS mc WITH (FORCESEEK)
         WHERE mc.TableDefId = t.T AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0 AND mc.MonthNumber IS NOT NULL)
                                 CROSS APPLY (SELECT CASE WHEN EXISTS (SELECT 1
          FROM cfg.TableDef AS td WITH (FORCESEEK)
         INNER LOOP JOIN cfg.SheetDef AS sd WITH (FORCESEEK) ON sd.Id = td.SheetDefId
         INNER LOOP JOIN cfg.TemplateVersion AS tv WITH (FORCESEEK) ON tv.Id = sd.TemplateVersionId AND tv.Layout = 1 -- YearWithMonthColumns
         WHERE td.Id = t.T) THEN 1 ELSE 0 END AS Routed) AS l
                                 CROSS APPLY (SELECT every.N FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS every (N) WHERE l.Routed = 0
                                              UNION ALL
                                              SELECT one.N
                                                FROM (SELECT TOP (1) e.PeriodKey % 100 AS N
                                                        FROM doc.TableInstance AS e WITH (FORCESEEK (UQ_TableInstance (PeriodKey)))
                                                       WHERE l.Routed = 1 AND e.PeriodKey BETWEEN y.Y * 100 + 1 AND y.Y * 100 + 12
                                                         AND e.DocumentId = y.D AND e.TableDefId = t.T AND e.SheetCopyId IS NULL
                                                       ORDER BY e.PeriodKey) AS one) AS n
                                 INNER LOOP JOIN doc.TableInstance AS a WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                                       ON a.PeriodKey = y.Y * 100 + n.N AND a.DocumentId = y.D AND a.TableDefId = t.T AND a.SheetCopyId IS NULL
                                 INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                                       ON r.PeriodKey = a.PeriodKey AND r.TableInstanceId = a.Id AND r.IsDeleted = 0
                                 INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                                       ON c.PeriodKey = a.PeriodKey AND c.TableRowId = r.Id AND c.ValueNumeric IS NOT NULL AND c.IsEmpty = 0) AS v
                               ON v.ColumnDefId = cd.Id AND cd.MonthNumber <> v.PeriodKey % 100
                         WHERE v.Routed = 0
                            OR NOT EXISTS (SELECT 1
                                             FROM doc.TableInstance AS oi WITH (FORCESEEK)
                                            INNER LOOP JOIN doc.TableRow AS o WITH (FORCESEEK)
                                                  ON o.PeriodKey = oi.PeriodKey AND o.TableInstanceId = oi.Id AND o.RowKey = v.RowKey AND o.IsDeleted = 0
                                            INNER LOOP JOIN doc.CellValue AS oc WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId, ColumnDefId)))
                                                  ON oc.PeriodKey = o.PeriodKey AND oc.TableRowId = o.Id AND oc.ColumnDefId = v.ColumnDefId
                                            WHERE oi.PeriodKey = v.Y * 100 + cd.MonthNumber AND oi.DocumentId = v.D AND oi.TableDefId = v.T
                                              AND oi.SheetCopyId IS NULL AND oc.ValueNumeric IS NOT NULL AND oc.IsEmpty = 0)
                        UNION ALL
                        SELECT y.D, y.Y, -res.PeriodKey, res.SourceRowKey, cd.Id, cd.MonthNumber, res.[Value]
                          FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                         INNER LOOP JOIN doc.Document AS d ON d.Id = y.D
                         INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = 0
                         CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS n (N)
                         INNER LOOP JOIN calc.CalculationRun AS cr WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                               ON cr.Status = N'Current' AND cr.ProjectId = d.ProjectId AND cr.PeriodKey = y.Y * 100 + n.N
                              AND (cr.DocumentId = y.D
                                   OR (cr.DocumentId IS NULL
                                       AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                                        WHERE own.Status = N'Current' AND own.ProjectId = d.ProjectId AND own.PeriodKey = y.Y * 100 + n.N
                                                          AND own.DocumentId = y.D)))
                         INNER LOOP JOIN calc.CalculationResult AS res WITH (FORCESEEK (IX_CalculationResult_DocRun (PeriodKey, DocumentId, CalculationRunId)))
                               ON res.PeriodKey = cr.PeriodKey AND res.DocumentId = y.D AND res.CalculationRunId = cr.Id
                         INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))
                               ON i.PeriodKey = res.PeriodKey AND i.Id = res.TableInstanceId AND i.DocumentId = y.D AND i.SheetCopyId IS NULL
                         INNER LOOP JOIN t ON t.D = y.D AND t.T = i.TableDefId AND NOT EXISTS (SELECT 1
          FROM cfg.TableDef AS td WITH (FORCESEEK)
         INNER LOOP JOIN cfg.SheetDef AS sd WITH (FORCESEEK) ON sd.Id = td.SheetDefId
         INNER LOOP JOIN cfg.TemplateVersion AS tv WITH (FORCESEEK) ON tv.Id = sd.TemplateVersionId AND tv.Layout = 1 -- YearWithMonthColumns
         WHERE td.Id = t.T)
                         INNER LOOP JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef (TableDefId, Code)))
                               ON cd.TableDefId = t.T AND cd.Code = res.OutputCode AND cd.IsMonthColumn = 1 AND cd.IsDeleted = 0 AND cd.MonthNumber <> n.N
                         INNER LOOP JOIN cfg.RowDef AS rd WITH (FORCESEEK (UQ_RowDef (TableDefId, RowKey)))
                               ON rd.TableDefId = t.T AND rd.RowKey = res.SourceRowKey AND rd.IsDeleted = 0 AND rd.CalculationRole <> 0) AS x
                 GROUP BY x.D, x.Y, x.MonthNumber) AS m
               ON m.D = s.D AND m.Y = s.P / 100 AND m.MonthNumber = s.P % 100
        """;

    /// <summary>
    /// Twelve pages of a year are read as twelve runs of rows, not as one seek for each row of the year; one asked month does not cost more
    /// than twelve.
    /// </summary>
    /// <remarks>MUTATION: read the cells of each row by its own seek - red for one month and for twelve.</remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    [Trait("Finding", "F244")]
    public async Task The_pages_of_a_year_are_read_as_runs_of_rows(int months)
    {
        const int rows = 100;
        var document = await BuildAsync(Period(1), TableLayoutKind.MonthsInColumns, monthColumns: 12, rowCount: 0);
        await FillYearOfPagesAsync(document, rows);
        Source[] sources = [new(document.DocumentId, [document.TableDefId], [.. Enumerable.Range(13 - months, months).Select(Period)])];

        var plain = await ReadsAsync(DocumentSourceIssues.SourceFingerprintSql, sources);
        var part = await ReadsAsync(DocumentSourceIssues.SourceFingerprintSql + "\n" + DocumentSourceIssues.MonthCopiesSql, sources) - plain;

        Assert.True(part < rows * 12, $"{part} pages for twelve pages of {rows} rows, {months} months asked: {_lastReads}.");
        await SameAsOldPartAsync(sources);
    }

    /// <summary>
    /// Both layouts, rows in one piece and scattered, a deleted row, an empty cell, a sheet copy, a month without a number of its own, results of
    /// the document and of the whole project: every asked month has the value of the former statement.
    /// </summary>
    /// <remarks>
    /// MUTATIONS: take the sheet copy too; take every page of a yearly layout; leave out the check of the calculated row - each is red.
    /// </remarks>
    [Fact]
    [Trait("Finding", "F244")]
    public async Task The_part_has_the_values_of_the_former_statement()
    {
        const int rows = 6;
        var document = await BuildAsync(Period(1), TableLayoutKind.MonthsInColumns, monthColumns: 12, rowCount: 0);
        var other = await BuildAsync(Period(1), TableLayoutKind.MonthsInColumns, monthColumns: 12, rowCount: 0);
        var february = (await FillYearOfPagesAsync(document, rows))[Period(2)];
        await FillYearOfPagesAsync(other, rows);

        // Rows added later: those of the two documents take turns, so no two ids of one document follow each other.
        await ExecAsync(
            $"""
             DECLARE @n int = 1;
             WHILE @n <= 4
             BEGIN
                 INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                 SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, CONCAT(N'LATE', @n), 100 + @n, SYSUTCDATETIME()
                   FROM doc.TableInstance AS i WHERE i.DocumentId IN ({document.DocumentId}, {other.DocumentId}) AND i.SheetCopyId IS NULL;
                 SET @n += 1;
             END;
             INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
             SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, r.Ordinal + c.MonthNumber, 0, 0
               FROM doc.TableRow AS r
               JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId AND i.DocumentId IN ({document.DocumentId}, {other.DocumentId})
               JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.IsMonthColumn = 1
              WHERE r.RowKey LIKE N'LATE%';
             UPDATE r SET IsDeleted = 1 FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              WHERE i.DocumentId = {document.DocumentId} AND r.RowKey = N'S2' AND r.PeriodKey % 3 = 0;
             UPDATE c SET IsEmpty = 1, ValueNumeric = NULL FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
               JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              WHERE i.DocumentId = {document.DocumentId} AND r.RowKey = N'S3' AND c.ColumnDefId % 2 = 0;
             DELETE c FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
               JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              WHERE i.DocumentId = {document.DocumentId} AND r.RowKey = N'S4' AND r.PeriodKey > {Period(1)};
             """);
        var copy = await InstanceAsync(document.DocumentId, document.TableDefId, Period(4), rows: 2, await CopySheetAsync(document));
        await ExecAsync(
            $"""
             INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
             SELECT r.PeriodKey, r.Id, {document.MonthColumnDefIds[8]}, {document.TableDefId}, 9, 0, 0
               FROM doc.TableRow AS r WHERE r.PeriodKey = {Period(4)} AND r.TableInstanceId = {copy}
             """);
        var january = await RunAsync(document.ProjectId, Period(1), document.DocumentId);
        await ResultAsync(january, document.DocumentId, Period(1), document.TableInstanceId, "F_A", 1.5m);
        await ResultAsync(january, document.DocumentId, Period(1), document.TableInstanceId, "F_TYPED", 2.5m);
        await ResultAsync(january, document.DocumentId, Period(1), null, "F_NO_INSTANCE", 3.5m);
        await ResultAsync(await RunAsync(document.ProjectId, Period(2), null), document.DocumentId, Period(2), february, "F_A", 4.5m);
        await ExecAsync(
            $"""
             UPDATE calc.CalculationResult SET OutputCode = (SELECT Code FROM cfg.ColumnDef WHERE Id = {document.MonthColumnDefIds[6]})
              WHERE DocumentId = {document.DocumentId};
             UPDATE cfg.RowDef SET CalculationRole = 0 WHERE TableDefId = {document.TableDefId} AND RowKey = N'F_TYPED';
             """);

        int[] year = [.. Enumerable.Range(1, 12).Select(Period)];
        Source[] both = [new(document.DocumentId, [document.TableDefId], year), new(other.DocumentId, [other.TableDefId], year)];
        try
        {
            foreach (var layout in new[] { 0, 1 })
            {
                await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = {layout} WHERE Id = {document.TemplateVersionId}");
                var parts = await SameAsOldPartAsync(both);
                Assert.Equal(24, parts.Count);
                Assert.All(parts.Where(p => p.Doc == other.DocumentId), p => Assert.DoesNotContain($"{DocumentSourceIssues.MonthCopiesMarker}0:", p.Value, StringComparison.Ordinal));
                await SameAsOldPartAsync([new(document.DocumentId, [document.TableDefId], [Period(7)])]);
            }
        }
        finally
        {
            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {document.TemplateVersionId}");
        }
    }

    /// <summary>
    /// The page, the row and the run of the results are looked up once, not once for each result: a source with many results is read as fast as its
    /// results are.
    /// </summary>
    /// <remarks>MUTATION: look up the page of each result by its key - red.</remarks>
    [Fact]
    [Trait("Finding", "F253")]
    public async Task The_page_and_the_run_are_not_looked_up_for_each_result()
    {
        const int resultsOfMonth = 500;
        var document = await BuildAsync(Period(1), TableLayoutKind.MonthsInColumns, monthColumns: 12, rowCount: 0);
        var pages = await FillYearOfPagesAsync(document, rows: 6);
        pages[Period(1)] = document.TableInstanceId;
        foreach (var (month, page) in pages)
        {
            await ResultAsync(await RunAsync(document.ProjectId, month, document.DocumentId), document.DocumentId, month, page, "F_A", 1m);
        }

        await ExecAsync(
            $"""
             INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
             SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.CalculationRunId, r.MethodologyVersionId, r.PeriodKey, r.DocumentId, r.SourceRowKey, CONCAT(N'M', n.v), n.v, r.UnitId,
                    r.TableInstanceId
               FROM calc.CalculationResult AS r
              CROSS JOIN (SELECT TOP ({resultsOfMonth}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) + 100 AS v FROM sys.all_columns) AS n
              WHERE r.DocumentId = {document.DocumentId};
             """);
        Source[] sources = [new(document.DocumentId, [document.TableDefId], [.. Enumerable.Range(1, 12).Select(Period)])];
        var statement = DocumentSourceIssues.SourceFingerprintSql + "\n" + DocumentSourceIssues.MonthCopiesSql;

        var instances = await ReadsAsync(statement, sources, "TableInstance");
        var runs = await ReadsAsync(statement, sources, "CalculationRun");

        const int results = resultsOfMonth * 12;
        Assert.True(instances < results / 4 && runs < results / 4, $"{instances} pages of instances and {runs} of runs for {results} results: {_lastReads}.");
        await SameAsOldPartAsync(sources);
        await AssertSameAsync(sources);
    }

    /// <summary>
    /// The statement keeps no more memory from the server than its joins need at least, however many results the server expects and whatever its
    /// edition is. The server keeps what a statement was given until it ends, so a statement that is given too much makes the reports and the
    /// lists wait, however little of it is used.
    /// </summary>
    /// <remarks>
    /// A full edition reads a table of more than 131,072 rows in batches (compatibility level 150) and gives each hash its share of the whole
    /// estimate: 625 MB, of which 14 were used. So the test writes that many results. What is compared is what the former statement is given on
    /// the same server at the same moment. MUTATION: leave out MAX_GRANT_PERCENT - red on a full edition; there and on a small one the statement
    /// of F244, which kept the results themselves in memory, is red.
    /// </remarks>
    [Fact]
    [Trait("Finding", "F253")]
    public async Task The_statement_is_given_no_more_memory_than_its_joins_need()
    {
        // Some ten hashes, and the server gives none of them less than about a megabyte.
        const long leastOfTheJoinsKb = 16 * 1024;
        const int resultsOfMonth = 12_000;
        var document = await BuildAsync(Period(1), TableLayoutKind.MonthsInColumns, monthColumns: 12, rowCount: 0);
        await FillYearOfPagesAsync(document, rows: 6);
        int[] year = [.. Enumerable.Range(1, 12).Select(Period)];
        Source[] sources = [new(document.DocumentId, [document.TableDefId], year)];
        foreach (var month in year)
        {
            await ResultAsync(await RunAsync(document.ProjectId, month, document.DocumentId), document.DocumentId, month, null, "MANY", 1m);

            // A month at a time: all in one transaction took the log of the test database to 200 MB.
            await ExecAsync(
                $"""
                 INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
                 SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.CalculationRunId, r.MethodologyVersionId, r.PeriodKey, r.DocumentId, r.SourceRowKey, r.OutputCode, n.v, r.UnitId
                   FROM calc.CalculationResult AS r
                  CROSS JOIN (SELECT TOP ({resultsOfMonth}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS v FROM sys.all_columns AS x CROSS JOIN sys.all_columns AS y) AS n
                  WHERE r.DocumentId = {document.DocumentId} AND r.PeriodKey = {month};
                 CHECKPOINT;
                 """);
        }

        await ExecAsync(
            """
            UPDATE STATISTICS calc.CalculationResult WITH FULLSCAN; UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN;
            UPDATE STATISTICS doc.TableInstance WITH FULLSCAN; UPDATE STATISTICS doc.TableRow WITH FULLSCAN; UPDATE STATISTICS doc.CellValue WITH FULLSCAN;
            ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
            """);
        var before = await MemoryAsync(DocumentSourceIssues.SourceFingerprintSql + "\n" + OldMonthCopiesSql, sources);
        var now = await MemoryAsync(DocumentSourceIssues.SourceFingerprintSql + "\n" + DocumentSourceIssues.MonthCopiesSql, sources);

        // The hint is a percentage: on a server with much memory one percent is more than the least.
        var allowed = before.GivenKb + Math.Max(leastOfTheJoinsKb, now.MostOfOneQueryKb / 100);
        Assert.True(now.GivenKb <= allowed, $"Allowed {allowed} KB. Now {now.Facts}. Before F244 {before.Facts}. Server {await ServerAsync()}.");
        await SameAsOldPartAsync(sources);
    }

    /// <summary>What the server gave a statement, and what of its plan explains it.</summary>
    private async Task<(long GivenKb, long MostOfOneQueryKb, string Facts)> MemoryAsync(string statement, Source[] sources)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET STATISTICS XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        Prepare(command, statement, sources);
        await using var reader = await command.ExecuteReaderAsync();
        string? text = null;
        do
        {
            while (await reader.ReadAsync())
            {
                text = reader.FieldCount == 1 ? reader.GetString(0) : text;
            }
        }
        while (await reader.NextResultAsync());

        Assert.NotNull(text);
        var plan = XDocument.Parse(text);
        var memory = plan.Descendants().First(e => e.Name.LocalName == "MemoryGrantInfo");
        var operators = plan.Descendants().Where(e => e.Name.LocalName == "RelOp").ToList();
        var largest = operators
            .Select(o => (Operator: o, Share: o.Elements().FirstOrDefault(e => e.Name.LocalName == "MemoryFractions")?.Attribute("Input")?.Value))
            .Where(o => o.Share is not null)
            .MaxBy(o => double.Parse(o.Share!, CultureInfo.InvariantCulture));
        var facts = $"given {Kb("GrantedMemory")} KB (least {Kb("SerialRequiredMemory")}, asked for {Kb("SerialDesiredMemory")} by one thread, used {Kb("MaxUsedMemory")}, "
            + $"one query may have {Kb("MaxQueryMemory")}), {plan.Descendants().First(e => e.Name.LocalName == "QueryPlan").Attribute("DegreeOfParallelism")?.Value} threads, "
            + $"{operators.Count(o => o.Attribute("EstimatedExecutionMode")?.Value == "Batch")} of {operators.Count} operators in batches, largest share {largest.Share}: "
            + $"{largest.Operator?.Attribute("PhysicalOp")?.Value} {largest.Operator?.Attribute("LogicalOp")?.Value} {largest.Operator?.Attribute("EstimatedExecutionMode")?.Value}";
        return (Kb("GrantedMemory"), Kb("MaxQueryMemory"), facts);

        long Kb(string name) => long.TryParse(memory.Attribute(name)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var kb) ? kb : 0;
    }

    /// <summary>Edition, version and compatibility level: they decide whether a plan may work in batches and in parallel.</summary>
    private async Task<string> ServerAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT CONCAT(CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), N' ', CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), N', level ',
                          (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()))
            """;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>The part now and before F244 for the same sources; both must say the same for every month.</summary>
    private async Task<List<(long Doc, int Period, string Value)>> SameAsOldPartAsync(Source[] sources)
    {
        var now = await ReadAsync(DocumentSourceIssues.SourceFingerprintSql + "\n" + DocumentSourceIssues.MonthCopiesSql, sources);
        Assert.Equal(await ReadAsync(DocumentSourceIssues.SourceFingerprintSql + "\n" + OldMonthCopiesSql, sources), now);
        return now.FindAll(r => r.Value.StartsWith(DocumentSourceIssues.MonthCopiesMarker, StringComparison.Ordinal));
    }

    /// <summary>A page for every month with the same rows, created together, and a number in every month column of each.</summary>
    /// <returns>The instance of every added page by its period.</returns>
    private async Task<Dictionary<int, long>> FillYearOfPagesAsync(TestDocument document, int rows)
    {
        var added = new Dictionary<int, long>();
        foreach (var month in Enumerable.Range(2, 11))
        {
            added[Period(month)] = await InstanceAsync(document.DocumentId, document.TableDefId, Period(month), rows: 0);
        }

        await ExecAsync(
            $"""
             INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq OVER (ORDER BY i.PeriodKey, n.v), i.Id, CONCAT(N'S', n.v), n.v, SYSUTCDATETIME()
               FROM doc.TableInstance AS i
              CROSS JOIN (SELECT TOP ({rows}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS v FROM sys.all_columns) AS n
              WHERE i.DocumentId = {document.DocumentId};
             INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
             SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, r.Ordinal * 100 + c.MonthNumber, 0, 0
               FROM doc.TableRow AS r
               JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId AND i.DocumentId = {document.DocumentId}
               JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.IsMonthColumn = 1;
             """);
        return added;
    }
}

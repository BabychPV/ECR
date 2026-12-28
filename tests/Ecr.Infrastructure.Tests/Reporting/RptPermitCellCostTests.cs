using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// <c>rpt.v_DocumentCellsByPermit</c> takes the permit of a cell from the permit column of its row, and where the row has none, from the row with the
/// same key in another month of the year. Each step of it is a search by a key: the price of a shown cell does not grow with the other documents.
/// </summary>
/// <remarks>
/// As one join of instance, row and cell the server chose the order over the whole view and went through the instances and rows of all documents for each
/// cell: 3.3 million pages for 9,600 cells. The documents beside the asked ones are here for that. F221: the changes of the permit were looked for with
/// an OR of row and header, which read all changes of all documents twice for each cell; they are counted too.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F208")]
public sealed class RptPermitCellCostTests(RptPermitCellWorld world) : IClassFixture<RptPermitCellWorld>
{
    /// <summary>The cell, its row, the instance of the row, the permit cell of the same row, and three times the changes of its permit (F221).</summary>
    private const int OwnSearches = 7;

    /// <summary>In each month of the year: the instance, the row by its key, the rest of that row, and its permit cell.</summary>
    private const int YearSearches = 4 * RptPermitCellWorld.Months;

    /// <summary>The instance of the result, the instance of the row, the row by its key, the rest of that row, its permit cell, and twice the changes of its permit.</summary>
    private const int ResultSearches = 7;

    /// <summary>One shown row against a thousand: the difference is searches by a key only, each as deep as the deepest index.</summary>
    [Theory]
    [InlineData("THOUSAND", OwnSearches, true)]
    [InlineData("THOUSAND", OwnSearches, false)]
    [InlineData("YEAR", OwnSearches + YearSearches, true)]
    public async Task The_permit_of_a_cell_costs_searches_by_a_key(string document, int searches, bool expectsFewCells)
    {
        Assert.Equal("1|1", await CountsAsync("ONE"));
        Assert.Equal("1000|1000", await CountsAsync(document));

        await world.ExpectAsync(expectsFewCells);
        var one = await world.PagesAsync(Report("ONE"), withChanges: true);
        var thousand = await world.PagesAsync(Report(document), withChanges: true);

        var limit = 1000L * searches * await world.IndexDepthAsync();
        Assert.True(one > 0 && thousand - one <= limit, $"{document}: one row {one} pages, a thousand {thousand}; the limit of the difference is {limit}");
    }

    /// <summary>
    /// F171: a result of a methodology is given the permit of its row. Its instance, the row by its key, the rest of it, the permit cell and its changes are searched
    /// for each result, in the year only where the month has none; a rule with an OR in it read all changes of the document for each result instead.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F171")]
    [InlineData("THOUSAND", ResultSearches, true)]
    [InlineData("THOUSAND", ResultSearches, false)]
    [InlineData("YEAR", ResultSearches + YearSearches, true)]
    public async Task The_permit_of_a_result_costs_searches_by_a_key(string document, int searches, bool expectsFewCells)
    {
        Assert.Equal("1|1", await ResultCountsAsync("ONE"));
        Assert.Equal("1000|1000", await ResultCountsAsync(document));

        await world.ExpectAsync(expectsFewCells);
        var one = await world.PagesAsync(Results("ONE"), withChanges: true);
        var thousand = await world.PagesAsync(Results(document), withChanges: true);

        var limit = 1000L * searches * await world.IndexDepthAsync();
        Assert.True(one > 0 && thousand - one <= limit, $"{document}: one result {one} pages, a thousand {thousand}; the limit of the difference is {limit}");
    }

    /// <summary>
    /// F05: a year layout that keeps the table once, with the months in its rows. The month of the row is searched by a key for each result, and nothing is read
    /// whole: the same thousand results in a layout by month are the measure. All pages are counted, those of the rows of the template and of the periods too.
    /// </summary>
    /// <remarks>Measured on 2019: 27,338 pages by month and 41,284 in the year layout; by permit 23,186 and 37,132. Fourteen pages a result.</remarks>
    [Theory]
    [Trait("Requirement", "F200")]
    [Trait("Finding", "F05")]
    [InlineData("v_CalculationResult")]
    [InlineData("v_CalculationResultByPermit")]
    public async Task The_month_of_the_row_costs_searches_by_a_key_for_each_result(string view)
    {
        const int results = 1000;
        const int pagesOfAResult = 20;
        var report = $"SELECT * FROM rpt.{view} WHERE DocumentKey = N'THOUSAND' AND PeriodKey = 202601";
        await world.ExpectAsync(fewCells: false);
        var byMonth = await world.SessionPagesAsync(report);
        long byYear;
        try
        {
            await world.KeepOnceAYearAsync(true);
            Assert.Equal("1000|1000", await world.ScalarAsync($"SELECT CONCAT(COUNT(*), N'|', COUNT(PermitId)) FROM ({report}) AS r"));
            byYear = await world.SessionPagesAsync(report);
        }
        finally
        {
            await world.KeepOnceAYearAsync(false);
        }

        Assert.True(
            byMonth > 0 && byYear - byMonth <= results * pagesOfAResult,
            $"{view}: {byMonth} pages in a layout by month, {byYear} in one of the year; the limit of the difference is {results * pagesOfAResult}");
    }

    /// <summary>
    /// F171: a month in the archive. Without the key of the row in the index of arc.TableRow a search for each result read every row of the table each
    /// time: four times the results cost sixteen times the pages.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F171")]
    [InlineData("ROWS250", "ROWS1000", "THOUSAND")]
    [InlineData("JUNE250", "JUNE1000", "YEAR")]
    public async Task The_permits_of_an_archived_month_cost_no_more_for_each_result_when_there_are_more(string quarter, string whole, string live)
    {
        Assert.Equal("250|250|250", await ArchivedCountsAsync(quarter));
        Assert.Equal("1000|1000|1000", await ArchivedCountsAsync(whole));

        await world.ExpectAsync(fewCells: false);
        var few = await world.PagesAsync(ArchivedResults(quarter), withChanges: true, archive: true);
        var many = await world.PagesAsync(ArchivedResults(whole), withChanges: true, archive: true);
        var inLiveMonth = await world.PagesAsync(Results(live), withChanges: true, archive: true);

        Assert.True(few > 0 && many <= 5 * few, $"250 archived results {few} pages, 1000 {many}");
        Assert.True(many <= 3 * inLiveMonth, $"1000 archived results {many} pages, 1000 of a live month {inLiveMonth}");
    }

    /// <summary>
    /// F200: a report of one month by permit pays for the parts of its own results only. The parts of other projects in the same month change what one search
    /// by a key costs, by the depth of the index of the parts at most, and nothing else; gathered for the whole database, a thousand divided cells cost
    /// thousands of pages for a single result. All pages of the session are counted, those inside functions too: a plan does not show them.
    /// </summary>
    /// <remarks>
    /// Measured on 2025: a result makes one search in the parts. It goes to every month of the year, but only the month that has parts costs pages, one for
    /// each level of the index: 2 with 1,000 divided cells, 3 with 10,000. Whole pages of a result are compared: two runs of a thousand results differ by
    /// about ten pages of 85,000 with nothing changed. What grows once for the whole report is seen with one result, where each page counts.
    /// </remarks>
    [Theory]
    [Trait("Requirement", "F200")]
    [InlineData("ONE", 1, true)]
    [InlineData("ONE", 1, false)]
    [InlineData("THOUSAND", 1000, true)]
    [InlineData("THOUSAND", 1000, false)]
    public async Task Parts_in_other_projects_do_not_make_a_report_by_permit_dearer(string document, int results, bool expectsFewCells)
    {
        var report = $"SELECT * FROM rpt.v_CalculationResultByPermit WHERE DocumentKey = N'{document}' AND PeriodKey = 202601";
        Assert.Equal($"{results}|0", await world.ScalarAsync($"SELECT CONCAT(COUNT(*), N'|', SUM(CAST(IsPart AS int))) FROM ({report}) AS r"));
        try
        {
            var pages = new Dictionary<int, long>();
            var limits = new Dictionary<int, int>();
            foreach (var cells in new[] { 0, 1000, 10000 })
            {
                await world.DivideInAnotherProjectAsync(cells);
                await world.ExpectAsync(expectsFewCells);
                pages[cells] = await world.SessionPagesAsync(report);
                limits[cells] = PartSearches * int.Parse((await world.ScalarAsync(PartsDepth))!, CultureInfo.InvariantCulture);
            }

            Assert.True(
                pages[0] > 0 && pages.All(p => (p.Value - pages[0]) / results <= limits[p.Key]),
                $"{document}: {string.Join(", ", pages.Select(p => $"{p.Key} divided cells elsewhere - {p.Value} pages, the limit is {limits[p.Key]} more for each result"))}");
        }
        finally
        {
            await world.DivideInAnotherProjectAsync(0);
        }
    }

    /// <summary>
    /// F321: the state of the rows of one project, month or document is read from its runs, however it is asked for, also when the statistics are from before
    /// the load. The view grouped the states of all projects first, so a report of 480 rows read a million of them, in 4 to 7 seconds.
    /// </summary>
    /// <remarks>Mutation: take <c>TOP (9223372036854775807)</c> out of the counting in <c>rpt.v_CalculationRowStatus</c>, or count before the joins again.</remarks>
    [Theory]
    [Trait("Requirement", "F321")]
    [InlineData("ProjectCode = N'ROWSTATE' AND PeriodKey = 202601", false)]
    [InlineData("ProjectCode = N'ROWSTATE'", false)]
    [InlineData("ProjectId = (SELECT Id FROM doc.Project WHERE Code = N'ROWSTATE')", false)]
    [InlineData("DocumentKey = N'OTHER4'", false)]
    [InlineData("DocumentId = @doc", false)]
    [InlineData("ProjectCode = N'ROWSTATE' AND PeriodKey = 202601", true)]
    [InlineData("ProjectCode = N'ROWSTATE'", true)]
    [InlineData("ProjectId = (SELECT Id FROM doc.Project WHERE Code = N'ROWSTATE')", true)]
    [InlineData("DocumentKey = N'OTHER4'", true)]
    [InlineData("DocumentId = @doc", true)]
    public async Task The_state_of_the_rows_of_one_project_does_not_cost_the_rows_of_the_others(string asked, bool oldStatistics)
    {
        var (shown, read) = await world.RowStatesAsync(asked, others: 400_000, oldStatistics);

        Assert.Equal(20, shown);
        Assert.True(read is > 0 and <= 1_000, $"{asked}: {read} states read for {shown} rows shown");
    }

    /// <summary>F321: a run of the whole project keeps the states of all its documents; one of them does not pay for the others.</summary>
    [Theory]
    [Trait("Requirement", "F321")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_state_of_one_document_does_not_cost_the_other_documents_of_its_run(bool oldStatistics)
    {
        var (shown, read) = await world.RowStatesAsync("DocumentId = @one AND PeriodKey = 202601", others: 400_000, oldStatistics, oneRun: true);

        Assert.Equal(400_000 / RptPermitCellWorld.TablesBeside, shown);
        Assert.True(read is > 0 && read <= shown * 3, $"{read} states read for {shown} rows shown");
    }

    /// <summary>F321: everything at once, or by what is no key, reads each state three times at most: to count it, and for the two lists of methodologies.</summary>
    /// <remarks>
    /// Two questions read more pages than by the former view, with less processor time (2025, fresh statistics): a document of a large project for all months
    /// 142,361 for 79,521 (125 ms for 250), a large project by <c>[Month] = 3</c>, without the period, 1,365,960 for 635,950 (641 ms for 750). The states are looked up table by table there
    /// and not read through once. With old statistics the former view read 28 million pages for everything, this one 6.
    /// </remarks>
    [Theory]
    [Trait("Requirement", "F321")]
    [InlineData("1 = 1")]
    [InlineData("CalculationStatus = N'Calculated'")]
    [InlineData("SheetCode = N'S'")]
    public async Task The_state_of_all_rows_reads_each_of_them_three_times_at_most(string asked)
    {
        var (shown, read) = await world.RowStatesAsync(asked, others: 40_000);

        Assert.Equal(20 + (40_000 / RptPermitCellWorld.TablesBeside * RptPermitCellWorld.TablesBeside), shown);
        Assert.True(read is > 0 && read <= shown * 3, $"{asked}: {read} states read for {shown} rows shown");
    }

    /// <summary>
    /// F171: the archive is asked only for a result whose permit doc.* does not give. Worked out as a set, the rows of the whole archive were read for one
    /// result of a live month: 663 pages instead of 343 with thirty thousand archived rows.
    /// </summary>
    [Theory]
    [Trait("Requirement", "F171")]
    [InlineData("ONE")]
    [InlineData("THOUSAND")]
    public async Task A_report_of_a_live_month_reads_no_rows_of_the_archive(string document)
    {
        await world.ExpectAsync(fewCells: false);
        Assert.Equal(0, await world.ArchivedRowsAsync(Results(document)));
        Assert.True(await world.ArchivedRowsAsync(ArchivedResults("JUNE250")) > 0, "The steps that read the archive were not found in the plan.");
    }

    /// <summary>The searches of one undivided result in doc.CellPermitPart.</summary>
    private const int PartSearches = 1;

    /// <summary>The levels of the index a result searches: the pages of one search, as the index stands now.</summary>
    private const string PartsDepth = """
        SELECT MAX(s.index_depth) FROM sys.indexes AS i
         CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), i.object_id, i.index_id, NULL, 'LIMITED') AS s
         WHERE i.object_id = OBJECT_ID(N'doc.CellPermitPart') AND i.name = N'IX_CellPermitPart_Result'
        """;

    private Task<string?> ArchivedCountsAsync(string document)
        => world.ScalarAsync($"SELECT CONCAT(COUNT(*), N'|', COUNT(PermitId), N'|', SUM(CAST(IsArchived AS int))) FROM rpt.v_CalculationResult WHERE DocumentKey = N'{document}' AND PeriodKey = 202401");

    private static string ArchivedResults(string document) => $"SELECT * FROM rpt.v_CalculationResult WHERE DocumentKey = N'{document}' AND PeriodKey = 202401";

    private Task<string?> ResultCountsAsync(string document)
        => world.ScalarAsync($"SELECT CONCAT(COUNT(*), N'|', COUNT(PermitId)) FROM rpt.v_CalculationResult WHERE DocumentKey = N'{document}' AND PeriodKey = 202601");

    private static string Results(string document) => $"SELECT * FROM rpt.v_CalculationResult WHERE DocumentKey = N'{document}' AND PeriodKey = 202601";

    private Task<string?> CountsAsync(string document)
        => world.ScalarAsync($"SELECT CONCAT(COUNT(*), N'|', COUNT(PermitId)) FROM rpt.v_DocumentCellsByPermit WHERE DocumentKey = N'{document}' AND PeriodKey = 202601");

    private static string Report(string document) => $"SELECT * FROM rpt.v_DocumentCellsByPermit WHERE DocumentKey = N'{document}' AND PeriodKey = 202601";
}

/// <summary>
/// A year of a table with a permit column. ONE and THOUSAND have the permit in each row; YEAR has it in June only, so each row of January is looked for
/// in the other months. A hundred documents stand beside them. A second project has the year 2024 and lies in the archive, put there by the real procedure:
/// ROWS has the permit in each row, JUNE in June only.
/// </summary>
public sealed class RptPermitCellWorld : IAsyncLifetime
{
    internal const int Months = 12;

    private SqlServerFixture? _database;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _database = SqlServerFixture.WithOwnDatabase("_permitcell");
        await _database.InitializeAsync();
        await ExecuteAsync(World(
            "PERMITCOST", 2026, "SELECT CASE No WHEN 1 THEN N'ONE' WHEN 2 THEN N'THOUSAND' WHEN 3 THEN N'YEAR' ELSE CONCAT(N'OTHER', No) END AS DocKey, "
                                + "CASE No WHEN 1 THEN 1 WHEN 2 THEN 1000 WHEN 3 THEN 1000 ELSE 20 END AS RowCnt INTO #docs FROM #n WHERE No <= 103;"));
        await PartitionBounds.EnsureAsync(_database.ConnectionString, 202401, 202412);
        await ExecuteAsync(World(
            "PERMITARC", 2024, "SELECT v.DocKey, v.RowCnt INTO #docs FROM (VALUES (N'ROWS250', 250), (N'ROWS1000', 1000), (N'JUNE250', 250), (N'JUNE1000', 1000)) AS v (DocKey, RowCnt);"));
        await ExecuteAsync("""
            DECLARE @p int = (SELECT Id FROM doc.Project WHERE Code = N'PERMITARC');
            UPDATE doc.Project SET Status = 4, ClosedAt = '20250110' WHERE Id = @p;
            EXEC arc.usp_ArchiveYear @ProjectId = @p, @FromPeriodKey = 202401, @ToPeriodKey = 202412;
            """);

        // Else the server refreshes the statistics of some table in the middle of a test and finds the results by another index: 323 pages became 331
        // between two runs of one report, and the difference was laid to the parts.
        await ExecuteAsync("EXEC sp_updatestats;");
    }

    /// <inheritdoc />
    public Task DisposeAsync() => _database?.DisposeAsync() ?? Task.CompletedTask;

    private const string ARunOfEachDocument = """
        INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
        SELECT i.ProjectId, i.PeriodKey, i.DocumentId, N'Current', '2026-01-10', '2026-01-10'
          FROM (SELECT DISTINCT d.ProjectId, t.PeriodKey, t.DocumentId FROM doc.TableInstance AS t JOIN doc.Document AS d ON d.Id = t.DocumentId WHERE d.ProjectId = @big) AS i
         WHERE NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS u WHERE u.DocumentId = i.DocumentId AND u.PeriodKey = i.PeriodKey AND u.Status = N'Current');
        SELECT u.Id AS RunId, t.Id AS InstanceId, t.DocumentId, t.PeriodKey INTO #others FROM doc.TableInstance AS t
          JOIN calc.CalculationRun AS u ON u.DocumentId = t.DocumentId AND u.PeriodKey = t.PeriodKey AND u.Status = N'Current' AND u.ProjectId = @big;
        """;

    private const string OneRunAMonth = """
        UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = @big;
        INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
        SELECT ProjectId, PeriodKey, NULL, N'Current', '2026-01-10', '2026-01-10' FROM doc.Period WHERE ProjectId = @big;
        SELECT u.Id AS RunId, t.Id AS InstanceId, t.DocumentId, t.PeriodKey INTO #others FROM doc.TableInstance AS t JOIN doc.Document AS d ON d.Id = t.DocumentId
          JOIN calc.CalculationRun AS u ON u.DocumentId IS NULL AND u.PeriodKey = t.PeriodKey AND u.Status = N'Current' AND u.ProjectId = @big WHERE d.ProjectId = @big;
        """;

    /// <summary>The tables of the project with many states: 102 documents, twelve months.</summary>
    internal const int TablesBeside = 102 * Months;

    /// <summary>
    /// Twenty states of rows in a project of its own (<c>@doc</c>), and many in another (<c>@one</c> is a document there): rows shown of what is asked, and
    /// states read for them. The other project has a run for each document, or one a month for all. Nothing stays.
    /// </summary>
    internal async Task<(int Shown, long Read)> RowStatesAsync(string asked, int others, bool oldStatistics = false, bool oneRun = false)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 300;
        command.CommandText = $"""
            DECLARE @p int, @m int = (SELECT MIN(Id) FROM calc.Methodology), @big int = (SELECT Id FROM doc.Project WHERE Code = N'PERMITCOST');
            DECLARE @doc bigint = (SELECT Id FROM doc.Document WHERE BusinessKey = N'OTHER4'), @one bigint = (SELECT Id FROM doc.Document WHERE BusinessKey = N'OTHER5');
            {(oldStatistics ? "UPDATE STATISTICS calc.CalculationRowStatus WITH FULLSCAN, NORECOMPUTE; UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN, NORECOMPUTE;" : "")}
            INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
            SELECT N'ROWSTATE', NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status FROM doc.Project WHERE Id = @big;
            SET @p = SCOPE_IDENTITY();
            UPDATE doc.Document SET ProjectId = @p WHERE Id = @doc;
            DELETE calc.CalculationRun WHERE DocumentId = @doc;
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt) VALUES (@p, 202601, @doc, N'Current', '2026-01-10', '2026-01-10');
            DECLARE @run bigint = SCOPE_IDENTITY();
            {(oneRun ? OneRunAMonth : ARunOfEachDocument)}
            INSERT INTO calc.CalculationRowStatus (CalculationRunId, TableInstanceId, RowKey, MethodologyId, DocumentId, PeriodKey, Reason)
            SELECT TOP (20) @run, i.Id, r.RowKey, @m, @doc, 202601, 0 FROM doc.TableInstance AS i JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             WHERE i.DocumentId = @doc AND i.PeriodKey = 202601;
            INSERT INTO calc.CalculationRowStatus (CalculationRunId, TableInstanceId, RowKey, MethodologyId, DocumentId, PeriodKey, Reason)
            SELECT o.RunId, o.InstanceId, CONCAT(N'X', n.No), @m, o.DocumentId, o.PeriodKey, 0
              FROM #others AS o CROSS JOIN (SELECT TOP ({others} / (SELECT COUNT(*) FROM #others)) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns) AS n;
            {(oldStatistics ? "UPDATE STATISTICS calc.CalculationRowStatus WITH ROWCOUNT = 1, PAGECOUNT = 1;" : "UPDATE STATISTICS calc.CalculationRowStatus WITH FULLSCAN; UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN;")}
            SET STATISTICS XML ON;
            SELECT * FROM rpt.v_CalculationRowStatus WHERE {asked} OPTION (RECOMPILE);
            """;
        var (shown, read) = (0, 0L);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount > 1)
                    {
                        shown++;
                    }
                    else if (reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        // By Object, the table a step opens: the list of columns a step passes on names the table too, and a join would count its rows again.
                        read += XDocument.Parse(text).Descendants()
                            .Where(e => e.Name.LocalName == "RelOp"
                                && e.Elements().Any(o => o.Elements().Any(t => t.Name.LocalName == "Object" && (string?)t.Attribute("Table") == "[CalculationRowStatus]")))
                            .SelectMany(e => e.Elements().Where(i => i.Name.LocalName == "RunTimeInformation").Elements())
                            .Sum(e => Math.Max((long?)e.Attribute("ActualRowsRead") ?? 0, (long?)e.Attribute("ActualRows") ?? 0));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        await transaction.RollbackAsync();
        return (shown, read);
    }

    /// <summary>Fresh statistics, or tables that say they hold one row: old statistics lead the server to the same mistake.</summary>
    internal async Task ExpectAsync(bool fewCells)
    {
        foreach (var table in new[] { "doc.TableInstance", "doc.TableRow", "doc.CellValue", "doc.PermitSegment", "calc.CalculationResult", "doc.CellPermitPart" })
        {
            await ExecuteAsync(fewCells
                ? $"UPDATE STATISTICS {table} WITH ROWCOUNT = 1, PAGECOUNT = 1;"
                : $"DBCC UPDATEUSAGE (0, N'{table}') WITH COUNT_ROWS, NO_INFOMSGS; UPDATE STATISTICS {table} WITH FULLSCAN;");
        }
    }

    /// <summary>The table of the asked year is kept once a year and all its rows are of February; or each month has it again, as the world was made.</summary>
    internal Task KeepOnceAYearAsync(bool once)
        => ExecuteAsync($"""
            DECLARE @v int = (SELECT TemplateVersionId FROM doc.Project WHERE Code = N'PERMITCOST');
            UPDATE cfg.TemplateVersion SET Layout = {(once ? 1 : 0)}, Status = 0 WHERE Id = @v;  -- the rows of a published version are frozen
            UPDATE t SET LayoutKind = {(once ? 3 : 0)} FROM cfg.TableDef AS t JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId = @v;
            UPDATE r SET MonthNumber = {(once ? "2" : "NULL")} FROM cfg.RowDef AS r JOIN cfg.TableDef AS t ON t.Id = r.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId = @v;
            UPDATE cfg.TemplateVersion SET Status = 1 WHERE Id = @v;
            """);

    /// <summary>So many cells of January of the asked year divided in two, all in a document of the other project; those of the call before are taken away.</summary>
    /// <remarks>TRUNCATE: after DELETE the index keeps its levels for a while, and a report beside no parts already pays for them.</remarks>
    internal Task DivideInAnotherProjectAsync(int cells)
        => ExecuteAsync($"""
            TRUNCATE TABLE doc.CellPermitPart;
            INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric, MethodologyId, OutputCode)
            SELECT 202601, d.Id, c.TableDefId, CONCAT(N'X', n.No), c.Id, x.PartNo, (SELECT MIN(Id) FROM dic.RegistryEntry), x.DayFrom, x.DayTo, n.No, m.Id, N'OUT'
              FROM (SELECT TOP ({cells}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS No FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              JOIN doc.Document AS d ON d.BusinessKey = N'ROWS1000'
              JOIN doc.Project AS p ON p.Id = d.ProjectId
              JOIN cfg.SheetDef AS s ON s.TemplateVersionId = p.TemplateVersionId
              JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id
              JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id AND c.Code = N'Q'
              JOIN calc.Methodology AS m ON m.Code = N'PERMITCOST'
             CROSS JOIN (VALUES (1, '2026-01-01', '2026-01-09'), (2, '2026-01-10', '2026-01-31')) AS x (PartNo, DayFrom, DayTo);
            """);

    /// <summary>
    /// All pages a run of a query reads, the lowest of three after the one that makes the plan. What a function reads inside is counted as well. One run alone
    /// is no measure: the session now and then reads pages that are not of the report (1,377 once, 329 in each run after it), and what the report reads is
    /// in all of them.
    /// </summary>
    internal async Task<long> SessionPagesAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await RunAsync();
        var lowest = long.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var before = await ReadAsync();
            await RunAsync();
            lowest = Math.Min(lowest, await ReadAsync() - before);
        }

        return lowest;

        async Task<long> ReadAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";
            return (long)(await command.ExecuteScalarAsync())!;
        }

        async Task RunAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            command.CommandTimeout = 300;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
            }
        }
    }

    internal async Task<string?> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>The levels of the deepest index of the three tables: the pages of one search at most.</summary>
    internal async Task<int> IndexDepthAsync()
        => int.Parse(
            (await ScalarAsync("""
                SELECT MAX(s.index_depth) FROM (VALUES (N'doc.TableInstance'), (N'doc.TableRow'), (N'doc.CellValue')) AS t (Name)
                 CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(t.Name), NULL, NULL, 'LIMITED') AS s
                """))!,
            CultureInfo.InvariantCulture);

    /// <summary>
    /// The pages of doc.TableInstance, doc.TableRow and doc.CellValue that the steps of the plan read; if asked also of doc.PermitSegment, and of the three
    /// in the archive, whose columns are read as LOB pages.
    /// </summary>
    internal async Task<long> PagesAsync(string query, bool withChanges = false, bool archive = false)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET STATISTICS XML ON; {query} OPTION (RECOMPILE);";
        long pages = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1 || reader.GetValue(0) is not string text || !text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var step in XDocument.Parse(text).Descendants().Where(e => e.Name.LocalName == "RelOp"))
                {
                    var source = step.Elements().SelectMany(e => e.Elements()).FirstOrDefault(e => e.Name.LocalName == "Object");
                    var schema = (string?)source?.Attribute("Schema");
                    if ((schema == "[doc]" || (archive && schema == "[arc]"))
                        && ((string?)source!.Attribute("Table") is ("[TableInstance]" or "[TableRow]" or "[CellValue]")
                            || (withChanges && (string?)source.Attribute("Table") == "[PermitSegment]")))
                    {
                        pages += step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements()
                            .Sum(t => ((long?)t.Attribute("ActualLogicalReads") ?? 0) + (archive ? (long?)t.Attribute("ActualLobLogicalReads") ?? 0 : 0));
                    }
                }
            }
        }
        while (await reader.NextResultAsync());

        return pages;
    }

    /// <summary>The rows the steps of the plan take out of arc.TableRow and arc.CellValue.</summary>
    internal async Task<long> ArchivedRowsAsync(string query)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"SET STATISTICS XML ON; {query} OPTION (RECOMPILE);";
        long rows = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1 || reader.GetValue(0) is not string text || !text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    continue;
                }

                rows += XDocument.Parse(text).Descendants().Where(e => e.Name.LocalName == "RelOp")
                    .Where(step => step.Elements().SelectMany(e => e.Elements()).FirstOrDefault(e => e.Name.LocalName == "Object") is { } source
                        && (string?)source.Attribute("Schema") == "[arc]" && (string?)source.Attribute("Table") is "[TableRow]" or "[CellValue]")
                    .SelectMany(step => step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements())
                    .Sum(t => (long?)t.Attribute("ActualRows") ?? 0);
            }
        }
        while (await reader.NextResultAsync());

        return rows;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(_database!.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static string World(string code, int year, string documents) => $$"""
        SET NOCOUNT ON; SET XACT_ABORT ON;
        DECLARE @t datetime2 = '{{year}}-01-10', @v int, @s int, @a int, @reg int, @q int, @c int, @p int, @e int;
        IF NOT EXISTS (SELECT 1 FROM doc.PeriodPolicy) INSERT INTO doc.PeriodPolicy (Code) VALUES (N'{{code}}');
        SELECT TOP (1000) IDENTITY(int, 1, 1) AS No INTO #n FROM sys.all_columns;
        INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'{{code}}', N'{}');
        SET @reg = SCOPE_IDENTITY();
        INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt, PublishedByUserId)
        VALUES (N'{{code}}', N'{}', 1, @reg, 1, @t, 1);
        INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@reg, N'PERMIT-1', N'{}', @t, 1);
        SET @e = SCOPE_IDENTITY();
        INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES (N'{{code}}', N'{}', @t, 1);
        INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, @t, 1);
        SET @v = SCOPE_IDENTITY();
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@v, N'S', N'{}', 1);
        SET @s = SCOPE_IDENTITY();
        INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (@s, N'A', N'{}', 1, 0, 0);
        SET @a = SCOPE_IDENTITY();
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType) VALUES (@a, N'Q', N'{}', 1, {{(int)CellDataType.Decimal}});
        SET @q = SCOPE_IDENTITY();
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId)
        VALUES (@a, N'PERMIT', N'{}', 2, {{(int)CellDataType.Lookup}}, @reg);
        SET @c = SCOPE_IDENTITY();
        INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind) SELECT @a, CONCAT(N'R', No), No, N'{}', {{(int)RowKind.Item}} FROM #n;
        UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = @t, PublishedByUserId = 1 WHERE Id = @v;

        INSERT INTO doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, TemplateVersionId, PeriodKind, PeriodPolicyId, TimeZoneId, Status)
        VALUES (N'{{code}}', N'{}', '{{year}}0101', '{{year}}1231', @v, 0, (SELECT MIN(Id) FROM doc.PeriodPolicy), N'Asia/Atyrau', 1);
        SET @p = SCOPE_IDENTITY();
        INSERT INTO doc.Period (ProjectId, PeriodKey, Sequence, PeriodStart, PeriodEnd, State, ComputedOpenAt, ComputedGraceAt, ComputedCloseAt, StateChangedAt)
        SELECT @p, {{year}}00 + No, No, DATEFROMPARTS({{year}}, No, 1), EOMONTH(DATEFROMPARTS({{year}}, No, 1)), 0, @t, @t, @t, @t FROM #n WHERE No <= {{Months}};

        -- ONE and THOUSAND have their permit in the row; YEAR has it only in June, so each row of January is looked for in the year. 100 documents beside them.
        {{documents}}
        INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId) SELECT @p, DocKey, @t, 1, @t, 1 FROM #docs;
        SELECT NEXT VALUE FOR doc.TableInstanceSeq AS Id, {{year}}00 + m.No AS PeriodKey, d.Id AS DocumentId, k.DocKey, k.RowCnt
          INTO #i FROM doc.Document AS d JOIN #docs AS k ON k.DocKey = d.BusinessKey JOIN #n AS m ON m.No <= {{Months}} WHERE d.ProjectId = @p;
        INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt) SELECT PeriodKey, Id, DocumentId, @a, @t, @t FROM #i;
        INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
        SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, rd.RowKey, rd.Id, rd.Ordinal, @t
          FROM #i AS i JOIN cfg.RowDef AS rd ON rd.TableDefId = @a AND rd.Ordinal <= i.RowCnt;
        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsEmpty)
        SELECT r.PeriodKey, r.Id, @q, @a, r.Ordinal, 0 FROM doc.TableRow AS r JOIN #i AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId;
        INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId, IsEmpty)
        SELECT r.PeriodKey, r.Id, @c, @a, @e, 0 FROM doc.TableRow AS r JOIN #i AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
         WHERE i.DocKey NOT IN (N'YEAR', N'JUNE250', N'JUNE1000') OR i.PeriodKey = {{year}}06;
        -- A change of the permit in each row of THOUSAND, and in January a result of a methodology for each row of the three.
        INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
        SELECT d.Id, @a, CONCAT(N'R', n.No), @c, '{{year}}0110', @e, (SELECT MIN(Id) FROM sec.[User]), @t FROM doc.Document AS d CROSS JOIN #n AS n WHERE d.ProjectId = @p AND d.BusinessKey = N'THOUSAND';
        INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'{{code}}', N'{}');
        INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, @t, 1);
        DECLARE @m int = SCOPE_IDENTITY();
        INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
        SELECT @p, {{year}}01, Id, N'Current', @t, @t FROM doc.Document WHERE ProjectId = @p AND BusinessKey NOT LIKE N'OTHER%';
        INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
        SELECT NEXT VALUE FOR calc.CalculationResultSeq, i.PeriodKey, u.Id, @m, i.DocumentId, i.Id, r.RowKey, N'OUT', r.Ordinal, (SELECT MIN(Id) FROM uom.Unit)
          FROM #i AS i JOIN calc.CalculationRun AS u ON u.DocumentId = i.DocumentId AND u.PeriodKey = i.PeriodKey
          JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id;
        """;
}

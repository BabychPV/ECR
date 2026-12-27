// tests/Ecr.Infrastructure.Tests/Persistence/SharedReadChangesReaderTests.Cost.cs
using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What the question costs: one command, and pages by the records of the one document and month after the approval.</summary>
/// <remarks>
/// Mutation: look the records up before they are counted - the pages of 10,000 records are red; drop a <c>FORCESEEK</c> - the pages with
/// 1,000 other documents can become a scan of the journal.
/// </remarks>
public sealed partial class SharedReadChangesReaderTests
{
    private const int OtherDocuments = 1_000;
    private const int RecordsOfOthers = 50;

    [Fact]
    public async Task The_pages_follow_the_records_of_the_document_up_to_the_limit()
    {
        var found = new List<(int Records, long Alone, long AmongOthers)>();
        var docs = new List<(int Records, TestDocument Doc, long Alone)>();
        foreach (var records in new[] { 0, 10, 2_000, 10_000 })
        {
            var doc = await _builder.BuildAsync(Period);
            await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[1], records);
            docs.Add((records, doc, await PagesAsync(doc, records)));
        }

        var first = docs[0].Doc;
        await ManyCellsAsync(
            [.. Enumerable.Range(1, OtherDocuments).Select(n => first.DocumentId + 50_000_000 + n)], first.RowIds[0], first.ColumnDefIds[1], RecordsOfOthers);
        foreach (var (records, doc, alone) in docs)
        {
            found.Add((records, alone, await PagesAsync(doc, records)));
        }

        var measured = string.Join("; ", found.Select(f => $"{f.Records}: {f.Alone}/{f.AmongOthers}"));
        output.WriteLine($"records: pages alone/among {OtherDocuments} documents = {measured}");
        Assert.All(found, f => Assert.True(Math.Max(f.Alone, f.AmongOthers) <= MostPages(f.Records), measured));
    }

    /// <summary>
    /// The registries and the calculations: the last calculation of the first month and its lost jobs are found by the document, however many
    /// documents, calculations and lost jobs the project has.
    /// </summary>
    [Fact]
    public async Task The_pages_of_registries_and_calculations_do_not_grow_with_the_project()
    {
        var doc = await _builder.BuildAsync(Period);
        var formulas = Enumerable.Range(0, 20).Select(n => 1_300_000_000 + (n * 10_000_000) + doc.TableDefId).ToList();
        foreach (var formula in formulas)
        {
            await RegistryAsync(formula, Approved.AddMinutes(-60));
        }

        await RunAsync(doc, Approved.AddMinutes(-30), "doc");
        var question = Question(
            doc.DocumentId, doc.ColumnDefIds, [], formulas, [new SharedReadSheet(doc.SheetDefId, null), new SharedReadSheet(doc.SheetDefId + 1, null)], far: false);
        var alone = await PagesAsync(question, answer => Assert.Equal((false, 0, 0), (answer.Unknown, answer.Cells.Count, answer.Formulas.Count)));

        await using (var db = _builder.CreateContext())
        {
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ModulesProfileJson)
                SELECT d.ProjectId, {Period}, d.Id + 50000000 + n.N % {OtherDocuments}, CASE WHEN n.N < {OtherDocuments} THEN N'Current' ELSE N'Failed' END,
                       {Approved.AddMinutes(-40)}, {Approved.AddMinutes(-40)}, NULL
                  FROM doc.Document AS d
                 CROSS JOIN (SELECT TOP ({OtherDocuments * 5}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS N
                               FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
                 WHERE d.Id = {doc.DocumentId};
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                SELECT DATEADD(SECOND, -(n.N % 600), {Approved}), {doc.DocumentId} + 50000000 + n.N % {OtherDocuments}, {Period}, {doc.TableInstanceId}, {doc.TableDefId},
                       0, N'', 3, 0, {CellChangeOrigins.FormulasNotWorkedOut}
                  FROM (SELECT TOP ({OtherDocuments * 5}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS N
                          FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
                """);
        }

        var among = await PagesAsync(question, answer => Assert.Equal((false, 0, 0), (answer.Unknown, answer.Cells.Count, answer.Formulas.Count)));
        output.WriteLine($"20 formulas with a registry and 2 sheets: pages alone/among {OtherDocuments} documents = {alone}/{among}");
        Assert.True(Math.Max(alone, among) <= 2_000 && among <= alone + 60, $"{alone}/{among}");
    }

    /// <summary>
    /// The plan is kept for a long time, and it may be made while the server takes the tables for almost empty: in a new installation, or before the
    /// statistics are refreshed. The calculation and the approvals of the one month are found by their document then too.
    /// </summary>
    /// <remarks>Mutation: drop a <c>FORCESEEK</c> from the moments of the sheets - the calculations and the approvals of all documents are read, the
    /// approvals through a work table, two pages each.</remarks>
    [Fact]
    public async Task The_calculations_and_approvals_of_others_are_not_read_by_a_plan_for_small_tables()
    {
        var doc = await _builder.BuildAsync(Period);
        var other = await _builder.BuildAsync(Period);
        await RunAsync(doc, Approved.AddMinutes(-30), "doc");
        var question = Question(doc.DocumentId, doc.ColumnDefIds, [], [], [new SharedReadSheet(doc.SheetDefId, null)], far: false);
        await using var db = _builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @n TABLE (N int NOT NULL PRIMARY KEY);
            INSERT INTO @n (N) SELECT TOP ({OtherDocuments * 2}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ModulesProfileJson)
            SELECT d.ProjectId, {Period}, d.Id + 70000000 + n.N, N'Current', {Approved}, {Approved}, REPLICATE(N' ', 500)
              FROM doc.Document AS d CROSS JOIN @n AS n WHERE d.Id = {other.DocumentId};
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            SELECT {other.DocumentId}, {other.SheetDefId}, 300000 + n.N, {(byte)DocumentStatus.Approved}, {Approved} FROM @n AS n;
            INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, At)
            SELECT {other.DocumentId}, {other.SheetDefId}, 300000 + n.N, 1, {(byte)DocumentStatus.Approved}, 1, {Approved} FROM @n AS n;
            """);
        try
        {
            var known = await PagesAsync(question, Nothing);
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE STATISTICS calc.CalculationRun WITH ROWCOUNT = 2, PAGECOUNT = 1;
                UPDATE STATISTICS wf.ApprovalState WITH ROWCOUNT = 2, PAGECOUNT = 1;
                UPDATE STATISTICS wf.ApprovalEvent WITH ROWCOUNT = 2, PAGECOUNT = 1;
                EXEC sys.sp_recompile N'calc.CalculationRun'; EXEC sys.sp_recompile N'wf.ApprovalState'; EXEC sys.sp_recompile N'wf.ApprovalEvent';
                """);
            var small = await PagesAsync(question, Nothing);

            output.WriteLine($"pages with a plan for {OtherDocuments * 2} calculations and approvals of others / for small tables = {known}/{small}");
            Assert.True(small <= known + 200, $"{known}/{small}");
        }
        finally
        {
            // The other tests of the database: no such months, and the real count of rows.
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM wf.ApprovalEvent WHERE DocumentId = {other.DocumentId} AND PeriodKey > 300000;
                DELETE FROM wf.ApprovalState WHERE DocumentId = {other.DocumentId} AND PeriodKey > 300000;
                DELETE FROM calc.CalculationRun WHERE DocumentId > {other.DocumentId + 70_000_000L} AND DocumentId <= {other.DocumentId + 70_000_000L + (OtherDocuments * 2)};
                """);
            await db.Database.ExecuteSqlRawAsync("""
                DBCC UPDATEUSAGE (0, 'calc.CalculationRun') WITH COUNT_ROWS, NO_INFOMSGS;
                DBCC UPDATEUSAGE (0, 'wf.ApprovalState') WITH COUNT_ROWS, NO_INFOMSGS;
                DBCC UPDATEUSAGE (0, 'wf.ApprovalEvent') WITH COUNT_ROWS, NO_INFOMSGS;
                EXEC sys.sp_recompile N'calc.CalculationRun'; EXEC sys.sp_recompile N'wf.ApprovalState'; EXEC sys.sp_recompile N'wf.ApprovalEvent';
                """);
        }

        static void Nothing(SharedReadChanges answer) => Assert.Equal((false, 0, 0), (answer.Unknown, answer.Cells.Count, answer.Formulas.Count));
    }

    /// <summary>
    /// The records are those of an earlier version, so what became of their columns and tables is looked up by the codes. That is found by the keys, however many
    /// other versions of templates there are, with a plan made for small tables too.
    /// </summary>
    /// <remarks>Mutation: drop the hints of the column, the table or the sheet - the columns of all versions are read for each record.</remarks>
    [Fact]
    public async Task The_pages_do_not_grow_with_the_versions_of_other_templates()
    {
        const int Few = 2;
        const int Many = 300;
        const int ColumnsOfEach = 20;
        var doc = await _builder.BuildAsync(Period);
        var other = await _builder.BuildAsync(Period);
        var next = await SameStructureAsync(doc);
        await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[1], 20);
        await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[2], 20, CellChangeOrigins.Recalculation, atOnce: 10);
        await RowAsync(doc, 0, RowChangeAction.Deleted, minutes: 1);
        await using var db = _builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET CreatedAt = {Approved.AddDays(-30)} WHERE Id = {doc.DocumentId}");
        var question = Question(doc.DocumentId, [next[1]], [next[2]], [], [new SharedReadSheet(doc.SheetDefId, Approved.AddMinutes(-1))], far: false);
        var answers = new List<int>();
        var versions = new List<int>();
        try
        {
            await AddAsync(Few);
            var few = await PagesOfSmallTablesAsync();
            await AddAsync(Many - Few);
            var many = await PagesOfSmallTablesAsync();

            output.WriteLine($"pages with a plan for small tables, {Few}/{Many} versions of another template: {few}/{many}; cells {answers[0]}");
            Assert.All(answers, a => Assert.Equal(answers[0], a));
            Assert.True(many <= few + 200, $"{few}/{many}");
        }
        finally
        {
            await db.ColumnDefs.Where(c => db.TableDefs.Any(t => t.Id == c.TableDefId
                && db.SheetDefs.Any(s => s.Id == t.SheetDefId && versions.Contains(s.TemplateVersionId)))).ExecuteDeleteAsync();
            await db.TableDefs.Where(t => db.SheetDefs.Any(s => s.Id == t.SheetDefId && versions.Contains(s.TemplateVersionId))).ExecuteDeleteAsync();
            await db.SheetDefs.Where(s => versions.Contains(s.TemplateVersionId)).ExecuteDeleteAsync();
            await db.TemplateVersions.Where(v => versions.Contains(v.Id)).ExecuteDeleteAsync();
            await db.Database.ExecuteSqlRawAsync("""
                DBCC UPDATEUSAGE (0, 'cfg.SheetDef') WITH COUNT_ROWS, NO_INFOMSGS;
                DBCC UPDATEUSAGE (0, 'cfg.TableDef') WITH COUNT_ROWS, NO_INFOMSGS;
                DBCC UPDATEUSAGE (0, 'cfg.ColumnDef') WITH COUNT_ROWS, NO_INFOMSGS;
                EXEC sys.sp_recompile N'cfg.SheetDef'; EXEC sys.sp_recompile N'cfg.TableDef'; EXEC sys.sp_recompile N'cfg.ColumnDef';
                """);
        }

        async Task AddAsync(int count)
        {
            await using var adding = _builder.CreateContext();
            adding.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Another version" });
            List<TemplateVersion> added = [.. Enumerable.Range(versions.Count + 1, count)
                .Select(n => new TemplateVersion(other.TemplateId, string.Create(CultureInfo.InvariantCulture, $"9.{n}.0"), 1, Approved))];
            adding.TemplateVersions.AddRange(added);
            await adding.SaveChangesAsync();
            versions.AddRange(added.Select(v => v.Id));
            List<SheetDef> sheets = [.. added.Select(v => new SheetDef(v.Id, EcrCode.Create("S1"), name, 1))];
            adding.SheetDefs.AddRange(sheets);
            await adding.SaveChangesAsync();
            List<TableDef> tables = [.. sheets.Select(s => new TableDef(s.Id, EcrCode.Create("T1"), name, 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed))];
            adding.TableDefs.AddRange(tables);
            await adding.SaveChangesAsync();
            adding.ColumnDefs.AddRange(tables.SelectMany(t => Enumerable.Range(1, ColumnsOfEach)
                .Select(n => new ColumnDef(t.Id, EcrCode.Create($"C{n}"), name, n, CellDataType.Decimal))));
            await adding.SaveChangesAsync();
        }

        async Task<long> PagesOfSmallTablesAsync()
        {
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE STATISTICS cfg.SheetDef WITH FULLSCAN; UPDATE STATISTICS cfg.TableDef WITH FULLSCAN; UPDATE STATISTICS cfg.ColumnDef WITH FULLSCAN;
                UPDATE STATISTICS cfg.SheetDef WITH ROWCOUNT = 2, PAGECOUNT = 1;
                UPDATE STATISTICS cfg.TableDef WITH ROWCOUNT = 2, PAGECOUNT = 1;
                UPDATE STATISTICS cfg.ColumnDef WITH ROWCOUNT = 2, PAGECOUNT = 1;
                EXEC sys.sp_recompile N'cfg.SheetDef'; EXEC sys.sp_recompile N'cfg.TableDef'; EXEC sys.sp_recompile N'cfg.ColumnDef';
                """);
            return await PagesAsync(question, answer =>
            {
                Assert.False(answer.Unknown);
                Assert.Contains(answer.Cells, c => c.ColumnDefId == next[1]);
                Assert.Contains(answer.Cells, c => c.ColumnDefId == next[2]);
                answers.Add(answer.Cells.Count);
            });
        }
    }

    /// <summary>
    /// The number reads a calculated number, so the column of every record of the calculation is looked up; here all are of another column. Those of
    /// one calculation stand side by side in the journal. Measured by statement for 9,000 records of 90 calculations: 1,460 for the empty question,
    /// 290 for the index of the journal, which is read three times (about 90 records a page), and 490 for the calculations, five or six each (three
    /// to the place, the rest their records). Too many calculations are not looked up at all, only counted.
    /// </summary>
    /// <param name="records">Records of the other column.</param>
    /// <param name="atOnce">Records of one calculation.</param>
    /// <param name="unknown">Whether there are too many calculations.</param>
    [Theory]
    [InlineData(9_000, 100, false)]
    [InlineData(9_000, 10, false)]
    [InlineData(9_000, 1, true)]
    public async Task The_pages_of_the_records_of_other_calculated_columns_have_a_limit(int records, int atOnce, bool unknown)
    {
        var doc = await _builder.BuildAsync(Period);
        await ManyCellsAsync([doc.DocumentId], doc.RowIds[0], doc.ColumnDefIds[2], records, CellChangeOrigins.Recalculation, atOnce);

        var pages = await PagesAsync(
            Question(doc.DocumentId, [], [doc.ColumnDefIds[1]], [], [new SharedReadSheet(doc.SheetDefId, null)], far: false),
            answer => Assert.Equal((unknown, 0), (answer.Unknown, answer.Cells.Count)));

        output.WriteLine($"{records} records of other calculated columns, {atOnce} at once: {pages} pages");
        Assert.True(pages <= 1_800 + (records / 30) + (unknown ? 0 : records / atOnce * 6L), $"{pages}");
    }

    /// <summary>
    /// 1,460 measured without a record: 1,300 to 1,400 of them create the six table variables in the catalogue of tempdb, each time. Then about six for
    /// each record that is compared, measured by statement: 1.2 to note it, 4.4 to find it by its key in the journal and to keep it, 0.3 to compare it.
    /// Here 200 rows have all the records; one that is the only one of its row costs four or five more, for the row and its table.
    /// </summary>
    /// <remarks>Mutation: join the kept records to the columns by their keys - 2,000 records cost 21,200, two pages a key, because the plan is made
    /// when the table variables are still empty.</remarks>
    private static long MostPages(int records) => records > SharedReadChangesReader.MaxRecords ? 6_500 : 1_800 + (records * 7L);

    /// <summary>Logical reads of one question, the least of three after the first; each is one trip to the server.</summary>
    private Task<long> PagesAsync(TestDocument doc, int records)
        => PagesAsync(
            Question(doc.DocumentId, doc.ColumnDefIds, [], [], [new SharedReadSheet(doc.SheetDefId, null)], far: false),
            answer => Assert.Equal(
                (records > SharedReadChangesReader.MaxRecords, records > SharedReadChangesReader.MaxRecords ? 0 : Math.Min(records, 200)),
                (answer.Unknown, answer.Cells.Count)));

    private async Task<long> PagesAsync(SharedReadQuestion question, Action<SharedReadChanges> check)
    {
        await using var db = _builder.CreateContext();
        await db.Database.OpenConnectionAsync();
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var reader = new SharedReadChangesReader(db);
        var least = long.MaxValue;
        for (var i = 0; i < 4; i++)
        {
            var before = await ReadsAsync(connection);
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();
            var answer = await reader.FindAsync(question, CancellationToken.None);
            var trips = Convert.ToInt32(connection.RetrieveStatistics()["ServerRoundtrips"], CultureInfo.InvariantCulture);
            connection.StatisticsEnabled = false;
            Assert.Equal(1, trips);
            check(answer);
            least = i == 0 ? least : Math.Min(least, await ReadsAsync(connection) - before);
        }

        return least;
    }

    private static async Task<long> ReadsAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}

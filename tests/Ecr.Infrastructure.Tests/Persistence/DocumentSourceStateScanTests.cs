// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStateScanTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-recalc-source-scan, part 1: the source-state token and fingerprint read the instances of the source document by key
/// (period, document, table) instead of scanning all instances of the database, and every value stays what it was.
/// </summary>
/// <remarks>
/// The fingerprint is stored in <c>CalculationRun.SourceStateJson</c> and compared later: one different character marks a
/// calculated month as out of date. So the old statements are frozen here (<see cref="OldTokenSql"/>,
/// <see cref="OldFingerprintSql"/>) and must never be edited together with the product.
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "perf-recalc-source-scan")]
public sealed partial class DocumentSourceStateScanTests(SqlServerFixture sql)
    : IClassFixture<SqlServerFixture>
{
    private const int Year = 2099;
    private static readonly DateTime Stamp = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private const string OldCte =
        """
        WITH s AS (SELECT j.D, j.P FROM OPENJSON(@src) WITH (D bigint '$.d', P int '$.p') AS j),
             t AS (SELECT j.D, j.T FROM OPENJSON(@tab) WITH (D bigint '$.d', T int '$.t') AS j),
             inst AS (SELECT i.Id, i.DocumentId
                        FROM doc.TableInstance AS i
                        JOIN t ON t.D = i.DocumentId AND t.T = i.TableDefId
                       WHERE i.SheetCopyId IS NULL)

        """;

    /// <summary>The token statement before the change (main 13ccdb8a4). Frozen.</summary>
    private const string OldTokenSql = OldCte +
        """
        SELECT s.D AS Doc, CONCAT(N'R', s.P, N'=', rs.Cnt, N':', rs.Sm) AS Value
          FROM s
         OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                        FROM doc.TableRow AS r
                       WHERE r.IsDeleted = 0 AND r.PeriodKey = s.P
                         AND r.TableInstanceId IN (SELECT inst.Id FROM inst WHERE inst.DocumentId = s.D)) AS rs
        UNION ALL
        SELECT res.DocumentId, CONCAT(N'C', res.PeriodKey, N'=', COUNT_BIG(*), N':', MAX(res.Id))
          FROM calc.CalculationResult AS res
          JOIN s ON s.D = res.DocumentId AND s.P = res.PeriodKey
         GROUP BY res.DocumentId, res.PeriodKey
        UNION ALL
        SELECT s.D, CONCAT(N'U', cr.PeriodKey, N'=', cr.Id)
          FROM s
          JOIN doc.Document AS d ON d.Id = s.D
          JOIN calc.CalculationRun AS cr ON cr.Status = N'Current' AND cr.PeriodKey = s.P
               AND (cr.DocumentId = s.D OR (cr.DocumentId IS NULL AND cr.ProjectId = d.ProjectId))
        """;

    /// <summary>The fingerprint statement before the change (main 13ccdb8a4). Frozen.</summary>
    private const string OldFingerprintSql = OldCte +
        """
        SELECT s.D AS Doc, s.P AS Period,
               CONCAT(rs.Cnt, N':', rs.Sm, N'|F2:', fs.Cnt, N':', fs.A, N':', fs.B) AS Value
          FROM s
         OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                        FROM doc.TableRow AS r
                       WHERE r.IsDeleted = 0 AND r.PeriodKey = s.P
                         AND r.TableInstanceId IN (SELECT inst.Id FROM inst WHERE inst.DocumentId = s.D)) AS rs
         OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt,
                             SUM(CAST(CAST(SUBSTRING(h.H, 1, 8) AS bigint) AS decimal(38, 0))) AS A,
                             SUM(CAST(CAST(SUBSTRING(h.H, 9, 8) AS bigint) AS decimal(38, 0))) AS B
                        FROM calc.CalculationRun AS cr
                        JOIN calc.CalculationResult AS res ON res.CalculationRunId = cr.Id
                        JOIN inst ON inst.Id = res.TableInstanceId AND inst.DocumentId = s.D
                       CROSS APPLY (SELECT HASHBYTES('SHA2_256', CONCAT(res.TableInstanceId, N'|', res.SourceRowKey, N'|',
                                           res.OutputCode, N'|', CONVERT(nvarchar(80), res.[Value]))) AS H) AS h
                       WHERE cr.Status = N'Current' AND res.PeriodKey = s.P AND res.DocumentId = s.D
                         AND res.SourceRowKey LIKE N'F[_]%'
                         AND (cr.DocumentId = s.D
                              OR (cr.DocumentId IS NULL
                                  AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = s.D)
                                  AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own
                                                   WHERE own.Status = N'Current' AND own.DocumentId = s.D
                                                     AND own.PeriodKey = s.P)))) AS fs
        """;

    /// <summary>A source document of the comparison: its source tables and the periods asked for.</summary>
    private sealed record Source(long DocumentId, int[] Tables, int[] Periods);

    [Fact]
    public async Task Every_stamp_equals_the_old_query()
    {
        var monthly = await BuildAsync(Period(1));
        var second = await new TestDocumentBuilder(sql.ConnectionString).AddTableAsync(monthly, TableLayoutKind.PerPeriodInstance, 0);
        var other = await new TestDocumentBuilder(sql.ConnectionString).AddTableAsync(monthly, TableLayoutKind.PerPeriodInstance, 0);
        var copyId = await CopySheetAsync(monthly);

        // January: a deleted row, a sheet copy, a table that is not read, results of all of them.
        await ExecAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {Period(1)} AND Id = {monthly.RowIds[0]}");
        var copy = await InstanceAsync(monthly.DocumentId, monthly.TableDefId, Period(1), rows: 2, copyId);
        var january = await RunAsync(monthly.ProjectId, Period(1), monthly.DocumentId);
        await ResultAsync(january, monthly.DocumentId, Period(1), monthly.TableInstanceId, "F_A", 1.5m);
        await ResultAsync(january, monthly.DocumentId, Period(1), second.TableInstanceId, "F_B", 0m);
        await ResultAsync(january, monthly.DocumentId, Period(1), other.TableInstanceId, "F_NOT_READ", 3m);
        await ResultAsync(january, monthly.DocumentId, Period(1), copy, "F_COPY", 4m);
        await ResultAsync(january, monthly.DocumentId, Period(1), monthly.TableInstanceId, "R_A", 5m);
        await ResultAsync(january, monthly.DocumentId, Period(1), null, "F_NO_INSTANCE", 6m);

        // February: only a run of the whole project. March: that run and an own one; one result names the February instance
        // (calc.CalculationResult has no key to the instance, so the schema allows it), one the instance of the sheet copy of
        // January and one an instance that is gone.
        var february = await InstanceAsync(monthly.DocumentId, monthly.TableDefId, Period(2), rows: 3);
        await ResultAsync(await RunAsync(monthly.ProjectId, Period(2), null), monthly.DocumentId, Period(2), february, "F_A", 7m);
        var march = await InstanceAsync(monthly.DocumentId, monthly.TableDefId, Period(3), rows: 1);
        await ResultAsync(await RunAsync(monthly.ProjectId, Period(3), null), monthly.DocumentId, Period(3), march, "F_A", 8m);
        var own = await RunAsync(monthly.ProjectId, Period(3), monthly.DocumentId);
        await ResultAsync(own, monthly.DocumentId, Period(3), march, "F_A", 9m);
        await ResultAsync(own, monthly.DocumentId, Period(3), february, "F_OTHER_PERIOD", 10m);
        await ResultAsync(own, monthly.DocumentId, Period(3), copy, "F_OTHER_PERIOD_COPY", 10m);
        await ResultAsync(own, monthly.DocumentId, Period(3), long.MaxValue, "F_GONE", 11m);

        // Year layout: one instance holds the year. The third document has an instance and no rows.
        var yearly = await BuildAsync(Period(1), TableLayoutKind.MonthsInColumns, monthColumns: 12);
        await ResultAsync(
            await RunAsync(yearly.ProjectId, Period(1), yearly.DocumentId), yearly.DocumentId, Period(1), yearly.TableInstanceId, "F_Y", 12m);
        var empty = await BuildAsync(Period(1), rowCount: 0);

        // The table lists differ on purpose: a table left out for the first document is named by the second one.
        Source[] sources =
        [
            new(monthly.DocumentId, [monthly.TableDefId, second.TableDefId], [Period(1), Period(2), Period(3), Period(4)]),
            new(yearly.DocumentId, [yearly.TableDefId, other.TableDefId], [Period(1)]),
            new(empty.DocumentId, [empty.TableDefId], [Period(1)]),
        ];

        var first = await AssertSameAsync(sources);
        Assert.StartsWith("6:", first[(monthly.DocumentId, Period(1))], StringComparison.Ordinal); // 3 live rows + 3 of the second table
        Assert.Contains("|F2:2:", first[(monthly.DocumentId, Period(1))], StringComparison.Ordinal);
        Assert.StartsWith("3:", first[(monthly.DocumentId, Period(2))], StringComparison.Ordinal);
        Assert.Contains("|F2:1:", first[(monthly.DocumentId, Period(2))], StringComparison.Ordinal);
        Assert.StartsWith("1:", first[(monthly.DocumentId, Period(3))], StringComparison.Ordinal);
        Assert.Contains("|F2:2:", first[(monthly.DocumentId, Period(3))], StringComparison.Ordinal);
        Assert.Equal("0:|F2:0::", first[(monthly.DocumentId, Period(4))]);
        Assert.Contains("|F2:1:", first[(yearly.DocumentId, Period(1))], StringComparison.Ordinal);
        Assert.Equal("0:|F2:0::", first[(empty.DocumentId, Period(1))]);

        // One table left out of the list: its rows and results leave the value.
        var less = await AssertSameAsync([sources[0] with { Tables = [second.TableDefId] }]);
        Assert.StartsWith("3:", less[(monthly.DocumentId, Period(1))], StringComparison.Ordinal);
        Assert.Contains("|F2:1:", less[(monthly.DocumentId, Period(1))], StringComparison.Ordinal);

        // Approval and reopening are not part of the value; an edit and a deletion are.
        await ApproveAsync(monthly, reopen: false);
        Assert.Equal(first, await AssertSameAsync(sources));
        await ApproveAsync(monthly, reopen: true);
        Assert.Equal(first, await AssertSameAsync(sources));
        await ExecAsync($"UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {Period(1)} AND Id = {monthly.RowIds[1]}");
        await ExecAsync($"DELETE doc.TableRow WHERE PeriodKey = {Period(2)} AND TableInstanceId = {february}");
        var edited = await AssertSameAsync(sources);
        Assert.NotEqual(first[(monthly.DocumentId, Period(1))], edited[(monthly.DocumentId, Period(1))]);
        Assert.StartsWith("0:|F2:1:", edited[(monthly.DocumentId, Period(2))], StringComparison.Ordinal);
    }

    /// <summary>A row cannot name an instance of another period: the key of the new join is the key of the foreign key.</summary>
    [Fact]
    public async Task A_row_with_another_period_than_its_instance_is_rejected_by_the_schema()
    {
        var document = await BuildAsync(Period(1));

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecAsync(
            $"""
             INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             VALUES ({Period(2)}, NEXT VALUE FOR doc.TableRowSeq, {document.TableInstanceId}, N'X', 1, SYSUTCDATETIME())
             """));

        Assert.Equal(547, error.Number);
        Assert.Contains("FK_TableRow_Instance", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A real transfer of the period to the archive: before, the value has rows and results; after, both statements give the
    /// same value of a period without rows.
    /// </summary>
    [Fact]
    public async Task An_archived_period_has_the_old_value()
    {
        const int archived = 202601;
        var database = SqlServerFixture.WithOwnDatabase("_srcarc");
        await database.InitializeAsync();
        try
        {
            var world = new DocumentSourceStateScanTests(database);
            var document = await world.BuildAsync(archived);
            await world.ResultAsync(
                await world.RunAsync(document.ProjectId, archived, document.DocumentId),
                document.DocumentId, archived, document.TableInstanceId, "F_A", 2m);
            Source[] sources = [new(document.DocumentId, [document.TableDefId], [archived, archived + 1])];
            var before = await world.AssertSameAsync(sources);
            Assert.StartsWith("4:", before[(document.DocumentId, archived)], StringComparison.Ordinal);
            Assert.Contains("|F2:1:", before[(document.DocumentId, archived)], StringComparison.Ordinal);

            await world.ExecAsync($"UPDATE doc.Project SET Status = 4 WHERE Id = {document.ProjectId}");
            await world.ExecAsync(
                $"EXEC arc.usp_ArchiveYear @ProjectId = {document.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {archived}, @ToPeriodKey = {archived}");

            var after = await world.AssertSameAsync(sources);
            Assert.StartsWith("0:|F2:", after[(document.DocumentId, archived)], StringComparison.Ordinal);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>
    /// The stored text (<c>SourceStateJson</c>) through the product path, for a source template with months as periods and
    /// with one period per year, with a sheet copy: every value is the value of the old query.
    /// </summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, 12)]
    [InlineData(PeriodKind.Yearly, 1)]
    public async Task The_recorded_state_of_a_consumer_equals_the_old_query(PeriodKind kind, int periods)
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        var documentId = world.Source.DocumentId;
        await ExecAsync($"UPDATE doc.Project SET PeriodKind = {(int)kind} WHERE Id = {world.Source.ProjectId}");
        var copyId = await CopySheetAsync(world.Source);
        await using var db = sql.CreateContext();
        var tables = (await SourceLinks.TableIdsByTemplateAsync(db, [world.SourceTemplateId], CancellationToken.None))[world.SourceTemplateId];
        foreach (var period in new[] { Period(1), Period(3) })
        {
            var id = await db.TableInstances
                         .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == period && i.TableDefId == tables[0])
                         .Select(i => (long?)i.Id).FirstOrDefaultAsync()
                     ?? await InstanceAsync(documentId, tables[0], period, rows: 0);
            await RowsAsync(id, period, 2);
            await InstanceAsync(documentId, tables[0], period, rows: 1, copyId);
            await ResultAsync(await RunAsync(world.Source.ProjectId, period, documentId), documentId, period, id, "F_A", period);
        }

        var json = await new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db))
            .SourceStatesJsonAsync(world.Land.DocumentId, [Year], CancellationToken.None);

        var recorded = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
        Assert.Equal(periods, recorded.Count);
        var asked = recorded.Keys.Select(k => int.Parse(k[(k.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture));
        var old = await ReadAsync(OldFingerprintSql, [new(documentId, [.. tables], [.. asked])]);
        Assert.Equal(periods, old.Count);

        // F104 adds what other months have of the page: here nothing, and in a project of one period there are no other months to ask.
        var otherMonths = kind == PeriodKind.Monthly ? $"{DocumentSourceIssues.MonthCopiesMarker}0:" : string.Empty;
        Assert.All(old, row => Assert.Equal(
            $"{row.Value}{otherMonths}", recorded[$"t{world.SourceTemplateId}:{row.Doc}:{row.Period}"]));
        Assert.Contains(
            old,
            row => row.Value.StartsWith("2:", StringComparison.Ordinal) && row.Value.Contains("|F2:1:", StringComparison.Ordinal));
    }

    /// <summary>
    /// The price of one read does not depend on the other documents of the database: 20 and 40 other documents
    /// (20 tables, 12 months, own runs each), every statement within 5 % of its pages.
    /// </summary>
    /// <remarks>
    /// Not from 1 document: until about 20 the indexes get their next level, and one level costs one page more for every look-up of an
    /// own row or result, once and never again until the table is hundreds of times larger. Measured for the fingerprint: 480 pages of
    /// <c>CalculationRun</c> at 10 documents, 811 of <c>TableRow</c> at 20, none from 20 to 40. A read of the other documents doubles
    /// here. Work tables do not count: they hold copies of rows whose reading is counted already.
    /// MUTATION: rows joined to an instance without its period - red.
    /// </remarks>
    [Fact]
    public async Task Reads_do_not_grow_with_other_documents()
    {
        var database = SqlServerFixture.WithOwnDatabase("_srcscan");
        await database.InitializeAsync();
        try
        {
            var world = new DocumentSourceStateScanTests(database);
            // With month columns: only such tables have the part of the numbers of other months (MonthCopiesSql).
            var document = await world.BuildAsync(Period(1), monthColumns: 2);
            var tables = new List<int> { document.TableDefId };
            for (var i = 1; i < 20; i++)
            {
                tables.Add((await new TestDocumentBuilder(database.ConnectionString)
                    .AddTableAsync(document, TableLayoutKind.PerPeriodInstance, 2)).TableDefId);
            }

            await world.FillYearAsync(document.DocumentId, document.ProjectId, tables);
            Source[] sources = [new(document.DocumentId, [.. tables.Take(6)], [.. Enumerable.Range(1, 12).Select(Period)])];

            await world.AddOtherDocumentsAsync(document.ProjectId, tables, 20);
            var twenty = await world.BothReadsAsync(sources);
            var before = world._lastReads;
            await world.AddOtherDocumentsAsync(document.ProjectId, tables, 20);
            var forty = await world.BothReadsAsync(sources);

            Assert.True(
                forty.Token <= twenty.Token * 1.05 && forty.Fingerprint <= twenty.Fingerprint * 1.05,
                $"Reads with 20 -> 40 other documents: token {twenty.Token} -> {forty.Token}, fingerprint {twenty.Fingerprint} -> {forty.Fingerprint} ({before} -> {world._lastReads}).");
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>
    /// The month was calculated for the whole project. Whether the document has a run of its own is a question to its project, not to the runs of all.
    /// </summary>
    [Fact]
    [Trait("Finding", "I06")]
    public async Task A_run_of_the_whole_project_does_not_cost_the_runs_of_other_projects()
    {
        var database = SqlServerFixture.WithOwnDatabase("_srcruns");
        await database.InitializeAsync();
        try
        {
            var world = new DocumentSourceStateScanTests(database);
            var document = await world.BuildAsync(Period(1));
            await world.ResultAsync(
                await world.RunAsync(document.ProjectId, Period(1), null), document.DocumentId, Period(1), document.TableInstanceId, "F_A", 2m);
            Source[] sources = [new(document.DocumentId, [document.TableDefId], [Period(1)])];
            await world.ExecAsync("ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL");
            await OthersAsync(50);
            var few = await world.ReadsAsync(DocumentSourceIssues.SourceFingerprintSql, sources, "CalculationRun");
            await OthersAsync(4_950);
            var many = await world.ReadsAsync(DocumentSourceIssues.SourceFingerprintSql, sources, "CalculationRun");

            Assert.True(many <= few + 5, $"Pages of the runs with 50 -> 5,000 runs of other projects: {few} -> {many}");
            Assert.Contains("|F2:1:", (await world.AssertSameAsync(sources))[(document.DocumentId, Period(1))], StringComparison.Ordinal);

            Task OthersAsync(int count) => world.ExecAsync(
                $"""
                 INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                 SELECT 1000000 + n.N % 20, {Period(1)}, 1000000 + {count} * 10 + n.N, N'Current', '2026-12-01', '2026-12-01'
                   FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                 UPDATE STATISTICS calc.CalculationRun;
                 """);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>
    /// <c>cfg.FormulaDef</c> (over 100,000 rows on live, no index by table) is not part of the state's statements, and is read once per
    /// process for a published source - with or without a draft version beside it. Does not depend on the size of the database.
    /// </summary>
    /// <remarks>MUTATIONS: the answer is not kept; a draft nobody uses is asked for its formulas - red.</remarks>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task The_formulas_of_a_source_are_read_once_and_never_by_the_state_itself()
    {
        Assert.DoesNotContain("FormulaDef", DocumentSourceIssues.SourceTokenSql, StringComparison.Ordinal);
        Assert.DoesNotContain("FormulaDef", DocumentSourceIssues.SourceFingerprintSql, StringComparison.Ordinal);

        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        await ExecAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE TemplateId = {world.SourceTemplateId}");
        Assert.Equal(1, await FormulaReadsAsync());
        Assert.Equal(0, await FormulaReadsAsync());

        await using (var db = sql.CreateContext())
        {
            LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });
            var version = new TemplateVersion(world.SourceTemplateId, "2.0.0-draft", 1, Stamp);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            var sheet = new SheetDef(version.Id, EcrCode.Create("DRAFT_SHEET"), Name("Draft"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var table = new TableDef(sheet.Id, EcrCode.Create("FG_Internal"), Name("Draft"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var month = new ColumnDef(table.Id, EcrCode.Create("M_03"), Name("March"), 1, CellDataType.Decimal);
            month.SetMonth(true, 3);
            db.ColumnDefs.Add(month);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await FormulaReadsAsync());

        async Task<int> FormulaReadsAsync()
        {
            DocumentSourceIssues.ClearStateCache();
            var recorder = new Jobs.CommandRecorder();
            await using var db = sql.CreateContext(recorder);
            var graph = NSubstitute.Substitute.For<Ecr.Application.Ports.IDependencyGraphProvider>();
            await using (var plain = sql.CreateContext())
            {
                var snapshot = await DependencyGraphTestKit.Provider(plain).GetAsync(CancellationToken.None);
                NSubstitute.SubstituteExtensions.Returns(graph.GetAsync(NSubstitute.Arg.Any<CancellationToken>()), snapshot);
            }

            Assert.NotEqual("{}", await new DocumentSourceIssues(db, graph).SourceStatesJsonAsync(world.Land.DocumentId, [Year], CancellationToken.None));
            return recorder.Matching("cfg.FormulaDef").Count;
        }
    }

    /// <summary>
    /// A published source WITH a formula: the first read (which asks for the formulas) and the later ones give the same text, the part of
    /// the instances included. What an open transaction publishes is not remembered: rolled back, the version may still change.
    /// </summary>
    /// <remarks>MUTATIONS: remembered inside a transaction; a draft version remembered - red.</remarks>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task The_remembered_answer_gives_the_same_state_and_is_never_taken_from_an_open_transaction()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        await using var db = sql.CreateContext();
        var version = await db.TemplateVersions.Where(v => v.TemplateId == world.SourceTemplateId).Select(v => v.Id).SingleAsync();
        var table = await (
                from t in db.TableDefs
                join s in db.SheetDefs on t.SheetDefId equals s.Id
                where s.TemplateVersionId == version && t.Code == "FG_Internal"
                select t.Id)
            .SingleAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 0, PublishedAt = NULL, PublishedByUserId = NULL WHERE Id = {version}");
        Assert.DoesNotContain("|I:", await StateAsync(), StringComparison.Ordinal); // a draft: asked, not remembered

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {version}");
            Assert.Empty(await SourceFormulaTables.OfAsync(db, [table], "[]", CancellationToken.None));
            await transaction.RollbackAsync();
        }

        var column = await db.ColumnDefs.Where(c => c.TableDefId == table && c.IsMonthColumn).Select(c => c.Id).FirstAsync();
        var formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(column);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {version}");

        var first = await StateAsync();
        Assert.Contains("|I:", first, StringComparison.Ordinal);
        Assert.Equal(first, await StateAsync());

        async Task<string> StateAsync()
        {
            DocumentSourceIssues.ClearStateCache();
            await using var read = sql.CreateContext();
            return await new DocumentSourceIssues(read, DependencyGraphTestKit.Provider(read))
                .SourceStatesJsonAsync(world.Land.DocumentId, [Year], CancellationToken.None);
        }
    }

    /// <summary>
    /// The token reads the 100 rows of an instance as a range of the primary key, not by a look-up per row. One more row, added after
    /// thousands of rows of another document, makes the range long (700 pages): then the rows are read one by one, and never those of the others.
    /// </summary>
    /// <remarks>
    /// Only the pages of <c>doc.TableRow</c>: the levels of the other indexes in the shared test database depend on the tests
    /// before this one.
    /// MUTATIONS: look-up per row (300 pages) - the first ceiling is red; always the range - the last ceiling is red.
    /// </remarks>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task The_token_reads_a_large_table_as_a_range_and_never_the_rows_of_others()
    {
        const int rows = 100;
        var document = await BuildAsync(Period(1), rowCount: 0);
        Source[] sources = [new(document.DocumentId, [document.TableDefId], [Period(1)])];
        await FillAsync(document.TableInstanceId, rows, "S");
        await AssertSameAsync(sources);
        var range = await ReadsAsync(DocumentSourceIssues.SourceTokenSql, sources, "TableRow");
        Assert.True(range < 60, $"{range} pages for {rows} rows in one piece: {_lastReads}.");

        var other = await BuildAsync(Period(1), rowCount: 0);
        await FillAsync(other.TableInstanceId, 60_000, "O");
        await FillAsync(document.TableInstanceId, 1, "LATE");
        await AssertSameAsync(sources);
        var scattered = await ReadsAsync(DocumentSourceIssues.SourceTokenSql, sources, "TableRow");
        Assert.True(scattered < 450, $"{scattered} pages for {rows + 1} scattered rows: {_lastReads}.");

        // In one statement, as the application creates the rows of a table: their ids lie together.
        Task FillAsync(long instance, int count, string key) => ExecAsync(
            $"""
             INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
             SELECT {Period(1)}, NEXT VALUE FOR doc.TableRowSeq, {instance}, CONCAT(N'{key}', n.v), n.v, SYSUTCDATETIME()
               FROM (SELECT TOP ({count}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS v
                       FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             """);
    }

    private static int Period(int month) => (Year * 100) + month;

    /// <summary>Runs the old and the new statements over all sources at once and one by one: no value may differ.</summary>
    private async Task<Dictionary<(long, int), string>> AssertSameAsync(Source[] sources)
    {
        foreach (var set in sources.Select(s => new[] { s }).Prepend(sources))
        {
            Assert.Equal(await ReadAsync(OldTokenSql, set), await ReadAsync(DocumentSourceIssues.SourceTokenSql, set));
            Assert.Equal(await ReadAsync(OldFingerprintSql, set), await ReadAsync(DocumentSourceIssues.SourceFingerprintSql, set));
        }

        var rows = await ReadAsync(DocumentSourceIssues.SourceFingerprintSql, sources);
        Assert.Equal(sources.Sum(s => s.Periods.Length), rows.Count);
        return rows.ToDictionary(r => (r.Doc, r.Period), r => r.Value);
    }

    private async Task<List<(long Doc, int Period, string Value)>> ReadAsync(string statement, Source[] sources)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        return await ReadAsync(connection, statement, sources);
    }

    private static async Task<List<(long Doc, int Period, string Value)>> ReadAsync(
        SqlConnection connection, string statement, Source[] sources)
    {
        await using var command = connection.CreateCommand();
        Prepare(command, statement, sources);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(long, int, string)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt64(0), reader.FieldCount == 3 ? reader.GetInt32(1) : 0, reader.GetString(reader.FieldCount - 1)));
        }

        rows.Sort();
        return rows;
    }

    private static void Prepare(SqlCommand command, string statement, Source[] sources)
    {
        command.CommandText = statement;
        command.Parameters.AddWithValue(
            "@src", JsonSerializer.Serialize(sources.SelectMany(s => s.Periods.Select(p => new { d = s.DocumentId, p }))));
        command.Parameters.AddWithValue(
            "@tab", JsonSerializer.Serialize(sources.SelectMany(s => s.Tables.Select(t => new { d = s.DocumentId, t }))));
        command.Parameters.AddWithValue("@ftab", "[]"); // no table of these documents has a formula
    }

    private async Task<(long Token, long Fingerprint)> BothReadsAsync(Source[] sources)
        => (await ReadsAsync(DocumentSourceIssues.SourceTokenSql, sources), await ReadsAsync(DocumentSourceIssues.SourceFingerprintSql + "\n" + DocumentSourceIssues.MonthCopiesSql, sources));

    /// <summary>
    /// Pages the statement reads from the tables (from one of them if named; never the work tables), with a plan compiled for their present size. As STATISTICS IO counts them, table by
    /// table: the counter of the session also contains the pages of a compilation or of new statistics (500-800), and the server
    /// may do either again at the second execution.
    /// </summary>
    private async Task<long> ReadsAsync(string statement, Source[] sources, string? table = null)
    {
        await ExecAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        Assert.NotEmpty(await ReadAsync(connection, statement, sources));

        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET LANGUAGE us_english; SET STATISTICS IO ON;";
            await on.ExecuteNonQueryAsync();
        }

        messages.Clear();
        await using var command = connection.CreateCommand();
        Prepare(command, statement, sources);
        await command.ExecuteNonQueryAsync(); // the messages come only without a reader

        var tables = System.Text.RegularExpressions.Regex.Matches(string.Join('\n', messages), @"Table '(?<t>[^']+)'\. Scan count \d+, logical reads (?<n>\d+)");
        Assert.NotEmpty(tables);
        _lastReads = string.Join(", ", tables.Select(t => $"{t.Groups["t"].Value} {t.Groups["n"].Value}"));
        return tables.Where(t => table is null ? !t.Groups["t"].Value.StartsWith("Work", StringComparison.Ordinal) : t.Groups["t"].Value == table).Sum(t => long.Parse(t.Groups["n"].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>The last <see cref="ReadsAsync"/> table by table, for the message of a red test.</summary>
    private string _lastReads = string.Empty;

    private Task<TestDocument> BuildAsync(
        int period, TableLayoutKind layout = TableLayoutKind.PerPeriodInstance, int monthColumns = 0, int rowCount = 4)
        => new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: period, rowCount: rowCount, layoutKind: layout, monthColumns: monthColumns);

    private async Task<long> CopySheetAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        var original = new DocumentSheet(document.DocumentId, document.SheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        return copy.Id;
    }

    private async Task<long> InstanceAsync(long documentId, int tableDefId, int period, int rows, long? copyId = null)
    {
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        await using var db = sql.CreateContext();
        db.TableInstances.Add(new TableInstance(new PeriodKey(period), id, documentId, tableDefId, Stamp, copyId));
        await db.SaveChangesAsync();
        await RowsAsync(id, period, rows);
        return id;
    }

    private async Task RowsAsync(long instanceId, int period, int count)
    {
        for (var i = 1; i <= count; i++)
        {
            await ExecAsync(
                $"""
                 INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                 VALUES ({period}, NEXT VALUE FOR doc.TableRowSeq, {instanceId}, N'S{i}', {i}, SYSUTCDATETIME())
                 """);
        }
    }

    private async Task<long> RunAsync(int projectId, int period, long? documentId)
    {
        await using var db = sql.CreateContext();
        var run = new CalculationRun(projectId, period, 5, Stamp, documentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete(CalculationRun.CurrentStatus, Stamp, null, null);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task ResultAsync(long runId, long documentId, int period, long? instanceId, string rowKey, decimal value)
    {
        var versionId = await MethodologyVersionAsync();
        await using var db = sql.CreateContext();
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        // The rows named F_ are calculated rows of their template: there the old query and the new one agree.
        if (rowKey.StartsWith("F_", StringComparison.Ordinal)
            && await db.TableInstances.Where(i => i.Id == instanceId).Select(i => (int?)i.TableDefId).FirstOrDefaultAsync() is { } tableDefId)
        {
            await CalculatedRow.EnsureAsync(db, tableDefId, rowKey);
        }

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT calc.CalculationResult
                 (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
             VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {runId}, {versionId}, {period}, {documentId}, {rowKey}, N'M3', {value}, {unitId},
                     {instanceId})
             """);
    }

    private async Task<int> MethodologyVersionAsync()
    {
        await using var db = sql.CreateContext();
        if (await db.MethodologyVersions.OrderBy(v => v.Id).Select(v => (int?)v.Id).FirstOrDefaultAsync() is { } id)
        {
            return id;
        }

        var methodology = new Methodology(
            EcrCode.Create($"SCAN_{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Stamp);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        return version.Id;
    }

    private async Task ApproveAsync(TestDocument document, bool reopen)
    {
        await using var db = sql.CreateContext();
        if (reopen)
        {
            var state = await db.ApprovalStates.SingleAsync(s => s.DocumentId == document.DocumentId && s.PeriodKey == Period(1));
            state.Reopen(userId: 7, "correction", Stamp.AddHours(2));
        }
        else
        {
            var state = new ApprovalState(document.DocumentId, document.SheetDefId, Period(1));
            state.Submit(userId: 5, Stamp);
            state.Approve(userId: 6, Stamp.AddHours(1));
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
    }

    /// <summary>The tables in 12 months, 10 rows each, and a current run per month with one result per table.</summary>
    private async Task FillYearAsync(long documentId, int projectId, List<int> tables)
    {
        var versionId = await MethodologyVersionAsync();
        for (var month = 1; month <= 12; month++)
        {
            var runId = await RunAsync(projectId, Period(month), documentId);
            await using var db = sql.CreateContext();
            var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await ExecAsync(
                $"""
                 INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                 SELECT {Period(month)}, NEXT VALUE FOR doc.TableInstanceSeq, {documentId}, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
                   FROM cfg.TableDef AS t
                  WHERE t.Id IN ({string.Join(',', tables)})
                    AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS x
                                     WHERE x.PeriodKey = {Period(month)} AND x.DocumentId = {documentId} AND x.TableDefId = t.Id);
                 INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
                 SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, CONCAT(N'S', n.value), n.value, SYSUTCDATETIME()
                   FROM doc.TableInstance AS i CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10)) AS n(value)
                  WHERE i.PeriodKey = {Period(month)} AND i.DocumentId = {documentId};
                 INSERT calc.CalculationResult
                     (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                 SELECT NEXT VALUE FOR calc.CalculationResultSeq, {runId}, {versionId}, i.PeriodKey, {documentId}, N'F_A', N'M3', i.Id % 97,
                        {unitId}, i.Id
                   FROM doc.TableInstance AS i
                  WHERE i.PeriodKey = {Period(month)} AND i.DocumentId = {documentId};
                 """);
        }
    }

    private async Task AddOtherDocumentsAsync(int projectId, List<int> tables, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await using var db = sql.CreateContext();
            var document = new Document(projectId, $"OTHER{Guid.NewGuid().ToString("N")[..8]}", 1, Stamp);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            await FillYearAsync(document.Id, projectId, tables);
        }
    }

    private async Task ExecAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }
}

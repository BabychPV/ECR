using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-registry-use-complete: the branch of template formulas (<c>StaleFormulaRegistries</c>) in a project newer than the statistics.
/// </summary>
/// <remarks>
/// SQL Server has no rows of such a project in its statistics and estimates one, also with <c>RECOMPILE</c>. Then it takes nested loops, and
/// what is written as one read of the month can be repeated for every document. So the statistics are refreshed BEFORE the project is
/// arranged and kept from being refreshed by themselves until the end of the test.
/// <para>
/// The limit is on every operator that reads a table: its index once, or a few rows and pages per document that has a run in the month. So
/// it doesn't depend on what other tests left in the database: their projects, registries and formulas are counted into it. Documents and runs of other months are added on purpose: a reader that
/// looks each of them up, or scans all runs ever made, is over the limit also in an empty database.
/// </para>
/// <para>
/// A page compares the moment of each of its documents with every registry. That is no equality, so the server can only go through the
/// registries per document (from the table or from a spool), and seek the formulas of each changed one. The number of documents is bounded by the page and
/// the registries are few, so the limit of a page is these pairs; it takes only the documents of the page, not those of the month.
/// </para>
/// </remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const int NewProjectDocuments = 200;

    /// <summary>Documents without a run in the month; each has a current run in <see cref="OtherMonths"/> other months.</summary>
    private const int OtherDocuments = 3_000;

    private const int OtherMonths = 4;

    /// <summary>The tables the branch reads; their statistics are fixed for the time of the test.</summary>
    private static readonly string[] FormulaBranchTables =
    [
        "calc.CalculationRun", "calc.CalculationResult", "doc.Document", "doc.TableInstance",
        "cfg.RegistryUse", "cfg.FormulaDef", "cfg.RegistryDef",
    ];

    /// <summary>The readers of the branch: the map of a month, a page of documents, the query of the whole month under the list.</summary>
    [Theory]
    [InlineData("map")]
    [InlineData("page")]
    [InlineData("month")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Registries_of_formulas_are_read_once_in_a_project_newer_than_the_statistics(string reader)
    {
        const int Period = 202508;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        await OtherDocumentsAsync(builder, db);
        var registries = reader == "page" ? await OtherRegistriesAsync(db) : [];
        await StatisticsAsync("WITH FULLSCAN, NORECOMPUTE");
        try
        {
            var documents = await FormulaMonthAsync(builder, db, Period);
            var capture = new TextCapture("cfg.FormulaDef");
            await using var captured = CapturingContext(capture);
            long[] page = [.. documents.Take(100)];
            var rows = reader switch
            {
                "map" => await StaleResultsByIdsQuery.PeriodDocuments(captured, Period).ToListAsync(),
                "page" => await StaleResultsByIdsQuery.Documents(captured, Period, page).ToListAsync(),
                _ => await StaleResultsQuery.Documents(captured, Period).ToListAsync(),
            };
            var expected = reader == "page" ? page : documents;
            Assert.Equal(expected.Order(), rows.Select(r => r.DocumentId).Where(documents.Contains).Distinct().Order());

            var command = Assert.Single(capture.Commands);
            var months = await db.CalculationRuns.Where(r => r.PeriodKey == Period && r.Status == "Current")
                .Select(r => new { r.ProjectId, r.DocumentId }).ToListAsync();
            var ofProject = months.Where(r => r.DocumentId == null).Select(r => r.ProjectId).ToList();
            var withRun = months.Count + await db.Documents.CountAsync(d => ofProject.Contains(d.ProjectId));
            var read = reader == "page" ? page.Length : withRun;
            var uses = await db.RegistryUses.CountAsync();   // formulas of all tests that read a registry
            var pairs = reader == "page" ? page.Length * (await db.RegistryDefs.CountAsync() + uses) : uses;
            var projects = reader == "page" ? 0 : await db.Projects.CountAsync();
            var over = await OverLimitAsync(command with { Text = command.Text + "\nOPTION (RECOMPILE)" }, read, pairs, projects);
            Assert.True(over.Count == 0, $"{read} documents, {pairs} pairs with a registry, over the limit:\n{string.Join('\n', over)}\nall:\n{_operators}");
        }
        finally
        {
            await db.RegistryDefs.Where(r => registries.Contains(r.Id)).ExecuteDeleteAsync();
            await StatisticsAsync(string.Empty);   // without NORECOMPUTE the server refreshes them by itself again
        }
    }

    /// <summary>
    /// Two registries changed between the moment of the month and the start of its last run, and three tables read both, so for every table and registry the
    /// question is what that run and the ones before it calculated. Half of the documents have the sheet approved, with its numbers of before the change: only
    /// these are named. The profile of a run, over 8 KB here, is parsed for its record once per document, table and registry at most: six times.
    /// </summary>
    /// <param name="reader">As in the test before.</param>
    [Theory]
    [InlineData("map")]
    [InlineData("page")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task The_record_of_a_run_is_read_once_per_document_table_and_changed_registry(string reader)
    {
        const int Period = 202509, Tables = 3, Registries = 2;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        await OtherDocumentsAsync(builder, db);
        await StatisticsAsync("WITH FULLSCAN, NORECOMPUTE");
        try
        {
            var documents = await FormulaMonthAsync(builder, db, Period, Tables, Registries);
            long[] approved = [.. documents.Where((_, i) => i % 2 == 0)];
            await CalculatedAfterTheChangeAsync(db, documents, approved, Period);

            var capture = new TextCapture("cfg.FormulaDef");
            await using var captured = CapturingContext(capture);
            long[] asked = reader == "page" ? [.. documents.Take(100)] : documents;
            var rows = reader == "page"
                ? await StaleResultsByIdsQuery.Documents(captured, Period, asked).ToListAsync()
                : await StaleResultsByIdsQuery.PeriodDocuments(captured, Period).ToListAsync();
            Assert.Equal(approved.Intersect(asked).Order(), rows.Select(r => r.DocumentId).Where(documents.Contains).Distinct().Order());

            var command = Assert.Single(capture.Commands);
            var withRun = await db.CalculationRuns.CountAsync(r => r.PeriodKey == Period && r.Status == "Current");
            var read = reader == "page" ? asked.Length : withRun;
            var lines = read * Tables * Registries;
            var uses = await db.RegistryUses.CountAsync();
            var pairs = lines + (reader == "page" ? asked.Length * (await db.RegistryDefs.CountAsync() + uses) : uses);
            var projects = reader == "page" ? 0 : await db.Projects.CountAsync();
            var over = await OverLimitAsync(command with { Text = command.Text + "\nOPTION (RECOMPILE)" }, read, pairs, projects);
            Assert.True(over.Count == 0, $"{read} documents, {pairs} pairs with a registry, over the limit:\n{string.Join('\n', over)}\nall:\n{_operators}");

            // These statements open JSON only in the record of a run: FullCalculation.RecordedOfFormulas and the list of NotLeftBehindByFirst. The plan names the function, never its alias.
            var parsed = Regex.Matches(_operators, @"\[OPENJSON_\w+\].* executions (\d+)").Select(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
            Assert.True(parsed.Count > 0, $"The record is not in the plan:\n{_operators}");
            Assert.True(parsed.Sum() <= lines, $"The record is read {parsed.Sum()} times for {read} documents, {lines} lines:\n{_operators}");

            // F423: these runs have no record of a first run, so nothing may open it as a table for each of the lines.
            Assert.DoesNotContain("[OPENJSON_EXPLICIT]", _operators, StringComparison.Ordinal);
        }
        finally
        {
            await StatisticsAsync(string.Empty);
        }
    }

    /// <summary>
    /// The runs of the month become runs of the document from after the change, in a month that never counts as full. The sheet of <paramref name="approved"/>
    /// was left out of them.
    /// </summary>
    private static async Task CalculatedAfterTheChangeAsync(EcrDbContext db, long[] documents, long[] approved, int period)
    {
        static string At(int minutes) => Now.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
        var first = documents[0];
        var sheet = await db.Database.SqlQuery<int>($"""
            SELECT DISTINCT td.SheetDefId AS [Value]
              FROM doc.TableInstance AS ti JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId
             WHERE ti.DocumentId = {first} AND ti.PeriodKey = {period}
            """).SingleAsync();
        var modules = string.Join(',', Enumerable.Range(101, 200).Select(i => $"{{\"code\":\"MODULE_{i}\",\"version\":\"1.0\",\"rows\":100}}"));
        Assert.True(modules.Length > 8_192);
        var all = $$$"""{"modules":[{{{modules}}}],"inputsScope":"doc","numbersSince":{"document":"{{{At(120)}}}","whole":"{{{At(120)}}}"}}""";
        var without = $$$"""{"modules":[{{{modules}}}],"inputsScope":"doc","numbersSince":{"document":"{{{At(120)}}}","whole":"{{{At(120)}}}","{{{sheet}}}":"{{{At(0)}}}"}}""";
        var (ofAll, ofApproved) = (System.Text.Json.JsonSerializer.Serialize(documents), System.Text.Json.JsonSerializer.Serialize(approved));
        await db.Database.ExecuteSqlAsync($"""
            UPDATE r
               SET StartedAt = {Now.AddHours(2)}, FinishedAt = {Now.AddHours(2).AddMinutes(1)}, FullAsOfUtc = {Now},
                   ModulesProfileJson = CASE WHEN r.DocumentId IN (SELECT CAST(a.value AS bigint) FROM OPENJSON({ofApproved}) AS a) THEN {without} ELSE {all} END
              FROM calc.CalculationRun AS r
             WHERE r.PeriodKey = {period} AND r.DocumentId IN (SELECT CAST(j.value AS bigint) FROM OPENJSON({ofAll}) AS j);
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ApprovedByUserId)
            SELECT CAST(j.value AS bigint), {sheet}, {period}, 2, {Now.AddMinutes(30)}, 1
              FROM OPENJSON({ofApproved}) AS j;
            """);
    }

    /// <summary>
    /// A new project: every document has the tables and its own run without results; a formula of each table reads the registries, which are all changed.
    /// </summary>
    private static async Task<long[]> FormulaMonthAsync(TestDocumentBuilder builder, EcrDbContext db, int period, int tables = 1, int registries = 1)
    {
        var chain = await builder.BuildAsync(periodKey: period, ct: CancellationToken.None);
        var version = await VersionAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        string[] codes = [.. Enumerable.Range(0, registries).Select(i => $"NP{tag}{i}")];
        List<RegistryDef> changed = [.. codes.Select(code => new RegistryDef(EcrCode.Create(code), Name("Registry"), isTemporal: false))];
        changed.ForEach(r => r.MarkDataChanged(Now.AddHours(1)));
        db.RegistryDefs.AddRange(changed);
        var tableIds = new List<int>();
        var formulas = new List<FormulaDef>();
        for (var i = 0; i < tables; i++)
        {
            var table = i == 0 ? chain : await builder.AddTableAsync(chain, TableLayoutKind.PerPeriodInstance, monthColumns: 0, ct: CancellationToken.None);
            var text = string.Join(" + ", codes.Select(code => $"REGCOUNT('{code}')"));
            var formula = new FormulaDef(table.TableDefId, FormulaScope.Column, text, ExpressionDialect.Template);
            formula.AssignColumn(table.ColumnDefIds[1]);
            tableIds.Add(table.TableDefId);
            formulas.Add(formula);
        }

        db.FormulaDefs.AddRange(formulas);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RegistryUses.AddRange(formulas.SelectMany(f => changed.Select(r => RegistryUse.ForTemplateFormula(f.Id, r.Id, null))));
        await db.SaveChangesAsync(CancellationToken.None);

        var documents = new long[NewProjectDocuments];
        for (var i = 0; i < documents.Length; i++)
        {
            documents[i] = await AddDocumentAsync(db, chain, $"NP{tag}-{i}");
            _ = await RunAsync(db, chain, version, Now, [], runDocumentId: documents[i]);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {period}, NEXT VALUE FOR doc.TableInstanceSeq, CAST(j.value AS bigint), CAST(t.value AS int), {Now}, {Now}
              FROM OPENJSON({System.Text.Json.JsonSerializer.Serialize(documents)}) AS j
             CROSS JOIN OPENJSON({System.Text.Json.JsonSerializer.Serialize(tableIds)}) AS t
            """);
        return documents;
    }

    /// <summary>
    /// Registries no formula reads, half of them changed after the calculation. A shared database has as many from other tests; here they
    /// are always there.
    /// </summary>
    private static async Task<int[]> OtherRegistriesAsync(EcrDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registries = Enumerable.Range(0, 80)
            .Select(i => new RegistryDef(EcrCode.Create($"NQ{tag}{i}"), Name("Registry"), isTemporal: false)).ToList();
        foreach (var changed in registries.Take(40))
        {
            changed.MarkDataChanged(Now.AddHours(1));
        }

        db.RegistryDefs.AddRange(registries);
        await db.SaveChangesAsync(CancellationToken.None);
        return [.. registries.Select(r => r.Id)];
    }

    /// <summary>Documents of another project with current, old runs in other months only; once for the database, it is shared.</summary>
    private static async Task OtherDocumentsAsync(TestDocumentBuilder builder, EcrDbContext db)
    {
        if (await db.Documents.AnyAsync(d => d.BusinessKey.StartsWith("NPO-")))
        {
            return;
        }

        var other = await builder.BuildAsync(periodKey: 202401, ct: CancellationToken.None);
        var longAgo = Now.AddYears(-1);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId)
            SELECT TOP ({OtherDocuments}) {other.ProjectId}, CONCAT(N'NPO-', NEWID()), {Now}, 1, {Now}, 1
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, 202401 + m.value, d.Id, N'Current', {longAgo}, {longAgo}
              FROM doc.Document AS d CROSS JOIN (SELECT TOP ({OtherMonths}) ROW_NUMBER() OVER (ORDER BY object_id) AS value FROM sys.all_objects) AS m
             WHERE d.ProjectId = {other.ProjectId};
            """);
    }

    private async Task StatisticsAsync(string options)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.Database.SetCommandTimeout(120);
        var statements = FormulaBranchTables.Select(table => $"UPDATE STATISTICS {table} {options};");
        await db.Database.ExecuteSqlRawAsync(string.Join(Environment.NewLine, statements));
    }

    /// <summary>The reads of the last plan, one line per operator, for the message of a failure: which operator, how often, on what.</summary>
    private string _operators = string.Empty;

    /// <summary>The operators of a plan that read a table: rows and pages read, executions, rows expected.</summary>
    private static string OperatorsText(IEnumerable<XElement> operators)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var lines = new List<string>();
        foreach (var op in operators)
        {
            var source = op.Elements().Elements(ns + "Object").FirstOrDefault();
            if (source is null)
            {
                continue;
            }

            long Sum(string name) => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                .Sum(t => long.Parse((string?)t.Attribute(name) ?? "0", CultureInfo.InvariantCulture));
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{(string?)op.Attribute("NodeId")} {(string?)op.Attribute("PhysicalOp")} {(string?)source.Attribute("Table")}.{(string?)source.Attribute("Index")} {(string?)source.Attribute("Alias")}: rows {Sum("ActualRowsRead")}, pages {Sum("ActualLogicalReads")}, executions {Sum("ActualExecutions")}, expected {(string?)op.Attribute("EstimateRows")}"));
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// The operators that read more than their index once and a few rows and pages per document. A run itself (its primary key) is only
    /// looked up: that table keeps every run ever made.
    /// </summary>
    /// <param name="command">The statement.</param>
    /// <param name="documents">Documents it reads.</param>
    /// <param name="pairs">Pairs "document, registry" it compares, or formulas that read a registry: a row and one seek (up to 3 pages) for each.</param>
    /// <param name="projects">Projects of the database: the month is looked up once in each (<c>RunsOfMonth</c>).</param>
    private async Task<List<string>> OverLimitAsync(CapturedCommand command, int documents, int pairs, int projects)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var operators = XDocument.Parse(await ActualPlanAsync(command)).Descendants(ns + "RelOp").ToList();
        _operators = OperatorsText(operators);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var sizes = (await db.Database.SqlQuery<IndexSize>($"""
                SELECT CONCAT('[', OBJECT_NAME(s.object_id), '].[', i.name, ']') AS Name, s.row_count AS [Rows], s.used_page_count AS Pages
                  FROM sys.dm_db_partition_stats AS s
                  JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
                """).ToListAsync())
            .GroupBy(s => s.Name).ToDictionary(g => g.Key, g => (Rows: g.Sum(s => s.Rows), Pages: g.Sum(s => s.Pages)));

        var over = new List<string>();
        foreach (var op in operators)
        {
            long Sum(params string[] names) => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                .Sum(t => names.Select(n => (string?)t.Attribute(n)).Where(v => v is not null).Select(v => long.Parse(v!, CultureInfo.InvariantCulture)).FirstOrDefault());
            var source = op.Elements().Elements(ns + "Object").FirstOrDefault();
            var name = source is null ? (string?)op.Attribute("PhysicalOp") : $"{(string?)source.Attribute("Table")}.{(string?)source.Attribute("Index")}";
            var once = name is null || name == "[CalculationRun].[PK_CalculationRun]" ? default : sizes.GetValueOrDefault(name);
            var spool = source is null && name!.EndsWith("Spool", StringComparison.Ordinal);
            var (rows, pages) = (Sum("ActualRowsRead", "ActualRows"), Sum("ActualLogicalReads"));
            var seeks = name == "[CalculationRun].[UX_CalculationRun_Current]" ? 3L * projects : 0;
            if ((source is not null || spool) && (rows > once.Rows + (5L * documents) + pairs || pages > once.Pages + (20L * documents) + (3L * pairs) + seeks))
            {
                over.Add($"{(string?)op.Attribute("NodeId")} {name}: rows {rows} of {once.Rows}, pages {pages} of {once.Pages}");
            }
        }

        Assert.Contains("[TableInstance]", _operators, StringComparison.Ordinal);
        return over;
    }

    private sealed record IndexSize(string Name, long Rows, long Pages);
}

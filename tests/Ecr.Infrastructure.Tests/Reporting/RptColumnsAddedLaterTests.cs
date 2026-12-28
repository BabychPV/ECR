using System.Data.Common;
using System.Xml.Linq;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// <c>rpt.fn_ColumnsAddedLater</c>: the columns of a table that another published version of the template does not have. It counts the versions with a
/// column in one reading; here its answer is compared with the rule said word for word, a search in each version for each column. So is the answer of
/// <c>rpt.fn_ColumnsAddedLaterOf</c>, which says the same for all tables of a template, or of all templates, at once.
/// </summary>
/// <remarks>Everything stands in a transaction that is rolled back: a published template left in the shared database would get views from other tests.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F60")]
public sealed class RptColumnsAddedLaterTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    /// <summary>The rule word for word, over all tables of a template.</summary>
    private const string WordForWord = """
        SELECT td.Id AS TableDefId, cd.Id AS ColumnDefId
          FROM cfg.TableDef AS td
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.WorkflowMode <> 1 AND tv.TemplateId = {0}
          JOIN cfg.ColumnDef AS cd ON cd.TableDefId = td.Id AND cd.IsDeleted = 0 AND cd.IsMonthColumn = 0
         WHERE EXISTS (SELECT 1 FROM cfg.TemplateVersion AS e
                        WHERE e.TemplateId = tv.TemplateId AND e.Id <> tv.Id AND e.Status IN (1, 2)
                          AND NOT EXISTS (SELECT 1 FROM cfg.SheetDef AS es
                                            JOIN cfg.TableDef AS et ON et.SheetDefId = es.Id AND et.Code = td.Code AND et.IsDeleted = 0
                                            JOIN cfg.ColumnDef AS ec ON ec.TableDefId = et.Id AND ec.Code = cd.Code AND ec.IsDeleted = 0
                                           WHERE es.TemplateVersionId = e.Id AND es.Code = sd.Code AND es.IsDeleted = 0))
        """;

    private const string OfTheFunction = """
        SELECT td.Id AS TableDefId, n.ColumnDefId
          FROM cfg.TableDef AS td
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.TemplateId = {0}
         CROSS APPLY rpt.fn_ColumnsAddedLater(td.Id) AS n
        """;

    private const string OfAllTables = "SELECT n.TableDefId, n.ColumnDefId FROM rpt.fn_ColumnsAddedLaterOf({0}) AS n";

    private const string OfAllTemplates = """
        SELECT n.TableDefId, n.ColumnDefId
          FROM rpt.fn_ColumnsAddedLaterOf(NULL) AS n
          JOIN cfg.TemplateVersion AS tv ON tv.Id = n.TemplateVersionId AND tv.TemplateId = {0}
        """;

    /// <summary>The body the function had before it counted: a search in each other version for each column.</summary>
    private const string SearchForEachColumn = """
         (@TableDefId int)
        RETURNS TABLE
        AS
        RETURN
        SELECT cd.Id AS ColumnDefId, cd.Code
          FROM cfg.TableDef AS td
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.WorkflowMode <> 1
          JOIN cfg.ColumnDef AS cd ON cd.TableDefId = td.Id AND cd.IsDeleted = 0 AND cd.IsMonthColumn = 0
         WHERE td.Id = @TableDefId
           AND EXISTS (SELECT 1 FROM cfg.TemplateVersion AS e
                        WHERE e.TemplateId = tv.TemplateId AND e.Id <> tv.Id AND e.Status IN (1, 2)
                          AND NOT EXISTS (SELECT 1 FROM cfg.SheetDef AS es
                                            JOIN cfg.TableDef AS et ON et.SheetDefId = es.Id AND et.Code = td.Code AND et.IsDeleted = 0
                                            JOIN cfg.ColumnDef AS ec ON ec.TableDefId = et.Id AND ec.Code = cd.Code AND ec.IsDeleted = 0
                                           WHERE es.TemplateVersionId = e.Id AND es.Code = sd.Code AND es.IsDeleted = 0));
        """;

    /// <summary>A column missing in one of the versions is found; a deleted one counts as missing; a draft is not asked; a month never comes.</summary>
    [Fact]
    public async Task A_column_that_one_published_version_does_not_have_is_found()
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var template = await TemplateAsync(db, "A");

        var first = await VersionAsync(db, template, "1.0.0.0", published: true, sheet: "S", "COMMON", "NOT_IN_SECOND", "ONLY_FIRST", "GONE_IN_SECOND", "NOT_IN_DRAFT", "CASED", "#MONTH", "-GONE_HERE");
        var second = await VersionAsync(db, template, "2.0.0.0", published: true, sheet: "S", "COMMON", "-GONE_IN_SECOND", "NOT_IN_DRAFT", "cased", "ONLY_SECOND");
        var third = await VersionAsync(db, template, "3.0.0.0", published: true, sheet: "S", "COMMON", "NOT_IN_SECOND", "GONE_IN_SECOND", "NOT_IN_DRAFT", "CASED");
        var draft = await VersionAsync(db, template, "4.0.0.0", published: false, sheet: "S", "COMMON");
        // An older version is still one a document can be approved on.
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 2 WHERE TemplateId = {template} AND Version = N'3.0.0.0'");

        Assert.Equal("GONE_IN_SECOND,NOT_IN_SECOND,ONLY_FIRST", await FoundAsync(db, first));
        Assert.Equal("ONLY_SECOND", await FoundAsync(db, second));
        Assert.Equal("GONE_IN_SECOND,NOT_IN_SECOND", await FoundAsync(db, third));
        Assert.Equal("", await FoundAsync(db, draft));
        await ExpectWordForWordAsync(db, template);
    }

    /// <summary>One version alone has no such column; beside a version without the sheet all its columns are such; without the workflow nothing is asked.</summary>
    [Fact]
    public async Task One_version_a_missing_sheet_and_a_template_without_approvals()
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var template = await TemplateAsync(db, "B");
        var first = await VersionAsync(db, template, "1.0.0.0", published: true, sheet: "S", "ONE", "TWO");
        Assert.Equal("", await FoundAsync(db, first));
        await ExpectWordForWordAsync(db, template);

        await VersionAsync(db, template, "2.0.0.0", published: true, sheet: "OTHER", "ONE", "TWO");
        Assert.Equal("ONE,TWO", await FoundAsync(db, first));
        await ExpectWordForWordAsync(db, template);

        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET WorkflowMode = 1 WHERE TemplateId = {template} AND Version = N'1.0.0.0'");
        Assert.Equal("", await FoundAsync(db, first));
        await ExpectWordForWordAsync(db, template);
    }

    /// <summary>
    /// A deleted sheet or table does not count as having the column, in another version and in its own; two sheets with the same table code are two
    /// tables; a column of another template counts for nothing.
    /// </summary>
    [Fact]
    public async Task A_deleted_table_or_sheet_a_second_sheet_and_another_template()
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var other = await TemplateAsync(db, "E");
        await VersionAsync(db, other, "1.0.0.0", published: true, sheet: "S", "ONE");
        await VersionAsync(db, other, "2.0.0.0", published: true, sheet: "S", "ONE", "TWO");

        var template = await TemplateAsync(db, "D");
        var first = await VersionAsync(db, template, "1.0.0.0", published: true, sheet: "S", "ONE", "TWO");
        // The second version has the column after all, but in a table of another sheet.
        var second = await VersionAsync(db, template, "2.0.0.0", published: false, sheet: "S", "ONE");
        var sheet = new SheetDef(await VersionOfAsync(db, second), EcrCode.Create("S2"), Name("sheet"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create("TWO"), Name("column"), 1, CellDataType.Decimal));
        await db.SaveChangesAsync();
        await PublishAsync(db, second);
        Assert.Equal("TWO", await FoundAsync(db, first));
        Assert.Equal("TWO", await FoundAsync(db, table.Id));
        await ExpectWordForWordAsync(db, template);

        foreach (var whole in new[] { false, true })
        {
            var deleted = await TemplateAsync(db, whole ? "G" : "H");
            var kept = await VersionAsync(db, deleted, "1.0.0.0", published: true, sheet: "S", "ONE", "TWO");
            var without = await VersionAsync(db, deleted, "2.0.0.0", published: false, sheet: "S", "ONE", "TWO", "THREE");
            await (whole
                ? db.Database.ExecuteSqlAsync($"UPDATE cfg.SheetDef SET IsDeleted = 1 WHERE Id = (SELECT td.SheetDefId FROM cfg.TableDef AS td WHERE td.Id = {without})")
                : db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET IsDeleted = 1 WHERE Id = {without}"));
            await PublishAsync(db, without);
            Assert.Equal("ONE,TWO", await FoundAsync(db, kept));
            Assert.Equal("THREE", await FoundAsync(db, without));
            await ExpectWordForWordAsync(db, deleted);
        }

        await ExpectWordForWordAsync(db, other);
    }

    /// <summary>
    /// The fingerprint of the views asks for the columns of all tables at once. Asked table by table, each table reads all versions, so a version costs
    /// the more the more versions there are; on a base with 26 of them that was a minute for each pass. Here a further version costs as much among
    /// thirty-six as among four; asked table by table it cost about three times as much: 414,000 pages in all, 55,000 now.
    /// </summary>
    [Fact]
    public async Task A_further_version_costs_the_fingerprint_no_more_among_many_versions()
    {
        const int few = 4;
        const int many = 36;
        const string fingerprint = "SELECT f.Id AS TableDefId, 0 AS ColumnDefId FROM rpt.fn_ViewsFingerprintOf(0) AS f WHERE f.Id = {0} AND f.Fingerprint = ''";

        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var template = await TemplateAsync(db, "F");
        var pages = new List<long>();
        foreach (var versions in new[] { 0, few, many })
        {
            for (var v = await db.TemplateVersions.CountAsync(x => x.TemplateId == template) + 1; v <= versions; v++)
            {
                await WideVersionAsync(db, template, $"{v}.0.0.0", tables: 40, columns: 12);
            }

            pages.Add(await PagesAsync(db, fingerprint, template));
        }

        var early = (double)(pages[1] - pages[0]) / few;
        var late = (double)(pages[2] - pages[1]) / (many - few);
        var asked = $"Pages with 0, {few} and {many} versions: {string.Join(", ", pages)}; a further version costs {early:F0}, later {late:F0}";
        output.WriteLine(asked);
        Assert.True(early > 0 && late <= 2 * early, asked);
    }

    /// <summary>Who goes through many tables does not ask for each of them: the two generators, and the fingerprint they begin with.</summary>
    [Theory]
    [InlineData("rpt.fn_ViewsFingerprintOf")]
    [InlineData("rpt.usp_GenerateTemplateViews")]
    [InlineData("rpt.usp_GenerateStableViews")]
    public async Task Nobody_who_goes_through_many_tables_asks_for_each(string module)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var body = await BodyAsync(db, transaction, module);
        Assert.Contains("rpt.fn_ColumnsAddedLaterOf(", body, StringComparison.Ordinal);
        Assert.DoesNotContain("rpt.fn_ColumnsAddedLater(", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// The versions are read once for a table, not once for each of its columns: twelve versions with 45 columns cost little more than with five. The
    /// same rows show what a search for each column costs: the rule word for word, run as such searches; the function has to grow by less than half of that.
    /// Not by a number of pages: where other templates have many columns, the server finds each column by an index and then reads its row, two or three
    /// pages for a column of a version instead of a part of one, and that is still once for each.
    /// </summary>
    [Fact]
    public async Task The_price_does_not_grow_with_a_search_for_each_column()
    {
        const int versions = 12;
        const int few = 5;
        const int many = 45;

        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var narrow = await TemplateAsync(db, "N");
        var wide = await TemplateAsync(db, "W");
        for (var v = 1; v <= versions; v++)
        {
            // Every version has all columns, so that a search has to go through all of them.
            await VersionAsync(db, narrow, $"{v}.0.0.0", published: true, sheet: "S", [.. Enumerable.Range(1, few).Select(i => $"C{i}")]);
            await VersionAsync(db, wide, $"{v}.0.0.0", published: true, sheet: "S", [.. Enumerable.Range(1, many).Select(i => $"C{i}")]);
        }

        var function = await PagesAsync(db, OfTheFunction, wide) - await PagesAsync(db, OfTheFunction, narrow);
        var searches = await PagesAsync(db, WordForWord + " OPTION (LOOP JOIN)", wide) - await PagesAsync(db, WordForWord + " OPTION (LOOP JOIN)", narrow);

        Console.WriteLine($"{many - few} columns more: {function} pages, a search for each of them {searches}");

        // A search is at least a page: each column added is sought in each other version, for the table of each version.
        const int least = versions * (versions - 1) * (many - few);
        Assert.True(searches >= least, $"The rows do not show a search for each column: it costs {searches} pages more, at least {least} were expected");
        Assert.True(function * 2 < searches, $"{many - few} columns more cost {function} pages, a search for each of them {searches}: not even half of it saved");
    }

    /// <summary>
    /// The server never has to ask "is this column missing in that version" for each pair of the two (an anti semi join in the plan). For a small template
    /// it answers that cheaply, by a hash, so pages do not tell the two texts apart; for 27 versions it searched, and that was half of the time of the
    /// generation. So the plan is judged. The same judge looks at the former body, made here as a function of its own: it has to find the question there.
    /// </summary>
    [Fact]
    public async Task The_plan_does_not_ask_for_each_column_in_each_version()
    {
        const int versions = 12;
        const int columns = 45;

        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var template = await TemplateAsync(db, "P");
        for (var v = 1; v <= versions; v++)
        {
            await VersionAsync(db, template, $"{v}.0.0.0", published: true, sheet: "S", [.. Enumerable.Range(1, columns).Select(i => $"C{i}")]);
        }

        const string function = "rpt.fn_ColumnsAddedLater";
        var former = $"dbo.fn_FormerColumnsAddedLater_{_tag}";
        await using (var create = Command(db, transaction, $"CREATE FUNCTION {former}{SearchForEachColumn}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        var ofTheFormer = OfTheFunction.Replace(function, former, StringComparison.Ordinal);
        var installed = await BodyAsync(db, transaction, function);
        output.WriteLine($"pages: {await PagesAsync(db, OfTheFunction, template)}, with the former body {await PagesAsync(db, ofTheFormer, template)}");
        output.WriteLine($"installed in {db.Database.GetDbConnection().Database}: {installed}");

        Assert.Contains("NOT EXISTS", await BodyAsync(db, transaction, former), StringComparison.Ordinal);
        Assert.True(await QuestionsAsync(db, transaction, ofTheFormer, template) > 0, "The judge does not see the question in the former body");
        var questions = await QuestionsAsync(db, transaction, OfTheFunction, template);
        Assert.True(questions == 0, $"The plan asks {questions} time(s) for each column in each version; the function installed is: {installed}");
    }

    /// <summary>How many anti semi joins the actual plan has.</summary>
    private static async Task<int> QuestionsAsync(EcrDbContext db, IDbContextTransaction transaction, string query, int templateId)
    {
        await using var command = Command(db, transaction, $"SET STATISTICS XML ON; {query.Replace("{0}", "@template", StringComparison.Ordinal)}; SET STATISTICS XML OFF;");
        var template = command.CreateParameter();
        template.ParameterName = "@template";
        template.Value = templateId;
        command.Parameters.Add(template);
        XDocument? plan = null;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    plan = XDocument.Parse(text);
                }
            }
        }
        while (await reader.NextResultAsync());

        Assert.NotNull(plan);
        var steps = plan.Descendants().Where(e => e.Name.LocalName == "RelOp").ToList();
        Assert.NotEmpty(steps);
        return steps.Count(e => ((string?)e.Attribute("LogicalOp") ?? "").Contains("Anti Semi", StringComparison.Ordinal));
    }

    /// <summary>The text of a function as the database has it.</summary>
    private static async Task<string> BodyAsync(EcrDbContext db, IDbContextTransaction transaction, string function)
    {
        await using var command = Command(db, transaction, $"SELECT m.definition FROM sys.sql_modules AS m WHERE m.object_id = OBJECT_ID(N'{function}')");
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }

    private static DbCommand Command(EcrDbContext db, IDbContextTransaction transaction, string text)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandTimeout = 120;
        command.CommandText = text;
        return command;
    }

    /// <summary>Pages the session reads for a query that finds nothing; the first run is left out, it makes the plan and the statistics.</summary>
    private static async Task<long> PagesAsync(EcrDbContext db, string query, int templateId)
    {
        var least = long.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var before = await SessionPagesAsync(db);
            Assert.Empty(await db.Database.SqlQueryRaw<Found>(query, templateId).ToListAsync());
            var pages = await SessionPagesAsync(db) - before;
            least = run == 0 ? least : Math.Min(least, pages);
        }

        return least;
    }

    private static async Task<long> SessionPagesAsync(EcrDbContext db)
        => (await db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").ToListAsync()).Single();

    /// <summary>The found columns by name; <c>CASED</c> is left to the comparison word for word: whether capitals differ is the database's to say.</summary>
    private static async Task<string> FoundAsync(EcrDbContext db, int tableId)
    {
        var codes = await db.Database.SqlQuery<string>($"SELECT Code AS Value FROM rpt.fn_ColumnsAddedLater({tableId})").ToListAsync();
        return string.Join(',', codes.Where(c => !c.Equals("CASED", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal));
    }

    private static async Task ExpectWordForWordAsync(EcrDbContext db, int templateId)
    {
        var expected = await db.Database.SqlQueryRaw<Found>(WordForWord, templateId).ToListAsync();
        foreach (var question in new[] { OfTheFunction, OfAllTables, OfAllTemplates })
        {
            var actual = await db.Database.SqlQueryRaw<Found>(question, templateId).ToListAsync();
            Assert.Equal(expected.OrderBy(f => f.TableDefId).ThenBy(f => f.ColumnDefId), actual.OrderBy(f => f.TableDefId).ThenBy(f => f.ColumnDefId));
        }
    }

    private async Task<int> TemplateAsync(EcrDbContext db, string code)
    {
        var template = new Template(EcrCode.Create($"LATE{code}{_tag}"), Name("template"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        return template.Id;
    }

    /// <summary>A version with one table; its Id is returned. <c>#</c> before a code makes a column of a month, <c>-</c> a deleted one.</summary>
    private static async Task<int> VersionAsync(EcrDbContext db, int templateId, string number, bool published, string sheet, params string[] columns)
    {
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheetDef = new SheetDef(version.Id, EcrCode.Create(sheet), Name("sheet"), 1);
        db.SheetDefs.Add(sheetDef);
        await db.SaveChangesAsync();
        var table = new TableDef(sheetDef.Id, EcrCode.Create("T"), Name("table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        db.ColumnDefs.AddRange(columns.Select((code, i) => new ColumnDef(table.Id, EcrCode.Create(code.TrimStart('#', '-')), Name(code), i + 1, CellDataType.Decimal)));
        await db.SaveChangesAsync();
        // Before the publishing: the columns of a published version do not change any more.
        foreach (var month in columns.Where(c => c.StartsWith('#')).Select(c => c[1..]))
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = 1 WHERE TableDefId = {table.Id} AND Code = {month}");
        }

        foreach (var gone in columns.Where(c => c.StartsWith('-')).Select(c => c[1..]))
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE TableDefId = {table.Id} AND Code = {gone}");
        }

        if (published)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1 WHERE Id = {version.Id}");
        }

        return table.Id;
    }

    private static Task<int> VersionOfAsync(EcrDbContext db, int tableId)
        => (from t in db.TableDefs join s in db.SheetDefs on t.SheetDefId equals s.Id where t.Id == tableId select s.TemplateVersionId).SingleAsync();

    private static async Task PublishAsync(EcrDbContext db, int tableId)
    {
        var version = await VersionOfAsync(db, tableId);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1 WHERE Id = {version}");
    }

    /// <summary>A published version with many tables, all with the same columns as in every other version.</summary>
    private static async Task WideVersionAsync(EcrDbContext db, int templateId, string number, int tables, int columns)
    {
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var all = Enumerable.Range(1, tables).Select(t => new TableDef(sheet.Id, EcrCode.Create($"T{t}"), Name("table"), t, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed)).ToList();
        db.TableDefs.AddRange(all);
        await db.SaveChangesAsync();
        db.ColumnDefs.AddRange(all.SelectMany(t => Enumerable.Range(1, columns).Select(c => new ColumnDef(t.Id, EcrCode.Create($"C{c}"), Name("column"), c, CellDataType.Decimal))));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1 WHERE Id = {version.Id}");
    }

    private static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

    private sealed record Found(int TableDefId, int ColumnDefId);
}

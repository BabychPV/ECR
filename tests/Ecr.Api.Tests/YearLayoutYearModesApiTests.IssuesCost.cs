// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.IssuesCost.cs
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The issues panel of a year whose rows have reasons: a row refused by the category rule of its methodology and a row no rule fits.
/// What a month and what a sheet cost, and that the answer of the year is the answer of its months.
/// </summary>
public sealed partial class YearLayoutYearModesApiTests
{
    /// <summary>
    /// Commands of a year answer for more months and for more sheets. Every sheet has a table with a methodology of its own, which
    /// takes a formula from a library, so a statement per methodology shows as a growth with the sheets.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "year-issues-cost")]
    public async Task Commands_of_a_year_with_reasons_depend_neither_on_months_nor_on_sheets()
    {
        var one = await ReasonCommandsAsync(months: 1, sheets: 1).ConfigureAwait(true);
        var two = await ReasonCommandsAsync(months: 2, sheets: 1).ConfigureAwait(true);
        var twelve = await ReasonCommandsAsync(months: 12, sheets: 1).ConfigureAwait(true);
        var fourteen = await ReasonCommandsAsync(months: 12, sheets: 14).ConfigureAwait(true);
        var numbers = $"1 month {one}, 2 months {two}, 12 months {twelve}, 12 months of 14 sheets {fourteen}";
        output.WriteLine($"SQL commands of the issues of a year: {numbers}");

        // January holds the columns of the whole year itself; any other month asks once more where they are and what they hold.
        Assert.True(twelve <= one + 3 && twelve <= two && fourteen <= twelve, numbers);
    }

    /// <summary>
    /// Pages of the same request, by table, before and after the project gets many other documents with runs and issues of their own.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "year-issues-cost")]
    public async Task Other_documents_beside_cost_the_issues_of_a_year_no_walk_per_month()
    {
        // 12,000 runs of others are at least 45 pages in the narrowest index: one walk through them fits, one per month (540) does not.
        const long Allowed = 300;
        var s = await ArrangeReasonsAsync(months: 12, sheets: 2).ConfigureAwait(true);
        try
        {
            using var app = CreateApp(RequestCommands.TemplateWindow);
            using var client = await SignInAsync(app, await AddUserAsync(s.Of, Jan, Jan + 11).ConfigureAwait(true)).ConfigureAwait(true);
            var url = $"/api/v1/documents/{s.Of.Doc.DocumentId}/calculation-issues?periodKey={Jan}&year=true";
            await GetJsonAsync(app, client, url).ConfigureAwait(true);

            var alone = await ReadsAsync(client, url).ConfigureAwait(true);
            await AddNeighboursAsync(s.Of, documents: 1000).ConfigureAwait(true);
            var among = await ReadsAsync(client, url).ConfigureAwait(true);

            var numbers = $"alone: {PagedOpenLoadKit.FormatReads(alone)}\namong 1000 other documents: {PagedOpenLoadKit.FormatReads(among)}";
            output.WriteLine(numbers);
            Assert.All(among, table => Assert.True(table.Value - alone.GetValueOrDefault(table.Key) <= Allowed, $"{table.Key} grew\n{numbers}"));
        }
        finally
        {
            await RemoveNeighboursAsync(s.Of).ConfigureAwait(true);
            await CleanupAsync(s.Of).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The items and the hints of the year are, to the byte, those of its months asked one by one: the methodology effective in the month,
    /// the value of a month column from the month that owns it, a calculated value of the month's own before it; a column that only its
    /// owner month computes; the rows of a sheet copy, which has values of its own in every month.
    /// </summary>
    /// <remarks>
    /// Not red on the code before the repair: it holds the old answer. MUTATIONS of <c>CalculationIssueHints.ValueInMonth</c>, each red:
    /// the opened month instead of the owner for a column the owner computes; a calculated cell without a value hiding the entered one. The
    /// months of an archived year: <see cref="ArchivedYearOwnerMonthApiTests"/>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "year-issues-cost")]
    public async Task Issues_of_a_year_are_those_of_its_months_to_the_byte()
    {
        var s = await ArrangeReasonsAsync(months: 12, sheets: 3).ConfigureAwait(true);
        try
        {
            var april = await AddMonthRuleAsync(s).ConfigureAwait(true);
            var copyId = await AddSheetCopyAsync(s, s.Tables[2]).ConfigureAwait(true);

            using var app = CreateApp(RequestCommands.TemplateWindow);
            using var client = await SignInAsync(app, await AddUserAsync(s.Of, Jan, Jan + 11).ConfigureAwait(true)).ConfigureAwait(true);
            var (year, items) = await YearOfMonthsAsync(app, client, s, string.Empty, tables: 3).ConfigureAwait(true);

            // The comparison is about something: a refused row names its empty column, a row shows its value.
            Assert.Contains(items, i => i.Contains($"\"code\":\"{s.Tables[0].EmptyColumn}\"", StringComparison.Ordinal));
            Assert.Contains(items, i => i.Contains("\"currentValues\":[\"other\"]", StringComparison.Ordinal));

            // March owns its column: its number is in every month, except in June, which holds a calculated one of its own.
            Assert.Equal([7m, 7m, 7m, 7m, 7m, 8m, 7m, 7m, 7m, 7m, 7m, 7m], ShownIn(year, s.Tables[2]));

            // Only April computes its column: its number is in every month, whatever stands in the others.
            Assert.Equal(Enumerable.Repeat((decimal?)april, 12), ShownIn(year, s.Tables[1]));

            // The copy shows what it holds itself, never the original and never another month.
            var (copy, _) = await YearOfMonthsAsync(app, client, s, $"&sheetCopyId={copyId}", tables: 1).ConfigureAwait(true);
            Assert.Equal([null, null, 21m, null, null, 22m, null, null, null, null, null, null], ShownIn(copy, s.Tables[2]));
        }
        finally
        {
            await CleanupAsync(s.Of).ConfigureAwait(true);
        }
    }

    /// <summary>The answer of the year, compared to the byte with the answers of its months, and its items.</summary>
    /// <param name="app">Application.</param>
    /// <param name="client">Signed in.</param>
    /// <param name="s">The year document.</param>
    /// <param name="query">The rest of the address: the sheet copy, or nothing.</param>
    /// <param name="tables">Tables with a hint; each has two issues in every month.</param>
    private static async Task<(JsonElement Year, List<string> Items)> YearOfMonthsAsync(
        EcrApiFactory app, HttpClient client, ReasonWorld s, string query, int tables)
    {
        var url = $"/api/v1/documents/{s.Of.Doc.DocumentId}/calculation-issues?periodKey=";
        var year = await GetJsonAsync(app, client, $"{url}{Jan}&year=true{query}").ConfigureAwait(false);

        var items = new List<string>();
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var month = 0; month < 12; month++)
        {
            var single = await GetJsonAsync(app, client, $"{url}{Jan + month}{query}").ConfigureAwait(false);
            items.AddRange(single.GetProperty("items").EnumerateArray().Select(i => i.GetRawText()));
            foreach (var hint in single.GetProperty("tables").EnumerateArray())
            {
                hints.TryAdd(hint.GetProperty("tableCode").GetString()!, hint.GetRawText());
            }
        }

        Assert.Equal(items, year.GetProperty("items").EnumerateArray().Select(i => i.GetRawText()));
        Assert.Equal(hints.Values, year.GetProperty("tables").EnumerateArray().Select(t => t.GetRawText()));
        Assert.Equal(tables, hints.Count);
        Assert.Equal(12 * tables * 2, items.Count);
        return (year, items);
    }

    /// <summary>The number shown for the row without a rule, month by month; <c>null</c> - none.</summary>
    private static List<decimal?> ShownIn(JsonElement year, ReasonTable table)
        =>
        [
            .. year.GetProperty("items").EnumerateArray()
                .Where(i => i.GetProperty("tableCode").GetString() == table.Code
                            && i.GetProperty("kind").GetString() == CalculationIssue.NoMatchingRuleKind)
                .Select(i => i.GetProperty("currentValues")[0].GetString()!)
                .Select(text => text.Length == 0 ? (decimal?)null : decimal.Parse(text, CultureInfo.InvariantCulture)),
        ];

    /// <param name="Of">The year document.</param>
    /// <param name="Tables">Its tables, one per sheet.</param>
    private sealed record ReasonWorld(Scenario Of, IReadOnlyList<ReasonTable> Tables);

    /// <param name="Doc">The table with its columns.</param>
    /// <param name="Code">Code of the table.</param>
    /// <param name="RowKey">Its only row.</param>
    /// <param name="EmptyColumn">The column the category rule needs.</param>
    /// <param name="Rows">The row by month.</param>
    private sealed record ReasonTable(TestDocument Doc, string Code, string RowKey, string EmptyColumn, Dictionary<int, long> Rows);

    private async Task<int> ReasonCommandsAsync(int months, int sheets)
    {
        var s = await ArrangeReasonsAsync(months, sheets).ConfigureAwait(false);
        try
        {
            using var app = CreateApp(RequestCommands.TemplateWindow);
            using var client = await SignInAsync(app, await AddUserAsync(s.Of, Jan, Jan + 11).ConfigureAwait(false)).ConfigureAwait(false);
            var url = $"/api/v1/documents/{s.Of.Doc.DocumentId}/calculation-issues?periodKey={Jan}&year=true";
            await GetJsonAsync(app, client, url).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
            var (commands, body) = await RequestCommands.OfAsync(client, request, HttpStatusCode.OK, () => app.ErrorsText).ConfigureAwait(false);
            using (body)
            {
                Assert.Equal(2 * months * sheets, body.RootElement.GetProperty("items").GetArrayLength());
                Assert.Equal(sheets, body.RootElement.GetProperty("tables").GetArrayLength());
            }

            return commands.Total;
        }
        finally
        {
            await CleanupAsync(s.Of).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The year document with a table on each of <paramref name="sheets"/> sheets and, in each of the first <paramref name="months"/>
    /// months, two issues per table: refused by the category rule, and without a rule.
    /// </summary>
    private async Task<ReasonWorld> ArrangeReasonsAsync(int months, int sheets)
    {
        var s = await ArrangeAsync().ConfigureAwait(false);
        var tables = new List<ReasonTable>();
        var methodologies = new List<int>();
        for (var sheet = 0; sheet < sheets; sheet++)
        {
            var doc = sheet == 0 ? s.Doc : await AddSheetWithTableAsync(s, sheet).ConfigureAwait(false);
            for (var period = Jan + 1; period < Jan + 12; period++)
            {
                if (sheet > 0 || period != Nov)
                {
                    await s.Builder.AddPeriodInstanceAsync(doc, new PeriodKey(period)).ConfigureAwait(false);
                }
            }

            var table = await DescribeAsync(s, doc).ConfigureAwait(false);
            tables.Add(table);
            await AddCellAsync(s, table, Jan, doc.ColumnDefIds[0], "other", null).ConfigureAwait(false);
            methodologies.Add(await AddMethodologyAsync(s, table).ConfigureAwait(false));
        }

        await using var db = s.Builder.CreateContext();
        for (var month = 0; month < months; month++)
        {
            var run = new CalculationRun(s.Doc.ProjectId, Jan + month, triggeredByUserId: null, Now, s.Doc.DocumentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync().ConfigureAwait(false);
            for (var i = 0; i < tables.Count; i++)
            {
                var (tableDefId, rowKey) = (tables[i].Doc.TableDefId, tables[i].RowKey);
                db.CalculationIssues.Add(new CalculationIssue(
                    s.Doc.DocumentId, Jan + month, tableDefId, null, rowKey, 1, methodologies[i], run.Id, Now,
                    CalculationIssue.CategoryRuleRejectedKind));
                db.CalculationIssues.Add(new CalculationIssue(
                    s.Doc.DocumentId, Jan + month, tableDefId, null, rowKey, 2, methodologies[i], run.Id, Now)); // the order goes by the number
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return new ReasonWorld(s, tables);
    }

    private static async Task<TestDocument> AddSheetWithTableAsync(Scenario s, int number)
    {
        int sheetId;
        await using (var db = s.Builder.CreateContext())
        {
            var sheet = new SheetDef(
                s.Doc.TemplateVersionId, EcrCode.Create($"SHEETR{number}_{s.Doc.SheetDefId}"), English($"Sheet {number}"), number + 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, sheet.Id));
            await db.SaveChangesAsync().ConfigureAwait(false);
            sheetId = sheet.Id;
        }

        return await s.Builder.AddTableAsync(
            s.Doc with { SheetDefId = sheetId }, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: 2, rowCount: 1).ConfigureAwait(false);
    }

    private static async Task<ReasonTable> DescribeAsync(Scenario s, TestDocument doc)
    {
        await using var db = s.Builder.CreateContext();
        var code = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var emptyColumn = await db.ColumnDefs.Where(c => c.Id == doc.ColumnDefIds[1]).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        var rows = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == doc.DocumentId && i.TableDefId == doc.TableDefId
                join r in db.TableRows.AsNoTracking()
                    on new { Period = i.PeriodKeyValue, Instance = i.Id } equals new { Period = r.PeriodKeyValue, Instance = r.TableInstanceId }
                select new { r.PeriodKeyValue, r.Id, r.RowKeyValue })
            .ToListAsync().ConfigureAwait(false);
        return new ReasonTable(doc, code, rows[0].RowKeyValue, emptyColumn, rows.ToDictionary(r => r.PeriodKeyValue, r => r.Id));
    }

    /// <summary>
    /// A methodology of the table: one rule by its first column, a category rule that leads through its own formula to one of a library,
    /// and a result in the last month column.
    /// </summary>
    private static async Task<int> AddMethodologyAsync(Scenario s, ReasonTable table)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = s.Builder.CreateContext();
        var first = await db.ColumnDefs.Where(c => c.Id == table.Doc.ColumnDefIds[0]).Select(c => c.Code).SingleAsync().ConfigureAwait(false);

        var library = await AddVersionAsync(db, "RL" + tag, MethodologyKind.Library, (_, versionId) =>
            db.MethodologyFormulas.Add(new MethodologyFormula(versionId, EcrCode.Create("SHARED"), $"@{first} * 1"))).ConfigureAwait(false);
        var methodologyId = await AddVersionAsync(db, "RM" + tag, MethodologyKind.DataDriven, (version, versionId) =>
        {
            db.MethodologyFormulas.Add(new MethodologyFormula(versionId, EcrCode.Create("CATEGORY"), $"@{table.EmptyColumn} + !SHARED"));
            db.MethodologyCategoryRules.Add(version.SetCategoryRule(null, "!CATEGORY", Now));
            db.MethodologyRules.Add(version.AddRule(EcrCode.Create("FUEL"), RuleOn(table.Doc.ColumnDefIds[0], "fuel"), 10));
            db.MethodologyImports.Add(new MethodologyImport(versionId, library, version.MethodologyId));
        }).ConfigureAwait(false);

        db.CalculationBindings.Add(new CalculationBinding(
            table.Doc.TableDefId, table.Doc.ColumnDefIds[^1], methodologyId, "OUT", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return methodologyId;
    }

    /// <summary>The methodology with its only version, published for every year of the tests.</summary>
    private static async Task<int> AddVersionAsync(
        EcrDbContext db, string code, MethodologyKind kind, Action<MethodologyVersion, int> compose)
    {
        var methodology = new Methodology(EcrCode.Create(code), English(code));
        methodology.SetKind(kind);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        compose(version, version.Id);
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "issues of a year", new DateOnly(2026, 1, 1), testsPassed: true, Now);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return methodology.Id;
    }

    /// <summary>
    /// The rule of the third table goes by the column of March, which four months hold differently; the rule of the second one by the column
    /// of April, which a formula computes. The number of April comes back.
    /// </summary>
    private static async Task<decimal> AddMonthRuleAsync(ReasonWorld s)
    {
        const decimal number = 11m;
        var (table, computed) = (s.Tables[2], s.Tables[1]);
        var (march, april) = (table.Doc.MonthColumnDefIds[2], computed.Doc.MonthColumnDefIds[3]);
        await RuleByAsync(s, table, march).ConfigureAwait(false);
        await RuleByAsync(s, computed, april).ConfigureAwait(false);
        await using (var db = s.Of.Builder.CreateContext())
        {
            await db.ColumnDefs.Where(c => c.Id == april)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.DataType, CellDataType.Formula)).ConfigureAwait(false);
        }

        await AddCellAsync(s.Of, computed, Jan + 3, april, null, number, calculated: true).ConfigureAwait(false);
        await AddCellAsync(s.Of, computed, Jan + 4, april, null, 13m).ConfigureAwait(false);                      // an old entered copy
        await AddCellAsync(s.Of, computed, Jan + 5, april, null, 12m, calculated: true).ConfigureAwait(false);    // an old calculated copy

        await AddCellAsync(s.Of, table, Jan + 2, march, null, 7m).ConfigureAwait(false);
        await AddCellAsync(s.Of, table, Jan + 4, march, null, 9m).ConfigureAwait(false);                          // an old entered copy
        await AddCellAsync(s.Of, table, Jan + 5, march, null, 8m, calculated: true).ConfigureAwait(false);        // calculated here
        await AddCellAsync(s.Of, table, Jan + 6, march, null, null, calculated: true).ConfigureAwait(false);      // calculated, no value
        return number;
    }

    /// <summary>The only rule of the table's methodology goes by this column.</summary>
    private static async Task RuleByAsync(ReasonWorld s, ReasonTable table, int columnDefId)
    {
        await using var db = s.Of.Builder.CreateContext();
        var versionId = await (
                from b in db.CalculationBindings
                where b.TableDefId == table.Doc.TableDefId
                join v in db.MethodologyVersions on b.MethodologyId equals v.MethodologyId
                select v.Id)
            .SingleAsync().ConfigureAwait(false);
        var json = RuleOn(columnDefId, "5");
        await db.MethodologyRules.Where(r => r.MethodologyVersionId == versionId)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.MatchJson, json)).ConfigureAwait(false);
    }

    /// <summary>
    /// A copy of the table's sheet with the same row in every month and the same two issues. March and June hold a number in the column of
    /// March. The id of the copy comes back.
    /// </summary>
    private async Task<long> AddSheetCopyAsync(ReasonWorld s, ReasonTable table)
    {
        var (documentId, tableDefId) = (table.Doc.DocumentId, table.Doc.TableDefId);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 12, CancellationToken.None).ConfigureAwait(false);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", 12, CancellationToken.None).ConfigureAwait(false);
        var rows = new Dictionary<int, long>();
        long copyId;
        await using (var db = s.Of.Builder.CreateContext())
        {
            var original = await db.DocumentSheets
                .SingleAsync(x => x.DocumentId == documentId && x.SheetDefId == table.Doc.SheetDefId).ConfigureAwait(false);
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync().ConfigureAwait(false);
            copyId = copy.Id;

            var methodologyId = await db.CalculationBindings.Where(b => b.TableDefId == tableDefId).Select(b => b.MethodologyId)
                .SingleAsync().ConfigureAwait(false);
            var runs = await db.CalculationRuns.Where(r => r.DocumentId == documentId && r.PeriodKey != null)
                .ToDictionaryAsync(r => r.PeriodKey!.Value, r => r.Id).ConfigureAwait(false);
            for (var month = 0; month < 12; month++)
            {
                var period = Jan + month;
                rows.Add(period, firstRow + month);
                db.TableInstances.Add(new TableInstance(new PeriodKey(period), firstInstance + month, documentId, tableDefId, Now, copyId));
                db.TableRows.Add(new TableRow(
                    new PeriodKey(period), firstRow + month, firstInstance + month, RowKey.Create(table.RowKey), 1, Now));
                db.CalculationIssues.Add(new CalculationIssue(
                    documentId, period, tableDefId, copyId, table.RowKey, 1, methodologyId, runs[period], Now,
                    CalculationIssue.CategoryRuleRejectedKind));
                db.CalculationIssues.Add(new CalculationIssue(
                    documentId, period, tableDefId, copyId, table.RowKey, 2, methodologyId, runs[period], Now));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var march = table.Doc.MonthColumnDefIds[2];
        var own = table with { Rows = rows };
        await AddCellAsync(s.Of, own, Jan + 2, march, null, 21m).ConfigureAwait(false);
        await AddCellAsync(s.Of, own, Jan + 5, march, null, 22m, calculated: true).ConfigureAwait(false);
        return copyId;
    }

    private static async Task AddCellAsync(
        Scenario s, ReasonTable table, int period, int columnDefId, string? text, decimal? number, bool calculated = false)
    {
        var empty = text is null && number is null;
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {table.Rows[period]}, {columnDefId}, {table.Doc.TableDefId}, {text}, {number}, {calculated}, {empty})
            """).ConfigureAwait(false);
    }

    /// <summary>Other documents of the project: in every month a current run and an issue of the same table.</summary>
    private static async Task AddNeighboursAsync(Scenario s, int documents)
    {
        await using var db = s.Builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(N'BESIDE', FORMAT(n.i, N'0000'), N'_', d.Id), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({documents}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             WHERE d.Id = {s.Doc.DocumentId};

            INSERT calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, p.PeriodKey, d.Id, {CalculationRun.CurrentStatus}, d.CreatedAt, d.CreatedAt
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             WHERE d.ProjectId = {s.Doc.ProjectId} AND d.BusinessKey LIKE N'BESIDE%';

            INSERT calc.CalculationIssue (DocumentId, PeriodKey, TableDefId, RowKey, RowNumber, Kind, CalculationRunId, DetectedAt)
            SELECT r.DocumentId, r.PeriodKey, {s.Doc.TableDefId}, {s.RowKey}, 1, {CalculationIssue.CategoryRuleRejectedKind}, r.Id, r.StartedAt
              FROM calc.CalculationRun AS r
              JOIN doc.Document AS d ON d.Id = r.DocumentId
             WHERE d.ProjectId = {s.Doc.ProjectId} AND d.BusinessKey LIKE N'BESIDE%';

            UPDATE STATISTICS doc.Document; UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS calc.CalculationIssue;
            """).ConfigureAwait(false);
    }

    /// <summary>The database is shared by the collection: the other documents do not stay for the tests after this one.</summary>
    private static async Task RemoveNeighboursAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync(
            $"""
            DELETE i FROM calc.CalculationIssue AS i JOIN doc.Document AS d ON d.Id = i.DocumentId
             WHERE d.ProjectId = {s.Doc.ProjectId} AND d.BusinessKey LIKE N'BESIDE%';
            DELETE r FROM calc.CalculationRun AS r JOIN doc.Document AS d ON d.Id = r.DocumentId
             WHERE d.ProjectId = {s.Doc.ProjectId} AND d.BusinessKey LIKE N'BESIDE%';
            DELETE FROM doc.Document WHERE ProjectId = {s.Doc.ProjectId} AND BusinessKey LIKE N'BESIDE%';
            """).ConfigureAwait(false);
    }

    /// <summary>Logical reads of the commands of one request, by table.</summary>
    private async Task<Dictionary<string, long>> ReadsAsync(HttpClient client, string url)
    {
        var commands = await CommandsAsync(client, url).ConfigureAwait(false);
        var (reads, replayed, skipped) = await PagedOpenLoadKit.LogicalReadsAsync(sql.ConnectionString, commands).ConfigureAwait(false);
        output.WriteLine($"{replayed} commands replayed, {skipped} skipped");
        Assert.True(replayed > skipped, $"{replayed} commands replayed, {skipped} skipped");
        return reads;
    }

    /// <summary>The commands of one request; they are found by the trace of the request.</summary>
    private static async Task<List<SqlCommand>> CommandsAsync(HttpClient client, string url)
    {
        var trace = ActivityTraceId.CreateRandom();
        var commands = new List<SqlCommand>();
        using (var counter = new SqlClientCommandCounter(new CommandTally(), Keep))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
            request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            counter.AssertObserved();
        }

        return commands;

        bool Keep(DbCommand command)
        {
            if (Activity.Current?.TraceId != trace)
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(((SqlCommand)command).Clone());
            }

            return true;
        }
    }

    private static string RuleOn(int columnDefId, string value)
        => JsonSerializer.Serialize(new Dictionary<string, string> { [columnDefId.ToString(CultureInfo.InvariantCulture)] = value });

    private static LocalizedText English(string text) => new(new Dictionary<string, string> { ["en"] = text });
}

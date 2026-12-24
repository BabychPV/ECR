// tests/Ecr.Api.Tests/DependentMonthsApiTests.OneNumber.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-one-cell-two-numbers: a formula may write into a column of ENTERED values (one cell of a balance). In a year sheet such a cell
/// was kept in every month, each month read its own copy, and an approved month kept the old number while the others showed a new one.
/// The number of a month is the one kept in that month, wherever it is read.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    private const int November = View + 1;

    /// <summary>The November column opened in October shows what approved November holds.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task An_approved_month_has_one_number_seen_from_every_month()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);

        Assert.Equal(5m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
        var row = (await SliceAsync(client, s).ConfigureAwait(true)).GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == s.RowKeys[0]).GetRawText();
        Assert.True(NumberIn(row, s, "M10") == 7m, row);
        Assert.True(NumberIn(row, s, "M11") == 5m, $"approved November is 5 in its own month, October shows: {row}");
    }

    /// <summary>
    /// The first screen (<c>rows</c>) and the next page (<c>cursor</c>) of the table opened in October hold the November values of November:
    /// the computed one of the first row and the typed one of the second.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task A_page_of_the_table_holds_the_values_of_the_month_that_owns_the_column()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        await PutAsync(s, November, s.RowKeys[0], 5m, calculated: true).ConfigureAwait(true);
        await PutAsync(s, November, s.RowKeys[1], 6m, calculated: false).ConfigureAwait(true);
        await PutAsync(s, View, s.RowKeys[0], 7m, calculated: true).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        var (screen, _) = await PageAsync(client, s, "rows=100").ConfigureAwait(true);
        var (_, next) = await PageAsync(client, s, "rows=1").ConfigureAwait(true);
        var (page, _) = await PageAsync(client, s, $"limit=100&cursor={Uri.EscapeDataString(next!)}").ConfigureAwait(true);

        Assert.Equal((5m, 6m), (screen.GetValueOrDefault(s.RowKeys[0]), screen.GetValueOrDefault(s.RowKeys[1])));
        Assert.Equal(6m, Assert.Single(page).Value);
    }

    /// <summary>
    /// The other readers of a long table opened in October: rows by place and by key, the totals, a filter with its own totals, a sort and the
    /// list of values. November is 5 (computed) and 6 (typed) for each of them; the 7 that October keeps for the first row is nowhere.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task Rows_totals_and_filters_of_a_long_table_use_the_values_of_the_month_that_owns_the_column()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        await PutAsync(s, November, s.RowKeys[0], 5m, calculated: true).ConfigureAwait(true);
        await PutAsync(s, November, s.RowKeys[1], 6m, calculated: false).ConfigureAwait(true);
        await PutAsync(s, View, s.RowKeys[0], 7m, calculated: true).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        var table = TableUrl(s);
        var column = s.ColumnCodes["M11"];

        var window = NovemberOf((await JsonAsync(client.GetAsync(new Uri($"{table}/rows?from=0&count=2", UriKind.Relative))).ConfigureAwait(true)).GetProperty("page"), s);
        var keyed = NovemberOf(
            (await JsonAsync(client.PostAsJsonAsync(new Uri($"{table}/rows/by-keys", UriKind.Relative), new { rowKeys = s.RowKeys.Take(2) }))
                .ConfigureAwait(true)).GetProperty("page"),
            s);
        foreach (var rows in new[] { window, keyed })
        {
            Assert.Equal((5m, 6m), (rows.GetValueOrDefault(s.RowKeys[0]), rows.GetValueOrDefault(s.RowKeys[1])));
        }

        var totals = (await JsonAsync(client.GetAsync(new Uri($"{table}/totals", UriKind.Relative))).ConfigureAwait(true))
            .GetProperty("columns").GetProperty(column);
        Assert.Equal(11m, decimal.Parse(totals.GetProperty("sum").ToString(), CultureInfo.InvariantCulture));

        var kept = await TableQueryApiTests.QueryAsync(client, table, new TableViewQuery([new QueryFilter(column, "between", "4", "5")], []))
            .ConfigureAwait(true);
        Assert.Equal([s.RowKeys[0]], kept.RowKeys);
        Assert.Equal(5m, kept.Totals[column].Sum);
        var stale = await TableQueryApiTests.QueryAsync(client, table, new TableViewQuery([new QueryFilter(column, "ge", "7")], []))
            .ConfigureAwait(true);
        Assert.Empty(stale.RowKeys);
        var sorted = await TableQueryApiTests.QueryAsync(client, table, new TableViewQuery([], [new QuerySort(column, "desc")]))
            .ConfigureAwait(true);
        Assert.Equal([s.RowKeys[1], s.RowKeys[0]], sorted.RowKeys.Take(2));

        var values = (await JsonAsync(client.GetAsync(new Uri($"{table}/columns/{column}/distinct", UriKind.Relative))).ConfigureAwait(true))
            .GetProperty("values").EnumerateArray()
            .Select(v => v.GetProperty("value").GetString())
            .Where(v => decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            .Select(v => decimal.Parse(v!, CultureInfo.InvariantCulture)).Order();
        Assert.Equal([5m, 6m], values);
    }

    private static string TableUrl(Scenario s)
        => $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/tables/"
           + s.Doc.TableInstanceId.ToString(CultureInfo.InvariantCulture);

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request.ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>The November values of one page, by row key, and the cursor of the next page.</summary>
    private static async Task<(Dictionary<string, decimal?> November, string? Next)> PageAsync(HttpClient client, Scenario s, string query)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(new Uri($"{TableUrl(s)}/compact?{query}", UriKind.Relative)).ConfigureAwait(false);
        return (NovemberOf(body, s), body.TryGetProperty("nextCursor", out var next) ? next.GetString() : null);
    }

    private static Dictionary<string, decimal?> NovemberOf(JsonElement body, Scenario s)
    {
        var column = body.GetProperty("cellColumns").EnumerateArray().Select(c => c.GetString()).ToList().IndexOf(s.ColumnCodes["M11"]);
        var values = new Dictionary<string, decimal?>(StringComparer.Ordinal);
        foreach (var row in body.GetProperty("rows").EnumerateArray())
        {
            var pairs = row.TryGetProperty("c", out var cells) ? cells.EnumerateArray().ToList() : [];
            var at = Enumerable.Range(0, pairs.Count / 2).Where(i => pairs[i * 2].GetInt32() == column).Select(i => (int?)i).SingleOrDefault();
            values[row.GetProperty("k").GetString()!] = at is { } i && pairs[(i * 2) + 1].ValueKind != JsonValueKind.Null
                ? decimal.Parse(pairs[(i * 2) + 1].ToString(), CultureInfo.InvariantCulture)
                : null;
        }

        return values;
    }

    /// <summary>A stored November value in the instance of a month.</summary>
    private static async Task PutAsync(Scenario s, int period, string rowKey, decimal value, bool calculated)
    {
        await using var db = s.Builder.CreateContext();
        var written = await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT r.PeriodKey, r.Id, {s.ColumnIds["M11"]}, i.TableDefId, {value}, {calculated}
              FROM doc.TableInstance AS i JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             WHERE i.DocumentId = {s.Doc.DocumentId} AND i.TableDefId = {s.Doc.TableDefId} AND i.PeriodKey = {period} AND r.RowKey = {rowKey}
            """).ConfigureAwait(false);
        Assert.Equal(1, written);
    }

    /// <summary>The answer of the edit itself holds no new number for approved November.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task An_edit_does_not_answer_with_another_number_for_the_approved_month()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        var answer = await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);

        Assert.DoesNotContain(s.ColumnCodes["M11"], answer, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The file exported from October holds the same number.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task An_export_from_another_month_holds_the_number_of_the_approved_month()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        await AllowAsync(s, "Document.Export").ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);

        var text = await ExportJsonAsync(app, client, s).ConfigureAwait(true);
        Assert.True(NumberIn(text, s, "M10") == 7m, text);
        Assert.True(NumberIn(text, s, "M11") == 5m, $"approved November is 5, the file from October holds: {text}");
    }

    /// <summary>The overview "results by month" names the November value once, in November.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task The_results_of_the_year_show_a_month_once_in_its_month()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        await AllowAsync(s, "Calculation.View").ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);

        // The copies of the other months are still stored: the overview must leave them out, not only find none.
        await using (var db = s.Builder.CreateContext())
        {
            var column = s.ColumnIds["M11"];
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                SELECT r.PeriodKey, r.Id, {column}, i.TableDefId, 7, 1
                  FROM doc.TableInstance AS i JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
                 WHERE i.DocumentId = {s.Doc.DocumentId} AND i.PeriodKey <> {November} AND r.RowKey = {s.RowKeys[0]}
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS c
                                    WHERE c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ColumnDefId = {column})
                """).ConfigureAwait(true);
        }

        var root = $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/calculation-results/year";
        var summary = await client.GetFromJsonAsync<JsonElement>(new Uri($"{root}/summary?year={Year}", UriKind.Relative)).ConfigureAwait(true);
        var shown = new List<(int Month, decimal Value)>();
        foreach (var table in summary.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("key").GetString()))
        {
            var page = await client.GetFromJsonAsync<JsonElement>(
                new Uri($"{root}/rows?year={Year}&table={table}&limit=1000", UriKind.Relative)).ConfigureAwait(true);
            foreach (var row in page.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("outputCode").GetString() == s.ColumnCodes["M11"]))
            {
                shown.AddRange(row.GetProperty("values").EnumerateArray()
                    .Select((v, i) => (Month: i + 1, Value: v))
                    .Where(v => v.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    .Select(v => (v.Month, decimal.Parse(v.Value.ToString(), CultureInfo.InvariantCulture))));
            }
        }

        Assert.Equal([(11, 5m)], shown);
    }

    /// <summary>
    /// The number of approved November is the same in every way it can be read: the table opened from each month and the page of it. Old
    /// copies in the other months do not show, and the approved month itself is stored as it was.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    [Trait("AC", "AC-D")]
    public async Task The_approved_number_is_the_same_from_every_month_with_old_copies_stored()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        await AllowAsync(s, "Document.Export").ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);
        var approved = await CellsOfAsync(s, November).ConfigureAwait(true);
        await AddCopiesAsync(s).ConfigureAwait(true);

        var opened = await InstancesAsync(s).ConfigureAwait(true);
        Assert.True(opened.Count >= 3, $"{opened.Count} months have the table");
        foreach (var (month, instance) in opened)
        {
            var row = await RowOfAsync(client, s, instance).ConfigureAwait(true);
            Assert.True(NumberIn(row, s, "M11") == 5m, $"opened from {month}: {row}");
        }

        Assert.Equal(5m, (await PageAsync(client, s, "rows=100").ConfigureAwait(true)).November.GetValueOrDefault(s.RowKeys[0]));
        var file = await ExportJsonAsync(app, client, s).ConfigureAwait(true);
        Assert.True(NumberIn(file, s, "M11") == 5m, file);
        Assert.Equal(approved, await CellsOfAsync(s, November).ConfigureAwait(true));
    }

    /// <summary>Old copies in the other months and an approved month add no SQL command to the opening of the table.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    [Trait("AC", "AC-P")]
    public async Task Old_copies_and_an_approved_month_add_no_command()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        await PutAsync(s, November, s.RowKeys[0], 5m, calculated: true).ConfigureAwait(true);
        Environment.SetEnvironmentVariable(FlagVariable, "true");
        EcrApiFactory app;
        HttpClient client;
        try
        {
            app = new EcrApiFactory(sql, revisionWindow: RequestCommands.TemplateWindow);
            client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }

        using var _ = app;
        using var __ = client;
        var plain = await SliceCommandsAsync(app, client, s).ConfigureAwait(true);
        await AddCopiesAsync(s).ConfigureAwait(true);
        var copies = await SliceCommandsAsync(app, client, s).ConfigureAwait(true);
        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);
        var approved = await SliceCommandsAsync(app, client, s).ConfigureAwait(true);
        Assert.True(copies <= plain && approved <= plain, $"no copies {plain}, with copies {copies}, November approved {approved}");
    }

    private static async Task<int> SliceCommandsAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        await SliceAsync(client, s).ConfigureAwait(false);
        using var request = new HttpRequestMessage(
            HttpMethod.Get, new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}"), UriKind.Relative));
        var (commands, body) = await RequestCommands.OfAsync(client, request, HttpStatusCode.OK, () => app.ErrorsText).ConfigureAwait(false);
        body.Dispose();
        return commands.Total;
    }

    /// <summary>A stale 7 for November in every month but November.</summary>
    private static async Task AddCopiesAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var column = s.ColumnIds["M11"];
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT r.PeriodKey, r.Id, {column}, i.TableDefId, 7, 1
              FROM doc.TableInstance AS i JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             WHERE i.DocumentId = {s.Doc.DocumentId} AND i.PeriodKey <> {November} AND r.RowKey = {s.RowKeys[0]}
               AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS c
                                WHERE c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ColumnDefId = {column})
            """).ConfigureAwait(false);
        Assert.Equal(7m, await KeptAsync(s, "M11", Anchor).ConfigureAwait(false));
    }

    private static async Task<List<(int Month, long Instance)>> InstancesAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var rows = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == s.Doc.DocumentId && i.TableDefId == s.Doc.TableDefId)
            .OrderBy(i => i.PeriodKeyValue).Select(i => new { i.PeriodKeyValue, i.Id }).ToListAsync().ConfigureAwait(false);
        return [.. rows.Select(i => (i.PeriodKeyValue, i.Id))];
    }

    private static async Task<string> RowOfAsync(HttpClient client, Scenario s, long instance)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/tables/{instance}"), UriKind.Relative)).ConfigureAwait(false);
        return body.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == s.RowKeys[0]).GetRawText();
    }

    /// <summary>What a month stores: row, column, number, text.</summary>
    private static async Task<List<string>> CellsOfAsync(Scenario s, int period)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(c.TableRowId, N'|', c.ColumnDefId, N'|', c.ValueNumeric, N'|', c.ValueString) AS Value
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
             WHERE i.DocumentId = {s.Doc.DocumentId} AND i.PeriodKey = {period}
            """).OrderBy(v => v).ToListAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A shared column (a total of the year, kept in January) that reads November: it follows November while that is open, and after the
    /// approval it reads the approved number, not one worked out again in January.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task A_total_of_the_year_reads_the_number_of_the_approved_month()
    {
        var s = await YearSheetAsync(withTotal: true).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 4m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal(4m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
        Assert.Equal(4m, await KeptAsync(s, Free, Anchor).ConfigureAwait(true));

        await ApproveNovemberThenEditOctoberAsync(app, client, s).ConfigureAwait(true);

        Assert.Equal(5m, await KeptAsync(s, "M11", November).ConfigureAwait(true));
        Assert.Equal(5m, await KeptAsync(s, Free, Anchor).ConfigureAwait(true));
    }

    private static async Task AllowAsync(Scenario s, string permission)
    {
        await using var db = s.Builder.CreateContext();
        var roleId = await db.RoleAssignments.Where(a => a.UserId == s.WriterId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(roleId, permission));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>October 5, November takes it over and is approved, October becomes 7.</summary>
    private static async Task<string> ApproveNovemberThenEditOctoberAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 5m))).ConfigureAwait(false);
        await SettledAsync(app, s).ConfigureAwait(false);
        Assert.Equal(5m, await KeptAsync(s, "M11", November).ConfigureAwait(false));
        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(false);
        var answer = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, ("M10", 7m))).ConfigureAwait(false);
        await SettledAsync(app, s).ConfigureAwait(false);
        Assert.Equal(7m, await KeptAsync(s, "M10", View).ConfigureAwait(false));
        return answer;
    }

    /// <summary>A year sheet whose November takes over October; with a total also FREE = November.</summary>
    private async Task<Scenario> YearSheetAsync(bool withTotal = false)
    {
        var s = await ArrangeAsync().ConfigureAwait(false);
        await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November)).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        foreach (var (target, source) in withTotal ? new[] { ("M11", "M10"), (Free, "M11") } : [("M11", "M10")])
        {
            var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes[source]}]", ExpressionDialect.Template);
            formula.AssignColumn(s.ColumnIds[target]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds[source],
                filterJson: null, periodOffset: null, sortOrder: 0));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {s.Doc.TemplateVersionId}")
            .ConfigureAwait(false);
        return s;
    }

    /// <summary>The number the instance of a month holds in the first row.</summary>
    private static async Task<decimal?> KeptAsync(Scenario s, string alias, int period)
        => (await StoredAsync(s, alias).ConfigureAwait(false)).Where(v => v.Period == period).Select(v => (decimal?)v.Value).SingleOrDefault();

    /// <summary>Waits until the worker of the host has done what the edits queued, in every month.</summary>
    private static async Task SettledAsync(EcrApiFactory app, Scenario s)
    {
        foreach (var month in Enumerable.Range(1, 12))
        {
            await DocumentRecalculationWait.UntilSettledAsync(app, s.Doc.DocumentId, (Year * 100) + month).ConfigureAwait(false);
        }
    }

    /// <summary>The first number after the code of the column.</summary>
    private static decimal? NumberIn(string json, Scenario s, string alias)
    {
        var found = Regex.Match(
            json, "\"" + Regex.Escape(s.ColumnCodes[alias]) + "\"\\s*:\\s*[^,}]*?(?<n>-?[0-9]+(\\.[0-9]+)?)", RegexOptions.IgnoreCase);
        return found.Success ? decimal.Parse(found.Groups["n"].Value, CultureInfo.InvariantCulture) : null;
    }

    private static async Task<string> ExportJsonAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var root = $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/export";
        using var start = await client.PostAsJsonAsync(
            new Uri(root, UriKind.Relative),
            new { includeFormulas = false, includeStyles = false, language = "en", periodKey = View, format = "json" }).ConfigureAwait(false);
        Assert.True(start.StatusCode == HttpStatusCode.Accepted, $"export: {start.StatusCode}: {app.ErrorsText}");
        var jobId = (await start.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false)).GetProperty("jobId").GetString()!;
        JsonElement job = default;
        for (var deadline = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < deadline; await Task.Delay(200).ConfigureAwait(false))
        {
            job = await client.GetFromJsonAsync<JsonElement>(
                new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", UriKind.Relative)).ConfigureAwait(false);
            if (job.GetProperty("state").GetString() is not ("Queued" or "Running"))
            {
                break;
            }
        }

        Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"{job.GetRawText()}\n{app.ErrorsText}");
        using var file = await client.GetAsync(new Uri($"{root}/{job.GetProperty("message").GetString()}", UriKind.Relative)).ConfigureAwait(false);
        Assert.True(file.StatusCode == HttpStatusCode.OK, $"file: {file.StatusCode}: {app.ErrorsText}");
        return await file.Content.ReadAsStringAsync().ConfigureAwait(false);
    }
}

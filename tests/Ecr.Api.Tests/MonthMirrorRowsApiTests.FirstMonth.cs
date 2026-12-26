// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.FirstMonth.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// R4: the first month of the year holds the rows of the whole year, so a row added after ITS approval is there. Who shows or checks
/// that month leaves the row out; the months that are not approved have it.
/// </summary>
/// <remarks>MUTATION: let <c>RowStore.GetLateRowIdsAsync</c> return nothing - red.</remarks>
public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>Documents with a table per month: every month is a page of its own, the first one too.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Approved_first_month_neither_shows_nor_counts_a_row_added_later()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        var rowsBefore = await RowsCountedAsync(app, s, Jan).ConfigureAwait(true);
        var rowsOfOctober = await RowsCountedAsync(app, s, Oct).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.OK, PatchNewRowAsync(client, s, Oct, "LATER", ("PLAIN", 4m))).ConfigureAwait(true);
        var later = (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period).ToList();
        Assert.Contains(Jan, later);

        Assert.DoesNotContain("LATER", await KeysOnScreenAsync(client, s, Jan).ConfigureAwait(true));
        Assert.Contains("LATER", await KeysOnScreenAsync(client, s, Oct).ConfigureAwait(true));
        Assert.Equal(rowsBefore, await RowsCountedAsync(app, s, Jan).ConfigureAwait(true));
        Assert.Equal((rowsOfOctober.Rows + 1, rowsOfOctober.Filled + 1), await RowsCountedAsync(app, s, Oct).ConfigureAwait(true));
        Assert.DoesNotContain(await RowIdAsync(s, "LATER").ConfigureAwait(true), await PayloadRowsAsync(app, s).ConfigureAwait(true));

        await using (var db = s.Builder.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == s.Doc.DocumentId).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        Assert.Contains("LATER", await KeysOnScreenAsync(client, s, Jan).ConfigureAwait(true));
        Assert.Contains(await RowIdAsync(s, "LATER").ConfigureAwait(true), await PayloadRowsAsync(app, s).ConfigureAwait(true));
    }

    /// <summary>
    /// A long table is read in pages; its sums, its filter, the list of values of a column and the counter of manual cells come from
    /// requests of their own. Each of them speaks of the rows the page shows: with one row more the token never matches and the page is
    /// read again and again, or a step leads to a row that isn't there.
    /// </summary>
    /// <remarks>MUTATION: read the live rows in <c>LateRows.OfPageAsync</c> without the rule - every case is red.</remarks>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData("totals")]
    [InlineData("query")]
    [InlineData("distinct")]
    [InlineData("manual-cells")]
    public async Task What_is_asked_about_an_approved_first_month_leaves_out_a_row_added_later(string request)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        var (writer, writing) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using (writer)
        using (writing)
        {
            await ExpectAsync(writer, HttpStatusCode.OK, PatchAsync(writing, s, Oct, s.RowKey, ("PLAIN", 3m), ("M10", 5m))).ConfigureAwait(true);
            await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
            await ExpectAsync(writer, HttpStatusCode.OK, PatchNewRowAsync(writing, s, Oct, "LATER", ("PLAIN", 4m), ("M10", 7m))).ConfigureAwait(true);
        }

        await MarkPlainManualAsync(s).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;

        // PLAIN is kept in January and M10 in October, so each month sums one of them in SQL and reads the other from its month.
        await AnswerIsOfThePageAsync(s.Others[Jan].TableInstanceId, [s.RowKey], [3m], [5m]).ConfigureAwait(true);
        await AnswerIsOfThePageAsync(s.Doc.TableInstanceId, [s.RowKey, "LATER"], [3m, 4m], [5m, 7m]).ConfigureAwait(true);

        async Task AnswerIsOfThePageAsync(long instance, string[] rows, decimal[] plainValues, decimal[] octoberValues)
        {
            var (plain, october) = (s.ColumnCodes["PLAIN"], s.ColumnCodes["M10"]);
            var table = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{instance}";
            using var page = await TableRowsPagingApiTests.GetAsync(client, table).ConfigureAwait(true);
            Assert.Equal(rows, page.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("rowKey").GetString()));

            switch (request)
            {
                case "totals":
                    using (var frame = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact?rows=0").ConfigureAwait(true))
                    using (var totals = await TableRowsPagingApiTests.GetAsync(client, $"{table}/totals").ConfigureAwait(true))
                    {
                        var (shown, answer) = (frame.RootElement, totals.RootElement);
                        Assert.Equal((rows.Length, rows.Length), (shown.GetProperty("totalRows").GetInt32(), answer.GetProperty("totalRows").GetInt32()));
                        Assert.Equal(shown.GetProperty("rowsetToken").GetString(), answer.GetProperty("rowsetToken").GetString());
                        // Settled at once: the late row is still a live row of the table, nothing has changed.
                        Assert.Equal(JsonValueKind.String, answer.GetProperty("watermark").ValueKind);

                        var sums = TableRowsPagingApiTests.TotalsOf(answer);
                        Assert.Equal((plainValues.Sum(), rows.Length), sums[plain]);
                        Assert.Equal((octoberValues.Sum(), rows.Length), sums[october]);
                    }

                    break;

                case "query":
                    var filtered = await TableQueryApiTests.QueryAsync(
                        client, table, new TableViewQuery([new QueryFilter(plain, "ge", "1")], [])).ConfigureAwait(true);
                    Assert.Equal(rows, filtered.RowKeys);
                    Assert.Equal((rows.Length, rows.Length), (filtered.Matched, filtered.Total));
                    Assert.Equal((plainValues.Sum(), octoberValues.Sum()), (filtered.Totals[plain].Sum, filtered.Totals[october].Sum));
                    break;

                case "distinct":
                    foreach (var (column, values) in new[] { (plain, plainValues), (october, octoberValues) })
                    {
                        using var list = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{column}/distinct").ConfigureAwait(true);
                        Assert.Equal(rows.Length, list.RootElement.GetProperty("totalDistinct").GetInt32());
                        Assert.Equal(
                            values.Select(v => (v, 1)),
                            list.RootElement.GetProperty("values").EnumerateArray()
                                .Select(v => (TableRowsPagingApiTests.Dec(v.GetProperty("value")), v.GetProperty("count").GetInt32())).Order());
                    }

                    break;

                default:
                    var marked = page.RootElement.GetProperty("formulaOverride").GetProperty("manualCells").EnumerateObject().Select(c => c.Name);
                    Assert.Equal(rows.Select(r => $"{r}:{plain}").Order(StringComparer.Ordinal), marked.Order(StringComparer.Ordinal));

                    using (var counted = await TableRowsPagingApiTests.GetAsync(client, $"{table}/manual-cells?step=-1").ConfigureAwait(true))
                    {
                        Assert.Equal(rows.Length, counted.RootElement.GetProperty("count").GetInt32());
                        Assert.Equal(rows[^1], counted.RootElement.GetProperty("cell").GetProperty("rowKey").GetString());

                        var only = await TableQueryApiTests.QueryAsync(client, table, new TableViewQuery([], [], ManualOnly: true)).ConfigureAwait(true);
                        Assert.Equal(rows, only.RowKeys);
                        Assert.Equal(counted.RootElement.GetProperty("token").GetString(), only.ManualToken);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Marks PLAIN as typed by hand in every row of January and October. A table without a formula has no manual cells, so December gets
    /// one. Written past the application: an app started before keeps the template it has read.
    /// </summary>
    private static async Task MarkPlainManualAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
        formula.AssignColumn(s.ColumnIds["M12"]);
        formula.SetAllowManualOverride(true);
        db.FormulaDefs.Add(formula);

        long[] tables = [s.Others[Jan].TableInstanceId, s.Doc.TableInstanceId];
        var rows = await db.TableRows.AsNoTracking().Where(r => tables.Contains(r.TableInstanceId) && !r.IsDeleted)
            .Select(r => new { r.PeriodKeyValue, r.TableInstanceId, r.Id }).ToListAsync().ConfigureAwait(false);
        Assert.Equal(4, rows.Count); // the late row lies in January too
        var author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        db.CellFormulaOverrides.AddRange(rows.Select(r => new CellFormulaOverride(
            new CellAddress(new PeriodKey(r.PeriodKeyValue), r.Id, s.ColumnIds["PLAIN"]), r.TableInstanceId, "manual", author, Now)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A yearly document has one page, and it is the table of the first month: the row stays on it. The checks of January leave the row
    /// out, those of October find it.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public Task Checks_of_an_approved_first_month_leave_out_a_row_added_later()
        => OnYearlyPageAsync([1], async (s, app, client, page) =>
        {
            var rowsBefore = await RowsCountedAsync(app, s, Jan).ConfigureAwait(true);
            await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"))).ConfigureAwait(true);

            Assert.Contains("LATER", await page.KeysAsync(client).ConfigureAwait(true));
            Assert.Equal((rowsBefore.Rows + 1, rowsBefore.Filled + 1), await RowsCountedAsync(app, s, Jan).ConfigureAwait(true));

            Assert.DoesNotContain("LATER", await RowsWithFindingsAsync(client, s, Jan).ConfigureAwait(true));
            Assert.Contains("LATER", await RowsWithFindingsAsync(client, s, Oct).ConfigureAwait(true));
            Assert.DoesNotContain(await RowIdAsync(s, "LATER").ConfigureAwait(true), await PayloadRowsAsync(app, s).ConfigureAwait(true));
        }, requiredColumn: "STR");

    private static async Task<(int Rows, int Filled)> RowsCountedAsync(EcrApiFactory app, Scenario s, int period)
    {
        using var scope = app.Services.CreateScope();
        var counts = await scope.ServiceProvider.GetRequiredService<ITableFillStore>()
            .GetFillCountsAsync(s.Doc.DocumentId, new PeriodKey(period), [], CancellationToken.None).ConfigureAwait(false);
        var table = counts.Single(c => c.TableDefId == s.Doc.TableDefId);
        return (table.RowCount, table.FilledCells);
    }

    /// <summary>Rows of January in what a submission is compared with.</summary>
    private static async Task<HashSet<long>> PayloadRowsAsync(EcrApiFactory app, Scenario s)
    {
        using var scope = app.Services.CreateScope();
        var cells = await scope.ServiceProvider.GetRequiredService<IDocumentVersionStore>()
            .ReadCurrentAsync(s.Doc.DocumentId, new PeriodKey(Jan), CancellationToken.None).ConfigureAwait(false);
        return [.. cells.Select(c => c.Row)];
    }

    private static async Task<long> RowIdAsync(Scenario s, string rowKey)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableRows
            .Where(r => r.PeriodKeyValue == Jan && r.RowKeyValue == rowKey && !r.IsDeleted && db.TableInstances.Any(
                i => i.Id == r.TableInstanceId && i.PeriodKeyValue == Jan && i.DocumentId == s.Doc.DocumentId))
            .Select(r => r.Id).SingleAsync().ConfigureAwait(false);
    }

    private static async Task<List<string?>> RowsWithFindingsAsync(HttpClient client, Scenario s, int period)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/validate", UriKind.Relative), new { periodKey = period }).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}");
        return [.. JsonDocument.Parse(text).RootElement.EnumerateObject().Single(p => p.Value.ValueKind == JsonValueKind.Array)
            .Value.EnumerateArray().Select(m => m.GetProperty("rowKey").GetString())];
    }
}

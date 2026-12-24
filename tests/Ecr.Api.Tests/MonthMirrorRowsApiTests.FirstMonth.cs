// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.FirstMonth.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Application.Ports;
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
    [Fact]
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
    /// A long table is read in pages; its sums and its filter come from requests of their own. They count the rows the page shows:
    /// with one row more the token never matches and the page is read again and again.
    /// </summary>
    /// <remarks>MUTATION: read the live rows in <c>LateRows.OfPageAsync</c> without the rule - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Sums_and_filter_of_an_approved_first_month_leave_out_a_row_added_later()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, Oct, s.RowKey, ("PLAIN", 3m), ("M10", 5m))).ConfigureAwait(true);
        await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchNewRowAsync(client, s, Oct, "LATER", ("PLAIN", 4m), ("M10", 7m))).ConfigureAwait(true);

        // PLAIN is kept in January and M10 in October, so each month sums one of them in SQL and reads the other from its month.
        var (plain, october) = (s.ColumnCodes["PLAIN"], s.ColumnCodes["M10"]);
        Assert.Equal(((3m, 1), (5m, 1)), await SumsAsync(s.Others[Jan].TableInstanceId, s.RowKey).ConfigureAwait(true));
        Assert.Equal(((7m, 2), (12m, 2)), await SumsAsync(s.Doc.TableInstanceId, s.RowKey, "LATER").ConfigureAwait(true));

        async Task<((decimal, int) Plain, (decimal, int) October)> SumsAsync(long instance, params string[] rows)
        {
            var table = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{instance}";
            using var frame = await TableRowsPagingApiTests.GetAsync(client, $"{table}/compact?rows=0").ConfigureAwait(true);
            using var totals = await TableRowsPagingApiTests.GetAsync(client, $"{table}/totals").ConfigureAwait(true);
            foreach (var answer in new[] { frame.RootElement, totals.RootElement })
            {
                Assert.Equal(rows.Length, answer.GetProperty("totalRows").GetInt32());
            }

            Assert.Equal(frame.RootElement.GetProperty("rowsetToken").GetString(), totals.RootElement.GetProperty("rowsetToken").GetString());
            // Settled at once: the late row is still a live row of the table, nothing has changed.
            Assert.Equal(JsonValueKind.String, totals.RootElement.GetProperty("watermark").ValueKind);

            var filtered = await TableQueryApiTests.QueryAsync(
                client, table, new TableViewQuery([new QueryFilter(plain, "ge", "1")], [])).ConfigureAwait(true);
            Assert.Equal(rows, filtered.RowKeys);
            Assert.Equal((rows.Length, rows.Length), (filtered.Matched, filtered.Total));

            var sums = TableRowsPagingApiTests.TotalsOf(totals.RootElement);
            Assert.Equal(sums[plain].Sum, filtered.Totals[plain].Sum);
            Assert.Equal(sums[october].Sum, filtered.Totals[october].Sum);
            return (sums[plain], sums[october]);
        }
    }

    /// <summary>
    /// A yearly document has one page, and it is the table of the first month: the row stays on it. The checks of January leave the row
    /// out, those of October find it.
    /// </summary>
    [Fact]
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

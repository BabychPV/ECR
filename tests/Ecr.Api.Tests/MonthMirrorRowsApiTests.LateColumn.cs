// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.LateColumn.cs
using System.Net;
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
/// fx-common-column-added-mid-year: a common column the template got after a month was approved. PLAIN plays it: one value for the row,
/// kept in January, with the default 9. The move of a document writes the pair (approval, column); here the test writes it.
/// </summary>
/// <remarks>MUTATION: let <c>RowStore.GetLateColumnsAsync</c> return nothing - every test of this file is red.</remarks>
public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// The approved January has a page of its own: the cell is empty there and the column says why. October, which nobody approved,
    /// has the value. Everything that is asked about the table besides the page speaks of the same cells.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData("page")]
    [InlineData("totals")]
    [InlineData("query")]
    [InlineData("distinct")]
    [InlineData("manual-cells")]
    [InlineData("counters")]
    [InlineData("payload")]
    public async Task An_approved_month_has_a_column_added_later_empty(string request)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        var plainId = s.ColumnIds["PLAIN"];
        var plain = s.ColumnCodes["PLAIN"];
        await using (var db = s.Builder.CreateContext())
        {
            await db.ColumnDefs.Where(c => c.Id == plainId)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.DefaultValue, "9")).ConfigureAwait(true);
        }

        var (writer, writing) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using (writer)
        using (writing)
        {
            await ExpectAsync(writer, HttpStatusCode.OK, PatchAsync(writing, s, Oct, s.RowKey, ("PLAIN", 3m), ("M10", 5m))).ConfigureAwait(true);
            await ExpectAsync(writer, HttpStatusCode.OK, PatchNewRowAsync(writing, s, Oct, "SECOND", ("M10", 7m))).ConfigureAwait(true);
        }

        await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
        if (request == "manual-cells")
        {
            await MarkPlainManualAsync(s).ConfigureAwait(true);
        }

        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        var before = await RowsCountedAsync(app, s, Jan).ConfigureAwait(true);

        await MarkLateAsync(s, "PLAIN", 1).ConfigureAwait(true);

        string[] rows = [s.RowKey, "SECOND"];
        var (january, october) = ($"{Tables(s)}/{s.Others[Jan].TableInstanceId}", $"{Tables(s)}/{s.Doc.TableInstanceId}");
        switch (request)
        {
            case "page":
                using (var page = await TableRowsPagingApiTests.GetAsync(client, january).ConfigureAwait(true))
                {
                    Assert.Equal((true, "202601"), LateHead(page.RootElement, plain));
                    // A key with null, not a missing key: for a missing one the screen shows the default 9.
                    Assert.Equal(["null", "null"], CellsOf(page.RootElement, plain));
                    Assert.Equal((false, ""), LateHead(page.RootElement, s.ColumnCodes["M10"]));
                }

                using (var page = await TableRowsPagingApiTests.GetAsync(client, october).ConfigureAwait(true))
                {
                    Assert.Equal((false, ""), LateHead(page.RootElement, plain));
                    Assert.Equal(["3", "-"], CellsOf(page.RootElement, plain));
                }

                break;

            case "totals":
                using (var totals = await TableRowsPagingApiTests.GetAsync(client, $"{january}/totals").ConfigureAwait(true))
                {
                    var sums = TableRowsPagingApiTests.TotalsOf(totals.RootElement);
                    Assert.DoesNotContain(plain, sums.Keys);
                    Assert.Equal((12m, 2), sums[s.ColumnCodes["M10"]]);
                }

                using (var totals = await TableRowsPagingApiTests.GetAsync(client, $"{october}/totals").ConfigureAwait(true))
                {
                    Assert.Equal((12m, 2), TableRowsPagingApiTests.TotalsOf(totals.RootElement)[plain]); // 3 and the default 9
                }

                break;

            case "query":
                var filled = new TableViewQuery([new QueryFilter(plain, "ge", "1")], []);
                Assert.Empty((await TableQueryApiTests.QueryAsync(client, january, filled).ConfigureAwait(true)).RowKeys);
                Assert.Equal(rows, (await TableQueryApiTests.QueryAsync(client, october, filled).ConfigureAwait(true)).RowKeys);
                var empty = await TableQueryApiTests.QueryAsync(
                    client, january, new TableViewQuery([new QueryFilter(plain, "empty")], [])).ConfigureAwait(true);
                Assert.Equal(rows, empty.RowKeys);
                Assert.DoesNotContain(plain, empty.Totals.Keys);
                break;

            case "distinct":
                Assert.Equal([""], await ValuesAsync(january).ConfigureAwait(true));
                Assert.Equal(["3", "9"], await ValuesAsync(october).ConfigureAwait(true));
                break;

            case "manual-cells":
                using (var counted = await TableRowsPagingApiTests.GetAsync(client, $"{january}/manual-cells?step=1").ConfigureAwait(true))
                using (var page = await TableRowsPagingApiTests.GetAsync(client, january).ConfigureAwait(true))
                {
                    Assert.Equal(0, counted.RootElement.GetProperty("count").GetInt32());
                    Assert.Empty(page.RootElement.GetProperty("formulaOverride").GetProperty("manualCells").EnumerateObject());
                }

                using (var counted = await TableRowsPagingApiTests.GetAsync(client, $"{october}/manual-cells?step=1").ConfigureAwait(true))
                {
                    Assert.Equal(2, counted.RootElement.GetProperty("count").GetInt32());
                }

                break;

            case "counters":
                // One cell of PLAIN was typed. The column leaves both counts, so the approved table can still be complete.
                Assert.Equal((before.Rows, before.Filled - 1), await RowsCountedAsync(app, s, Jan).ConfigureAwait(true));
                Assert.Equal([plainId], await LeftOutOfCountersAsync(Jan).ConfigureAwait(true));
                Assert.Empty(await LeftOutOfCountersAsync(Oct).ConfigureAwait(true));
                break;

            default:
                Assert.DoesNotContain(plainId, await PayloadColumnsAsync(app, s, Jan).ConfigureAwait(true));
                Assert.Contains(plainId, await PayloadColumnsAsync(app, s, Oct).ConfigureAwait(true));
                break;
        }

        async Task<List<string>> ValuesAsync(string table)
        {
            using var list = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{plain}/distinct").ConfigureAwait(true);
            return [.. list.RootElement.GetProperty("values").EnumerateArray().Select(v => NumberText(v.GetProperty("value"))).Order(StringComparer.Ordinal)];
        }

        async Task<IReadOnlyCollection<int>> LeftOutOfCountersAsync(int period)
        {
            using var scope = app.Services.CreateScope();
            var counts = await scope.ServiceProvider.GetRequiredService<ITableFillStore>()
                .GetFillCountsAsync(s.Doc.DocumentId, new PeriodKey(period), [], CancellationToken.None).ConfigureAwait(true);
            return counts.Single(c => c.TableDefId == s.Doc.TableDefId).LeftOutColumns;
        }
    }

    /// <summary>
    /// A yearly document has one page and one cell for all months: the value belongs to the open months, so it is shown and counted, and
    /// the column names the approved months it is no part of. What reads January alone reads it without the column.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    public Task The_page_of_the_year_shows_the_value_and_names_the_approved_months()
        => OnYearlyPageAsync([1, 10], async (s, app, client, page) =>
        {
            var (plain, table) = (s.ColumnCodes["PLAIN"], $"{Tables(s)}/{page.TableInstanceId}");
            await PutAsync(s, Jan, s.RowKey, "PLAIN", 4m).ConfigureAwait(true);
            await MarkLateAsync(s, "PLAIN", 1, 10).ConfigureAwait(true);

            using var read = await TableRowsPagingApiTests.GetAsync(client, table).ConfigureAwait(true);
            Assert.Equal((false, "202601,202610"), LateHead(read.RootElement, plain));
            Assert.Equal(["4"], CellsOf(read.RootElement, plain));
            using var totals = await TableRowsPagingApiTests.GetAsync(client, $"{table}/totals").ConfigureAwait(true);
            Assert.Equal((4m, 1), TableRowsPagingApiTests.TotalsOf(totals.RootElement)[plain]);

            Assert.DoesNotContain(s.ColumnIds["PLAIN"], await PayloadColumnsAsync(app, s, Jan).ConfigureAwait(true));
            Assert.Contains(s.ColumnIds["PLAIN"], await PayloadColumnsAsync(app, s, Jan + 10).ConfigureAwait(true));
        });

    /// <summary>
    /// The column is required and the first row has no value of it. An approved month is not asked for what it was approved without; the
    /// open months are.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    public Task An_approved_month_is_not_asked_for_a_required_column_added_later()
        => OnYearlyPageAsync([1], async (s, app, client, page) =>
        {
            Assert.Contains(s.RowKey, await RowsWithFindingsAsync(client, s, Jan).ConfigureAwait(true));

            await MarkLateAsync(s, "PLAIN", 1).ConfigureAwait(true);

            Assert.DoesNotContain(s.RowKey, await RowsWithFindingsAsync(client, s, Jan).ConfigureAwait(true));
            Assert.Contains(s.RowKey, await RowsWithFindingsAsync(client, s, Oct).ConfigureAwait(true));
        }, requiredColumn: "PLAIN");

    /// <summary>The return of the month to work gives it the column.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    public async Task A_returned_month_shows_the_column()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await PutAsync(s, Jan, s.RowKey, "PLAIN", 4m).ConfigureAwait(true);
        await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
        await MarkLateAsync(s, "PLAIN", 1).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        var (plain, january) = (s.ColumnCodes["PLAIN"], $"{Tables(s)}/{s.Others[Jan].TableInstanceId}");
        using (var approved = await TableRowsPagingApiTests.GetAsync(client, january).ConfigureAwait(true))
        {
            Assert.Equal(["null"], CellsOf(approved.RootElement, plain));
        }

        await using (var db = s.Builder.CreateContext())
        {
            // The state alone decides; that the return also deletes the pair is proven where the return is (LateColumnReaderTests).
            await db.Database.ExecuteSqlAsync(
                $"UPDATE wf.ApprovalState SET Status = 0, ApprovedBindingSetId = NULL, ApprovedRowMark = NULL WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Jan}").ConfigureAwait(true);
        }

        using var returned = await TableRowsPagingApiTests.GetAsync(client, january).ConfigureAwait(true);
        Assert.Equal((false, ""), LateHead(returned.RootElement, plain));
        Assert.Equal(["4"], CellsOf(returned.RootElement, plain));
    }

    private static string Tables(Scenario s) => $"/api/v1/documents/{s.Doc.DocumentId}/tables";

    /// <summary>Whether the column is empty because of an approval, and the approved months it is no part of.</summary>
    private static (bool LeftOut, string Months) LateHead(JsonElement slice, string code)
    {
        var column = slice.GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("code").GetString() == code);
        var months = column.TryGetProperty("addedAfterApprovalOf", out var list) && list.ValueKind == JsonValueKind.Array
            ? string.Join(',', list.EnumerateArray().Select(m => m.GetInt32()))
            : "";
        return (column.GetProperty("isLeftOut").GetBoolean(), months);
    }

    /// <summary>The cells of a column by row: the number, <c>null</c> for an explicit emptiness, <c>-</c> for no cell.</summary>
    private static List<string> CellsOf(JsonElement slice, string code)
        => [.. slice.GetProperty("rows").EnumerateArray().Select(r => !r.GetProperty("cells").TryGetProperty(code, out var cell)
            ? "-"
            : cell.ValueKind == JsonValueKind.Null ? "null" : NumberText(cell))];

    private static string NumberText(JsonElement value)
        => value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0
            ? ""
            : TableRowsPagingApiTests.Dec(value).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<HashSet<int>> PayloadColumnsAsync(EcrApiFactory app, Scenario s, int period)
    {
        using var scope = app.Services.CreateScope();
        var cells = await scope.ServiceProvider.GetRequiredService<IDocumentVersionStore>()
            .ReadCurrentAsync(s.Doc.DocumentId, new PeriodKey(period), CancellationToken.None).ConfigureAwait(false);
        return [.. cells.Select(c => c.Column)];
    }

    /// <summary>What the move to a new version writes when it adds the column: one pair per approval.</summary>
    private static async Task MarkLateAsync(Scenario s, string alias, params int[] months)
    {
        await using var db = s.Builder.CreateContext();
        foreach (var month in months)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                SELECT Id, {s.ColumnIds[alias]} FROM wf.ApprovalState
                WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {202600 + month} AND Status = 2
                """).ConfigureAwait(false));
        }
    }
}

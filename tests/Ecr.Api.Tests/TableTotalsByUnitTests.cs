using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// E06: rows of one column with different units have one total for each unit, in the order the units first appear, and nothing is
/// converted: <c>GET …/totals</c>, the totals of <c>POST …/query</c>, and what the page needs to add up by itself. The unit of a number is
/// the one in the unit column beside it, else that of the template row. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableTotalsByUnitTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private readonly SqlServerFixture sql = database.Sql;

    /// <summary>
    /// Rows 1-6 hold 10-60 in columns 2, 4 and 5. Column 3 beside column 2 is the unit: b, a, b, none, none, a. The template row 5 has the
    /// unit c. Column 5 has the unit a of its own.
    /// </summary>
    [Fact]
    public async Task Every_unit_has_its_own_total_and_nothing_is_added_across_them()
    {
        var (doc, a, b, c) = await ArrangeAsync().ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        var codes = await TableRowsPagingApiTests.CodesAsync(sql, doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var url = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (amount, plain, own) = (codes[doc.ColumnDefIds[1]], codes[doc.ColumnDefIds[3]], codes[doc.ColumnDefIds[4]]);

        using (var totals = await TableRowsPagingApiTests.GetAsync(client, $"{url}/totals").ConfigureAwait(true))
        {
            var columns = totals.RootElement.GetProperty("columns");
            AssertUnits(columns, amount, (b, 40m, 2), (a, 80m, 2), (null, 40m, 1), (c, 50m, 1));
            AssertUnits(columns, plain, (null, 160m, 5), (c, 50m, 1));

            // One unit for the whole column: the answer it always had.
            Assert.False(columns.GetProperty(own).TryGetProperty("units", out _));
            Assert.Equal((210m, 6), TableRowsPagingApiTests.TotalsOf(totals.RootElement)[own]);
        }

        // A filtered view: the matching rows 4, 5 and 6 only.
        using var response = await client.PostAsJsonAsync(
            new Uri($"{url}/query", UriKind.Relative), new TableViewQuery([new QueryFilter(own, "gt", "35")], [])).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, body);
        using var view = JsonDocument.Parse(body);
        AssertUnits(view.RootElement.GetProperty("totals"), amount, (null, 40m, 1), (c, 50m, 1), (a, 60m, 1));
    }

    [Fact]
    public async Task The_page_is_told_which_column_holds_the_unit_and_the_unit_of_a_template_row()
    {
        var (doc, _, _, c) = await ArrangeAsync().ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        var codes = await TableRowsPagingApiTests.CodesAsync(sql, doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        using var slice = await TableRowsPagingApiTests
            .GetAsync(client, $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}/compact").ConfigureAwait(true);

        var beside = slice.RootElement.GetProperty("slice").GetProperty("columns").EnumerateArray()
            .ToDictionary(x => x.GetProperty("code").GetString()!, x => Text(x, "unitColumnCode"), StringComparer.Ordinal);
        Assert.Equal(codes[doc.ColumnDefIds[2]], beside[codes[doc.ColumnDefIds[1]]]);
        Assert.Null(beside[codes[doc.ColumnDefIds[3]]]);
        var ofRows = slice.RootElement.GetProperty("rows").EnumerateArray().Select(r => Text(r, "u")).ToArray();
        Assert.Equal(new string?[] { null, null, null, null, c.ToString(CultureInfo.InvariantCulture), null }, ofRows);
    }

    /// <summary>"amount, amount, unit": every number column that stands before the unit column takes its unit; a text column ends the group.</summary>
    [Fact]
    public async Task All_number_columns_before_the_unit_column_take_its_unit()
    {
        var (doc, a, b, c) = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            // The order becomes 4, 1, 5, 2, 3: number, text, number with a unit of its own, number, unit.
            Assert.Equal(5, await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE cfg.ColumnDef
                   SET Ordinal = CASE Id WHEN {doc.ColumnDefIds[3]} THEN 1 WHEN {doc.ColumnDefIds[0]} THEN 3 WHEN {doc.ColumnDefIds[4]} THEN 5
                                         WHEN {doc.ColumnDefIds[1]} THEN 6 ELSE 7 END
                 WHERE TableDefId = {doc.TableDefId};
                """).ConfigureAwait(true));
        }

        await ExpectAsync(doc, first: [(null, 160m, 5), (c, 50m, 1)]).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            // The text column moves to the front: 1, 4, 5, 2, 3.
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.ColumnDef SET Ordinal = 0 WHERE Id = {doc.ColumnDefIds[0]}").ConfigureAwait(true));
        }

        await ExpectAsync(doc, first: [(b, 40m, 2), (a, 80m, 2), (null, 40m, 1), (c, 50m, 1)]).ConfigureAwait(true);

        async Task ExpectAsync(TestDocument document, (int? Unit, decimal Sum, int Count)[] first)
        {
            var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, document, denyColumn: false).ConfigureAwait(false);
            var codes = await TableRowsPagingApiTests.CodesAsync(sql, document).ConfigureAwait(false);
            using var app = new EcrApiFactory(sql);
            using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(false);
            using var totals = await TableRowsPagingApiTests
                .GetAsync(client, $"/api/v1/documents/{document.DocumentId}/tables/{document.TableInstanceId}/totals").ConfigureAwait(false);
            var columns = totals.RootElement.GetProperty("columns");
            AssertUnits(columns, codes[document.ColumnDefIds[3]], first);
            AssertUnits(columns, codes[document.ColumnDefIds[1]], (b, 40m, 2), (a, 80m, 2), (null, 40m, 1), (c, 50m, 1));
            Assert.False(columns.GetProperty(codes[document.ColumnDefIds[4]]).TryGetProperty("units", out _));
        }
    }

    /// <summary>Defaults: a cell nobody filled counts with the number and the unit of its column, one left empty on purpose does not.</summary>
    [Fact]
    public async Task Cells_nobody_filled_count_by_unit_with_their_defaults()
    {
        var (doc, a, b, c) = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE cfg.ColumnDef SET DefaultValue = N'7' WHERE Id = {doc.ColumnDefIds[1]};
                UPDATE cfg.ColumnDef SET DefaultValue = {c.ToString(CultureInfo.InvariantCulture)} WHERE Id = {doc.ColumnDefIds[2]};
                DELETE FROM doc.CellValue WHERE ColumnDefId = {doc.ColumnDefIds[1]} AND ValueNumeric IN (20, 40);
                UPDATE doc.CellValue SET ValueNumeric = NULL, IsEmpty = 1 WHERE ColumnDefId = {doc.ColumnDefIds[1]} AND ValueNumeric = 30;
                """).ConfigureAwait(true);
        }

        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        var codes = await TableRowsPagingApiTests.CodesAsync(sql, doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        using var totals = await TableRowsPagingApiTests
            .GetAsync(client, $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}/totals").ConfigureAwait(true);

        // b: 10 of row 1 (row 3 is empty on purpose); a: 7 of row 2 and 60 of row 6; c: 7 of row 4 and 50 of row 5.
        AssertUnits(totals.RootElement.GetProperty("columns"), codes[doc.ColumnDefIds[1]], (b, 10m, 1), (a, 67m, 2), (c, 57m, 2));
    }

    /// <summary>A denied unit column gives nothing away: neither its code nor its units; the unit of the template row is still used.</summary>
    [Fact]
    public async Task A_unit_column_the_reader_may_not_see_splits_nothing()
    {
        var (doc, _, _, c) = await ArrangeAsync().ConfigureAwait(true);
        var (user, denied) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: true).ConfigureAwait(true);
        var codes = await TableRowsPagingApiTests.CodesAsync(sql, doc).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var url = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";

        using var slice = await TableRowsPagingApiTests.GetAsync(client, $"{url}/compact").ConfigureAwait(true);
        Assert.DoesNotContain(denied, slice.RootElement.GetRawText(), StringComparison.Ordinal);
        using var totals = await TableRowsPagingApiTests.GetAsync(client, $"{url}/totals").ConfigureAwait(true);
        AssertUnits(totals.RootElement.GetProperty("columns"), codes[doc.ColumnDefIds[1]], (null, 160m, 5), (c, 50m, 1));
    }

    private static void AssertUnits(JsonElement columns, string code, params (int? Unit, decimal Sum, int Count)[] expected)
        => Assert.Equal(expected, UnitsOf(columns, code));

    private static (int? Unit, decimal Sum, int Count)[] UnitsOf(JsonElement columns, string code)
        => columns.GetProperty(code).TryGetProperty("units", out var units)
            ? [.. units.EnumerateArray().Select(u => (
                u.GetProperty("unitId").ValueKind == JsonValueKind.Null ? (int?)null : u.GetProperty("unitId").GetInt32(),
                decimal.Parse(u.GetProperty("sum").ToString(), CultureInfo.InvariantCulture),
                u.GetProperty("count").GetInt32()))]
            : [];

    private static string? Text(JsonElement owner, string name)
        => owner.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private async Task<(TestDocument Doc, int A, int B, int C)> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 5, rowCount: 6).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        var units = await db.Database.SqlQuery<int>($"SELECT TOP (3) Id AS Value FROM uom.Unit ORDER BY Id").ToListAsync().ConfigureAwait(false);
        var (a, b, c) = (units[0], units[1], units[2]);
        var unitColumn = doc.ColumnDefIds[2];
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Unit} WHERE Id = {unitColumn};
            UPDATE cfg.ColumnDef SET UnitId = {a} WHERE Id = {doc.ColumnDefIds[4]};
            UPDATE cfg.RowDef SET UnitId = {c} WHERE Id = {doc.RowDefIds[4]};
            """).ConfigureAwait(false);

        int?[] chosen = [b, a, b, null, null, a];
        for (var i = 0; i < chosen.Length; i++)
        {
            var (rowDef, value) = (doc.RowDefIds[i], (i + 1) * 10m);
            Assert.Equal(3, await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
                SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, {value}
                  FROM doc.TableRow AS r
                  JOIN cfg.RowDef AS d ON d.Id = {rowDef} AND d.RowKey = r.RowKey
                  JOIN cfg.ColumnDef AS c ON c.TableDefId = d.TableDefId
                 WHERE r.PeriodKey = {doc.PeriodKey.Value} AND r.TableInstanceId = {doc.TableInstanceId}
                   AND c.Id IN ({doc.ColumnDefIds[1]}, {doc.ColumnDefIds[3]}, {doc.ColumnDefIds[4]});
                """).ConfigureAwait(false));
            if (chosen[i] is { } unit)
            {
                Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueUnitId)
                    SELECT r.PeriodKey, r.Id, {unitColumn}, d.TableDefId, {unit}
                      FROM doc.TableRow AS r
                      JOIN cfg.RowDef AS d ON d.Id = {rowDef} AND d.RowKey = r.RowKey
                     WHERE r.PeriodKey = {doc.PeriodKey.Value} AND r.TableInstanceId = {doc.TableInstanceId};
                    """).ConfigureAwait(false));
            }
        }

        return (doc, a, b, c);
    }
}

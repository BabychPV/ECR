// tests/Ecr.Api.Tests/YearLayoutOpenAndEditSqlTests.StaleVersion.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A save based on an old version of a cell is refused, whatever month the cell was opened in and whoever saves first.
/// </summary>
public sealed partial class YearLayoutOpenAndEditSqlTests
{
    private const int Dec = 209912;

    /// <summary>What the late user does with the cell.</summary>
    public enum Save
    {
        /// <summary>A new value: typing, paste, fill, undo and the page-leave request all send this.</summary>
        Value,

        /// <summary>The cell is cleared.</summary>
        Clear,
    }

    /// <summary>Both users open the row, the first saves, the second saves the same cell from what he opened.</summary>
    [Theory]
    [InlineData(Shape.Year, "M11", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Year, "M11", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Year, "Shared", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Year, "Shared", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Monthly, "Shared", Jan, Nov, Save.Value, false)]
    [InlineData(Shape.Monthly, "Shared", Nov, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Dec, Jan, Save.Value, false)]
    [InlineData(Shape.Monthly, "M11", Nov, Jan, Save.Clear, false)]
    [InlineData(Shape.Monthly, "M11", Nov, Jan, Save.Value, true)]
    public async Task Second_save_from_an_old_version_is_refused(
        Shape shape, string column, int firstView, int secondView, Save save, bool sameUser)
    {
        var s = await ArrangeAsync(shape, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var other = sameUser ? null : await SignInAsync(app, s).ConfigureAwait(true);
            var second = other ?? first;
            var keys = await RowKeysAsync(s).ConfigureAwait(true);
            var firstRows = await OpenAsync(first, s, firstView).ConfigureAwait(true);
            var secondRows = await OpenAsync(second, s, secondView).ConfigureAwait(true);

            var saved = await SaveAsync(first, s, firstView, (keys[0], firstRows[keys[0]], column, "50")).ConfigureAwait(true);
            Assert.True(saved.Status == HttpStatusCode.OK, $"{saved.Status}\n{saved.Body}\n{app.ErrorsText}");
            var late = await SaveAsync(
                second, s, secondView, (keys[0], secondRows[keys[0]], column, save == Save.Clear ? null : "60")).ConfigureAwait(true);

            var stored = await StoredInRowAsync(s, keys[0], column).ConfigureAwait(true);
            Assert.True(
                late.Status == HttpStatusCode.Conflict && stored == 50m,
                $"second save: {(int)late.Status}, stored {stored?.ToString("0.##", CultureInfo.InvariantCulture) ?? "nothing"} instead of 50");
            Assert.Contains("ECR-CELL-0409", late.Body, StringComparison.Ordinal);
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>Two rows in one request, only the second is out of date: nothing of the request is stored.</summary>
    [Fact]
    public async Task One_old_row_refuses_the_whole_request()
    {
        var s = await ArrangeAsync(Shape.Monthly, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Monthly);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);
            var keys = await RowKeysAsync(s).ConfigureAwait(true);
            var november = await OpenAsync(first, s, Nov).ConfigureAwait(true);
            var january = await OpenAsync(second, s, Jan).ConfigureAwait(true);

            var saved = await SaveAsync(first, s, Nov, (keys[1], november[keys[1]], "M11", "50")).ConfigureAwait(true);
            Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
            var late = await SaveAsync(
                second, s, Jan, (keys[0], january[keys[0]], "M11", "61"), (keys[1], january[keys[1]], "M11", "62")).ConfigureAwait(true);

            Assert.Equal(
                (HttpStatusCode.Conflict, 11m, 50m),
                (late.Status, await StoredInRowAsync(s, keys[0], "M11").ConfigureAwait(true),
                    await StoredInRowAsync(s, keys[1], "M11").ConfigureAwait(true)));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// What must not change: different cells of one row from two months both succeed, from one month the second is refused
    /// (the version is of the row), and a user's own next edit succeeds.
    /// </summary>
    [Theory]
    [InlineData(Nov, Jan, HttpStatusCode.OK)]
    [InlineData(Dec, Jan, HttpStatusCode.OK)]
    [InlineData(Jan, Jan, HttpStatusCode.Conflict)]
    public async Task Different_cells_of_a_row_behave_as_before(int firstView, int secondView, HttpStatusCode expected)
    {
        var s = await ArrangeAsync(Shape.Monthly, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Monthly);
            using var first = await SignInAsync(app, s).ConfigureAwait(true);
            using var second = await SignInAsync(app, s).ConfigureAwait(true);
            var key = (await RowKeysAsync(s).ConfigureAwait(true))[0];
            var firstRows = await OpenAsync(first, s, firstView).ConfigureAwait(true);
            var secondRows = await OpenAsync(second, s, secondView).ConfigureAwait(true);

            var saved = await SaveAsync(first, s, firstView, (key, firstRows[key], "M11", "50")).ConfigureAwait(true);
            Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
            Assert.Equal(
                expected, (await SaveAsync(second, s, secondView, (key, secondRows[key], "Shared", "60")).ConfigureAwait(true)).Status);

            var version = JsonDocument.Parse(saved.Body).RootElement.GetProperty("rowVersions").GetProperty(key).GetString()!;
            if (expected == HttpStatusCode.OK)
            {
                Assert.Equal(
                    HttpStatusCode.OK, (await SaveAsync(first, s, firstView, (key, version, "M11", "51")).ConfigureAwait(true)).Status);
            }
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    private static async Task<List<string>> RowKeysAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == Jan && r.TableInstanceId == s.Doc.TableInstanceId)
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);
    }

    private static async Task<long> InstanceAsync(Scenario s, int view)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == view && i.DocumentId == s.Doc.DocumentId).Select(i => i.Id).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>Row versions the user holds after opening the table in this month.</summary>
    private static async Task<Dictionary<string, string>> OpenAsync(HttpClient client, Scenario s, int view)
    {
        var text = await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{await InstanceAsync(s, view).ConfigureAwait(false)}", UriKind.Relative))
            .ConfigureAwait(false);
        return JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray()
            .ToDictionary(r => r.GetProperty("rowKey").GetString()!, r => r.GetProperty("rowVersion").GetString()!);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SaveAsync(
        HttpClient client, Scenario s, int view, params (string RowKey, string Version, string Column, string? Value)[] cells)
    {
        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = await InstanceAsync(s, view).ConfigureAwait(false),
                periodKey = view,
                origin = "UserEdit",
                rows = cells.Select(c => new
                {
                    rowKey = c.RowKey,
                    baseVersion = c.Version,
                    cells = new[] { new { columnCode = s.Codes[c.Column], value = (object?)c.Value } },
                }).ToArray(),
            }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>The number of the cell, in whichever month it lies; more than one month is an error.</summary>
    private static async Task<decimal?> StoredInRowAsync(Scenario s, string rowKey, string column)
    {
        await using var db = s.Builder.CreateContext();
        var columnId = s.Ids[column];
        return await (
                from cell in db.CellValues.AsNoTracking()
                where cell.ColumnDefId == columnId
                join row in db.TableRows.AsNoTracking()
                    on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                where row.RowKeyValue == rowKey
                select cell.ValueNumeric)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }
}

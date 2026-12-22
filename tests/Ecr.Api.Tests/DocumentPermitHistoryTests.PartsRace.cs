// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.PartsRace.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-permit-split-lost-update: the parts of a month are saved as a whole, so the dialog says which parts it showed
/// (<c>expectedParts</c>). Parts that somebody saved in between are not replaced: 409, nothing of the request is written.
/// </summary>
/// <remarks>
/// A partial save (one part still empty) writes no total, so neither the row version nor <c>expected</c> noticed it.
/// </remarks>
public sealed partial class DocumentPermitHistoryTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    [InlineData(null, 7.0, null)] // the other one entered the second part, this one a first part
    [InlineData(5.0, 7.0, null)] // the other one finished the split, this one saves a partial one over it
    [InlineData(5.0, 7.0, 8.0)] // both finished it
    public async Task Parts_saved_by_somebody_else_in_between_are_not_replaced(double? theirsA, double? theirsB, double? mineB)
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SplitAsync(client, s, (decimal?)theirsA, (decimal?)theirsB).ConfigureAwait(true)).StatusCode);
        var total = await CellAsync(s).ConfigureAwait(true);

        // The dialog was opened before that: it showed a month that was not split.
        var mine = await SplitSeenAsync(client, s, [4m, (decimal?)mineB], [null, null]).ConfigureAwait(true);
        var body = await mine.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(mine.StatusCode == HttpStatusCode.Conflict, $"{mine.StatusCode}: {body}\n{app.ErrorsText}");
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal("ECR-CELL-0409", root.GetProperty("errorCode").GetString());
        var conflict = Assert.Single(root.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(s.RowKey, conflict.GetProperty("rowKey").GetString());
        Assert.Equal(s.DataColumnCode, conflict.GetProperty("columnCode").GetString());
        Assert.Equal(Entered((decimal?)theirsA, (decimal?)theirsB), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal(total, await CellAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    public async Task Parts_nobody_touched_are_saved_and_sending_the_stored_ones_again_is_no_conflict()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);

        // From an unsplit month, then over the own partial save, then over the full one.
        foreach (var (parts, seen) in new (decimal?[] Parts, decimal?[] Seen)[]
                 {
                     ([5m, null], [null, null]),
                     ([5m, 7.25m], [5m, null]),
                     ([6m, 7.25m], [5.0m, 7.2500m]),
                 })
        {
            var saved = await SplitSeenAsync(client, s, parts, seen).ConfigureAwait(true);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync().ConfigureAwait(true));
            Assert.Equal(Entered(parts[0], parts[1]), await StoredPartsAsync(s).ConfigureAwait(true));
        }

        // The answer of the last save was lost and the dialog sends it once more.
        var again = await SplitSeenAsync(client, s, [6m, 7.25m], [5m, 7.25m]).ConfigureAwait(true);
        Assert.True(again.StatusCode == HttpStatusCode.OK, await again.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(Entered(6m, 7.25m), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>A page left open through the update sends no <c>expectedParts</c>: it has to be reloaded, as in PATCH.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    public async Task Parts_without_the_values_the_user_saw_are_refused()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SplitAsync(client, s, 5m, null).ConfigureAwait(true)).StatusCode);

        var response = await SplitSeenAsync(client, s, [4m, null], null).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-CELL-0409.reloadPage", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(Entered(5m, null), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    private static (int PartNo, decimal? Value)[] Entered(decimal? a, decimal? b) => [(1, a), (2, b)];

    private async Task<(int PartNo, decimal? Value)[]> StoredPartsAsync(Scenario s)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PartNo, ValueNumeric FROM doc.CellPermitPart WHERE DocumentId = @id ORDER BY PartNo;";
        command.Parameters.AddWithValue("@id", s.DocumentId);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var parts = new List<(int, decimal?)>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            parts.Add((
                Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                await reader.IsDBNullAsync(1).ConfigureAwait(false) ? null : reader.GetDecimal(1)));
        }

        return [.. parts];
    }

    private async Task<HttpResponseMessage> SplitSeenAsync(HttpClient client, Scenario s, decimal?[] parts, decimal?[]? seen)
        => await client.PutAsJsonAsync(
            new Uri($"{Base(s)}/splits", UriKind.Relative),
            new
            {
                periodKey = 202601,
                items = new[]
                {
                    new
                    {
                        tableInstanceId = s.TableInstanceId,
                        rowKey = s.RowKey,
                        columnCode = s.DataColumnCode,
                        baseVersion = await RowVersionAsync(s).ConfigureAwait(false),
                        parts,
                        expectedParts = seen,
                    },
                },
            }).ConfigureAwait(false);
}

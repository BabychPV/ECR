// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.PartsRaceMore.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-permit-split-lost-update, the other cases of the rule: clearing a cell, a quarter and a year, the permit of the header,
/// one stale cell among several, two people at the same moment, and the number of commands.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>Clearing a cell takes its parts away, so it says which parts were on screen, as the dialog does.</summary>
    /// <remarks>Mutation: drop the comparison in <c>ClearPartsOfClearedCellsAsync</c>: 200 and somebody else's part is gone.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    [InlineData(null, 7.0)] // a part of an unfinished split: the cell itself has not changed
    [InlineData(5.0, 7.0)] // the same total, other parts
    public async Task Clearing_a_cell_does_not_remove_parts_the_person_has_not_seen(double? theirsA, double theirsB)
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SplitAsync(client, s, (decimal?)theirsA, (decimal)theirsB).ConfigureAwait(true)).StatusCode);

        // `[]` — the page showed no parts; no field at all — a page or a client that does not know about them.
        foreach (var (seen, key) in new (decimal?[]? Seen, string Key)[]
                 {
                     ([], "err.ECR-CELL-0409.batchStale"),
                     (null, "err.ECR-CELL-0409.reloadPage"),
                 })
        {
            var refused = await ClearSeenAsync(client, s, seen).ConfigureAwait(true);
            var body = await refused.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, $"{refused.StatusCode}: {body}\n{app.ErrorsText}");
            var root = JsonDocument.Parse(body).RootElement;
            Assert.Equal(key, root.GetProperty("messageKey").GetString());
            if (seen is not null)
            {
                var conflict = Assert.Single(root.GetProperty("conflicts").EnumerateArray());
                Assert.Equal((s.RowKey, s.DataColumnCode), (conflict.GetProperty("rowKey").GetString(), conflict.GetProperty("columnCode").GetString()));
                Assert.Equal(await RowVersionAsync(s).ConfigureAwait(true), conflict.GetProperty("currentVersion").GetString());
                Assert.Equal(
                    [(decimal?)theirsA, (decimal)theirsB],
                    conflict.GetProperty("theirParts").EnumerateArray().Select(DecimalOf));
            }

            Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
            Assert.Equal(Entered((decimal?)theirsA, (decimal)theirsB), await StoredPartsAsync(s).ConfigureAwait(true));
        }

        // The person has seen them now and still clears the cell: the parts go, and the journal keeps what they were.
        var cleared = await ClearSeenAsync(client, s, [(decimal?)theirsA, (decimal)theirsB]).ConfigureAwait(true);
        Assert.True(cleared.StatusCode == HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Null(await CellAsync(s).ConfigureAwait(true));
        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));
        var journal = JsonDocument.Parse(await AuditAsync(s, "Remove", "CellPermitPart").ConfigureAwait(true)).RootElement;
        Assert.Equal((s.RowKey, s.DataColumnCode), (journal.GetProperty("rowKey").GetString(), journal.GetProperty("column").GetString()));
        Assert.Equal(
            [(decimal?)theirsA, (decimal)theirsB],
            journal.GetProperty("parts").EnumerateArray().Select(p => DecimalOf(p.GetProperty("value"))));
    }

    /// <summary>The rule does not depend on what the value is divided by: a quarter, a year, a permit of the header.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    [InlineData("2026-01-31", "2026-01-15", true)]
    [InlineData("2026-03-31", "2026-02-15", false)]
    [InlineData("2026-03-31", "2026-02-15", true)]
    [InlineData("2026-12-31", "2026-07-01", false)]
    [InlineData("2026-12-31", "2026-07-01", true)]
    public async Task Parts_of_a_quarter_a_year_and_a_header_permit_are_not_replaced_either(string periodEnd, string from, bool header)
    {
        var s = await ArrangeAsync(rowBase: header ? null : "year").ConfigureAwait(true);
        await SetPeriodEndAsync(s, periodEnd).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var added = header
            ? await AddHeaderAsync(client, s, s.MidJanId, from).ConfigureAwait(true)
            : await AddRowAsync(client, s, s.MidJanId, from).ConfigureAwait(true);
        Assert.True(added.StatusCode == HttpStatusCode.OK, await added.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.OK, (await SplitAsync(client, s, null, 7m).ConfigureAwait(true)).StatusCode);

        var split = await SplitSeenAsync(client, s, [4m, null], [null, null]).ConfigureAwait(true);
        var clear = await ClearSeenAsync(client, s, []).ConfigureAwait(true);

        Assert.Equal((HttpStatusCode.Conflict, HttpStatusCode.Conflict), (split.StatusCode, clear.StatusCode));
        Assert.Equal(Entered(null, 7m), await StoredPartsAsync(s).ConfigureAwait(true));
        Assert.Equal(12m, await CellAsync(s).ConfigureAwait(true));
    }

    /// <summary>One cell of several is stale: the answer names exactly it, and none of the others is written.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    public async Task One_stale_cell_among_several_is_named_and_nothing_is_written()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var columns = await MoreColumnsAsync(s, 4).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SplitManyAsync(client, s, [columns[2]], [null, 7m], [null, null]).ConfigureAwait(true)).StatusCode);

        var response = await SplitManyAsync(client, s, columns, [4m, 5m], [null, null]).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        var conflict = Assert.Single(JsonDocument.Parse(body).RootElement.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(columns[2], conflict.GetProperty("columnCode").GetString());
        Assert.Equal(Entered(null, 7m), await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>Two people save the same month at the same moment: one is saved, the other one is told. 20 rounds.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    public async Task Of_two_people_at_the_same_moment_exactly_one_is_saved()
    {
        const int Rounds = 20;
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var one = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var two = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(one, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);

        for (var round = 1; round <= Rounds; round++)
        {
            var seen = (await StoredPartsAsync(s).ConfigureAwait(true)).Select(p => p.Value).ToArray();

            // Unfinished splits: neither the total nor the version of the row changes, only the parts can tell. Every third
            // round the second person clears the cell instead.
            var clears = round % 3 == 0;
            var answers = await Task.WhenAll(
                SplitSeenAsync(one, s, [round, null], seen),
                clears ? ClearSeenAsync(two, s, seen) : SplitSeenAsync(two, s, [null, 100 + round], seen)).ConfigureAwait(true);
            var codes = answers.Select(a => a.StatusCode).ToList();
            var stored = await StoredPartsAsync(s).ConfigureAwait(true);

            Assert.True(
                codes.Count(c => c == HttpStatusCode.OK) == 1 && codes.Count(c => c == HttpStatusCode.Conflict) == 1,
                $"round {round}: {string.Join(", ", codes)}\n{await answers[0].Content.ReadAsStringAsync().ConfigureAwait(true)}\n{await answers[1].Content.ReadAsStringAsync().ConfigureAwait(true)}");
            Assert.Equal(
                codes[0] == HttpStatusCode.OK ? Entered(round, null) : clears ? [] : Entered(null, 100 + round),
                stored);
        }
    }

    /// <summary>The check of the parts is one question for all cells of a table, for a save and for clearing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-permit-split-lost-update")]
    public async Task The_parts_are_asked_for_once_whatever_the_number_of_cells()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var columns = await MoreColumnsAsync(s, 12).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);

        async Task<int> PartReadsAsync(Func<Task<HttpResponseMessage>> send)
        {
            using var counter = new SqlClientCommandCounter(
                new CommandTally(), c => c.CommandText.Contains("doc.CellPermitPart WITH (UPDLOCK)", StringComparison.Ordinal));
            var response = await send().ConfigureAwait(true);
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync().ConfigureAwait(true));
            return counter.Tally.Snapshot().Total;
        }

        Assert.Equal(1, await PartReadsAsync(() => SplitManyAsync(client, s, [columns[0]], [4m, 5m], [])).ConfigureAwait(true));
        Assert.Equal(1, await PartReadsAsync(() => SplitManyAsync(client, s, columns, [6m, 7m], [], [4m, 5m])).ConfigureAwait(true));
        Assert.Equal(1, await PartReadsAsync(() => ClearSeenAsync(client, s, [6m, 7m], columns)).ConfigureAwait(true));
        Assert.Empty(await StoredPartsAsync(s).ConfigureAwait(true));
    }

    private static decimal? DecimalOf(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture),
            _ => value.GetDecimal(),
        };

    private async Task SetPeriodEndAsync(Scenario s, string end)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE p SET PeriodEnd = @end
              FROM doc.Period AS p JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
             WHERE d.Id = @id AND p.PeriodKey = 202601;
            """;
        command.Parameters.AddWithValue("@id", s.DocumentId);
        command.Parameters.AddWithValue("@end", end);
        Assert.Equal(1, await command.ExecuteNonQueryAsync().ConfigureAwait(false));
    }

    /// <summary>More number columns of the same table; the cells of the row hold 12, as the first one does.</summary>
    private async Task<IReadOnlyList<string>> MoreColumnsAsync(Scenario s, int count)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var table = await db.ColumnDefs.Where(c => c.Id == s.DataColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var columns = Enumerable.Range(1, count)
            .Select(i => new ColumnDef(table, EcrCode.Create($"X{i}_{tag}"), Text($"Extra {i}"), 20 + i, CellDataType.Decimal))
            .ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CellValues.AddRange(columns.Select(c => new CellValue(
            new CellAddress(new PeriodKey(202601), s.RowId, c.Id), table, new CellValueData { ValueNumeric = 12m })));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return [.. columns.Select(c => c.Code.ToString())];
    }

    private async Task<HttpResponseMessage> SplitManyAsync(
        HttpClient client, Scenario s, IReadOnlyList<string> columns, decimal?[] parts, decimal?[] seen, decimal?[]? seenOfFirst = null)
    {
        var version = await RowVersionAsync(s).ConfigureAwait(false);
        return await client.PutAsJsonAsync(
            new Uri($"{Base(s)}/splits", UriKind.Relative),
            new
            {
                periodKey = 202601,
                items = columns.Select((code, i) => new
                {
                    tableInstanceId = s.TableInstanceId,
                    rowKey = s.RowKey,
                    columnCode = code,
                    baseVersion = version,
                    parts,
                    expectedParts = i == 0 && seenOfFirst is not null ? seenOfFirst : seen,
                }).ToArray(),
            }).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> ClearSeenAsync(
        HttpClient client, Scenario s, decimal?[]? seen, IReadOnlyList<string>? columns = null)
        => await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.TableInstanceId,
                periodKey = 202601,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = await RowVersionAsync(s).ConfigureAwait(false),
                        cells = (columns ?? [s.DataColumnCode])
                            .Select(code => new { columnCode = code, value = (object?)null, expectedParts = seen }).ToArray(),
                    },
                },
            }).ConfigureAwait(false);
}

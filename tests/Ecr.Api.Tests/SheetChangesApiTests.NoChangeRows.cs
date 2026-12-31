// tests/Ecr.Api.Tests/SheetChangesApiTests.NoChangeRows.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A row in which a save changes nothing raises no version and claims none. Another person may save the same row between what this save has read and its
/// write: their value stays, and the answer names the version this person has seen, so that the next edit is refused and not laid over it.
/// </summary>
public sealed partial class SheetChangesApiTests
{
    /// <summary>The same value again, or a clearing of an empty cell, while the other person enters 42 in that very cell.</summary>
    /// <param name="stored">The value before; <c>null</c> - none.</param>
    /// <remarks>Mutation: leave the cells of such a row in the write - the value of the other person is gone in both cases.</remarks>
    [Theory]
    [InlineData("10")]
    [InlineData(null)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task A_save_that_changes_nothing_leaves_what_another_person_entered_meanwhile(string? stored)
    {
        await using var w = await RaceAsync(stored).ConfigureAwait(true);
        w.Between.Arm(() => w.SaveAsync(w.Bob, [(0, w.Number, "42")]));

        var answer = await w.SaveAsync(w.Alice, [(0, w.Number, stored)]).ConfigureAwait(true);

        Assert.True(w.Between.Done);
        Assert.Equal(42m, await w.StoredAsync(0).ConfigureAwait(true));
        Assert.Equal(w.Versions[w.Keys[0]], answer.GetProperty("rowVersions").GetProperty(w.Keys[0]).GetString());
        await w.NextEditIsRefusedAsync(answer).ConfigureAwait(true);
    }

    /// <summary>The other person changes another cell of the row. The answer must not name their version: this person does not see their value.</summary>
    /// <remarks>Mutation: read the versions after the commit - the next edit is accepted.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task The_next_edit_after_a_save_that_changed_nothing_is_refused_when_the_row_has_changed()
    {
        await using var w = await RaceAsync("10").ConfigureAwait(true);
        w.Between.Arm(() => w.SaveAsync(w.Bob, [(0, w.Text, "theirs")]));

        var answer = await w.SaveAsync(w.Alice, [(0, w.Number, "10")]).ConfigureAwait(true);

        Assert.True(w.Between.Done);
        await w.NextEditIsRefusedAsync(answer).ConfigureAwait(true);
    }

    /// <summary>One row is written, the other is not: each has the version it is to have, and the value of the other person stays.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task Beside_a_row_that_is_written_the_unchanged_one_keeps_the_version_that_was_seen()
    {
        await using var w = await RaceAsync("10").ConfigureAwait(true);
        w.Between.Arm(() => w.SaveAsync(w.Bob, [(0, w.Number, "42")]));

        var answer = await w.SaveAsync(w.Alice, [(0, w.Number, "10"), (1, w.Number, "7")]).ConfigureAwait(true);

        Assert.True(w.Between.Done);
        Assert.Equal(42m, await w.StoredAsync(0).ConfigureAwait(true));
        Assert.Equal(7m, await w.StoredAsync(1).ConfigureAwait(true));
        await w.NextEditIsRefusedAsync(answer).ConfigureAwait(true);
        await w.SaveAsync(w.Alice, [(1, w.Number, "8")], Version(answer, w.Keys[1])).ConfigureAwait(true);
    }

    /// <summary>An unchanged cell of a row that is written is covered by the version of the row: the whole save is refused.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task An_unchanged_cell_beside_a_changed_one_is_refused_with_its_row()
    {
        await using var w = await RaceAsync("10").ConfigureAwait(true);
        w.Between.Arm(() => w.SaveAsync(w.Bob, [(0, w.Number, "42")]));

        var (status, body) = await w.SendAsync(w.Alice, [(0, w.Number, "10"), (0, w.Text, "mine")], null).ConfigureAwait(true);

        Assert.True(w.Between.Done);
        Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}");
        Assert.Equal(42m, await w.StoredAsync(0).ConfigureAwait(true));
    }

    /// <summary>A source writes two tables at once and one of them does not change: what a person entered there meanwhile stays, the other is written.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task Of_two_tables_written_at_once_the_unchanged_one_is_left_alone()
    {
        await using var w = await RaceAsync("10").ConfigureAwait(true);
        await using var db = sql.CreateContext();
        var second = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == w.S.Period && r.Id == w.S.Table2RowId).Select(r => new { r.TableInstanceId, r.RowKeyValue }).SingleAsync()
            .ConfigureAwait(true);
        var column = await db.ColumnDefs.Where(c => c.Id == w.S.Table2ColumnId).Select(c => new { c.Code, c.DataType }).SingleAsync().ConfigureAwait(true);
        object value = column.DataType == CellDataType.Decimal ? 7m : "7";
        await using var scope = w.App.Services.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(true);
        w.Between.Of = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        w.Between.Arm(() => w.SaveAsync(w.Bob, [(0, w.Number, "42")]));

        var outcomes = await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleManyAsync(
            [
                new PatchCellsRequest(w.S.Table1InstanceId, w.S.Period, CellChangeOrigins.Integration, [new PatchRow(w.Keys[0], w.Versions[w.Keys[0]], [new PatchCell(w.Number, 10m)])]),
                new PatchCellsRequest(
                    second.TableInstanceId, w.S.Period, CellChangeOrigins.Integration,
                    [new PatchRow(second.RowKeyValue, await VersionOfAsync(w.S.Table2RowId).ConfigureAwait(true), [new PatchCell(column.Code, value)])]),
            ],
            CancellationToken.None).ConfigureAwait(true);

        Assert.True(w.Between.Done);
        Assert.All(outcomes, o => Assert.Null(o.Refusal));
        Assert.Equal(42m, await w.StoredAsync(0).ConfigureAwait(true));
        Assert.True(await db.CellValues.AsNoTracking().AnyAsync(
            c => c.PeriodKeyValue == w.S.Period && c.TableRowId == w.S.Table2RowId && c.ColumnDefId == w.S.Table2ColumnId).ConfigureAwait(true));

        async Task<string> VersionOfAsync(long rowId)
            => Convert.ToBase64String(await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == w.S.Period && r.Id == rowId).Select(r => r.RowVersion).SingleAsync().ConfigureAwait(false));
    }

    private static string Version(JsonElement answer, string rowKey) => answer.GetProperty("rowVersions").GetProperty(rowKey).GetString()!;

    /// <summary>Two persons with the table open; the first row holds the given number.</summary>
    private async Task<Race> RaceAsync(string? stored)
    {
        var s = await ArrangeAsync().ConfigureAwait(false);
        var between = new BeforeTheWrite();
        var app = new EcrApiFactory(sql) { ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(o => o.AddInterceptors(between)) };
        var alice = await SignedInAsync(app, s.Alice.UserName).ConfigureAwait(false);
        var bob = await SignedInAsync(app, s.Bob.UserName).ConfigureAwait(false);
        var (number, versions) = await OpenSliceAsync(alice, s, app).ConfigureAwait(false);
        var keys = versions.Keys.Order(StringComparer.Ordinal).ToList();
        if (stored is not null)
        {
            await PatchAsync(alice, s, keys[0], versions[keys[0]], number, stored, app).ConfigureAwait(false);
            (_, versions) = await OpenSliceAsync(alice, s, app).ConfigureAwait(false);
        }

        await using var db = sql.CreateContext();
        var columns = await db.ColumnDefs
            .Where(c => db.TableInstances.Any(i => i.Id == s.Table1InstanceId && i.TableDefId == c.TableDefId))
            .OrderBy(c => c.Ordinal).Select(c => new { c.Id, c.Code }).ToListAsync().ConfigureAwait(false);
        return new Race(sql, s, app, alice, bob, between, columns[0].Code, number, columns[^1].Id, keys, versions);
    }

    private sealed record Race(
        SqlServerFixture Sql, Scenario S, EcrApiFactory App, HttpClient Alice, HttpClient Bob, BeforeTheWrite Between,
        string Text, string Number, int NumberId, List<string> Keys, Dictionary<string, string> Versions) : IAsyncDisposable
    {
        /// <summary>Saves with the versions seen when the table was opened, or with the given one.</summary>
        public async Task<(HttpStatusCode Status, string Body)> SendAsync(
            HttpClient client, (int Row, string Column, string? Value)[] cells, string? version)
        {
            using var response = await client.PatchAsJsonAsync(new Uri($"/api/v1/documents/{Num(S.DocumentId)}/cells", UriKind.Relative), new
            {
                tableInstanceId = S.Table1InstanceId,
                periodKey = S.Period,
                origin = "UserEdit",
                rows = cells.GroupBy(c => c.Row).Select(g => new
                {
                    rowKey = Keys[g.Key],
                    baseVersion = version ?? Versions[Keys[g.Key]],
                    cells = g.Select(c => new { columnCode = c.Column, value = (object?)c.Value }),
                }),
            }).ConfigureAwait(false);
            return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        public async Task<JsonElement> SaveAsync(HttpClient client, (int Row, string Column, string? Value)[] cells, string? version = null)
        {
            var (status, body) = await SendAsync(client, cells, version).ConfigureAwait(false);
            Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{App.ErrorsText}");
            return JsonDocument.Parse(body).RootElement;
        }

        public async Task NextEditIsRefusedAsync(JsonElement answer)
        {
            var (status, body) = await SendAsync(Alice, [(0, Number, "11")], Version(answer, Keys[0])).ConfigureAwait(false);
            Assert.True(status == HttpStatusCode.Conflict, $"The next edit: {status}: {body}");
        }

        public async Task<decimal?> StoredAsync(int row)
        {
            await using var db = Sql.CreateContext();
            var key = Keys[row];
            return await db.Database.SqlQuery<decimal?>(
                $"""
                SELECT (SELECT c.ValueNumeric FROM doc.TableRow AS r JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                         WHERE r.PeriodKey = {S.Period} AND r.TableInstanceId = {S.Table1InstanceId} AND r.RowKey = {key} AND c.ColumnDefId = {NumberId}) AS Value
                """).SingleAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            Alice.Dispose();
            Bob.Dispose();
            await App.DisposeAsync().ConfigureAwait(false);
        }
    }
}

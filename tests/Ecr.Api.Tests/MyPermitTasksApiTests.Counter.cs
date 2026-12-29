// tests/Ecr.Api.Tests/MyPermitTasksApiTests.Counter.cs
using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F352: the button asks for its number on every page of everybody. A search takes a few places of a permit and looks at the others only when these do not
/// answer; people who ask for the number share the places found, never the answer.
/// </summary>
public sealed partial class MyPermitTasksApiTests
{
    /// <summary>More places than the first look takes, and the one that counts is behind them.</summary>
    private const int Many = 12;

    [Theory]
    [InlineData("")]
    [InlineData("?counter=true")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task A_place_behind_many_that_went_on_to_another_permit_is_found(string query)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var permit = await kit.PermitAsync("BEHIND", 5).ConfigureAwait(true);
        for (var i = 0; i < Many; i++)
        {
            await kit.FollowInRowAsync(await kit.UseInRowAsync(permit).ConfigureAwait(true), next, 5).ConfigureAwait(true);
        }

        await kit.UsedAsync("LATER", 7).ConfigureAwait(true);
        Assert.Equal([("LATER", 7)], (await kit.TasksAsync(kit.Editor, query).ConfigureAwait(true)).Tasks);

        await kit.UseInRowBeforeAsync(permit).ConfigureAwait(true);
        Assert.Equal([("BEHIND", 5), ("LATER", 7)], (await kit.TasksAsync(kit.Editor, query).ConfigureAwait(true)).Tasks);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?counter=true")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task A_place_behind_many_that_the_reader_may_not_see_is_found(string query)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var permit = await kit.PermitAsync("BEHIND", 5).ConfigureAwait(true);
        for (var i = 0; i < Many; i++)
        {
            await kit.UseInRowAsync(permit).ConfigureAwait(true);
        }

        var reader = await kit.LimitedUserAsync("column").ConfigureAwait(true);
        Assert.Empty((await kit.TasksAsync(reader, query).ConfigureAwait(true)).Tasks);

        await kit.UseInOtherColumnBeforeAsync(permit).ConfigureAwait(true);
        Assert.Equal([("BEHIND", 5)], (await kit.TasksAsync(reader, query).ConfigureAwait(true)).Tasks);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task A_hundred_requests_of_ten_people_are_one_search()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-1", 3).ConfigureAwait(true);
        await kit.UsedAsync("P-2", 4).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var people = new List<HttpClient>();
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var name = await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View"], project: true).ConfigureAwait(true);
                people.Add(await Kit.SignInAsync(app, name).ConfigureAwait(true));
            }

            var searches = 0;
            bool Count(DbCommand command)
            {
                if (command.CommandText.Contains("@due", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref searches);
                }

                return false;
            }

            using (new SqlClientCommandCounter(new CommandTally(), Count))
            {
                var answers = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => NumbersAsync(people[i % 10], "?counter=true"))).ConfigureAwait(true);
                Assert.All(answers, a => Assert.Equal(["P-1", "P-2"], a));
                Assert.Equal(1, Volatile.Read(ref searches));

                // The list itself is asked anew.
                await NumbersAsync(people[0], string.Empty).ConfigureAwait(true);
                Assert.Equal(2, Volatile.Read(ref searches));
            }
        }
        finally
        {
            people.ForEach(p => p.Dispose());
        }
    }

    /// <summary>Somebody who sees all has asked before; the kept places give nobody else more than they may see.</summary>
    [Theory]
    [InlineData("column")]
    [InlineData("registry")]
    [InlineData("project")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task The_kept_places_do_not_count_for_who_may_not_see_them(string limit)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-1", 3).ConfigureAwait(true);
        var name = limit == "project"
            ? await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View"], project: false).ConfigureAwait(true)
            : await kit.LimitedUserAsync(limit).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var editor = await Kit.SignInAsync(app, kit.Editor).ConfigureAwait(true);
        using var reader = await Kit.SignInAsync(app, name).ConfigureAwait(true);

        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
        Assert.Empty(await NumbersAsync(reader, "?counter=true").ConfigureAwait(true));
        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
    }

    /// <summary>A change in a document may take five minutes to reach the number, unless somebody looks at the list; a saved permit none.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F352")]
    public async Task The_number_is_new_after_a_look_at_the_list_and_when_a_permit_was_saved()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-1", 3).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var editor = await Kit.SignInAsync(app, kit.Editor).ConfigureAwait(true);
        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));

        await kit.UsedAsync("P-2", 4).ConfigureAwait(true);
        Assert.Equal(["P-1"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
        Assert.Equal(["P-1", "P-2"], await NumbersAsync(editor, string.Empty).ConfigureAwait(true));

        Assert.Equal(["P-1", "P-2"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));

        await kit.UsedAsync("P-3", 5).ConfigureAwait(true);
        Assert.Equal(["P-1", "P-2"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
        await kit.SavedAsync().ConfigureAwait(true);
        Assert.Equal(["P-1", "P-2", "P-3"], await NumbersAsync(editor, "?counter=true").ConfigureAwait(true));
    }

    private static async Task<string[]> NumbersAsync(HttpClient client, string query)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(new Uri(Route + query, UriKind.Relative)).ConfigureAwait(false);
        return [.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("number").GetString()!)];
    }

    internal sealed partial class Kit
    {
        /// <summary>The permit in the first column of the template, in a row of the month before.</summary>
        public async Task UseInOtherColumnBeforeAsync(long permit)
        {
            await using var db = _sql.CreateContext();
            var (period, key, column) = (_before.PeriodKey.Value, _keys[_row++], Document.ColumnDefIds[0]);
            await db.Database.ExecuteSqlAsync(
                $"""
                 DECLARE @row bigint = (SELECT Id FROM doc.TableRow WHERE PeriodKey = {period} AND TableInstanceId = {_before.TableInstanceId} AND RowKey = {key});
                 DELETE FROM doc.CellValue WHERE PeriodKey = {period} AND TableRowId = @row AND ColumnDefId = {column};
                 INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueRegistryEntryId)
                 VALUES ({period}, @row, {column}, {Document.TableDefId}, {permit});
                 """).ConfigureAwait(false);
        }

        /// <summary>What every handler that saves a permit does to its registry.</summary>
        public async Task SavedAsync()
        {
            await using var db = _sql.CreateContext();
            (await db.RegistryDefs.SingleAsync(r => r.Id == _ids.Registry).ConfigureAwait(false)).BumpDataRevision();
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }
}

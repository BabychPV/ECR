// tests/Ecr.Api.Tests/MyPermitTasksRunSqlTests.cs
using System.Data.Common;
using System.Diagnostics;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>F295: what the permits of "My tasks" cost. The button in the header asks for them on every page.</summary>
[Collection("SqlServer")]
public sealed class MyPermitTasksRunSqlTests(SqlServerFixture sql, ITestOutputHelper output)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task One_permit_and_ten_cost_the_same_commands_and_few_pages()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-00", 3).ConfigureAwait(true);
        var (one, onePages) = await CostAsync(kit, 1).ConfigureAwait(true);

        for (var i = 1; i < 10; i++)
        {
            await kit.UsedAsync($"P-{i:D2}", 3 + i).ConfigureAwait(true);
        }

        var (ten, tenPages) = await CostAsync(kit, 10).ConfigureAwait(true);
        output.WriteLine($"one permit: {one.Count} commands, {onePages} pages; ten: {ten.Count} commands, {tenPages} pages");

        foreach (var command in ten)
        {
            output.WriteLine(command.ReplaceLineEndings(" ")[..Math.Min(command.Length, 160)]);
        }

        // Its own commands are two: the types of permits, then one batch; the others read the profile of the caller and the limits of the documents.
        Assert.Equal(one, ten);
        Assert.Equal(2, ten.Count(c => c.Contains("PermitTypeDef", StringComparison.Ordinal) || c.Contains("@permit", StringComparison.Ordinal)));
        Assert.True(ten.Count <= 6, $"The request sent {ten.Count} commands.");

        // Most of the pages are the temporary tables of the batch.
        Assert.True(tenPages is > 0 and < 5_000, $"Ten permits read {tenPages} pages.");
        Assert.True(tenPages - onePages < 9 * 200, $"One permit read {onePages} pages, ten read {tenPages}.");
    }

    /// <summary>The header asks this on every page: neither the versions of a template nor the documents of a project may multiply the pages.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task Fifty_template_versions_and_eight_thousand_documents_are_read_once()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("IN-ROW", 3).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("IN-HEADER", 4).ConfigureAwait(true)).ConfigureAwait(true);
        var (few, _) = await CostAsync(kit, 2).ConfigureAwait(true);

        await kit.GrowAsync(versions: 50, documents: 8_000).ConfigureAwait(true);
        var clock = Stopwatch.StartNew();
        var (many, pages) = await CostAsync(kit, 2).ConfigureAwait(true);
        output.WriteLine($"{many.Count} commands, {pages} pages, {clock.ElapsedMilliseconds} ms with two requests and two readings");

        Assert.Equal(few, many);
        Assert.True(pages is > 0 and < 12_000, $"Two permits read {pages} pages.");
    }

    /// <summary>The commands of the second request of a person (the first one reads the profile), and the pages of the batch.</summary>
    private async Task<(List<string> Commands, long Pages)> CostAsync(MyPermitTasksApiTests.Kit kit, int expected)
    {
        // The template of the test is a draft, whose structure is kept for this window only: a slow machine would read it again in between.
        using var app = new EcrApiFactory(sql, revisionWindow: TimeSpan.FromMinutes(10));
        using var client = await MyPermitTasksApiTests.Kit.SignInAsync(app, kit.Editor).ConfigureAwait(false);
        var url = new Uri("/api/v1/me/permit-tasks", UriKind.Relative);
        using (var warm = await client.GetAsync(url).ConfigureAwait(false))
        {
            Assert.True(warm.IsSuccessStatusCode, app.ErrorsText);
        }

        var trace = ActivityTraceId.CreateRandom();
        var commands = new List<string>();
        bool Mine(DbCommand command)
        {
            if (Activity.Current?.TraceId != trace)
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(command.CommandText);
            }

            return true;
        }

        using (new SqlClientCommandCounter(new CommandTally(), Mine))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            Assert.True(response.IsSuccessStatusCode, app.ErrorsText);
        }

        await using var db = sql.CreateContext();
        var store = new PermitTaskStore(db);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        async Task<int> ReadAsync()
            => (await store.ListAsync([kit.Registry], [kit.Document.ProjectId], today, today.AddDays(30), false, CancellationToken.None).ConfigureAwait(false)).Count;
        await db.Database.OpenConnectionAsync().ConfigureAwait(false);
        await ReadAsync().ConfigureAwait(false);
        var session = (await db.Database.SqlQueryRaw<int>("SELECT CAST(@@SPID AS int) AS Value").ToListAsync().ConfigureAwait(false)).Single();
        var before = await PagesReadAsync(session).ConfigureAwait(false);
        Assert.Equal(expected, await ReadAsync().ConfigureAwait(false));
        var pages = await PagesReadAsync(session).ConfigureAwait(false) - before;
        lock (commands)
        {
            return ([.. commands], pages);
        }
    }

    /// <summary>Pages the session has read so far, asked on a connection of its own.</summary>
    private async Task<long> PagesReadAsync(int session)
    {
        await using var other = sql.CreateContext();
        return (await other.Database
            .SqlQuery<long>($"SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = {session}")
            .ToListAsync().ConfigureAwait(false)).Single();
    }
}

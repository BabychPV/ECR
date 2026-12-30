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
            var text = command.ReplaceLineEndings(" ");
            output.WriteLine(text[..Math.Min(text.Length, 160)]);
        }

        // Its own commands are two: the types of permits, then one batch; the others read the profile of the caller and the limits of the documents.
        Assert.Equal(one, ten);
        Assert.Equal(2, ten.Count(c => c.Contains("PermitTypeDef", StringComparison.Ordinal) || c.Contains("@due", StringComparison.Ordinal)));
        // The seventh reads the data revisions of the registries, so that the exact list also renews the number on the button (F352): one command for all
        // registries, however many permits there are.
        Assert.True(ten.Count <= 7, $"The request sent {ten.Count} commands.");

        // About 2,300 pages are the eight table variables themselves, which the server creates in every call (270 to 350 each); the rest is the data.
        Assert.True(tenPages is > 0 and < 3_500, $"Ten permits read {tenPages} pages.");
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
        output.WriteLine($"{many.Count} commands, {pages} pages, {clock.ElapsedMilliseconds} ms with two requests and four readings");

        Assert.Equal(few, many);
        Assert.True(pages is > 0 and < 4_300, $"Two permits read {pages} pages.");
    }

    /// <summary>Projects that nobody asks about cost nothing: a look for each of their months and documents was a third of all pages.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F376")]
    public async Task Four_hundred_other_projects_cost_no_pages()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("P-ONE", 3).ConfigureAwait(true);
        await kit.UsedAsync("P-TWO", 4).ConfigureAwait(true);
        var (_, before) = await CostAsync(kit, 2).ConfigureAwait(true);

        await kit.AddOtherProjectsAsync(400).ConfigureAwait(true);
        try
        {
            var (_, after) = await CostAsync(kit, 2).ConfigureAwait(true);
            output.WriteLine($"{before} pages, with 400 other projects {after}");

            // The table of months is read once, so its own few pages may be added.
            Assert.True(after - before < 300, $"{before} pages before, {after} with 400 other projects.");
        }
        finally
        {
            await kit.RemoveOtherProjectsAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Documents of another project created between ours, each with a permit in its header, cost nothing: the search goes from the permits that end soon to the
    /// documents, not over all header values between our first and our last document.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F376")]
    public async Task Header_values_of_foreign_documents_between_ours_cost_no_pages()
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("IN-ROW", 3).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("IN-HEADER", 4).ConfigureAwait(true)).ConfigureAwait(true);
        var later = await kit.PermitAsync("MUCH-LATER", 900).ConfigureAwait(true);
        var (_, before) = await CostAsync(kit, 2).ConfigureAwait(true);
        try
        {
            await kit.AddForeignDocumentsBetweenAsync(2_000, later).ConfigureAwait(true);
            var (_, once) = await CostAsync(kit, 2).ConfigureAwait(true);
            await kit.AddForeignDocumentsBetweenAsync(18_000, later).ConfigureAwait(true);
            var (_, tenTimes) = await CostAsync(kit, 2).ConfigureAwait(true);
            output.WriteLine($"{before} pages, {once} with 2,000 foreign documents between ours, {tenTimes} with 20,000");

            Assert.True(once - before < 100, $"{before} pages before, {once} with 2,000 foreign documents.");
            Assert.True(tenTimes - before < 100, $"{before} pages before, {tenTimes} with 20,000 foreign documents.");
        }
        finally
        {
            await kit.RemoveForeignDocumentsAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// F376: an owner of a hundred documents, each looked at by itself and each with a permit of its own, costs the commands of an owner of one; in the list
    /// and in the number, also from the places that everybody shares. After one of the hundred is handed over the number costs one look more, once.
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("?counter=true", false)]
    [InlineData("?counter=true", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F376")]
    public async Task An_owner_of_a_hundred_documents_costs_the_commands_of_an_owner_of_one(string query, bool isShared)
    {
        var kit = await MyPermitTasksApiTests.Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("P-000", 3).ConfigureAwait(true)).ConfigureAwait(true);
        var owner = await kit.OwnerAsync().ConfigureAwait(true);
        if (!isShared)
        {
            await kit.ParticipantAsync(owner).ConfigureAwait(true);
        }

        await kit.GiveDocumentAsync(owner).ConfigureAwait(true);
        await kit.ShowOwnDocumentsOnlyAsync().ConfigureAwait(true);
        var one = await CommandsAsync(1).ConfigureAwait(true);

        await kit.OwnMoreAsync(99).ConfigureAwait(true);
        var hundred = await CommandsAsync(100).ConfigureAwait(true);
        output.WriteLine($"one document: {one} commands, a hundred: {hundred}");
        Assert.Equal(one, hundred);

        async Task<int> CommandsAsync(int expected)
        {
            using var app = new EcrApiFactory(sql, revisionWindow: TimeSpan.FromMinutes(10));
            using var client = await MyPermitTasksApiTests.Kit.SignInAsync(app, owner).ConfigureAwait(false);
            if (isShared)
            {
                await MyPermitTasksApiTests.Kit.ManyAskAsync(app).ConfigureAwait(false);
            }

            // The first request reads the profile and the template, and keeps the places for the number.
            var url = new Uri($"/api/v1/me/permit-tasks{query}{(query.Length == 0 ? '?' : '&')}limit=200", UriKind.Relative);
            using (var warm = await client.GetAsync(url).ConfigureAwait(false))
            {
                Assert.True(warm.IsSuccessStatusCode, app.ErrorsText);
            }

            var commands = await CountAsync(app, client, url, expected).ConfigureAwait(false);
            Assert.InRange(commands, 1, 12);
            if (isShared && expected > 1)
            {
                await kit.HandOverLastAsync().ConfigureAwait(false);
                var after = await CountAsync(app, client, url, expected - 1).ConfigureAwait(false);
                output.WriteLine($"the first number after a document was handed over: {after} commands");
                Assert.InRange(after, commands + 1, commands + 3);
                Assert.InRange(await CountAsync(app, client, url, expected - 1).ConfigureAwait(false), 1, commands);
            }

            return commands;
        }

        static async Task<int> CountAsync(EcrApiFactory app, HttpClient client, Uri url, int expected)
        {
            var trace = ActivityTraceId.CreateRandom();
            var commands = 0;
            using (new SqlClientCommandCounter(new CommandTally(), _ =>
            {
                if (Activity.Current?.TraceId == trace)
                {
                    Interlocked.Increment(ref commands);
                }

                return false;
            }))
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
                using var response = await client.SendAsync(request).ConfigureAwait(false);
                Assert.True(response.IsSuccessStatusCode, app.ErrorsText);
                using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                Assert.Equal(expected, body.RootElement.GetProperty("items").GetArrayLength());
            }

            return commands;
        }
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
        var (pages, answer) = await PagesOf.SmallestAsync(db, ReadAsync).ConfigureAwait(false);
        Assert.Equal(expected, answer);
        lock (commands)
        {
            return ([.. commands], pages);
        }
    }
}

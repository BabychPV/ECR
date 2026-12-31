// tests/Ecr.Api.Tests/GasCompositionApiTests.Version.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F418: the second person who saves a stream, a case or a composition does not write over the first one without knowing.</summary>
public sealed partial class GasCompositionApiTests
{
    private static readonly string[] MayEdit = ["GasComposition.View", "GasComposition.Edit"];

    /// <summary>Two people open the same stream; the first changes it, the second is refused and what the first one wrote stays.</summary>
    /// <remarks>Mutation: leave out <c>RequireSame</c> in <c>GasCompositionService</c>.</remarks>
    [Theory]
    [InlineData("stream", "gasStreamChanged")]
    [InlineData("version", "gasVersionChanged")]
    [InlineData("rename", "gasCaseChanged")]
    [InlineData("deleteVersion", "gasVersionChanged")]
    [InlineData("deleteStream", "gasStreamChanged")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task A_change_made_from_an_older_state_is_refused_and_nothing_is_written(string second, string key)
    {
        using var app = new EcrApiFactory(sql);
        using var first = await SignedInAsync(app, MayEdit);
        using var other = await SignedInAsync(app, MayEdit);
        var opened = await NewStreamAsync(app, first, "North", ("2026-01-01", 97m), ("2026-05-01", 98m));
        var id = Id(opened);

        if (second == "stream")
        {
            await OkAsync(await first.PutAsJsonAsync(Url($"streams/{id}"), With(Stream(Name(opened) + " A"), Text(opened, "version"))), app);
        }
        else
        {
            var target = VersionsOf(opened, "North")[1];
            await OkAsync(await first.PutAsJsonAsync(
                Url($"versions/{Id(target)}"), With(Update("2026-05-01", ("Methane", 91m)), Text(target, "version"))), app);
        }

        var stored = await StreamAsync(app, first, id);
        await AssertProblemAsync(await SendAsync(other, second, opened), HttpStatusCode.Conflict, $"err.ECR-REG-4093.{key}");
        Assert.Equal(stored.GetRawText(), (await StreamAsync(app, first, id)).GetRawText());

        // From what is stored now it goes through.
        await OkAsync(await SendAsync(other, second, stored), app);
    }

    /// <summary>What someone else changed beside it does not stand in the way: another case, another stream, the attributes.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task A_change_of_something_else_meanwhile_does_not_refuse()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, MayEdit);
        var opened = await NewStreamAsync(app, client, "North", ("2026-01-01", 97m));
        var id = Id(opened);
        await OkAsync(await client.PostAsJsonAsync(Url($"streams/{id}/versions"), Version("South", "2026-01-01", ("Methane", 90m))), app);
        await OkAsync(await client.PutAsJsonAsync(Url($"streams/{id}"), With(Stream(Name(opened) + " A"), Text(opened, "version"))), app);

        await OkAsync(await SendAsync(client, "version", opened, index: 0), app);
        var now = await StreamAsync(app, client, id);
        await OkAsync(await SendAsync(client, "rename", now), app);
    }

    /// <summary>A call that sends no version works as before: the last save wins.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task Without_a_version_the_last_save_wins()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, MayEdit);
        var opened = await NewStreamAsync(app, client, "North", ("2026-01-01", 97m));
        var target = Id(VersionsOf(opened, "North")[0]);

        await OkAsync(await client.PutAsJsonAsync(Url($"versions/{target}"), Update("2026-01-01", ("Methane", 91m))), app);
        await OkAsync(await client.PutAsJsonAsync(Url($"versions/{target}"), Update("2026-01-01", ("Methane", 92m))), app);
        await OkAsync(await client.DeleteAsync(Url($"versions/{target}")), app);
        await OkAsync(await client.DeleteAsync(Url($"streams/{Id(opened)}")), app);
    }

    /// <summary>Both save at the same moment from the same state: one is written, the other is told.</summary>
    /// <remarks>Mutation: leave out <c>RequireStillAsync</c>, the look under the lock.</remarks>
    [Theory]
    [InlineData("version")]
    [InlineData("stream")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task Of_two_saves_at_the_same_moment_one_is_refused(string change)
    {
        using var app = new EcrApiFactory(sql);
        using var first = await SignedInAsync(app, MayEdit);
        using var other = await SignedInAsync(app, MayEdit);
        var opened = await NewStreamAsync(app, first, "North", ("2026-01-01", 97m));
        for (var round = 0; round < 8; round++)
        {
            var answers = await Task.WhenAll(SendAsync(first, change, opened, 0), SendAsync(other, change, opened, 0));
            var codes = answers.Select(a => a.StatusCode).Order().ToList();
            Assert.True(codes is [HttpStatusCode.OK, HttpStatusCode.Conflict], $"round {round}: {string.Join(", ", codes)} {app.ErrorsText}");
            foreach (var answer in answers)
            {
                answer.Dispose();
            }

            opened = await StreamAsync(app, first, Id(opened));
        }
    }

    /// <summary>The look for a change costs the same for a stream with two compositions and with twelve.</summary>
    [Theory]
    [InlineData("stream")]
    [InlineData("version")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task The_commands_of_a_save_do_not_grow_with_the_compositions(string change)
    {
        using var app = new EcrApiFactory(sql);
        app.Server.PreserveExecutionContext = true; // Before the client: it takes the setting when it is made.
        using var client = await SignedInAsync(app, MayEdit);
        var small = await NewStreamAsync(app, client, "North", ("2026-01-01", 97m), ("2026-02-01", 98m));
        var large = await NewStreamAsync(app, client, "South", [.. Enumerable.Range(1, 12).Select(m => ($"2026-{m:00}-01", 80m + m))]);
        // Only what the request itself sends: the recalculation queued by the save before runs in this process too.
        var sent = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            sent.Enqueue(command.CommandText);
            return true;
        });

        // What is read once for the process is not counted.
        small = await SavedAsync(small, 1);
        var two = await CommandsAsync(small, 1);
        var many = await CommandsAsync(large, 11);

        counter.AssertObserved();
        var more = many.CountBy(c => c).Where(c => c.Value > two.Count(t => t == c.Key)).Select(c => $"{c.Value} x {c.Key}");
        Assert.True(two.Count == many.Count, $"2 compositions: {two.Count} commands, 12: {many.Count}. More of: {string.Join(" | ", more)}");

        async Task<JsonElement> SavedAsync(JsonElement opened, int index)
        {
            await OkAsync(await SendAsync(client, change, opened, index), app);
            return await StreamAsync(app, client, Id(opened));
        }

        async Task<List<string>> CommandsAsync(JsonElement opened, int index)
        {
            sent.Clear();
            var flag = new System.Runtime.CompilerServices.StrongBox<bool>(true);
            Measuring.Value = flag;
            try
            {
                await OkAsync(await SendAsync(client, change, opened, index), app);
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            return [.. sent];
        }
    }

    private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<bool>?> Measuring = new();

    /// <summary>The change with the version of what the person has seen (<paramref name="opened"/>).</summary>
    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string change, JsonElement opened, int index = 1)
    {
        var item = opened.GetProperty("cases")[0];
        var versions = item.GetProperty("versions");
        var version = versions[Math.Min(index, versions.GetArrayLength() - 1)];
        return change switch
        {
            "stream" => client.PutAsJsonAsync(
                Url($"streams/{Id(opened)}"), With(Stream($"Test stream {Guid.NewGuid():N}"[..30]), Text(opened, "version"))),
            "version" => client.PutAsJsonAsync(
                Url($"versions/{Id(version)}"),
                With(Update(version.GetProperty("validFrom").GetString()!, ("Methane", Random.Shared.Next(100, 9_900) / 100m)), Text(version, "version"))),
            "rename" => client.PutAsJsonAsync(
                Url($"streams/{Id(opened)}/cases"),
                new { from = item.GetProperty("name").GetString(), to = $"Case {Guid.NewGuid():N}", baseVersion = Text(item, "version") }),
            "deleteVersion" => client.DeleteAsync(Url($"versions/{Id(version)}?baseVersion={Uri.EscapeDataString(Text(version, "version"))}")),
            _ => client.DeleteAsync(Url($"streams/{Id(opened)}?baseVersion={Uri.EscapeDataString(Text(opened, "contentVersion"))}")),
        };
    }

    private static async Task<JsonElement> NewStreamAsync(
        EcrApiFactory app, HttpClient client, string caseName, params (string From, decimal Methane)[] compositions)
    {
        var created = await OkAsync(await client.PostAsJsonAsync(Url("streams"), Stream($"Test stream {Guid.NewGuid():N}"[..30])), app);
        var id = Id(created.GetProperty("stream"));
        foreach (var (from, methane) in compositions)
        {
            await OkAsync(await client.PostAsJsonAsync(Url($"streams/{id}/versions"), Version(caseName, from, ("Methane", methane))), app);
        }

        return await StreamAsync(app, client, id);
    }

    private static async Task<JsonElement> StreamAsync(EcrApiFactory app, HttpClient client, long id)
        => await OkAsync(await client.GetAsync(Url($"streams/{id}")), app);

    private static List<JsonElement> VersionsOf(JsonElement stream, string caseName)
        => [.. stream.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("name").GetString() == caseName).GetProperty("versions").EnumerateArray()];

    private static long Id(JsonElement item) => item.GetProperty("id").GetInt64();

    private static string Name(JsonElement stream) => stream.GetProperty("name").GetString()!;

    private static string Text(JsonElement item, string property)
    {
        var text = item.GetProperty(property).GetString();
        Assert.False(string.IsNullOrEmpty(text), property);
        return text!;
    }

    private static JsonObject With(object request, string baseVersion)
    {
        var body = JsonSerializer.SerializeToNode(request)!.AsObject();
        body["baseVersion"] = baseVersion;
        return body;
    }
}

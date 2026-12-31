using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F403: values and the version of a record come by several statements, and each sees its own moment. A save that commits between two of them must never
/// be left behind a version that counts as having seen it.
/// </summary>
/// <remarks>Mutation: read the values before the version - the first two are red; read the versions of a batch after its commit - the third.</remarks>
public sealed partial class RegistryBatchHttpTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_save_between_any_two_reads_of_another_save_is_not_lost()
    {
        var between = new BetweenRegistryReads();
        using var app = Watched(between);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var lost = new List<string>();
        var question = 1;
        for (; ; question++)
        {
            var id = await CreateAsync(client, fixture, $"S{question}", $"{question}");
            var code = $"S{question}{fixture.Tag}";
            var opened = await FormVersionAsync(client, fixture, id);
            await Task.Delay(20);
            between.Before(question, async () => Assert.Equal(HttpStatusCode.OK, (await SaveNamedAsync(client, fixture, id, code, opened, "7")).Status));

            var (status, body) = await SaveNamedAsync(client, fixture, id, code, opened, "8");
            if (!between.Saved())
            {
                break;
            }

            if (status != HttpStatusCode.Conflict || await TemperatureAsync(id) != 7m)
            {
                lost.Add($"before question {question}: {status}, {await TemperatureAsync(id)} {body}");
            }
        }

        Assert.True(question > 3, $"only {question - 1} gaps");
        Assert.True(lost.Count == 0, string.Join('\n', lost));
    }

    /// <summary>The grid: whoever is shown the old value or name is refused; whoever is shown the new one may save.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_save_between_any_two_reads_of_the_grid_is_shown_or_refuses_the_next_save()
    {
        var between = new BetweenRegistryReads();
        using var app = Watched(between);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var lost = new List<string>();
        var question = 1;
        for (; ; question++)
        {
            var id = await CreateAsync(client, fixture, $"G{question}", $"{question}");
            var code = $"G{question}{fixture.Tag}";
            var opened = await FormVersionAsync(client, fixture, id);
            await Task.Delay(20);
            between.Before(question, async () => Assert.Equal(HttpStatusCode.OK, (await SaveNamedAsync(client, fixture, id, code, opened, "7", "Renamed")).Status));

            var page = await client.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/registries/{fixture.Code}/rows?limit=50", UriKind.Relative));
            if (!between.Saved())
            {
                break;
            }

            var row = page.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == id);
            var seen = row.GetRawText().Contains("Renamed", StringComparison.Ordinal)
                && row.GetProperty("values").TryGetProperty("T_C", out var shown)
                && decimal.Parse(shown.GetProperty("value").GetString()!, CultureInfo.InvariantCulture) == 7m;
            var (status, body) = await BatchAsync(
                client, fixture, dryRun: false, Upsert("r", id, row.GetProperty("version").GetString(), ("STREAM", $"{question}"), ("T_C", "8")));
            Assert.Equal(HttpStatusCode.OK, status);
            if (!seen && body.GetProperty("applied").GetBoolean())
            {
                lost.Add($"before question {question}: {row}");
            }
        }

        Assert.True(question > 3, $"only {question - 1} gaps");
        Assert.True(lost.Count == 0, string.Join('\n', lost));
    }

    /// <summary>The grid goes on with the version its save has answered: it is the one of that save, not of another right after it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_version_a_batch_answers_is_not_the_one_of_a_save_right_after_it()
    {
        var between = new BetweenRegistryReads();
        using var app = Watched(between);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var id = await CreateAsync(client, fixture, "B1", "1");
        var opened = (await VersionsAsync(client, fixture))[id];
        await Task.Delay(20);
        between.AfterCommit(async () =>
        {
            await Task.Delay(20);
            Assert.True((await SaveTemperatureAsync(null, "7")).GetProperty("applied").GetBoolean());
        });

        // A service in the background commits too, at any moment: that is not the save the other person comes right after.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            await using var work = await db.Database.BeginTransactionAsync();
            await work.CommitAsync();
        }

        var mine = await SaveTemperatureAsync(opened, "6");
        Assert.True(mine.GetProperty("applied").GetBoolean(), mine.ToString());
        Assert.True(between.Saved());
        var next = await SaveTemperatureAsync(Rows(mine)[0].GetProperty("version").GetString(), "8");
        Assert.False(next.GetProperty("applied").GetBoolean(), next.ToString());
        Assert.Equal(7m, await TemperatureAsync(id));

        async Task<JsonElement> SaveTemperatureAsync(string? version, string value)
            => (await BatchAsync(client, fixture, dryRun: false, Upsert("r", id, version, ("STREAM", "1"), ("T_C", value)))).Body;
    }

    private EcrApiFactory Watched(BetweenRegistryReads between)
        => new(sql) { ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(between)) };

    private static async Task<(HttpStatusCode Status, string Body)> SaveNamedAsync(
        HttpClient client, Fixture fixture, long id, string code, string? baseVersion, string temperature, string name = "Entry")
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{fixture.Code}/entries", UriKind.Relative),
            new
            {
                id,
                registryDefId = fixture.DefinitionId,
                code,
                display = new { values = new Dictionary<string, string> { ["en"] = name } },
                parentEntryId = (long?)null,
                values = new Dictionary<string, object?> { ["T_C"] = temperature },
                baseVersion,
            });
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F403 for a permit: its dates, its fields and the rows of its tables against the version they are given out with.</summary>
/// <remarks>Mutation: take the dates from the entry that was read before its version - the first is red; read the values before the version - both.</remarks>
public sealed partial class PermitsHttpTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_change_between_any_two_reads_of_a_permit_is_shown_or_refuses_the_next_change()
    {
        var between = new BetweenRegistryReads();
        using var app = Watched(between);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, app, "Registry.View", "Registry.EditData", "Permit.EditType", "Permit.PublishType");
        var type = await PublishTypeAsync(client, app);
        var lost = new List<string>();
        var question = 1;
        for (; ; question++)
        {
            var number = $"TR-{question}";
            var created = await Json(await client.PostAsJsonAsync(new Uri("/api/v1/permits", UriKind.Relative), Create(type, number, "2026-01-01", "2027-01-01")));
            var id = created.GetProperty("id").GetInt64();
            await Task.Delay(20);
            between.Before(question, async () => Assert.Equal(
                HttpStatusCode.OK, await ChangeAsync(id, created.GetProperty("rowVersion").GetString()!, number, "Moved", "2028-01-01")));

            var read = await Json(await client.GetAsync(new Uri($"/api/v1/permits/{id}", UriKind.Relative)));
            if (!between.Saved())
            {
                break;
            }

            var seen = (read.GetProperty("location").GetString(), read.GetProperty("validTo").GetString()) == ("Moved", "2028-01-01");
            var status = await ChangeAsync(id, read.GetProperty("rowVersion").GetString()!, number, "Mine", read.GetProperty("validTo").GetString()!);
            if (!seen && status != HttpStatusCode.Conflict)
            {
                lost.Add($"before question {question}: {status}, shown {read.GetProperty("location")} until {read.GetProperty("validTo")}");
            }
        }

        Assert.True(question > 3, $"only {question - 1} gaps");
        Assert.True(lost.Count == 0, string.Join('\n', lost));

        async Task<HttpStatusCode> ChangeAsync(long id, string rowVersion, string number, string location, string validTo)
            => (await client.PutAsJsonAsync(
                new Uri($"/api/v1/permits/{id}", UriKind.Relative),
                new { rowVersion, number, location, issueDate = (string?)null, validFrom = "2026-01-01", validTo, actualEnd = (string?)null, reportingFlags = (object?)null })).StatusCode;
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_change_between_any_two_reads_of_the_rows_of_a_permit_is_shown_or_refuses_the_next_save()
    {
        var between = new BetweenRegistryReads();
        using var app = Watched(between);
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, app, "Registry.View", "Registry.EditData", "Permit.EditType", "Permit.PublishType");
        var type = await PublishTypeAsync(client, app);
        var created = await Json(await client.PostAsJsonAsync(new Uri("/api/v1/permits", UriKind.Relative), Create(type, "TR-R", "2026-01-01", "2027-01-01")));
        var permit = created.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var activated = await client.PostAsJsonAsync(
            new Uri($"/api/v1/permits/{permit}/activate", UriKind.Relative), new { rowVersion = created.GetProperty("rowVersion").GetString() });
        Assert.True(activated.IsSuccessStatusCode, await activated.Content.ReadAsStringAsync()); // the rows of a draft are not listed
        var lost = new List<string>();
        var question = 1;
        for (; ; question++)
        {
            var added = await SaveAsync(null, null, $"Row {question}");
            var id = added.GetProperty("rows")[0].GetProperty("entryId").GetInt64();
            await Task.Delay(20);
            between.Before(question, async () => Assert.True((await SaveAsync(id, null, $"Theirs {question}")).GetProperty("applied").GetBoolean()));

            var page = await Json(await client.GetAsync(new Uri($"/api/v1/registries/PRM_{type}_Rows/rows?limit=50&asOf=2026-06-01", UriKind.Relative)));
            if (!between.Saved())
            {
                break;
            }

            var row = page.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == id);
            var seen = row.GetProperty("values").GetProperty("Name").GetProperty("value").GetString() == $"Theirs {question}";
            var mine = await SaveAsync(id, row.GetProperty("version").GetString(), $"Mine {question}");
            if (!seen && mine.GetProperty("applied").GetBoolean())
            {
                lost.Add($"before question {question}: {row}");
            }
        }

        Assert.True(question > 3, $"only {question - 1} gaps");
        Assert.True(lost.Count == 0, string.Join('\n', lost));

        async Task<JsonElement> SaveAsync(long? id, string? baseVersion, string name)
            => await Json(await client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/PRM_{type}_Rows/entries/batch?dryRun=false", UriKind.Relative),
                new
                {
                    items = new[]
                    {
                        new { clientRowId = "r", op = "upsert", id, code = (string?)null, baseVersion, values = new Dictionary<string, string?> { ["PERMIT"] = permit, ["Name"] = name } },
                    },
                }));
    }

    private EcrApiFactory Watched(BetweenRegistryReads between)
        => new(sql) { ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(between)) };
}

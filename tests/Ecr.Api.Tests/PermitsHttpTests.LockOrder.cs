using System.Data.Common;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F404: whoever changes a permit locks the definition of the registry first, the record and the number of the permit after it, as a save, an import and a
/// synchronisation do. The other way round two of them wait for each other, and the database ends one.
/// </summary>
public sealed partial class PermitsHttpTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Every_change_of_a_permit_locks_the_definition_before_the_record_and_the_number()
    {
        var locks = new LockOrder();
        using var app = new EcrApiFactory(sql) { ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(locks)) };
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, app, "Registry.View", "Registry.EditData", "Permit.EditType", "Permit.PublishType");
        var type = await PublishTypeAsync(client, app);
        var wrong = new List<string>();
        var created = await Json(await TakenAsync(
            "create", () => client.PostAsJsonAsync(new Uri("/api/v1/permits", UriKind.Relative), Create(type, "LO-1", $"{Year}-01-01", $"{Year + 1}-01-01")), "number"));
        var id = created.GetProperty("id").GetInt64();

        await TakenAsync("edit", () => client.PutAsJsonAsync(
            Permit(id),
            new { rowVersion = created.GetProperty("rowVersion").GetString(), number = "LO-2", location = "Moved", issueDate = (string?)null, validFrom = $"{Year}-01-01", validTo = $"{Year + 1}-01-01", actualEnd = (string?)null, reportingFlags = (object?)null }), "record", "number");
        await TakenAsync("activate", () => client.PostAsJsonAsync(Permit(id, "/activate"), new { }), "record");
        var renewed = await Json(await TakenAsync("renew", () => client.PostAsJsonAsync(Permit(id, "/renew"), new { validTo = $"{Year + 2}-01-01" }), "record", "number"));
        await TakenAsync("delete", () => client.DeleteAsync(Permit(renewed.GetProperty("id").GetInt64())), "record");
        await TakenAsync("end", () => client.PostAsJsonAsync(Permit(id, "/end"), new { reason = "The site is closed for good", endDate = $"{Year}-12-01" }), "record");

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));

        async Task<HttpResponseMessage> TakenAsync(string name, Func<Task<HttpResponseMessage>> change, params string[] after)
        {
            locks.Taken.Clear();
            var response = await change();
            Assert.True(response.IsSuccessStatusCode, $"{name}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var taken = locks.Taken.ToArray();
            if (taken is not ["definition", ..] || after.Except(taken).Any())
            {
                wrong.Add($"{name}: {string.Join(", ", taken)}");
            }

            return response;
        }
    }

    /// <summary>
    /// F418: a change that writes into the tables of a permit too takes all definitions in the order of their numbers, whatever the order of the tables
    /// in the type is. A publication, a renewal and a deletion that take them each in its own order wait for each other.
    /// </summary>
    /// <remarks>Mutation: take them in the order of the type.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task Several_definitions_are_locked_in_the_order_of_their_numbers()
    {
        var locks = new LockOrder();
        using var app = new EcrApiFactory(sql) { ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(locks)) };
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, app, "Registry.View", "Registry.EditData", "Permit.EditType", "Permit.PublishType");
        var type = await PublishTypeAsync(client, app);
        await RepublishAsync(tables => tables.Add(Table(tables[0]!, "Later", 2)));

        // The table with the higher number comes first now.
        await RepublishAsync(tables =>
        {
            var first = tables[0]!;
            tables.RemoveAt(0);
            tables.Add(first);
            (tables[0]!["order"], tables[1]!["order"]) = (1, 2);
        });
        InOrder("publish", 3);

        var created = await Json(await client.PostAsJsonAsync(new Uri("/api/v1/permits", UriKind.Relative), Create(type, "LO-3", $"{Year}-01-01", $"{Year + 1}-01-01")));
        var id = created.GetProperty("id").GetInt64();
        Assert.True((await client.PostAsJsonAsync(Permit(id, "/activate"), new { })).IsSuccessStatusCode, app.ErrorsText);
        locks.Definitions.Clear();
        using var renewed = await client.PostAsJsonAsync(Permit(id, "/renew"), new { validTo = $"{Year + 2}-01-01" });
        Assert.True(renewed.IsSuccessStatusCode, await renewed.Content.ReadAsStringAsync());
        InOrder("renew", 3);

        locks.Definitions.Clear();
        using var deleted = await client.DeleteAsync(Permit((await Json(renewed)).GetProperty("id").GetInt64()));
        Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        InOrder("delete", 3);

        void InOrder(string change, int count)
        {
            var taken = locks.Definitions.Distinct().ToList();
            Assert.True(taken.Count == count && taken.SequenceEqual(taken.Order()), $"{change}: {string.Join(", ", taken)}");
        }

        async Task RepublishAsync(Action<JsonArray> edit)
        {
            var draft = JsonNode.Parse(await OkTextAsync(await client.PostAsync(new Uri($"/api/v1/permit-types/{type}/new-version", UriKind.Relative), null)))!;
            edit(draft["tables"]!.AsArray());
            var saved = JsonNode.Parse(await OkTextAsync(await client.PutAsJsonAsync(new Uri($"/api/v1/permit-types/{type}", UriKind.Relative), draft)))!;
            locks.Definitions.Clear();
            await OkTextAsync(await client.PostAsJsonAsync(
                new Uri($"/api/v1/permit-types/{type}/publish", UriKind.Relative), new { reason = "the tables in another order", rowVersion = (string?)saved["rowVersion"] }));
        }

        async Task<string> OkTextAsync(HttpResponseMessage response)
        {
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync();
                Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text} | {app.ErrorsText}");
                return text;
            }
        }
    }

    private static JsonNode Table(JsonNode other, string code, int order)
    {
        var table = other.DeepClone();
        (table["code"], table["order"], table["nameL10n"]) = (code, order, new JsonObject { ["en"] = code });
        return table;
    }

    private static Uri Permit(long id, string action = "")
        => new(string.Create(CultureInfo.InvariantCulture, $"/api/v1/permits/{id}{action}"), UriKind.Relative);

    /// <summary>The locks of definitions and records of registries and of numbers of permits that requests take, in their order.</summary>
    private sealed class LockOrder : DbCommandInterceptor
    {
        private static readonly Microsoft.AspNetCore.Http.HttpContextAccessor Request = new();

        public System.Collections.Concurrent.ConcurrentQueue<string> Taken { get; } = new();

        /// <summary>The numbers of the locked definitions.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<int> Definitions { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Request.HttpContext is not null && command.CommandText.Contains("UPDLOCK", StringComparison.Ordinal))
            {
                if (command.CommandText.Contains("cfg.RegistryDef ", StringComparison.Ordinal))
                {
                    Taken.Enqueue("definition");
                    var number = System.Text.RegularExpressions.Regex.Match(command.CommandText, @"WHERE Id = @(\w+)").Groups[1].Value;
                    if (command.Parameters.Cast<DbParameter>().FirstOrDefault(p => p.ParameterName.TrimStart('@') == number)?.Value is int id)
                    {
                        Definitions.Enqueue(id);
                    }
                }
                else if (command.CommandText.Contains("dic.RegistryEntry ", StringComparison.Ordinal))
                {
                    Taken.Enqueue("record");
                }
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Request.HttpContext is not null && command.CommandText.Contains("sp_getapplock", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is string name && name.StartsWith("ecr.permit-number.", StringComparison.Ordinal)))
            {
                Taken.Enqueue("number");
            }

            return ValueTask.FromResult(result);
        }
    }
}

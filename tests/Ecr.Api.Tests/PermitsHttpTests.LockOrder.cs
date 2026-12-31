using System.Data.Common;
using System.Globalization;
using System.Net.Http.Json;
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
            "create", () => client.PostAsJsonAsync(new Uri("/api/v1/permits", UriKind.Relative), Create(type, "LO-1", "2026-01-01", "2027-01-01")), "number"));
        var id = created.GetProperty("id").GetInt64();

        await TakenAsync("edit", () => client.PutAsJsonAsync(
            Permit(id),
            new { rowVersion = created.GetProperty("rowVersion").GetString(), number = "LO-2", location = "Moved", issueDate = (string?)null, validFrom = "2026-01-01", validTo = "2027-01-01", actualEnd = (string?)null, reportingFlags = (object?)null }), "record", "number");
        await TakenAsync("activate", () => client.PostAsJsonAsync(Permit(id, "/activate"), new { }), "record");
        var renewed = await Json(await TakenAsync("renew", () => client.PostAsJsonAsync(Permit(id, "/renew"), new { validTo = "2028-01-01" }), "record", "number"));
        await TakenAsync("delete", () => client.DeleteAsync(Permit(renewed.GetProperty("id").GetInt64())), "record");
        await TakenAsync("end", () => client.PostAsJsonAsync(Permit(id, "/end"), new { reason = "The site is closed for good", endDate = "2026-12-01" }), "record");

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

    private static Uri Permit(long id, string action = "")
        => new(string.Create(CultureInfo.InvariantCulture, $"/api/v1/permits/{id}{action}"), UriKind.Relative);

    /// <summary>The locks of definitions and records of registries and of numbers of permits that requests take, in their order.</summary>
    private sealed class LockOrder : DbCommandInterceptor
    {
        private static readonly Microsoft.AspNetCore.Http.HttpContextAccessor Request = new();

        public System.Collections.Concurrent.ConcurrentQueue<string> Taken { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Request.HttpContext is not null && command.CommandText.Contains("UPDLOCK", StringComparison.Ordinal))
            {
                if (command.CommandText.Contains("cfg.RegistryDef ", StringComparison.Ordinal))
                {
                    Taken.Enqueue("definition");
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

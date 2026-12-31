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
/// F404: whoever changes a permit locks the definition of the registry first and the record after it, as a save, an import and a synchronisation do. The
/// other way round two of them wait for each other, and the database ends one.
/// </summary>
public sealed partial class PermitsHttpTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Every_change_of_a_permit_locks_the_definition_before_the_record()
    {
        var locks = new LockOrder();
        using var app = new EcrApiFactory(sql) { ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(locks)) };
        using var client = await SystemHealthControllerTests.SignedInAsync(
            sql, app, "Registry.View", "Registry.EditData", "Permit.EditType", "Permit.PublishType");
        var type = await PublishTypeAsync(client, app);
        var created = await Json(await client.PostAsJsonAsync(new Uri("/api/v1/permits", UriKind.Relative), Create(type, "LO-1", "2026-01-01", "2027-01-01")));
        var id = created.GetProperty("id").GetInt64();
        var wrong = new List<string>();

        await TakenAsync("edit", () => client.PutAsJsonAsync(
            Permit(id),
            new { rowVersion = created.GetProperty("rowVersion").GetString(), number = "LO-1", location = "Moved", issueDate = (string?)null, validFrom = "2026-01-01", validTo = "2027-01-01", actualEnd = (string?)null, reportingFlags = (object?)null }));
        await TakenAsync("activate", () => client.PostAsJsonAsync(Permit(id, "/activate"), new { }));
        var renewed = await Json(await TakenAsync("renew", () => client.PostAsJsonAsync(Permit(id, "/renew"), new { validTo = "2028-01-01" })));
        await TakenAsync("delete", () => client.DeleteAsync(Permit(renewed.GetProperty("id").GetInt64())));
        await TakenAsync("end", () => client.PostAsJsonAsync(Permit(id, "/end"), new { reason = "The site is closed for good", endDate = "2026-12-01" }));

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));

        async Task<HttpResponseMessage> TakenAsync(string name, Func<Task<HttpResponseMessage>> change)
        {
            locks.Taken.Clear();
            var response = await change();
            Assert.True(response.IsSuccessStatusCode, $"{name}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var taken = locks.Taken.ToArray();
            if (taken is not ["definition", ..] || !taken.Contains("record"))
            {
                wrong.Add($"{name}: {string.Join(", ", taken)}");
            }

            return response;
        }
    }

    private static Uri Permit(long id, string action = "")
        => new(string.Create(CultureInfo.InvariantCulture, $"/api/v1/permits/{id}{action}"), UriKind.Relative);

    /// <summary>The locks of definitions and records of registries that requests take, in their order.</summary>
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
    }
}

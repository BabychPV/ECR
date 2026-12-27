// tests/Ecr.Api.Tests/CellSourceBindingsApiTests.LostDeadlock.cs
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Ecr.Api.Tests.Errors;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What a person who binds a cell gets when the transaction loses a deadlock (error 1205).</summary>
public sealed partial class CellSourceBindingsApiTests
{
    /// <summary>
    /// The field is new, so the first attempt has saved its mapping before it loses. The whole transaction runs once more: the person gets 201, and
    /// there is one mapping and one binding, not a general error.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_binding_of_a_new_field_that_loses_a_deadlock_is_repeated_as_a_whole()
    {
        await using var stand = await ArrangeAsync();
        var lost = new LostOnce();
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(lost)),
        };
        using var manager = await SignedInAsync(app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage);

        var created = await manager.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[0]]));

        Assert.True(lost.Met, "No mark was asked for: the test shows nothing.");
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM ext.CellSourceBinding WHERE TableDefId = {stand.TableDefId}"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE SourceEntityId = {stand.EntityId} AND SourceField = N'{stand.Field}'"));
    }

    /// <summary>The first command that sets marks is the victim of a deadlock.</summary>
    private sealed class LostOnce : DbCommandInterceptor
    {
        public bool Met { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Met && command.CommandText.Contains("INSERT INTO doc.CellFormulaOverride", StringComparison.Ordinal))
            {
                Met = true;
                throw TransientDatabaseFailureMappingTests.Sql(1205);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

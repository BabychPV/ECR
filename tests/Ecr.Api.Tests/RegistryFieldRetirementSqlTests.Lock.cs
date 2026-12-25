using System.Data.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The scripts are read before the row of the registry is locked; under the lock only what may have changed since is read again.
/// </summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_person_saving_an_entry_while_the_scripts_are_read_is_not_stopped()
    {
        var (registry, field) = await SeedRegistryWithOwnFieldAsync();
        var saved = new List<string?>();
        var spy = new CommandSpy("ScriptText", async () => saved.Add(await TryBumpDataAsync(registry.Id)));

        await using var db = Context(spy);
        await Retirement(db).RetireAsync(
            registry.Code, field, "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);

        Assert.Equal([null], saved);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_version_published_between_the_analysis_and_the_lock_is_found()
    {
        var (registry, field) = await SeedRegistryWithOwnFieldAsync();
        string? added = null;

        await using var db = Context();
        var between = new BindingLockHook(new RegistryBindingLock(db), async entry =>
        {
            if (entry == 1)
            {
                (_, _, added) = await SeedLibraryAsync($"function note(e) = REGFIELD(e, '{field}');");
            }
        });
        var error = await Record.ExceptionAsync(() => Retirement(db, bindingLock: between).RetireAsync(
            registry.Code, field, "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));

        var refused = Assert.IsType<BusinessRuleException>(error);
        Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
        Assert.Contains(added!, (string)refused.Details["reader"]!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Versions_published_again_and_again_end_in_a_refusal_after_a_few_tries()
    {
        var (registry, field) = await SeedRegistryWithOwnFieldAsync();
        var entries = 0;

        await using var db = Context();
        var between = new BindingLockHook(new RegistryBindingLock(db), async entry =>
        {
            entries = entry;
            await SeedLibraryAsync($"function note(e) = REGFIELD(e, 'X{Guid.NewGuid():N}');");
        });
        var error = await Record.ExceptionAsync(() => Retirement(db, bindingLock: between).RetireAsync(
            registry.Code, field, "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));

        var refused = Assert.IsType<BusinessRuleException>(error);
        Assert.Equal("err.ECR-REG-0422.retireChangedWhileChecked", refused.Details!["messageKey"]);
        Assert.Equal(3, entries);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_number_of_commands_does_not_grow_with_the_number_of_script_versions()
    {
        var (registry, field) = await SeedRegistryWithOwnFieldAsync();
        await SeedLibraryAsync($"function note(e) = REGFIELD(e, 'A{Guid.NewGuid():N}');");

        async Task<int> CountAsync()
        {
            var spy = new CommandSpy(string.Empty, null);
            await using var db = Context(spy);
            await Retirement(db).UsageAsync(registry.Code, field, CancellationToken.None);
            return spy.Count;
        }

        var before = await CountAsync();
        for (var i = 0; i < 5; i++)
        {
            await SeedLibraryAsync($"function note(e) = REGFIELD(e, 'B{Guid.NewGuid():N}');");
        }

        Assert.Equal(before, await CountAsync());
    }

    /// <summary><c>null</c> - the data revision of the registry could be raised, as a save of an entry does.</summary>
    private async Task<string?> TryBumpDataAsync(int registryDefId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET LOCK_TIMEOUT 2000; UPDATE cfg.RegistryDef SET DataRevision = DataRevision + 1 WHERE Id = @id;";
        command.Parameters.AddWithValue("@id", registryDefId);
        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (SqlException error)
        {
            return error.Message;
        }
    }

    private EcrDbContext Context(IInterceptor interceptor)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(interceptor).Options);

    /// <summary>Counts commands; runs an action before the first one whose text has the marker.</summary>
    private sealed class CommandSpy(string marker, Func<Task>? once) : DbCommandInterceptor
    {
        private bool _done;

        public int Count { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            if (once is not null && !_done && command.CommandText.Contains(marker, StringComparison.Ordinal))
            {
                _done = true;
                await once();
            }

            return result;
        }
    }

    /// <summary>Runs an action each time the change is about to take its locks.</summary>
    private sealed class BindingLockHook(IRegistryBindingLock inner, Func<int, Task> before) : IRegistryBindingLock
    {
        private int _entries;

        public async Task<bool> EnterBindAsync(int registryDefId, CancellationToken ct)
        {
            await before(++_entries);
            return await inner.EnterBindAsync(registryDefId, ct);
        }
    }
}

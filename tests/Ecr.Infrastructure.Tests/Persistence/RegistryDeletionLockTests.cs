// tests/Ecr.Infrastructure.Tests/Persistence/RegistryDeletionLockTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F424: whoever archives or deletes a registry holds its row, not only the entry of its code in the index: a save of a record, which holds
/// the definition by Id, waits, and after the wait learns that the registry has changed or is gone.
/// </summary>
/// <remarks>
/// Mutations: in <c>RegistryDeletionStore.ReadFactsAsync</c> search the locked row by its code - the save does not wait; in
/// <c>SetArchivedAsync</c> leave the version as it is - the save does not learn of the archiving.
/// </remarks>
[Collection("SqlServer")]
public sealed class RegistryDeletionLockTests(SqlServerFixture sql)
{
    private static readonly AsyncLocal<bool> Measuring = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F424")]
    public async Task A_save_waits_for_the_archiving_or_the_deletion_of_its_registry(bool delete)
    {
        var (id, code, version) = await AddAsync();

        await using var one = sql.CreateContext();
        await using var changing = await one.Database.BeginTransactionAsync();
        var store = new RegistryDeletionStore(one);
        var facts = await store.ReadFactsAsync(code, lockForChange: true, default);
        Assert.Equal(id, facts!.RegistryDefId);

        await using (var two = sql.CreateContext())
        {
            await using var saving = await two.Database.BeginTransactionAsync();
            await two.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1000;");
            var refused = await Record.ExceptionAsync(() => new RegistryStore(two).LockDefinitionIsStaleAsync(id, version, default));
            Assert.True(refused?.GetBaseException() is SqlException { Number: 1222 }, $"The save did not wait: {refused?.Message ?? "it got the lock"}");
        }

        if (delete)
        {
            await store.PurgeAsync(id, default);
        }
        else
        {
            await store.SetArchivedAsync(id, archived: true, default);
        }

        await changing.CommitAsync();

        await using var after = sql.CreateContext();
        await using var late = await after.Database.BeginTransactionAsync();
        Assert.True(await new RegistryStore(after).LockDefinitionIsStaleAsync(id, version, default), "The save does not see the change.");

        // F445: the refusal says that it is archived, not that its definition is another one.
        Assert.Equal(!delete, await new RegistryStore(after).IsArchivedNowAsync(id, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F424")]
    public async Task The_lock_costs_the_same_two_commands()
    {
        var (_, code, _) = await AddAsync();
        var sent = 0;
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value && Interlocked.Increment(ref sent) > 0);

        // What is read once for the process is not counted.
        await CountAsync(lockForChange: false);
        var plain = await CountAsync(lockForChange: false);
        var locked = await CountAsync(lockForChange: true);

        counter.AssertObserved();
        Assert.Equal(plain + 2, locked);

        async Task<int> CountAsync(bool lockForChange)
        {
            await using var db = sql.CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var before = Volatile.Read(ref sent);
            Measuring.Value = true;
            await new RegistryDeletionStore(db).ReadFactsAsync(code, lockForChange, default);
            Measuring.Value = false;
            return Volatile.Read(ref sent) - before;
        }
    }

    private async Task<(int Id, string Code, int Version)> AddAsync()
    {
        await using var db = sql.CreateContext();
        var code = "RL" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(
            EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), isTemporal: false);
        registry.SwitchSource(RegistrySourceKind.Local);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        return (registry.Id, code, registry.DefinitionVersion);
    }
}

// tests/Ecr.Infrastructure.Tests/Persistence/RegistrySavesTests.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Whether a registry is being saved at this moment, asked by a submission.</summary>
[Collection("SqlServer")]
public sealed class RegistrySavesTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 4, 5, 6, 7, 8, DateTimeKind.Utc);

    /// <summary>
    /// An open save of a registry that a formula reads: no moment, and nobody is waited for. A registry that nothing reads holds nobody up. Afterwards the
    /// session waits for locks as before.
    /// </summary>
    /// <remarks>Mutation: the registries are read without locks - the open save is not seen.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-submission-moment")]
    public async Task There_is_no_moment_while_a_registry_that_is_read_is_being_saved(bool read)
    {
        var id = await RegistryAsync(read);
        await using var asking = sql.CreateContext();
        await asking.Database.OpenConnectionAsync();
        var saves = new RegistrySaves(asking, new FixedClock());

        await using (var writer = sql.CreateContext())
        {
            await using var save = await writer.Database.BeginTransactionAsync();
            Assert.Equal(1, await writer.RegistryDefs.Where(r => r.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.DataRevision, r => r.DataRevision + 1)));

            Assert.Equal(read ? null : Now, await saves.FreeAtAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
            await save.CommitAsync();
        }

        Assert.Equal(-1, await asking.Database.SqlQueryRaw<int>("SELECT @@LOCK_TIMEOUT AS Value").SingleAsync());
        Assert.Equal(Now, await saves.FreeAtAsync(CancellationToken.None));
    }

    private async Task<int> RegistryAsync(bool read)
    {
        await using var db = sql.CreateContext();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Registry" });
        var registry = new RegistryDef(EcrCode.Create($"RS{Guid.NewGuid():N}"[..12].ToUpperInvariant()), name, isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        if (read)
        {
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(int.MaxValue - registry.Id, registry.Id, null));
            await db.SaveChangesAsync();
        }

        return registry.Id;
    }

    private sealed class FixedClock : IClock
    {
        public DateTime UtcNow => Now;
    }
}

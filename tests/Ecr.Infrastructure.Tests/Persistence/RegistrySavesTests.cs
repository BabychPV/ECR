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

    /// <summary>
    /// F345: the definition of a table is locked for a moment, not a registry. The error comes while the reader is being opened, and there EF wraps it
    /// or repeats the command. The answer is the same as for an open save: not free, not in time.
    /// </summary>
    /// <param name="retries">The context repeats transient failures, as the one of the application does.</param>
    /// <param name="known">The server has the plan of the question; without it the question is compiled first, and that waits as well.</param>
    /// <remarks>Mutation: only a bare <c>SqlException</c> is recognised, or the limit is set in the batch that is compiled under the lock.</remarks>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F345")]
    public async Task A_locked_definition_of_a_table_is_a_wait_that_ran_out_and_no_failure(bool retries, bool known)
    {
        // A limit that no other question has: its text is new to the server.
        var waitMs = 200 + (retries ? 2 : 0) + (known ? 1 : 0);
        await RegistryAsync(read: true);
        await using var asking = Asking(retries);
        await asking.Database.OpenConnectionAsync();
        var saves = new RegistrySaves(asking, new FixedClock());
        if (known)
        {
            Assert.Equal(Now, await saves.FreeAtAsync(CancellationToken.None));
            Assert.True(await saves.EachWrittenAsync(waitMs, CancellationToken.None));
        }

        await using (var holder = sql.CreateContext())
        {
            // It is what the table has already: only the lock matters, and it is given back with the rollback.
            await using var hold = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlRawAsync("ALTER TABLE cfg.RegistryUse SET (LOCK_ESCALATION = TABLE);");

            Assert.False(await saves.EachWrittenAsync(waitMs, CancellationToken.None));
            Assert.Equal(-1, await LimitAsync(asking));
            Assert.Null(await saves.FreeAtAsync(CancellationToken.None));
            Assert.Equal(-1, await LimitAsync(asking));
            await hold.RollbackAsync();
        }

        Assert.True(await saves.EachWrittenAsync(waitMs, CancellationToken.None));
        Assert.Equal(Now, await saves.FreeAtAsync(CancellationToken.None));
    }

    /// <summary>F345: the wait is given up from outside. It is a cancel, and the session waits for locks as before all the same.</summary>
    /// <param name="retries">The context repeats transient failures.</param>
    /// <remarks>Mutation: the limit is taken back only after a wait that ran out.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F345")]
    public async Task A_wait_that_is_cancelled_leaves_no_limit_in_the_session(bool retries)
    {
        var id = await RegistryAsync(read: true);
        await using var asking = Asking(retries);
        await asking.Database.OpenConnectionAsync();
        await using var writer = sql.CreateContext();
        await using var save = await writer.Database.BeginTransactionAsync();
        Assert.Equal(1, await writer.RegistryDefs.Where(r => r.Id == id)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.DataRevision, r => r.DataRevision + 1)));
        var session = await writer.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync();

        using var cancel = new CancellationTokenSource();
        var waiting = new RegistrySaves(asking, new FixedClock()).EachWrittenAsync(60_000, cancel.Token);
        await using (var watch = sql.CreateContext())
        {
            var until = DateTime.UtcNow.AddSeconds(30);
            while (await watch.Database
                       .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}")
                       .SingleAsync() == 0)
            {
                Assert.False(waiting.IsCompleted, "The question did not wait for the save.");
                Assert.True(DateTime.UtcNow < until, "Nobody waits for the save.");
                await Task.Yield();
            }
        }

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => waiting);
        Assert.Equal(-1, await LimitAsync(asking));
        await save.RollbackAsync();
    }

    private static Task<int> LimitAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<int>("SELECT @@LOCK_TIMEOUT AS Value").SingleAsync();

    private EcrDbContext Asking(bool retries)
        => retries
            ? new EcrDbContext(EfWarningGuard.Apply(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(
                sql.ConnectionString, o => o.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(1), errorNumbersToAdd: null))).Options)
            : sql.CreateContext();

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

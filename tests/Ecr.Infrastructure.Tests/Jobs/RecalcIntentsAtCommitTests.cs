using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: the recalculation of what an integration writes is stored by the commit of the write.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-recalc-self-heal")]
public sealed class RecalcIntentsAtCommitTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const int FirstProject = 970_000_001;

    private const int SecondProject = 970_000_002;

    private static readonly DateTime Now = new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc);

    public Task InitializeAsync() => ClearAsync();

    public Task DisposeAsync() => ClearAsync();

    /// <summary>One command per commit and one intent per project, whatever the number of documents.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [Trait("AC", "AC-P")]
    public async Task Commit_stores_one_intent_per_project_in_one_command(int documents)
    {
        var cost = new StatementCost();
        await using var db = cost.Context(sql.ConnectionString);
        var stored = new List<RecalcIntentTicket>();
        using (RecalcIntentsAtCommit.Begin(db, Outbox(db), Targets(documents), stored))
        {
            await new UnitOfWork(db).ExecuteInTransactionAsync(_ => Task.CompletedTask, CancellationToken.None);
        }

        output.WriteLine($"documents {documents} in each of 2 projects: {cost}");
        Assert.Equal(1, cost.Commands);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(RecalcIntents.DocumentPeriods, r.Kind));
        Assert.All(rows, r => Assert.Equal(
            documents, RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(r.PayloadJson).Documents.Count));

        // What the writer closes when it has queued the recalculation.
        Assert.Equal(rows.Select(r => new RecalcIntentTicket(r.Id, r.PayloadJson)).OrderBy(t => t.Id), stored.OrderBy(t => t.Id));

        // The writer is done: a later transaction of the same context stores nothing.
        await new UnitOfWork(db).ExecuteInTransactionAsync(_ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(1, cost.Commands);
    }

    [Fact]
    public async Task Write_that_is_rolled_back_stores_nothing_and_another_context_is_not_touched()
    {
        await using var db = sql.CreateContext();
        await using var other = sql.CreateContext();
        using (RecalcIntentsAtCommit.Begin(db, Outbox(db), Targets(1), []))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => new UnitOfWork(db).ExecuteInTransactionAsync(
                _ => throw new InvalidOperationException("injected: the write failed"), CancellationToken.None));
            await new UnitOfWork(other).ExecuteInTransactionAsync(_ => Task.CompletedTask, CancellationToken.None);
        }

        Assert.Empty(await RowsAsync());
    }

    private static IEnumerable<(int ProjectId, CalculationTarget Target)> Targets(int documents)
        => from project in new[] { FirstProject, SecondProject }
           from n in Enumerable.Range(0, documents)
           select (project, new CalculationTarget((project * 1000L) + n, new PeriodKey(202601)));

    private static RecalcOutbox Outbox(EcrDbContext db) => new(db, Substitute.For<IServiceScopeFactory>(), new TestClock(Now));

    private async Task<List<RecalcOutboxItem>> RowsAsync()
    {
        await using var db = sql.CreateContext();
        return await db.RecalcOutbox.AsNoTracking().Where(i => i.DedupKey.StartsWith("project97000000")).ToListAsync();
    }

    private async Task ClearAsync()
    {
        await using var db = sql.CreateContext();
        await db.RecalcOutbox.Where(i => i.DedupKey.StartsWith("project97000000")).ExecuteDeleteAsync();
    }
}

using System.Data.Common;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: documents held by a change (<see cref="IRecalcOutbox.HoldAsync"/>) and freed again.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-recalc-self-heal")]
public sealed class RecalcHoldTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const long First = 9_700_000_001L;

    private static readonly int[] Months = [202601, 202602, 202602, 202701];

    private static readonly DateTime Now = new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc);

    public Task InitializeAsync() => ChangeIntentGate.ClearAsync(sql.ConnectionString);

    public Task DisposeAsync() => ChangeIntentGate.ClearAsync(sql.ConnectionString);

    /// <summary>One statement to hold and one to free, one intent per document and year, whatever the number of documents and months.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [Trait("AC", "AC-P")]
    public async Task Hold_and_release_are_one_statement_each(int documents)
    {
        var counter = new Counter();
        await using var db = Context(counter);
        var outbox = Outbox(db);
        var targets = Enumerable.Range(0, documents)
            .SelectMany(d => Months.Select(p => new CalculationTarget(First + d, new PeriodKey(p))))
            .ToList();

        var reads = await CountReadsAsync(db);
        var hold = await InTransactionAsync(db, () => outbox.HoldAsync(targets, CancellationToken.None));
        Assert.Equal(1, counter.Commands);
        var holdReads = reads();
        var rows = await RowsAsync();
        Assert.Equal(documents * 2, rows.Count);
        Assert.All(rows, r => Assert.Equal(Now + RecalcOutbox.FastPathGrace, r.AvailableAt));
        Assert.Contains(rows, r => r.DedupKey == $"doc{First}:202601,202602");

        await outbox.ReleaseAsync(hold!, CancellationToken.None);
        Assert.Equal(2, counter.Commands);
        output.WriteLine($"documents {documents}: logical reads hold {holdReads}, release {reads() - holdReads}");
        Assert.Empty(await RowsAsync());
    }

    /// <summary>Logical reads of the context's connection since this call.</summary>
    private static async Task<Func<long>> CountReadsAsync(EcrDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        var connection = (Microsoft.Data.SqlClient.SqlConnection)db.Database.GetDbConnection();
        long total = 0;
        connection.InfoMessage += (_, e) => total += System.Text.RegularExpressions.Regex
            .Matches(e.Message, @"(?<!lob )logical reads (\d+)")
            .Sum(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        await using var command = connection.CreateCommand();
        command.CommandText = "SET LANGUAGE us_english; SET STATISTICS IO ON;";
        await command.ExecuteNonQueryAsync();
        return () => total;
    }

    [Fact]
    public async Task Rolled_back_change_holds_nothing_and_a_hold_needs_a_transaction()
    {
        await using var db = Context();
        CalculationTarget[] targets = [new(First, new PeriodKey(202601))];
        await using (await db.Database.BeginTransactionAsync())
        {
            await Outbox(db).HoldAsync(targets, CancellationToken.None);
        }

        Assert.Empty(await RowsAsync());
        Assert.Null(await Outbox(db).HoldAsync([], CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Outbox(db).HoldAsync(targets, CancellationToken.None));
    }

    /// <summary>Two changes need the same document: the success of one does not free it for the other.</summary>
    [Fact]
    public async Task Document_needed_by_two_changes_is_freed_by_neither()
    {
        await using var db = Context();
        CalculationTarget[] targets = [new(First, new PeriodKey(202601))];
        var failed = await InTransactionAsync(db, () => Outbox(db).HoldAsync(targets, CancellationToken.None));
        var enqueued = await InTransactionAsync(db, () => Outbox(db).HoldAsync(targets, CancellationToken.None));

        await Outbox(db).ReleaseAsync(enqueued!, CancellationToken.None);
        Assert.Single(await RowsAsync());
        await Outbox(db).ReleaseAsync(failed!, CancellationToken.None);
        Assert.Single(await RowsAsync());
    }

    /// <summary>Several transactions of one caller are one hold.</summary>
    [Fact]
    public async Task Same_stamp_is_one_hold()
    {
        await using var db = Context();
        CalculationTarget[] targets = [new(First, new PeriodKey(202601))];
        await InTransactionAsync(db, () => Outbox(db).HoldAsync(targets, CancellationToken.None, "caller"));
        var hold = await InTransactionAsync(db, () => Outbox(db).HoldAsync(targets, CancellationToken.None, "caller", TimeSpan.FromMinutes(2)));
        Assert.Single(await RowsAsync());

        await Outbox(db).ReleaseAsync(hold!, CancellationToken.None);
        Assert.Empty(await RowsAsync());
    }

    /// <summary>The part of a methodology publish keeps its methodology and is not taken away; its settled months are to be done again.</summary>
    [Fact]
    public async Task Part_of_a_publish_is_kept()
    {
        await using var db = Context();
        var publish = RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(First, 2026, [202601, 202602], 77, [202601]));
        await Outbox(db).AddDueAsync(publish.Kind, [publish], CancellationToken.None);
        var hold = await InTransactionAsync(
            db,
            () => Outbox(db).HoldAsync(
                [new(First, new PeriodKey(202601)), new(First, new PeriodKey(202602))], CancellationToken.None));
        await Outbox(db).ReleaseAsync(hold!, CancellationToken.None);

        var part = RecalcIntents.Read<PublishRecalculationPart>(Assert.Single(await RowsAsync()).PayloadJson);
        Assert.Equal(77, part.MethodologyId);
        Assert.Null(part.SettledPeriodKeys);
    }

    private static async Task<RecalcHold?> InTransactionAsync(EcrDbContext db, Func<Task<RecalcHold?>> write)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var hold = await write();
        await transaction.CommitAsync();
        return hold;
    }

    private static RecalcOutbox Outbox(EcrDbContext db) => new(db, Substitute.For<IServiceScopeFactory>(), new TestClock(Now));

    private async Task<List<RecalcOutboxItem>> RowsAsync()
    {
        await using var db = Context();
        return await db.RecalcOutbox.AsNoTracking().ToListAsync();
    }

    private EcrDbContext Context(params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(interceptors).Options);

    private sealed class Counter : DbCommandInterceptor
    {
        public int Commands { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands++;
            return new ValueTask<InterceptionResult<int>>(result);
        }
    }
}

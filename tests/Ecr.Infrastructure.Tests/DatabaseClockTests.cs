// tests/Ecr.Infrastructure.Tests/DatabaseClockTests.cs
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests;

/// <summary>The clock of the program follows the clock of the database, and does so without a command for each question.</summary>
[Collection("SqlServer")]
public sealed class DatabaseClockTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>Before the first answer, and on the machine of the database itself, it is the clock of the machine to the tick.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Clock_of_the_machine_is_kept_while_the_answer_allows_it()
    {
        var machine = new TestClock(Now);
        var clock = new DatabaseClock(machine);
        Assert.Equal(Now, clock.UtcNow);

        // The answer took 8 ms and was given 1 ms after the question: the middle of it would be 3 ms off.
        Assert.True(clock.Observe([new DatabaseClockSample(Now, Now.AddMilliseconds(1), Now.AddMilliseconds(8))]));
        Assert.Equal(TimeSpan.Zero, clock.Offset);
        Assert.Equal(Now, clock.UtcNow);
        Assert.Equal(DateTimeKind.Utc, clock.UtcNow.Kind);
    }

    /// <summary>The narrowest bounds of all the answers count, not the first or the last answer.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Difference_is_taken_from_all_answers_together()
    {
        var clock = new DatabaseClock(new TestClock(Now));
        var ahead = TimeSpan.FromSeconds(2);

        Assert.True(clock.Observe(
            [
                // At the end of a slow answer, at the start of a slow answer: together they leave 2 ms.
                new DatabaseClockSample(Now, Now + ahead + TimeSpan.FromMilliseconds(19), Now.AddMilliseconds(20)),
                new DatabaseClockSample(Now, Now + ahead + TimeSpan.FromMilliseconds(1), Now.AddMilliseconds(20)),
            ]));

        Assert.InRange(clock.Offset, ahead - TimeSpan.FromMilliseconds(1), ahead + TimeSpan.FromMilliseconds(1));
        Assert.Equal(Now + clock.Offset, clock.UtcNow);
    }

    /// <summary>A difference that gets smaller holds the clock for a moment; a big one is taken at once.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Clock_does_not_go_back_by_a_little()
    {
        var machine = new TestClock(Now);
        var clock = new DatabaseClock(machine);
        Observe(clock, machine, Now.AddSeconds(2));
        Assert.Equal(Now.AddSeconds(2), clock.UtcNow);

        Observe(clock, machine, Now);
        Assert.Equal(Now.AddSeconds(2), clock.UtcNow);
        machine.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(Now.AddSeconds(3), clock.UtcNow);

        Observe(clock, machine, Now.AddHours(-1));
        Assert.Equal(Now.AddHours(-1), clock.UtcNow);
    }

    /// <summary>A slow answer, a clock set back between the two looks, answers that contradict each other, and none at all.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Answers_that_say_nothing_leave_the_known_difference()
    {
        var machine = new TestClock(Now);
        var clock = new DatabaseClock(machine);
        Observe(clock, machine, Now.AddSeconds(2));

        Assert.False(clock.Observe([]));
        Assert.False(clock.Observe([new DatabaseClockSample(Now, Now.AddHours(1), Now + DatabaseClock.SlowestAnswer + TimeSpan.FromTicks(1))]));
        Assert.False(clock.Observe([new DatabaseClockSample(Now, Now.AddHours(1), Now.AddSeconds(-1))]));
        Assert.False(clock.Observe(
            [new DatabaseClockSample(Now, Now.AddHours(1), Now), new DatabaseClockSample(Now, Now.AddHours(2), Now)]));

        Assert.Equal(TimeSpan.FromSeconds(2), clock.Offset);
    }

    /// <summary>A machine an hour ahead of the real database stamps by the database, for three commands a look and none for a question.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Refresher_takes_the_difference_from_the_database()
    {
        var clock = new DatabaseClock(new ShiftedClock(TimeSpan.FromHours(1)));
        await using var services = new ServiceCollection()
            .AddDbContext<EcrDbContext>(o => o.UseSqlServer(sql.ConnectionString))
            .BuildServiceProvider();
        using var refresher = new DatabaseClockRefresher(
            clock, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<DatabaseClockRefresher>.Instance);

        var tally = new CommandTally();
        using (new SqlClientCommandCounter(
                   tally, command => command.CommandText.Contains("SYSUTCDATETIME", StringComparison.Ordinal)
                                     && command.CommandText.Contains("@turn", StringComparison.Ordinal)))
        {
            await refresher.RefreshAsync(CancellationToken.None);
            for (var question = 0; question < 100; question++)
            {
                _ = clock.UtcNow;
            }
        }

        Assert.Equal(DatabaseClockRefresher.Answers, tally.Snapshot().Total);

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        var database = await db.Database.SqlQuery<DateTime>($"SELECT SYSUTCDATETIME() AS Value").SingleAsync();
        Assert.InRange(clock.UtcNow - DateTime.SpecifyKind(database, DateTimeKind.Utc), TimeSpan.FromSeconds(-2), TimeSpan.FromSeconds(2));
    }

    /// <summary>A database that is away must not stop the program.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Database_that_does_not_answer_leaves_the_clock_of_the_machine()
    {
        var clock = new DatabaseClock(new TestClock(Now));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var refresher = new DatabaseClockRefresher(
            clock, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<DatabaseClockRefresher>.Instance);

        await refresher.RefreshAsync(CancellationToken.None);

        Assert.Equal(Now, clock.UtcNow);
    }

    private static void Observe(DatabaseClock clock, TestClock machine, DateTime database)
        => Assert.True(clock.Observe([new DatabaseClockSample(machine.UtcNow, database, machine.UtcNow)]));

    private sealed class ShiftedClock(TimeSpan by) : IClock
    {
        private readonly SystemClock _machine = new();

        public DateTime UtcNow => _machine.UtcNow + by;
    }
}

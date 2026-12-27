// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.OnePress.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>C05: a press on the whole document keeps the entered numbers of the year for its months; a number written meanwhile is not lost.</summary>
public sealed partial class CrossPeriodRoutedSqlTests
{
    /// <summary>
    /// An integration writes November while a press calculates May, and the automatic recalculation after edits is off (the formula job has
    /// none). The write queues its formulas all the same, that ends the claim, and June is calculated from the new number.
    /// </summary>
    /// <remarks>
    /// MUTATION: the queue does not name a waiting formula job (<c>DbJobQueue.TryContinueInPlaceAsync</c>, 'edit') - red, one claim for all
    /// months, and June to December get the old number.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C05")]
    public async Task A_number_written_by_an_integration_during_a_press_reaches_its_later_months()
    {
        var world = await ArrangeAsync(fullYear: true);
        await SetOwnerValueAsync(world, 7m);
        await PurgeQueueAsync();
        try
        {
            var log = new List<string>();
            var written = false;
            await QueuePressAsync(world);

            var first = await PressClaimAsync(world, log, async month =>
            {
                if (month == 5 && !written)
                {
                    written = true;
                    await WriteByIntegrationAsync(world, OwnerMonth, 9m);
                }
            });

            Assert.True(written);
            Assert.Equal([1, 2, 3, 4, 5], first);
            Assert.Contains("ends its claim after 202605: edit;", Assert.Single(log), StringComparison.Ordinal);

            // The press waits for the formulas of the write: nobody calculates June before them.
            Assert.Null(await PressClaimAsync(world, log));
            await RunWaitingFormulasAsync(world);
            await SetCellAsync(world, Period(6), world.Doc.ColumnDefIds[2], StaleOutput, calculated: true);

            Assert.Equal([6, 7, 8, 9, 10, 11, 12], await PressClaimAsync(world, log));

            var shown = new List<decimal?>();
            for (var month = 1; month <= 12; month++)
            {
                shown.Add(await OutputAsync(world, Period(month)));
            }

            Assert.Equal(Enumerable.Repeat<decimal?>(18m, 12), shown);
        }
        finally
        {
            await PurgeQueueAsync();
        }
    }

    private async Task PurgeQueueAsync()
    {
        await using var db = sql.CreateContext();
        await db.JobProgresses.Where(p => p.Lane != null).ExecuteDeleteAsync();
    }

    private static DbBackgroundJobScheduler QueueScheduler(EcrDbContext db, DbJobQueue queue)
        => new(queue, new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()), new JobQueueSignal());

    private static async Task QueuePressAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        await QueueScheduler(db, new DbJobQueue(db, new SystemClock())).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(world.Doc.DocumentId, Year, null),
            new
            {
                world.Doc.DocumentId,
                PeriodKey = (int?)null,
                Year,
                TriggeredByUserId = 1,
                ForceFull = true,
                ScreenPeriods = new[] { Period(1) },
            },
            CancellationToken.None,
            1);
    }

    /// <summary>One claim of the recalculation lane, with the real store of cells and the real queue.</summary>
    /// <param name="world">World.</param>
    /// <param name="log">Why the claims ended.</param>
    /// <param name="duringMonth">Runs while a month is calculated.</param>
    /// <param name="cost">What the claim cost on its connection.</param>
    /// <returns>The calculated months; <c>null</c> - nothing to claim.</returns>
    private static async Task<List<int>?> PressClaimAsync(
        World world, List<string> log, Func<int, Task>? duringMonth = null, Action<ConnectionCost>? cost = null)
    {
        await using var queueDb = world.Builder.CreateContext();
        var queue = new DbJobQueue(queueDb, new SystemClock());
        if (await queue.ClaimAsync([JobLanes.Recalc], "test/c05", JobQueueLimits.DefaultLease, CancellationToken.None) is not { } claimed)
        {
            return null;
        }

        var months = new List<int>();
        await using var db = world.Builder.CreateContext();
        var clock = new TestClock(Now);
        var router = new MonthColumnRouter(db, Config(true));
        var store = new MonthRoutedCellStore(new NormalizedCellStore(db), router, world.Metadata, db);
        var lease = Substitute.For<IJobLeaseContext>();
        lease.Current.Returns(claimed.Claim);
        var job = new RecalculationJob(
            db,
            new MonthsRunner(months, duringMonth),
            new RunCalculationHandler(
                Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), new CalculationResultStore(db, clock),
                Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(db), Substitute.For<IAccessDecisionService>(),
                Substitute.For<ICurrentUser>(), clock),
            Formulas(db, world, store, router),
            clock,
            jobs: QueueScheduler(queueDb, queue),
            lease: lease,
            queue: queue,
            logger: new ClaimEndLogger(log))
        {
            StepBudgetMs = 600_000,
            YieldToQueuedAfterMs = 0,
        };

        try
        {
            if (cost is null)
            {
                await job.ExecuteAsync(claimed.PayloadJson, new CapturingJobProgress(), CancellationToken.None);
            }
            else
            {
                cost(await ConnectionCost.OfAsync(
                    db, () => job.ExecuteAsync(claimed.PayloadJson, new CapturingJobProgress(), CancellationToken.None)));
            }

            Assert.True(await queue.CompleteAsync(claimed.Claim, CancellationToken.None));
        }
        catch (JobContinuedException next)
        {
            Assert.True(await queue.ContinueAsync(
                claimed.Claim, next.PayloadJson, next.Delay, next.SettleThrough, CancellationToken.None));
        }

        return months;
    }

    /// <summary>Writes the month's own column of its instance the way the integration does; the queue is the real one.</summary>
    private async Task WriteByIntegrationAsync(World world, int month, decimal value)
    {
        await using var db = world.Builder.CreateContext();
        var version = Assert.Single(
            await new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now))
                .GetRowVersionsAsync(world.Others[month].TableInstanceId, new PeriodKey(Period(month)), CancellationToken.None));
        await PatchFromAsync(
            world, QueueScheduler(db, new DbJobQueue(db, new SystemClock())), month, routing: true, book: false,
            CellChangeOrigins.Integration, new PatchRow(version.Key, version.Value, [new PatchCell($"M{month}", value)]));
    }

    /// <summary>The waiting formula job, without the automatic recalculation after it.</summary>
    private async Task RunWaitingFormulasAsync(World world)
    {
        await using var queueDb = world.Builder.CreateContext();
        var queue = new DbJobQueue(queueDb, new SystemClock());
        var claimed = await queue.ClaimAsync([JobLanes.Interactive], "test/c05", JobQueueLimits.DefaultLease, CancellationToken.None);
        Assert.NotNull(claimed);
        await RunJobWithStoreAsync(world, [], claimed.PayloadJson, routing: true);
        Assert.True(await queue.CompleteAsync(claimed.Claim, CancellationToken.None));
    }

    /// <summary>No methodology: it notes the month and lets the test act while the month is calculated.</summary>
    private sealed class MonthsRunner(List<int> months, Func<int, Task>? duringMonth) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, CancellationToken ct)
        {
            var month = periodKey.Value % 100;
            months.Add(month);
            if (duringMonth is not null)
            {
                await duringMonth(month);
            }

            return new ModuleProfile();
        }
    }

    private sealed class ClaimEndLogger(List<string> entries) : ILogger<RecalculationJob>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (text.Contains("ends its claim", StringComparison.Ordinal))
            {
                entries.Add(text);
            }
        }
    }
}

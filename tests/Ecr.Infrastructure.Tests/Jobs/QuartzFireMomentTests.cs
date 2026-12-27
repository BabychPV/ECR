// tests/Ecr.Infrastructure.Tests/Jobs/QuartzFireMomentTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Quartz.Impl;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F18: the clock of the program follows the database, but Quartz fires by the clock of the machine. A wait of 1.5 s has to be 1.5 s of the
/// machine, wherever the database is: ahead, the job would come minutes late; behind, the wait would be lost.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Finding", "F18")]
public sealed class QuartzFireMomentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1.5);

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public async Task The_merge_window_is_counted_by_the_clock_of_the_machine(int databaseAheadMinutes)
    {
        var factory = new StdSchedulerFactory(new System.Collections.Specialized.NameValueCollection
        {
            ["quartz.scheduler.instanceName"] = $"ecr-fire-{Guid.NewGuid():N}",
            ["quartz.threadPool.threadCount"] = "1",
        });
        var quartz = await factory.GetScheduler();
        try
        {
            var jobs = new QuartzJobScheduler(factory, clock: DatabaseAhead(databaseAheadMinutes));
            var before = SystemTime.UtcNow();

            var id = await jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                CalculationTrigger.AutoTargetOf(9_571_801, new PeriodKey(202604)),
                new { DocumentId = 9_571_801L, PeriodKey = 202604 }, Wait, CancellationToken.None);

            AssertAfter(before, Wait, Assert.Single(await quartz.GetTriggersOfJob(new JobKey(id))));
        }
        finally
        {
            await quartz.Shutdown(waitForJobsToComplete: false);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public async Task A_deferred_job_comes_back_by_the_clock_of_the_machine(int databaseAheadMinutes)
    {
        var before = SystemTime.UtcNow();
        AssertAfter(before, Wait, await ScheduledByAsync<WaitingJob>(databaseAheadMinutes));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public async Task A_failed_job_is_repeated_by_the_clock_of_the_machine(int databaseAheadMinutes)
    {
        var before = SystemTime.UtcNow();
        AssertAfter(before, JobRetryPolicy.DelayBefore(1), await ScheduledByAsync<FailingJob>(databaseAheadMinutes));
    }

    /// <summary>The next fire time is the wait after a moment of the test; Quartz may cut the parts of a second below a millisecond.</summary>
    private static void AssertAfter(DateTimeOffset before, TimeSpan wait, ITrigger trigger)
        => Assert.InRange(
            trigger.GetNextFireTimeUtc() ?? trigger.StartTimeUtc,
            before + wait - TimeSpan.FromMilliseconds(50),
            SystemTime.UtcNow() + wait + TimeSpan.FromMilliseconds(50));

    /// <summary>The clock of a program whose database is that far ahead of this machine.</summary>
    private static DatabaseClock DatabaseAhead(int minutes)
    {
        var clock = new DatabaseClock(new SystemClock());
        var now = clock.MachineUtcNow;
        Assert.True(clock.Observe([new DatabaseClockSample(now, now.AddMinutes(minutes), now)]));
        return clock;
    }

    private static async Task<ITrigger> ScheduledByAsync<TJob>(int databaseAheadMinutes)
        where TJob : class, IBackgroundJob
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IJobProgressStore>());
        services.AddSingleton<IClock>(DatabaseAhead(databaseAheadMinutes));
        services.AddScoped<TJob>();
        await using var provider = services.BuildServiceProvider();

        var detail = Substitute.For<IJobDetail>();
        detail.Key.Returns(new JobKey("fire-moment-1"));
        detail.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.JobCodeKey, typeof(TJob).FullName! },
            { QuartzJobScheduler.PayloadKey, "null" },
        });
        var trigger = Substitute.For<ITrigger>();
        trigger.JobDataMap.Returns(new JobDataMap());
        var scheduler = Substitute.For<IScheduler>();
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.Returns(detail);
        context.Trigger.Returns(trigger);
        context.Scheduler.Returns(scheduler);

        await new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance).Execute(context);

        return (ITrigger)Assert.Single(
            scheduler.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IScheduler.ScheduleJob)).GetArguments()[0]!;
    }

    private sealed class WaitingJob : IBackgroundJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new JobDeferredException(Wait, "busy");
    }

    private sealed class FailingJob : IBackgroundJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new InvalidOperationException("fails");
    }
}

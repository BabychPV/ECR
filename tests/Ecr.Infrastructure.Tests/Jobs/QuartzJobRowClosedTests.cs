using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-memory-queue-lost-on-restart: a job that is over has a closed row, whatever happens to the marks of the months that read it and
/// whatever exception the stop of the service ends it with. An open row makes the next stop queue old recalculations again.
/// </summary>
[Collection("SqlServer")]
public sealed class QuartzJobRowClosedTests(SqlServerFixture sql)
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    [InlineData(true, 0, "Cancelled")]
    [InlineData(false, QuartzJobAdapter.MaxRetryAttempts, "Failed")]
    public async Task A_mark_that_cannot_be_written_leaves_no_open_row(bool cancelled, int attempt, string state)
    {
        var asked = 0;
        var (jobId, provider) = Build(
            cancelled ? new OperationCanceledException() : new TimeoutException(),
            services => services.AddScoped<FailedFormulaJobMarks>(_ =>
            {
                asked++;
                throw new ObjectDisposedException("services");
            }));
        await using var _ = provider;

        await Assert.ThrowsAnyAsync<Exception>(() => ExecuteAsync(provider, jobId, attempt));

        Assert.Equal(1, asked);
        Assert.Equal(state, await StateAsync(jobId));
    }

    /// <summary>
    /// An interrupted database command ends with an exception of its own, not with a cancellation. The interrupt of a stopping service comes
    /// after its open jobs are stored for the next process, so such a job may be closed.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    public async Task An_interrupted_job_is_closed_and_not_repeated_whatever_it_ends_with()
    {
        using var interrupt = new CancellationTokenSource();
        var (jobId, provider) = Build(new TimeoutException(), _ => { }, interrupt.Cancel);
        await using var _ = provider;
        var scheduler = Substitute.For<IScheduler>();

        await Assert.ThrowsAsync<TimeoutException>(() => ExecuteAsync(provider, jobId, attempt: 0, scheduler, interrupt: interrupt.Token));

        Assert.Equal("Cancelled", await StateAsync(jobId));
        await scheduler.DidNotReceive().ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The storing for the next process failed: the open row is all that is left of the recalculation.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_interrupted_job_that_is_not_stored_keeps_its_row_open(bool byToken)
    {
        using var interrupt = new CancellationTokenSource();
        var (jobId, provider) = Build(byToken ? new OperationCanceledException() : new TimeoutException(), _ => { }, interrupt.Cancel);
        await using var _ = provider;

        await Assert.ThrowsAnyAsync<Exception>(
            () => ExecuteAsync(provider, jobId, attempt: 0, staysOpen: true, interrupt: interrupt.Token));

        Assert.Equal("Running", await StateAsync(jobId));
    }

    /// <summary>The service stops, and its open jobs are not stored yet: one that is closed now would be missed, and with it its recalculation.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    [InlineData(true, "Queued")]
    [InlineData(false, "Running")]
    public async Task A_job_that_ends_by_itself_while_the_service_stops_stays_open_to_be_stored(bool deferred, string state)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(new CancellationToken(canceled: true));
        var (jobId, provider) = Build(
            deferred ? new JobDeferredException(TimeSpan.FromSeconds(5), "busy") : new TimeoutException(), services => services.AddSingleton(lifetime));
        await using var _ = provider;

        await ExecuteAsync(provider, jobId, attempt: 0);

        Assert.Equal(state, await StateAsync(jobId));
    }

    /// <summary>
    /// The scheduler starts a job after the service has paused it to stop: a trigger that had fired already. The running jobs are told to stop once,
    /// so nothing of this one runs, and its row does not change: it is stored, or its open row is, for the next process.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stop-job-started-after-signal")]
    public async Task A_job_started_while_the_service_stops_does_not_run_and_keeps_its_row()
    {
        var ran = false;
        var (jobId, provider) = Build(new TimeoutException(), _ => { }, whileRunning: () => ran = true);
        await using var _ = provider;
        await using (var db = sql.CreateContext())
        {
            await new JobProgressStore(db).QueueAsync(
                jobId, typeof(IFormulaRecalculationJob).FullName!, new DateTime(2026, 9, 21, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        }

        var scheduler = Substitute.For<IScheduler>();
        scheduler.Context.Returns(new SchedulerContext());
        var factory = Substitute.For<ISchedulerFactory>();
        factory.GetScheduler(Arg.Any<CancellationToken>()).Returns(scheduler);
        await new QuartzJobScheduler(factory).StandbyAsync(CancellationToken.None);

        await ExecuteAsync(provider, jobId, attempt: 0, scheduler);

        Assert.False(ran, "The job runs although nobody will tell it to stop.");
        Assert.Equal("Queued", await StateAsync(jobId));
    }

    private (string JobId, ServiceProvider Provider) Build(
        Exception ending, Action<IServiceCollection> more, Action? whileRunning = null)
    {
        var job = Substitute.For<IFormulaRecalculationJob>();
        job.ExecuteAsync(Arg.Any<object?>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            whileRunning?.Invoke();
            return Task.FromException(ending);
        });

        var services = new ServiceCollection();
        services.AddDbContext<EcrDbContext>(o => o.UseSqlServer(sql.ConnectionString));
        services.AddScoped<IJobProgressStore, JobProgressStore>();
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(new DateTime(2026, 9, 21, 0, 0, 0, DateTimeKind.Utc)));
        services.AddScoped(_ => job);
        more(services);
        return ($"rowclosed-{Guid.NewGuid():N}", services.BuildServiceProvider());
    }

    private static Task ExecuteAsync(
        ServiceProvider provider, string jobId, int attempt, IScheduler? scheduler = null, bool staysOpen = false,
        CancellationToken interrupt = default)
    {
        var detail = Substitute.For<IJobDetail>();
        detail.Key.Returns(new JobKey(jobId));
        detail.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.JobCodeKey, typeof(IFormulaRecalculationJob).FullName! },
            { QuartzJobScheduler.PayloadKey, "null" },
        });
        var trigger = Substitute.For<ITrigger>();
        var data = new JobDataMap();
        if (attempt > 0)
        {
            data[QuartzJobScheduler.RetryAttemptKey] = attempt.ToString(CultureInfo.InvariantCulture);
        }

        trigger.JobDataMap.Returns(data);
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.Returns(detail);
        context.Trigger.Returns(trigger);
        context.Scheduler.Returns(scheduler ?? Substitute.For<IScheduler>());
        context.CancellationToken.Returns(interrupt);
        context.Get(QuartzJobScheduler.StaysOpenKey).Returns(staysOpen ? (object)true : null);
        return new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance).Execute(context);
    }

    private async Task<string?> StateAsync(string jobId)
    {
        await using var db = sql.CreateContext();
        return (await new JobProgressStore(db).FindAsync(jobId, CancellationToken.None))?.State;
    }
}

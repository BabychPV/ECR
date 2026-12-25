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

    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    [InlineData(true, "Cancelled", 0)]
    [InlineData(false, "Running", 1)]
    public async Task A_failure_while_the_service_stops_is_not_repeated_in_it(bool stopping, string state, int repeats)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(new CancellationToken(stopping));
        var (jobId, provider) = Build(new TimeoutException(), services => services.AddSingleton(lifetime));
        await using var _ = provider;
        var scheduler = Substitute.For<IScheduler>();

        var ended = await Record.ExceptionAsync(() => ExecuteAsync(provider, jobId, attempt: 0, scheduler));

        Assert.Equal(stopping, ended is TimeoutException);
        Assert.Equal(state, await StateAsync(jobId));
        await scheduler.Received(repeats).ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<CancellationToken>());
    }

    private (string JobId, ServiceProvider Provider) Build(Exception ending, Action<IServiceCollection> more)
    {
        var job = Substitute.For<IFormulaRecalculationJob>();
        job.ExecuteAsync(Arg.Any<object?>(), Arg.Any<IJobProgress>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(ending));

        var services = new ServiceCollection();
        services.AddDbContext<EcrDbContext>(o => o.UseSqlServer(sql.ConnectionString));
        services.AddScoped<IJobProgressStore, JobProgressStore>();
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(new DateTime(2026, 9, 21, 0, 0, 0, DateTimeKind.Utc)));
        services.AddScoped(_ => job);
        more(services);
        return ($"rowclosed-{Guid.NewGuid():N}", services.BuildServiceProvider());
    }

    private static Task ExecuteAsync(ServiceProvider provider, string jobId, int attempt, IScheduler? scheduler = null)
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
        context.CancellationToken.Returns(CancellationToken.None);
        return new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance).Execute(context);
    }

    private async Task<string?> StateAsync(string jobId)
    {
        await using var db = sql.CreateContext();
        return (await new JobProgressStore(db).FindAsync(jobId, CancellationToken.None))?.State;
    }
}

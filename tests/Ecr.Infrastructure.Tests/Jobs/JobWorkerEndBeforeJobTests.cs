using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F433: a process that stands on settings that no longer count ends before the next job. The job is not lost and not begun, and the question is
/// asked once for a job, never while the queue is empty.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F433")]
public sealed class JobWorkerEndBeforeJobTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task The_job_goes_back_untouched_and_the_next_process_does_it()
    {
        var probe = new WorkerProbe();
        await using var provider = Services(probe);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await EnqueueJobAsync<WorkerProbeJob>(provider);

        using (var old = Worker(provider, () => ended.TrySetResult()))
        {
            await old.StartAsync(CancellationToken.None);
            await ended.Task.WaitAsync(Patience);
            await old.ExecuteTask!.WaitAsync(Patience);

            await WaitForStateAsync(job, "Queued");
            Assert.Empty(probe.Runs);
        }

        var asked = 0;
        using var next = Worker(provider, () => false, () => Interlocked.Increment(ref asked));
        await next.StartAsync(CancellationToken.None);
        await WaitForStateAsync(job, "Succeeded");

        var second = await EnqueueJobAsync<WorkerProbeJob>(provider);
        await WaitForStateAsync(second, "Succeeded");
        await next.StopAsync(CancellationToken.None);

        Assert.Equal(2, asked);
        Assert.Equal(2, probe.Runs.Count);
    }

    private static async Task<string> EnqueueJobAsync<TJob>(ServiceProvider host)
        where TJob : IBackgroundJob
    {
        await using var scope = host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DbBackgroundJobScheduler>()
            .EnqueueAsync<TJob>(new { n = 1 }, CancellationToken.None);
    }

    private Task<Domain.Entities.Integration.JobProgress> WaitForStateAsync(string jobId, string state)
        => WaitForAsync(jobId, state, r => r?.State == state);

    private async Task<Domain.Entities.Integration.JobProgress> WaitForAsync(
        string jobId, string expected, Func<Domain.Entities.Integration.JobProgress?, bool> reached)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var row = await RowAsync(jobId);
            if (reached(row))
            {
                return row!;
            }

            Assert.True(clock.Elapsed < Patience, $"{jobId}: очікувався {expected}, стан {row?.State ?? "—"}.");
            await Task.Delay(50);
        }
    }

    private ServiceProvider Services(WorkerProbe probe)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Sql.CreateContext());
        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped<IJobQueue>(sp => new DbJobQueue(sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IClock>()));
        services.AddScoped<IJobProgressStore>(sp => new JobProgressStore(sp.GetRequiredService<EcrDbContext>()));
        services.AddScoped<JobLeaseContext>();
        services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<JobLeaseContext>());
        services.AddSingleton<JobQueueSignal>();
        services.AddScoped(sp => new QuartzJobScheduler(null, sp.GetService<IJobProgressStore>(), sp.GetService<IClock>()));
        services.AddScoped<DbBackgroundJobScheduler>();
        services.AddSingleton(probe);
        services.AddScoped<WorkerProbeJob>();
        return services.BuildServiceProvider();
    }

    private static JobWorker Worker(ServiceProvider provider, Func<bool> mustEnd, Action? asked = null)
        => new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new JobWorkerOptions
            {
                Lanes = JobLanes.All,
                Role = JobProgressStore.CurrentRole,
                MaxConcurrency = 1,
                PollInterval = TimeSpan.FromMilliseconds(50),
                MustEndBeforeJob = (_, _) =>
                {
                    asked?.Invoke();
                    return Task.FromResult(mustEnd());
                },
            },
            provider.GetRequiredService<JobQueueSignal>(),
            NullLogger<JobWorker>.Instance);
}

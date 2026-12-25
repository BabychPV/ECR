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
/// perf-queue-cleanup-outside-place: the purge of replaced runs, handed to the worker after the row of the job is closed, does not
/// keep the place: on a project of 45 documents it took 27 % of the time of all places.
/// </summary>
[Collection("SqlServer")]
public sealed class JobWorkerCleanupOutsidePlaceTests(SqlServerFixture sql)
{
    /// <summary>With one place the next job runs while the first one's cleanup is still going on.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_next_job_starts_while_the_cleanup_of_the_one_before_still_runs()
    {
        var probe = new CleanupProbe();
        await using var stand = await Stand.StartAsync(sql, probe, jobs: 2);

        await probe.UntilAsync(p => p.Bodies == 2, "the second job did not start before the cleanup of the first one ended");
        Assert.Equal(0, probe.Cleaned);

        probe.Open();
        await probe.UntilAsync(p => p.Cleaned == 2, "a cleanup was lost");
    }

    /// <summary>
    /// The backlog is bounded: when as many cleanups wait as the worker has places, a job keeps its place until its own is done. One
    /// cleanup runs at a time, and none is lost.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_full_backlog_of_cleanups_keeps_the_place_and_loses_nothing()
    {
        var probe = new CleanupProbe();
        await using var stand = await Stand.StartAsync(sql, probe, jobs: 4);

        await probe.UntilAsync(p => p.Bodies == 2, "the second job did not start");
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(2, probe.Bodies);

        probe.Open();
        await probe.UntilAsync(p => p.Bodies == 4 && p.Cleaned == 4, "a job or a cleanup was lost");
        Assert.Equal(1, probe.MostAtOnce);
    }

    /// <summary>A stop of the worker ends the cleanups that wait: the nightly pass removes the rest.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_stop_does_not_wait_for_cleanups()
    {
        var probe = new CleanupProbe();
        var stand = await Stand.StartAsync(sql, probe, jobs: 2);
        await probe.UntilAsync(p => p.Bodies == 2, "the second job did not start");

        await stand.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, probe.Cleaned);
    }

    private sealed class Stand(ServiceProvider provider, JobWorker worker) : IAsyncDisposable
    {
        public static async Task<Stand> StartAsync(SqlServerFixture sql, CleanupProbe probe, int jobs)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => sql.CreateContext());
            services.AddSingleton<IClock, SystemClock>();
            services.AddScoped<IJobQueue>(sp => new DbJobQueue(sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IClock>()));
            services.AddScoped<IJobProgressStore>(sp => new JobProgressStore(sp.GetRequiredService<EcrDbContext>()));
            services.AddScoped<JobLeaseContext>();
            services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<JobLeaseContext>());
            services.AddSingleton<JobQueueSignal>();
            services.AddSingleton(probe);
            services.AddScoped<CleanupProbeJob>();
            var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
            {
                var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
                for (var i = 0; i < jobs; i++)
                {
                    await queue.EnqueueAsync(new JobEnqueueRequest(typeof(CleanupProbeJob).FullName!, JobLanes.Default, "{}"), CancellationToken.None);
                }
            }

            var worker = new JobWorker(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new JobWorkerOptions
                {
                    Lanes = [JobLanes.Default],
                    Role = JobProgressStore.CurrentRole,
                    MaxConcurrency = 1,
                    PollInterval = TimeSpan.FromMilliseconds(50),
                },
                provider.GetRequiredService<JobQueueSignal>(),
                NullLogger<JobWorker>.Instance);
            await worker.StartAsync(CancellationToken.None);
            return new Stand(provider, worker);
        }

        public async ValueTask DisposeAsync()
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
            await provider.DisposeAsync();
        }
    }
}

/// <summary>What the jobs of <see cref="JobWorkerCleanupOutsidePlaceTests"/> did; their cleanups wait for <see cref="Open"/>.</summary>
public sealed class CleanupProbe
{
    private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int bodies;
    private int cleaned;
    private int now;
    private int most;

    /// <summary>Bodies that ran.</summary>
    public int Bodies => Volatile.Read(ref bodies);

    /// <summary>Cleanups that ended.</summary>
    public int Cleaned => Volatile.Read(ref cleaned);

    /// <summary>Most cleanups at the same time.</summary>
    public int MostAtOnce => Volatile.Read(ref most);

    /// <summary>Lets the cleanups end.</summary>
    public void Open() => gate.TrySetResult();

    internal void Body() => Interlocked.Increment(ref bodies);

    internal async Task CleanAsync(CancellationToken ct)
    {
        var running = Interlocked.Increment(ref now);
        most = Math.Max(most, running);
        try
        {
            await gate.Task.WaitAsync(ct);
            Interlocked.Increment(ref cleaned);
        }
        finally
        {
            Interlocked.Decrement(ref now);
        }
    }

    internal async Task UntilAsync(Func<CleanupProbe, bool> done, string otherwise)
    {
        for (var i = 0; i < 200 && !done(this); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(done(this), $"{otherwise}: {Bodies} bodies, {Cleaned} cleanups");
    }
}

/// <summary>A job that hands the worker a cleanup for after the closing of its row.</summary>
public sealed class CleanupProbeJob(IJobLeaseContext lease, CleanupProbe probe) : IBackgroundJob
{
    /// <inheritdoc />
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        probe.Body();
        Assert.True(lease.TryRunAfterSettle(probe.CleanAsync));
        return Task.CompletedTask;
    }
}

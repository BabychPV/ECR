// tests/Ecr.Infrastructure.Tests/Jobs/StoppingWorkerClaimTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-mark-order N-3: a <see cref="JobWorker"/> that is being stopped puts its job back into the queue. A claim that was already on its way
/// takes the job again, and the same process begins it a second time before it gives it back for good.
/// </summary>
/// <remarks>
/// The order is fixed by the maintenance window, which the worker asks between its last look at the stop and the claim: this read is held
/// until the job is back in the queue. The job stands for one that does something before it looks at its token.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-mark-order")]
public sealed class StoppingWorkerClaimTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>The first step is done once, whatever the worker was doing when it was told to stop.</summary>
    [Fact]
    public async Task Stopping_worker_does_not_begin_the_returned_job_again()
    {
        var (_, begun) = await StopWithAClaimOnItsWayAsync();

        Assert.True(
            begun == 1,
            $"The service that was stopping began the same job {begun} times: it did its first step again after it had put the job back, "
            + "and the stop waited for it.");
    }

    /// <summary>
    /// What the second beginning does not harm: the stopped process keeps no lease, no attempt is counted, and the next process gets the
    /// job at once.
    /// </summary>
    [Fact]
    public async Task Job_of_a_stopped_worker_is_free_for_the_next_process_with_all_its_attempts()
    {
        var (jobId, _) = await StopWithAClaimOnItsWayAsync();

        var row = await RowAsync(jobId);
        Assert.NotNull(row);
        Assert.True(row.State == "Queued", $"The job is lost: after the stop it is {row.State}, not in the queue.");
        Assert.True((row.Attempt ?? 0) == 0, $"The stop took {row.Attempt} of the attempts of the job: it fails sooner than it should.");
        Assert.True((row.ReclaimCount ?? 0) == 0, "The stop counts as a crash of the job: after a few of them it is closed as broken.");
        Assert.True(
            row.ClaimToken is null && row.LeaseUntil is null,
            $"The stopped process still holds the job until {row.LeaseUntil:O}: the next process waits for nothing.");

        await using var next = NewHost();
        var claimed = await next.ClaimAsync("next/host");
        Assert.NotNull(claimed);
        Assert.Equal((jobId, 1, false), (claimed.Claim.JobId, claimed.Attempt, claimed.Reclaimed));
    }

    /// <summary>The control: with one place, which the job holds, no claim can be on its way when the worker is told to stop.</summary>
    [Fact]
    public async Task Worker_without_a_free_place_begins_the_job_once()
    {
        var gate = new ClaimGate();
        var steps = new ClaimSteps();
        await using var provider = BuildProvider(gate, steps);
        using var worker = NewWorker(provider, places: 1);

        var jobId = await StartJobAsync(provider, worker, steps);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, steps.Begun);
        Assert.Equal("Queued", (await RowAsync(jobId))?.State);
    }

    private async Task<(string JobId, int Begun)> StopWithAClaimOnItsWayAsync()
    {
        var gate = new ClaimGate();
        var steps = new ClaimSteps();
        await using var provider = BuildProvider(gate, steps);
        using var worker = NewWorker(provider, places: 2);
        var jobId = await StartJobAsync(provider, worker, steps);

        gate.HoldNext();
        Task stop;
        try
        {
            // The worker has looked at the stop, has a free place and is about to claim.
            await gate.Reached.WaitAsync(Patience);
            stop = worker.StopAsync(CancellationToken.None);

            // The job has seen the stop and is back in the queue, free to be taken.
            await WaitUntilFreeAsync(jobId);
            Assert.Equal(1, steps.Begun);
            Assert.False(stop.IsCompleted, "The worker stopped without its claim, so the order is not the one of this test.");
        }
        finally
        {
            gate.Release();
        }

        await stop.WaitAsync(Patience);
        return (jobId, steps.Begun);
    }

    private static async Task<string> StartJobAsync(ServiceProvider provider, JobWorker worker, ClaimSteps steps)
    {
        string jobId;
        await using (var scope = provider.CreateAsyncScope())
        {
            jobId = await scope.ServiceProvider.GetRequiredService<DbBackgroundJobScheduler>()
                .EnqueueAsync<ClaimStepsJob>(new { n = 1 }, CancellationToken.None);
        }

        await worker.StartAsync(CancellationToken.None);
        await steps.FirstBegun.WaitAsync(Patience);
        return jobId;
    }

    private async Task WaitUntilFreeAsync(string jobId)
    {
        await using var connection = new SqlConnection(Sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM itg.JobProgress WHERE JobId = @id AND [State] = 'Queued' "
            + "AND (AvailableAt IS NULL OR AvailableAt <= SYSUTCDATETIME());";
        command.Parameters.AddWithValue("@id", jobId);
        for (var deadline = DateTime.UtcNow + Patience; !await IsOneAsync(command); await Task.Delay(20))
        {
            Assert.True(DateTime.UtcNow < deadline, $"{jobId} did not come back into the queue.");
        }
    }

    private static async Task<bool> IsOneAsync(SqlCommand command) => (int)(await command.ExecuteScalarAsync())! == 1;

    private ServiceProvider BuildProvider(ClaimGate gate, ClaimSteps steps)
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
        services.AddSingleton<IMaintenanceWindow>(gate);
        services.AddSingleton(steps);
        services.AddScoped<ClaimStepsJob>();
        return services.BuildServiceProvider();
    }

    private static JobWorker NewWorker(ServiceProvider provider, int places)
        => new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new JobWorkerOptions
            {
                Lanes = [JobLanes.Default],
                Role = JobProgressStore.CurrentRole,
                MaxConcurrency = places,
                PollInterval = TimeSpan.FromMilliseconds(50),
                RenewInterval = TimeSpan.FromMilliseconds(100),
            },
            provider.GetRequiredService<JobQueueSignal>(),
            NullLogger<JobWorker>.Instance);

    /// <summary>No maintenance; holds one read when asked to.</summary>
    private sealed class ClaimGate : IMaintenanceWindow
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Reached => _reached.Task;

        public void HoldNext() => Volatile.Write(ref _armed, 1);

        public void Release() => _released.TrySetResult();

        public async ValueTask<MaintenanceWindowStatus?> ReadAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _reached.TrySetResult();
                await _released.Task;
            }

            return null;
        }

        public void Invalidate()
        {
        }
    }
}

/// <summary>How often <see cref="ClaimStepsJob"/> was begun.</summary>
public sealed class ClaimSteps
{
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _begun;

    public int Begun => Volatile.Read(ref _begun);

    public Task FirstBegun => _first.Task;

    public void Begin()
    {
        Interlocked.Increment(ref _begun);
        _first.TrySetResult();
    }
}

/// <summary>Does its first step, then works until it is told to stop.</summary>
public sealed class ClaimStepsJob(ClaimSteps steps) : IBackgroundJob
{
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        steps.Begin();
        await Task.Delay(Timeout.Infinite, ct);
    }
}

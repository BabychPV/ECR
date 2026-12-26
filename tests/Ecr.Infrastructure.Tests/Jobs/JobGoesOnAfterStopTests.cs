// tests/Ecr.Infrastructure.Tests/Jobs/JobGoesOnAfterStopTests.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A job the service stopped in the middle goes on: the next process takes the same row of the queue, with the same
/// payload, and does the work to its end. Proven for the report views job and for a long job of each lane.
/// </summary>
/// <remarks>
/// <c>JobWorkerTests</c> and <c>DbJobQueueReleaseTests</c> prove only that a stopped job is Queued again; that the next
/// process finishes it was not proven. "Process" here is a provider and a worker of its own, as in <c>JobWorkerTests</c>.
/// <para>
/// Mutations: (1) <c>JobWorker.ExecuteInScopeAsync</c> closes a job stopped with the host as cancelled instead of
/// <c>ReleaseAsync</c> - the two "stopped" tests are red (state Cancelled); (2) <c>JobProgressStore.FailPreviousInstanceAsync</c>
/// without <c>p.Lane == null</c> - the "killed" test is red (the start of the next process closes the row as Failed).
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class JobGoesOnAfterStopTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly DateTime PublishedAt = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Report_views_job_stopped_between_the_views_goes_on_in_the_next_process()
    {
        var doc = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync();
        await using (var db = Sql.CreateContext())
        {
            await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId).ExecuteUpdateAsync(x => x
                .SetProperty(v => v.Status, TemplateVersionStatus.Published)
                .SetProperty(v => v.PublishedAt, PublishedAt)
                .SetProperty(v => v.PublishedByUserId, 1));
        }

        // The first process: the views of the version are built, the service stops while the stable views are being built.
        var first = new HeldViewGenerator(holdStable: true);
        string jobId;
        await using (var host = await StartHostAsync(s => AddReportViews(s, first)))
        {
            jobId = await EnqueueAsync<IReportViewsJob>(host.Provider, new ReportViewsTask(doc.TemplateId, doc.TemplateVersionId));
            await first.Halfway.Task.WaitAsync(Patience);
        }

        // The stable views were not built here; see the long jobs below for why the first step may be there twice.
        Assert.Equal([$"version {doc.TemplateVersionId}"], first.Built.Distinct());

        // The next process knows nothing of the first one: its card of the views is empty, only the row of the queue is left.
        var second = new HeldViewGenerator(holdStable: false);
        await using (await StartHostAsync(s => AddReportViews(s, second)))
        {
            var row = await WaitForEndAsync(jobId);
            Assert.Equal(("Succeeded", (int?)1), (row.State, row.Attempt));
        }

        Assert.Equal([$"version {doc.TemplateVersionId}", $"stable {doc.TemplateId}"], second.Built);
    }

    [Theory]
    [InlineData(JobLanes.Default)]
    [InlineData(JobLanes.Recalc)]
    [InlineData(JobLanes.Interactive)]
    [InlineData(JobLanes.Excel)]
    public async Task Long_job_stopped_in_the_middle_is_done_to_its_end_by_the_next_process(string lane)
    {
        var first = new LongJobProbe(hold: true);
        string jobId;
        await using (var host = await StartHostAsync(s => AddLongJobs(s, first)))
        {
            jobId = await EnqueueLongAsync(host.Provider, lane);
            await first.Halfway.Task.WaitAsync(Patience);
        }

        // Never past its first step here. A stopping process whose claim is already on its way may take the returned job once more
        // and give it back again (seen on GitHub, run 51741399987): the step is repeated, nothing is lost.
        Assert.NotEmpty(first.Steps);
        Assert.All(first.Steps, step => Assert.Equal(1, step));

        await DoneByTheNextProcessAsync(jobId, lane, Assert.Single(first.Payloads.Distinct()));
    }

    [Theory]
    [InlineData(JobLanes.Default)]
    [InlineData(JobLanes.Recalc)]
    [InlineData(JobLanes.Interactive)]
    [InlineData(JobLanes.Excel)]
    public async Task Long_job_of_a_killed_process_is_done_to_its_end_by_the_next_process(string lane)
    {
        // A killed process gives nothing back: its row stays Running with a lease nobody prolongs any more.
        var machine = $"t{Guid.NewGuid():N}"[..12];
        var killed = JobProgressStore.InstanceIdOf(machine, JobProgressStore.RoleApi, Guid.NewGuid());
        var current = JobProgressStore.InstanceIdOf(machine, JobProgressStore.RoleApi, Guid.NewGuid());
        string jobId;
        await using (var enqueuer = BuildProvider(s => AddLongJobs(s, new LongJobProbe(hold: false))))
        {
            jobId = await EnqueueLongAsync(enqueuer, lane);
        }

        string? payload;
        await using (var dead = NewHost())
        {
            var claimed = await dead.Queue.ClaimAsync([lane], killed, JobQueueLimits.DefaultLease, CancellationToken.None);
            Assert.Equal(jobId, claimed?.Claim.JobId);
            payload = claimed!.PayloadJson;
        }

        // The start of the next process on this machine clears the jobs of the previous one - but not the rows of the queue.
        await using (var db = Sql.CreateContext())
        {
            Assert.Equal(0, await new JobProgressStore(db).FailPreviousInstanceAsync(
                machine, JobProgressStore.RoleApi, current, "The service was restarted.", DateTime.UtcNow, CancellationToken.None));
        }

        await ExpireLeaseAsync(jobId);

        await DoneByTheNextProcessAsync(jobId, lane, payload);
    }

    private async Task DoneByTheNextProcessAsync(string jobId, string lane, string? payload)
    {
        var second = new LongJobProbe(hold: false);
        await using (await StartHostAsync(s => AddLongJobs(s, second)))
        {
            var row = await WaitForEndAsync(jobId);

            // One attempt: a stop of the service is not a failure of the job.
            Assert.Equal(("Succeeded", lane, (int?)1), (row.State, row.Lane, row.Attempt));
        }

        Assert.Equal([1, 2, 3], second.Steps);
        Assert.Equal([payload], second.Payloads);
    }

    private static void AddReportViews(IServiceCollection services, HeldViewGenerator generator)
        => services.AddScoped<IReportViewsJob>(
            sp => new ReportViewsJob(sp.GetRequiredService<EcrDbContext>(), generator, new ReportViewStatus()));

    private static void AddLongJobs(IServiceCollection services, LongJobProbe probe)
    {
        services.AddSingleton(probe);
        services.AddScoped<LongDefaultJob>();
        services.AddScoped<LongRecalcJob>();
        services.AddScoped<LongInteractiveJob>();
        services.AddScoped<LongExcelJob>();
    }

    private static Task<string> EnqueueLongAsync(ServiceProvider provider, string lane)
    {
        var payload = new { year = 2026, part = Guid.NewGuid() };
        return lane switch
        {
            JobLanes.Recalc => EnqueueAsync<LongRecalcJob>(provider, payload),
            JobLanes.Interactive => EnqueueAsync<LongInteractiveJob>(provider, payload),
            JobLanes.Excel => EnqueueAsync<LongExcelJob>(provider, payload),
            _ => EnqueueAsync<LongDefaultJob>(provider, payload),
        };
    }

    private static async Task<string> EnqueueAsync<TJob>(ServiceProvider provider, object payload)
        where TJob : IBackgroundJob
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DbBackgroundJobScheduler>()
            .EnqueueAsync<TJob>(payload, CancellationToken.None);
    }

    private async Task<JobProgress> WaitForEndAsync(string jobId)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var row = await RowAsync(jobId);
            if (row is { State: "Succeeded" or "Failed" or "Cancelled" })
            {
                return row;
            }

            Assert.True(clock.Elapsed < Patience, $"{jobId}: nobody went on with the job, its state is {row?.State ?? "none"}.");
            await Task.Delay(50);
        }
    }

    private ServiceProvider BuildProvider(Action<IServiceCollection> addJobs)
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
        addJobs(services);
        return services.BuildServiceProvider();
    }

    private async Task<Process> StartHostAsync(Action<IServiceCollection> addJobs)
    {
        var provider = BuildProvider(addJobs);
        var worker = new JobWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new JobWorkerOptions
            {
                Lanes = JobLanes.All,
                Role = JobProgressStore.CurrentRole,
                PollInterval = TimeSpan.FromMilliseconds(50),
                RenewInterval = TimeSpan.FromMilliseconds(100),
            },
            provider.GetRequiredService<JobQueueSignal>(),
            NullLogger<JobWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        return new Process(provider, worker);
    }

    /// <summary>One process of the service: disposing it stops the worker as the host of the service does.</summary>
    private sealed class Process(ServiceProvider provider, JobWorker worker) : IAsyncDisposable
    {
        public ServiceProvider Provider { get; } = provider;

        public async ValueTask DisposeAsync()
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
            await Provider.DisposeAsync();
        }
    }

    /// <summary>Writes down what was built; the held one stays in the stable views until the service stops.</summary>
    private sealed class HeldViewGenerator(bool holdStable) : IReportViewGenerator
    {
        private readonly ConcurrentQueue<string> built = new();

        public IReadOnlyList<string> Built => [.. built];

        public TaskCompletionSource Halfway { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task GenerateAsync(int? templateVersionId, CancellationToken ct)
        {
            built.Enqueue($"all {templateVersionId}");
            return Task.CompletedTask;
        }

        public Task GenerateVersionViewsAsync(int templateVersionId, CancellationToken ct)
        {
            built.Enqueue($"version {templateVersionId}");
            return Task.CompletedTask;
        }

        public async Task GenerateStableViewsAsync(int templateId, int anchorVersionId, CancellationToken ct)
        {
            if (holdStable)
            {
                Halfway.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            built.Enqueue($"stable {templateId}");
        }
    }
}

/// <summary>What the long jobs of <see cref="JobGoesOnAfterStopTests"/> did in one process.</summary>
public sealed class LongJobProbe(bool hold)
{
    private readonly ConcurrentQueue<string?> payloads = new();
    private readonly ConcurrentQueue<int> steps = new();

    public IReadOnlyList<string?> Payloads => [.. payloads];

    public IReadOnlyList<int> Steps => [.. steps];

    public TaskCompletionSource Halfway { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A long job of three steps; the held one stays after its first step until the service stops.</summary>
    public async Task RunAsync(object? payload, CancellationToken ct)
    {
        payloads.Enqueue(payload as string);
        for (var step = 1; step <= 3; step++)
        {
            if (hold && step == 2)
            {
                Halfway.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }

            steps.Enqueue(step);
        }
    }
}

public sealed class LongDefaultJob(LongJobProbe probe) : IBackgroundJob
{
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct) => probe.RunAsync(payload, ct);
}

public sealed class LongRecalcJob(LongJobProbe probe) : IRecalculationJob
{
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct) => probe.RunAsync(payload, ct);
}

public sealed class LongInteractiveJob(LongJobProbe probe) : IFormulaRecalculationJob
{
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct) => probe.RunAsync(payload, ct);
}

public sealed class LongExcelJob(LongJobProbe probe) : IExcelExportJob
{
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct) => probe.RunAsync(payload, ct);
}

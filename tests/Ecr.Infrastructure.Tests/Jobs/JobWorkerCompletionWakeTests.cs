// tests/Ecr.Infrastructure.Tests/Jobs/JobWorkerCompletionWakeTests.cs
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ CALC-ENGINE-PERF (черга в БД): завершення задачі будить цикл, що має вільне місце, але чий claim повертав null
/// (стеля важких перерахунків, документ чи ціль зайняті), — наступна задача береться одразу, а не через
/// <see cref="JobWorkerOptions.PollInterval"/>.
/// </summary>
/// <remarks>
/// <c>PollInterval</c> = 10 с: раніше за половину інтервалу наступну задачу може взяти ЛИШЕ сигнал завершення (не мілісекунди раннера). Вимір — від фіксації
/// (<c>CompleteAsync</c>) першої задачі до claim, що віддав другу; 30 с — лише запобіжник від зависання.
/// Мутація: прибрати <c>signal.Notify(job.Lane)</c> з <c>JobWorker.RunAsync</c> — червоний (таймаут).
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class JobWorkerCompletionWakeTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);
    private static readonly string JobCode = typeof(CompletionWakeProbeJob).FullName!;

    [Fact]
    public async Task Job_completion_wakes_loop_so_next_claim_comes_well_before_poll_interval()
    {
        var signal = new JobQueueSignal();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long completedAt = 0;
        var claims = 0;

        ClaimedJob Job(string id) => new(
            new JobClaimToken(id, Guid.NewGuid()), JobCode, JobLanes.Recalc, null, null, 1, 0,
            Reclaimed: false, new SystemClock().UtcNow.AddMinutes(5), null, null, null, 0);

        // Перший claim — задача 1; далі null (стеля зайнята задачею 1), доки її не зафіксовано; тоді — задача 2.
        Task<ClaimedJob?> Claim()
        {
            var n = Interlocked.Increment(ref claims);
            if (n == 1)
            {
                return Task.FromResult<ClaimedJob?>(Job("completion-wake-1"));
            }

            if (Interlocked.Read(ref completedAt) == 0)
            {
                idle.TrySetResult();
                return Task.FromResult<ClaimedJob?>(null);
            }

            return second.TrySetResult(Stopwatch.GetTimestamp())
                ? Task.FromResult<ClaimedJob?>(Job("completion-wake-2"))
                : Task.FromResult<ClaimedJob?>(null);
        }

        var queue = Substitute.For<IJobQueue>();
        queue.ClaimAsync(default!, default!, default, default).ReturnsForAnyArgs(_ => Claim());
        queue.ClaimExceptFanOutAsync(default!, default!, default, default).ReturnsForAnyArgs(_ => Claim());
        queue.RenewAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(LeaseState.Held));
        queue.CompleteAsync(default!, default).ReturnsForAnyArgs(call =>
        {
            if (call.ArgAt<JobClaimToken>(0).JobId == "completion-wake-1")
            {
                Interlocked.Exchange(ref completedAt, Stopwatch.GetTimestamp());
            }
            else
            {
                settled.TrySetResult();
            }

            return Task.FromResult(true);
        });

        var services = new ServiceCollection();
        services.AddScoped(_ => queue);
        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped<JobLeaseContext>();
        services.AddSingleton(gate);
        services.AddScoped<CompletionWakeProbeJob>();
        await using var provider = services.BuildServiceProvider();

        using var worker = new JobWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new JobWorkerOptions
            {
                Lanes = [JobLanes.Recalc],
                Role = JobProgressStore.CurrentRole,
                MaxConcurrency = 2,
                PollInterval = Poll,
            },
            signal,
            NullLogger<JobWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            // Цикл має вільне місце, але claim порожній — він іде в очікування; лише тоді задача 1 завершується.
            await idle.Task.WaitAsync(TimeSpan.FromSeconds(30));
            gate.TrySetResult();

            var claimedAt = await second.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var wake = Stopwatch.GetElapsedTime(Interlocked.Read(ref completedAt), claimedAt);
            Assert.True(wake < Poll / 2, $"Between completion and the next claim: {wake.TotalMilliseconds:0} ms; poll interval {Poll.TotalMilliseconds:0} ms.");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Задача, що чекає дозволу тесту: предмет — момент claim після її завершення.</summary>
    public sealed class CompletionWakeProbeJob(TaskCompletionSource gate) : IBackgroundJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct) => gate.Task.WaitAsync(ct);
    }
}

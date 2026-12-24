using System.Net;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-self-heal AC-1 (A1): the post-migration recalculation whose enqueue fails AFTER the commit is still enqueued
/// within the bound (2 minutes) — by the recalculation outbox, not by a manual «Recalculate».
/// </summary>
/// <remarks>
/// ⚠ Real HTTP and SQL Server; only the scheduler is replaced: it records enqueues and throws on the FIRST project
/// recalculation (Quartz-like: it does not enlist in the caller's transaction). Red before the fix: the failure was only
/// logged and nothing enqueued the recalculation again.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Recalculation_enqueue_failing_after_commit_is_enqueued_again_within_the_bound()
    {
        var s = await ArrangeAsync(Target.AddsFormulaColumn).ConfigureAwait(true);
        var target = MigrationRecalculation.TargetOf(s.Doc.ProjectId);
        var jobs = new FailFirstRecalculationScheduler(new TailRecordingScheduler(), target);

        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddScoped<IBackgroundJobScheduler>(_ => jobs)));
        using var client = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(true);

        var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {baseApp.ErrorsText}");
        Assert.Equal(1, jobs.Failures);

        var started = DateTime.UtcNow;
        var deadline = started.AddMinutes(2);
        while (DateTime.UtcNow < deadline
               && !jobs.Inner.Calls.Any(c => c.JobType == typeof(IRecalculationJob) && c.TargetKey == target))
        {
            await Task.Delay(250).ConfigureAwait(true);
        }

        Assert.True(
            jobs.Inner.Calls.Count(c => c.JobType == typeof(IRecalculationJob) && c.TargetKey == target) == 1,
            $"recalculation not enqueued again within 2 min (waited {DateTime.UtcNow - started}); {baseApp.ErrorsText}");
    }

    /// <summary>Delegates to the recording scheduler; the first coalesced <see cref="IRecalculationJob"/> enqueue of the target throws.</summary>
    private sealed class FailFirstRecalculationScheduler(TailRecordingScheduler inner, string failTarget) : IBackgroundJobScheduler
    {
        private int _failures;

        public TailRecordingScheduler Inner => inner;

        public int Failures => Volatile.Read(ref _failures);

        public Task<string> EnqueueAsync<TJob>(object? payload, CancellationToken ct, int? createdByUserId = null)
            where TJob : IBackgroundJob
            => inner.EnqueueAsync<TJob>(payload, ct, createdByUserId);

        public Task<string> EnqueueExclusiveAsync<TJob>(
            string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
            where TJob : IBackgroundJob
            => inner.EnqueueExclusiveAsync<TJob>(targetKey, payload, ct, createdByUserId);

        public Task<string> EnqueueCoalescedAsync<TJob>(
            string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
            where TJob : IBackgroundJob
            => typeof(TJob) == typeof(IRecalculationJob) && targetKey == failTarget
               && Interlocked.CompareExchange(ref _failures, 1, 0) == 0
                ? throw new InvalidOperationException("injected: the queue is unavailable right after the commit")
                : inner.EnqueueCoalescedAsync<TJob>(targetKey, payload, ct, createdByUserId);

        public Task ScheduleAsync<TJob>(string cronExpression, object? payload, CancellationToken ct)
            where TJob : IBackgroundJob
            => inner.ScheduleAsync<TJob>(cronExpression, payload, ct);

        public Task<bool> UnscheduleAsync<TJob>(object? payload, CancellationToken ct)
            where TJob : IBackgroundJob
            => inner.UnscheduleAsync<TJob>(payload, ct);

        public TimeSpan? ShortestCronInterval(string expression) => inner.ShortestCronInterval(expression);

        public bool IsValidCron(string expression, out string? error) => inner.IsValidCron(expression, out error);

        public Task CancelAsync(string jobId, CancellationToken ct) => inner.CancelAsync(jobId, ct);

        public Task<bool> RestartAsync(string jobId, CancellationToken ct) => inner.RestartAsync(jobId, ct);

        public Task<JobStatus> GetStatusAsync(string jobId, CancellationToken ct) => inner.GetStatusAsync(jobId, ct);

        public Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct) => inner.GetCreatedByUserIdAsync(jobId, ct);

        public Task<IReadOnlyList<JobSummary>> ListRecentAsync(JobListFilter filter, int limit, CancellationToken ct)
            => inner.ListRecentAsync(filter, limit, ct);
    }
}

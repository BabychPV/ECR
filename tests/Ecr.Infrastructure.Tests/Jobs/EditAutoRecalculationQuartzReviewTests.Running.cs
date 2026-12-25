using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal, Quartz: requests that arrive while the job of their target runs are merged by the same rules as those
/// merged into a job that waits, which are the rules of the queue in the database (<c>DbJobQueue.MergePressFieldsSql</c>); before,
/// all but the months of the last request was lost. Also the fields the Quartz merge did not know: <c>screenPeriods</c>,
/// <c>forceFull</c> and <c>fanOutParentJobId</c>.
/// </summary>
public sealed partial class EditAutoRecalculationQuartzReviewTests
{
    [Theory]
    [InlineData("{}", """{"screenPeriods":[202604]}""", "202604")]
    [InlineData("""{"screenPeriods":null}""", """{"screenPeriods":[202604]}""", "202604")]
    [InlineData("""{"screenPeriods":[202604]}""", """{"screenPeriods":null}""", "202604")]
    [InlineData("""{"screenPeriods":[202604]}""", "{}", "202604")]
    [InlineData("""{"screenPeriods":[202605]}""", """{"screenPeriods":[202604,202605]}""", "202604,202605")]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Months_on_the_screen_of_both_presses_stay(string waiting, string added, string expected)
        => Assert.Equal(expected, Periods(QuartzRecalculationMerge.Merge(waiting, added), "screenPeriods"));

    [Theory]
    [InlineData("""{"fanOutParentJobId":"a"}""", """{"fanOutParentJobId":"b"}""", "b")]
    [InlineData("{}", """{"fanOutParentJobId":"b"}""", "b")]
    [InlineData("""{"fanOutParentJobId":"a"}""", """{"fanOutParentJobId":null}""", "a")]
    [InlineData("""{"fanOutParentJobId":"a"}""", "{}", "a")]
    [InlineData("{}", "{}", null)]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Later_parent_of_a_project_run_holds(string waiting, string added, string? expected)
        => Assert.Equal(
            expected, JsonNode.Parse(QuartzRecalculationMerge.Merge(waiting, added))!["fanOutParentJobId"]?.GetValue<string>());

    /// <summary>
    /// A month one person sees does not become a closed month another person was allowed to change, in either order: the two lists
    /// are never mixed.
    /// </summary>
    [Theory]
    [InlineData("""{"screenPeriods":[202604]}""", """{"screenPeriods":[202606],"adminClosedPeriods":[202606]}""")]
    [InlineData("""{"screenPeriods":[202606],"adminClosedPeriods":[202606]}""", """{"screenPeriods":[202604]}""")]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Permission_for_a_closed_month_stays_with_that_month(string waiting, string added)
    {
        var merged = QuartzRecalculationMerge.Merge(waiting, added);

        Assert.Equal("202604,202606", Periods(merged, "screenPeriods"));
        Assert.Equal("202606", Periods(merged, "adminClosedPeriods"));
    }

    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public Task Document_job_merges_the_requests_of_its_run_as_a_waiting_job_does()
        => RunningAsWaitingAsync<IRecalculationJob>(
            """{"documentId":0,"triggeredByUserId":7,"personEdit":true,"sourceMonths":[5],"sourceHop":2,"approverSheets":[8,9],"skipIfFresh":true,"screenPeriods":[202605]}""",
            """{"documentId":0,"triggeredByUserId":9,"forceFull":true,"sourceMonths":[7],"sourceHop":1,"approverSheets":[9],"adminClosedPeriods":[202607],"fanOutParentJobId":"p1"}""",
            """{"documentId":0,"triggeredByUserId":3,"settingsChanged":true,"sourceMonths":[1],"sourceHop":3,"approverSheets":[9],"skipIfFresh":true,"screenPeriods":[202601]}""",
            """{"documentId":0,"triggeredByUserId":7,"personEdit":true,"sourceMonths":[1,5,7],"sourceHop":1,"approverSheets":[9],"skipIfFresh":false,"screenPeriods":[202601,202605],"adminClosedPeriods":[202607],"fanOutParentJobId":"p1","forceFull":true,"settingsChanged":true}""");

    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public Task Source_job_merges_the_requests_of_its_run_as_a_waiting_job_does()
        => RunningAsWaitingAsync<IRegistryImpactRecalculationJob>(
            """{"personEdit":true,"hop":0,"includeApproved":true,"overrideUserId":7,"overrideReason":"Act 13","overrideConfirmedAt":"2026-12-23T10:00:00Z"}""",
            """{"settingsChanged":true,"hop":0,"includeApproved":true,"overrideUserId":9,"overrideReason":"Act 12","overrideConfirmedAt":"2026-12-23T09:00:00Z"}""",
            """{"hop":0,"includeApproved":true,"overrideUserId":3,"overrideReason":"Act 11","overrideConfirmedAt":"2026-12-23T08:00:00Z"}""",
            """{"personEdit":true,"settingsChanged":true,"hop":0,"includeApproved":true,"overrideUserId":7,"overrideReason":"Act 13","overrideConfirmedAt":"2026-12-23T10:00:00Z"}""");

    /// <summary>The events of a source: the widest window of all requests, everything when one of them asks for everything, for everybody.</summary>
    [Fact]
    [Trait("Card", "fx-refresh-event-row-conflict")]
    public async Task Events_job_merges_the_requests_of_its_run_as_a_waiting_job_does()
    {
        var merged = await RunningAsWaitingAsync<ISourceEventSyncJob>(
            """{"sourceEntityId":5,"fromUtc":"2026-02-01T00:00:00Z","toUtc":"2026-03-01T00:00:00Z","busy":[{"documentId":1,"periodKey":202602}],"repeat":1}""",
            """{"sourceEntityId":5,"fromUtc":"2026-01-01T00:00:00Z","toUtc":"2026-02-01T00:00:00Z","busy":[{"documentId":2,"periodKey":202601}],"repeat":2}""",
            """{"sourceEntityId":5,"fromUtc":"2026-02-01T00:00:00Z","toUtc":"2026-04-01T00:00:00Z","changedSinceUtc":"2026-02-10T00:00:00Z"}""",
            """{"sourceEntityId":5,"fromUtc":"2026-01-01T00:00:00Z","toUtc":"2026-04-01T00:00:00Z","confirmRemoval":false,"confirmedRemovals":null,"changedSinceUtc":null,"repeat":2}""");

        Assert.Null(JsonNode.Parse(merged)!["busy"]);
    }

    /// <summary>The run that failed for good or was cancelled passes on everything that arrived while it ran.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failed_or_cancelled_run_passes_on_all_its_requests(bool cancel)
    {
        var job = new GatedPayloadJob { Failure = new InsufficientExecutionStackException() };
        await using var world = await RunningWorldAsync(job);
        var (jobs, target, running) = await StartedAsync<IRecalculationJob>(world, job);

        await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            target, JsonNode.Parse("""{"personEdit":true}"""), CancellationToken.None);
        await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            target, JsonNode.Parse("""{"settingsChanged":true}"""), CancellationToken.None);

        if (cancel)
        {
            await jobs.CancelAsync(running, CancellationToken.None);
        }
        else
        {
            job.Release.TrySetResult();
        }

        AssertSame("""{"personEdit":true,"settingsChanged":true}""", await job.Second.Task.WaitAsync(Safety));
    }

    /// <summary>
    /// A job that waits for its next attempt is cancelled: what arrived during the first attempt was accepted for a run of its own
    /// and gets it, as when the job is cancelled while it runs.
    /// </summary>
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Job_cancelled_between_attempts_passes_on_the_requests_of_its_run()
    {
        var job = new GatedPayloadJob { Failure = new InvalidOperationException("Synthetic failure.") };
        await using var world = await RunningWorldAsync(job);
        var (jobs, target, running) = await StartedAsync<IRecalculationJob>(world, job);

        await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            target, JsonNode.Parse("""{"personEdit":true}"""), CancellationToken.None);
        job.Release.TrySetResult();
        await BetweenAttemptsAsync(running);

        await jobs.CancelAsync(running, CancellationToken.None);

        AssertSame("""{"personEdit":true}""", await job.Second.Task.WaitAsync(Safety));
    }

    /// <summary>The job queued after the run belongs to the person of the request its payload starts from, not to the last one.</summary>
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Job_after_the_run_belongs_to_the_first_person_who_asked()
    {
        var authors = new ConcurrentQueue<int?>();
        var progress = Substitute.For<IJobProgressStore>();
        progress.When(p => p.QueueAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<string?>()))
            .Do(c => authors.Enqueue(c.ArgAt<int?>(4)));
        var job = new GatedPayloadJob();
        await using var world = await RunningWorldAsync(job, progress);
        var (jobs, target, _) = await StartedAsync<IRecalculationJob>(world, job);

        await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            target, JsonNode.Parse("""{"triggeredByUserId":7}"""), CancellationToken.None, createdByUserId: 7);
        await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            target, JsonNode.Parse("""{"triggeredByUserId":9}"""), CancellationToken.None, createdByUserId: 9);
        job.Release.TrySetResult();

        AssertSame("""{"triggeredByUserId":7}""", await job.Second.Task.WaitAsync(Safety));
        Assert.Equal<int?>([null, 7], authors);
    }

    /// <summary>
    /// Memory: however many requests arrive, one merged body is held for the job, and none after its end - after a success, a final
    /// failure, a cancel during the run and between attempts, and when the requeue itself keeps failing.
    /// </summary>
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    [InlineData("cancel-between-attempts")]
    [InlineData("requeue-fails")]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Merged_body_is_held_once_and_let_go_with_the_job(string end)
    {
        var queued = 0;
        var progress = Substitute.For<IJobProgressStore>();
        progress.QueueAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<int?>(),
                Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<string?>())
            .Returns(_ => Interlocked.Increment(ref queued) > 1 && end == "requeue-fails"
                ? Task.FromException(new InvalidOperationException("Synthetic failure."))
                : Task.CompletedTask);
        var job = new GatedPayloadJob
        {
            Failure = end switch
            {
                "failure" => new InsufficientExecutionStackException(),
                "cancel-between-attempts" => new InvalidOperationException("Synthetic failure."),
                _ => null,
            },
        };
        await using var world = await RunningWorldAsync(job, progress);
        var (jobs, target, running) = await StartedAsync<IRecalculationJob>(world, job);

        for (var month = 1; month <= 12; month++)
        {
            await jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                target, new { ScreenPeriods = new[] { 202600 + month } }, CancellationToken.None);
        }

        Assert.Equal(1, QuartzJobScheduler.HeldRequeues(quartz!));

        if (end == "cancel")
        {
            await jobs.CancelAsync(running, CancellationToken.None);
        }
        else
        {
            job.Release.TrySetResult();
        }

        if (end == "cancel-between-attempts")
        {
            await BetweenAttemptsAsync(running);
            Assert.Equal(1, QuartzJobScheduler.HeldRequeues(quartz!));
            await jobs.CancelAsync(running, CancellationToken.None);
        }

        var deadline = DateTime.UtcNow + Safety;
        while (QuartzJobScheduler.HeldRequeues(quartz!) > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(0, QuartzJobScheduler.HeldRequeues(quartz!));
        if (end != "requeue-fails")
        {
            Assert.Equal(12, JsonNode.Parse(await job.Second.Task.WaitAsync(Safety))!["screenPeriods"]!.AsArray().Count);
        }
    }

    /// <returns>The payload of the job queued after the run.</returns>
    private async Task<string> RunningAsWaitingAsync<TJob>(string first, string second, string third, string expected)
        where TJob : IBackgroundJob
    {
        string[] requests = [first, second, third];

        // The rule for a job that waits.
        var waiting = await StandbyAsync();
        var waitingTarget = $"waiting-{Guid.NewGuid():N}";
        var id = string.Empty;
        foreach (var request in requests)
        {
            id = await waiting.EnqueueCoalescedAsync<TJob>(waitingTarget, JsonNode.Parse(request), CancellationToken.None);
        }

        AssertSame(expected, Payload(id));
        QuartzPayloadMerges.Forget(id);
        await quartz!.Shutdown(waitForJobsToComplete: false);

        // The same requests while a job runs.
        var job = new GatedPayloadJob();
        await using var world = await RunningWorldAsync(job);
        var (jobs, target, running) = await StartedAsync<TJob>(world, job);
        foreach (var request in requests)
        {
            Assert.Equal(running, await jobs.EnqueueCoalescedAsync<TJob>(target, JsonNode.Parse(request), CancellationToken.None));
        }

        job.Release.TrySetResult();
        var merged = await job.Second.Task.WaitAsync(Safety);
        AssertSame(expected, merged);
        return merged;
    }

    private async Task<RunningWorld> RunningWorldAsync(GatedPayloadJob job, IJobProgressStore? progress = null)
    {
        var factory = Factory();
        quartz = await factory.GetScheduler();
        var services = new ServiceCollection();
        services.AddSingleton<Ecr.Domain.Abstractions.IClock, SystemClock>();
        services.AddSingleton<IRecalculationJob>(job);
        services.AddSingleton<IRegistryImpactRecalculationJob>(job);
        services.AddSingleton<ISourceEventSyncJob>(job);
        var provider = services.BuildServiceProvider();
        quartz.JobFactory = new AdapterFactory(provider);
        await quartz.Start();
        return new RunningWorld(new QuartzJobScheduler(factory, progress, new SystemClock()), provider);
    }

    private static async Task<(QuartzJobScheduler Jobs, string Target, string Running)> StartedAsync<TJob>(
        RunningWorld world, GatedPayloadJob job)
        where TJob : IBackgroundJob
    {
        var target = $"running-{Guid.NewGuid():N}";
        var running = await world.Jobs.EnqueueCoalescedAsync<TJob>(target, JsonNode.Parse("{}"), CancellationToken.None);
        await job.Started.Task.WaitAsync(Safety);
        return (world.Jobs, target, running);
    }

    /// <summary>Waits until the first attempt is over and the trigger of the next one is set.</summary>
    private async Task BetweenAttemptsAsync(string jobId)
    {
        var deadline = DateTime.UtcNow + Safety;
        while (DateTime.UtcNow < deadline)
        {
            if ((await quartz!.GetCurrentlyExecutingJobs()).Count == 0
                && (await quartz.GetTriggersOfJob(new JobKey(jobId))).Count > 0)
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail("The job did not reach the pause between its attempts.");
    }

    private static string? Periods(string json, string property)
        => JsonNode.Parse(json)![property] is JsonArray periods
            ? string.Join(',', periods.Select(p => p!.GetValue<int>()))
            : null;

    private static void AssertSame(string expected, string actual)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), $"Expected {expected}, got {actual}");

    private sealed record RunningWorld(QuartzJobScheduler Jobs, ServiceProvider Provider) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    /// <summary>The first run waits for <see cref="Release"/> (and then fails, if told so); the second one reports its payload.</summary>
    private sealed class GatedPayloadJob : IRecalculationJob, IRegistryImpactRecalculationJob, ISourceEventSyncJob
    {
        private int runs;

        public Exception? Failure { get; init; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct).ConfigureAwait(false);
                if (Failure is not null)
                {
                    throw Failure;
                }

                return;
            }

            Second.TrySetResult(payload?.ToString() ?? string.Empty);
        }
    }
}

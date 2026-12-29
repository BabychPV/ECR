// tests/Ecr.Infrastructure.Tests/Jobs/ProjectMonthsRecalculationJobTests.cs
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The job that asks for the documents of a project: what a failure in the middle leaves, and the size of the payload.</summary>
public sealed class ProjectMonthsRecalculationJobTests
{
    private const int ProjectId = 7;

    /// <summary>Document 3 of 5 fails once: the others are asked once, a new job names only document 3, and then it is asked.</summary>
    /// <param name="months">Months of each document: one month goes through the common request, several through their own.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Failure_in_the_middle_leaves_a_job_with_only_the_failed_document(int months)
    {
        var world = new World { FailingDocument = 3 };

        await world.RunAsync(RequestOf(documents: 5, months));

        Assert.Equal([1, 2, 4, 5], world.Queued.Select(q => q.Document));
        var rest = Assert.Single(world.Jobs);
        Assert.Equal(JobRetryPolicy.RetryBaseDelay, rest.Delay);
        Assert.Equal([3L], rest.Request.Documents.Select(d => d.Document));
        Assert.Equal(months, rest.Request.Documents[0].Months.Count);

        world.FailingDocument = 0;
        await world.RunAsync(rest.Request);

        Assert.Equal([1, 2, 4, 5, 3], world.Queued.Select(q => q.Document));
        Assert.All(world.Queued, q => Assert.Equal(months, q.Months));
        Assert.Single(world.Jobs);
    }

    /// <summary>The trigger is asked once for 2 and once for 20 documents with several months; every document and month is in the call.</summary>
    /// <remarks>MUTATION: <c>BatchesOf</c> gives each of these documents a call of its own - red.</remarks>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(20, 1)]
    [InlineData(250, 3)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "perf-window-months-one-batch")]
    public async Task Documents_with_several_months_are_asked_together(int documents, int calls)
    {
        var world = new World();

        await world.RunAsync(RequestOf(documents, months: 12));

        Assert.Equal(calls, world.Calls);
        Assert.Equal(Enumerable.Range(1, documents).Select(d => ((long)d, 12)), world.Queued);
        Assert.Empty(world.Jobs);
    }

    /// <summary>
    /// A document that always fails: the others are asked once, three more jobs try it after 30, 60 and 120 seconds, and the last
    /// one fails for good, without a new job and without retries of the worker.
    /// </summary>
    /// <param name="documents">Documents of the opening; with one, nothing at all could be asked.</param>
    [Theory]
    [InlineData(5)]
    [InlineData(1)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Document_that_always_fails_ends_the_chain_after_the_usual_retries(int documents)
    {
        var world = new World { FailingDocument = 1 };
        await world.RunAsync(RequestOf(documents, months: 2));
        for (var attempt = 1; attempt < JobRetryPolicy.MaxRetryAttempts; attempt++)
        {
            await world.RunAsync(world.Jobs[^1].Request);
        }

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => world.RunAsync(world.Jobs[^1].Request));

        Assert.False(JobRetryPolicy.IsWorthRetrying(error));

        // J16: whoever may open the job reads the count; which documents, only in the whole reason, which follows the rights of its reader.
        Assert.True(JobProgressMessageCodec.TryDecode(JobFailureText.ForStored(error, "c-1"), out var reason));
        Assert.Equal(["documents", "projectId"], reason.Params!.Keys.Order(StringComparer.Ordinal));
        Assert.True(JobProgressMessageCodec.TryDecode(JobFailureText.DetailsForStored(error), out var whole));
        Assert.Equal("1", whole.Params!.GetValueOrDefault("documentIds"));
        Assert.Equal([30.0, 60.0, 120.0], world.Jobs.Select(j => j.Delay.TotalSeconds));
        Assert.Equal([1, 2, 3], world.Jobs.Select(j => j.Request.Attempt));
        Assert.All(world.Jobs, j => Assert.Equal([1L], j.Request.Documents.Select(d => d.Document)));
        Assert.Equal(Enumerable.Range(2, documents - 1).Select(d => (long)d), world.Queued.Select(q => q.Document));
        Assert.Contains(world.Log.Entries, e => e.Contains("documents 1 could not be enqueued", StringComparison.Ordinal)
                                                && e.Contains("nothing repeats it", StringComparison.Ordinal));
    }

    /// <summary>
    /// F217: what the opening says about the source months reaches the trigger, also from the job that tries the failed document again, and such a
    /// request does not merge with one that says nothing: that one asks for the whole year.
    /// </summary>
    /// <remarks>MUTATIONS: the retry without the months - red; the same target for both - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F217")]
    public async Task Source_months_reach_the_trigger_and_the_retry()
    {
        var world = new World { FailingDocument = 2 };
        var request = RequestOf(documents: 2, months: 1) with { SourceMonths = NothingTaken };

        await world.RunAsync(request);
        world.FailingDocument = 0;
        await world.RunAsync(Assert.Single(world.Jobs).Request);

        Assert.Equal([1, 2], world.Queued.Select(q => q.Document));
        Assert.NotEmpty(world.SourceMonths);
        Assert.All(world.SourceMonths, m => Assert.Equal(NothingTaken, m));
        Assert.NotEqual(ProjectMonthsRecalculationTarget.Of(RequestOf(documents: 2, months: 1)), ProjectMonthsRecalculationTarget.Of(request));
        Assert.DoesNotContain(
            "sourceMonths", JsonSerializer.Serialize(RequestOf(documents: 2, months: 1), JsonSerializerOptions.Web), StringComparison.Ordinal);
    }

    private static readonly int[] NothingTaken = [0];

    /// <summary>Every month is in the payload once; 200 documents with 12 months take tens of kilobytes; larger sets are split.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Payload_names_every_month_and_has_a_bounded_size()
    {
        var request = RequestOf(documents: 200, months: 12);
        var json = JsonSerializer.Serialize(request, JsonSerializerOptions.Web);
        Assert.InRange(json.Length, 1, 30_000);
        Assert.Equal(request.Targets(), ProjectMonthsRecalculationRequest.Parse(json).Targets());
        Assert.Equal(2_400, request.Targets().Distinct().Count());

        var many = ProjectMonthsRecalculationRequest.Of(ProjectId, TargetsOf(documents: 2_500, months: 12));
        Assert.Equal([1000, 1000, 500], many.Select(r => r.Documents.Count));
        Assert.Equal(30_000, many.SelectMany(r => r.Targets()).Distinct().Count());
        Assert.All(many, r => Assert.InRange(JsonSerializer.Serialize(r, JsonSerializerOptions.Web).Length, 1, 200_000));
    }

    /// <summary>The same months are the same target (they merge); other months are another target (nothing to lose by a merge).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Target_is_the_same_only_for_the_same_months()
    {
        var target = ProjectMonthsRecalculationTarget.Of(RequestOf(documents: 3, months: 2));

        Assert.StartsWith("project7-months-", target, StringComparison.Ordinal);
        Assert.Equal(target, ProjectMonthsRecalculationTarget.Of(Assert.Single(
            ProjectMonthsRecalculationRequest.Of(ProjectId, TargetsOf(documents: 3, months: 2).Reverse()))));
        Assert.NotEqual(target, ProjectMonthsRecalculationTarget.Of(RequestOf(documents: 3, months: 3)));
        Assert.NotEqual(target, ProjectMonthsRecalculationTarget.Of(RequestOf(documents: 2, months: 2)));

        // A new opening does not merge into the last attempt of an old one.
        Assert.Equal(target + "-r3", ProjectMonthsRecalculationTarget.Of(RequestOf(documents: 3, months: 2) with { Attempt = 3 }));
    }

    private static ProjectMonthsRecalculationRequest RequestOf(int documents, int months)
        => Assert.Single(ProjectMonthsRecalculationRequest.Of(ProjectId, TargetsOf(documents, months)));

    private static IEnumerable<CalculationTarget> TargetsOf(int documents, int months)
        => from d in Enumerable.Range(1, documents)
           from m in Enumerable.Range(1, months)
           select new CalculationTarget(d, new PeriodKey(202600 + m));

    private sealed class World
    {
        private readonly ICalculationTrigger _trigger = Substitute.For<ICalculationTrigger>();
        private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();

        public World()
        {
            // The months wait for another template version: a chain that already runs must not take them over (SettingsChanged).
            _trigger.RequestSourceCascadesAsync(default!, default, default, default).ReturnsForAnyArgs(call =>
            {
                Assert.Equal(CascadeOrigins.SettingsChanged, call.Arg<CascadeOrigins>());
                var byDocument = call.ArgAt<IReadOnlyCollection<CalculationTarget>>(0).GroupBy(t => t.DocumentId).ToList();
                Calls++;
                byDocument.ForEach(d => ThrowIfFailing(d.Key));
                Queued.AddRange(byDocument.Select(d => (d.Key, d.Count())));
                return Task.FromResult<IReadOnlyList<SourceCascadeEnqueued>>(
                    [.. byDocument.Select(d => new SourceCascadeEnqueued("job", [.. d.Select(t => t.PeriodKey.Value)]))]);
            });
            _trigger.RequestManyAsync(default!, default, default).ReturnsForAnyArgs(
                call => Queue(call.ArgAt<IReadOnlyCollection<CalculationTarget>>(0), call.Arg<CascadeOrigins>()));
            _trigger.RequestManyAsync(default!, default!, default, default).ReturnsForAnyArgs(call =>
            {
                SourceMonths.Add(call.ArgAt<IReadOnlyCollection<int>>(1));
                return Queue(call.ArgAt<IReadOnlyCollection<CalculationTarget>>(0), call.Arg<CascadeOrigins>());
            });
            _jobs.EnqueueCoalescedDelayedAsync<IProjectMonthsRecalculationJob>(default!, default, default, default, default)
                .ReturnsForAnyArgs(call =>
                {
                    Jobs.Add((Assert.IsType<ProjectMonthsRecalculationRequest>(call.ArgAt<object?>(1)), call.ArgAt<TimeSpan>(2)));
                    return Task.FromResult("job");
                });

            Task<IReadOnlyDictionary<CalculationTarget, string>> Queue(
                IReadOnlyCollection<CalculationTarget> targets, CascadeOrigins origins)
            {
                Assert.Equal(CascadeOrigins.SettingsChanged, origins);
                foreach (var target in targets)
                {
                    ThrowIfFailing(target.DocumentId);
                }

                Queued.AddRange(targets.Select(t => (t.DocumentId, 1)));
                return Task.FromResult<IReadOnlyDictionary<CalculationTarget, string>>(targets.ToDictionary(t => t, _ => "job"));
            }
        }

        public ListLogger Log { get; } = new();

        public long FailingDocument { get; set; }

        /// <summary>Calls of the trigger for documents with several months.</summary>
        public int Calls { get; private set; }

        public List<(long Document, int Months)> Queued { get; } = [];

        /// <summary>What the calls for documents with one month said about the source months, if they said it.</summary>
        public List<IReadOnlyCollection<int>> SourceMonths { get; } = [];

        public List<(ProjectMonthsRecalculationRequest Request, TimeSpan Delay)> Jobs { get; } = [];

        public Task RunAsync(ProjectMonthsRecalculationRequest request)
            => new ProjectMonthsRecalculationJob(_trigger, _jobs, Log).ExecuteAsync(
                JsonSerializer.Serialize(request, JsonSerializerOptions.Web), Substitute.For<IJobProgress>(), CancellationToken.None);

        private void ThrowIfFailing(long document)
        {
            if (document == FailingDocument)
            {
                throw new TimeoutException("synthetic failure");
            }
        }
    }

    private sealed class ListLogger : ILogger<ProjectMonthsRecalculationJob>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(formatter(state, exception));
    }
}

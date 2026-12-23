using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>The cascade jobs of many documents in one call against the same jobs asked document by document.</summary>
public sealed partial class CalculationTriggerBatchTests
{
    /// <summary>
    /// The same jobs with the same months, target, payload, delay and author, over random states, windows, archived projects, approvals
    /// and months that already wait in a job «with approved ones».
    /// </summary>
    /// <remarks>
    /// MUTATIONS: the months are not filtered; a covered month goes as a period instead of a seed; the delay is not passed - red.
    /// </remarks>
    [Theory]
    [InlineData(3)]
    [InlineData(42)]
    [InlineData(1918)]
    [InlineData(20261223)]
    [Trait("Requirement", "perf-window-months-one-batch")]
    public async Task Cascades_of_many_documents_are_the_jobs_of_the_single_requests(int seed)
    {
        var world = World.Random(seed, documents: 60);
        var targets = world.Targets(seed);
        var random = new Random(seed + 2);
        var covered = targets.Where(_ => random.Next(5) == 0)
            .Select(t => CalculationTrigger.DependentsApprovedTargetOf(t.DocumentId, t.PeriodKey)).ToHashSet(StringComparer.Ordinal);

        var single = new CascadeQueue(covered, inBatch: false);
        var trigger = Trigger(world, single);
        var expected = new List<SourceCascadeEnqueued>();
        foreach (var months in targets.Distinct().GroupBy(t => (t.DocumentId, t.PeriodKey.Year)).OrderBy(g => g.Key.DocumentId))
        {
            expected.Add(await trigger.RequestSourceCascadeAsync(
                months.Key.DocumentId, months.Key.Year, [.. months.Select(t => t.PeriodKey.Value)], 2, CascadeOrigins.SettingsChanged, CancellationToken.None));
        }

        var batch = new CascadeQueue(covered, inBatch: true);
        var answers = await Trigger(world, batch).RequestSourceCascadesAsync(targets, 2, CascadeOrigins.SettingsChanged, CancellationToken.None);

        Assert.Equal(single.Queued, batch.Queued);
        Assert.Equal(expected.Select(Text), answers.Select(Text));

        // The data has all the cases: jobs with a seed, documents without a job, months left out.
        Assert.Contains(single.Queued, q => q.Contains("\"cascadeSeeds\":[", StringComparison.Ordinal));
        Assert.Contains(expected, e => e.JobId is null);
        Assert.True(expected.Sum(e => e.Periods.Count) < targets.Distinct().Count());

        static string Text(SourceCascadeEnqueued answer) => $"{answer.JobId}|{string.Join(',', answer.Periods)}";
    }

    /// <summary>The number of reads and of calls to the queue is the same for 2 and for 20 documents.</summary>
    [Fact]
    [Trait("Requirement", "perf-window-months-one-batch")]
    public async Task Cascades_of_20_documents_ask_as_often_as_those_of_2()
    {
        var two = await CallsAsync(2);
        Assert.Equal(two, await CallsAsync(20));
        Assert.NotEmpty(two);

        static async Task<List<string>> CallsAsync(int documents)
        {
            var world = new World();
            var targets = new List<CalculationTarget>();
            for (long document = 1; document <= documents; document++)
            {
                foreach (var period in PeriodKeys)
                {
                    world.Add(document, period, PeriodState.Open, included: [10]);
                    targets.Add(new CalculationTarget(document, new Domain.ValueObjects.PeriodKey(period)));
                }
            }

            var (periods, workflow, store, copies) = (world.Periods(), world.Workflow(), world.Documents(), world.Copies());
            var queue = new CascadeQueue([], inBatch: true);
            await new CalculationTrigger(queue.Jobs, periods, workflow, store, copies)
                .RequestSourceCascadesAsync(targets, 1, CascadeOrigins.SettingsChanged, CancellationToken.None);
            Assert.Equal(documents, queue.Queued.Count);

            // The window of a document is remembered from its state: no command (PeriodStore); the commands are counted in the Api tests.
            return [.. new object[] { periods, workflow, store, copies, queue.Jobs }
                .SelectMany(port => port.ReceivedCalls())
                .Select(call => call.GetMethodInfo().Name)
                .Where(name => name != nameof(IPeriodStore.FindRecalculationWindowAsync) && !name.StartsWith("get_", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)];
        }
    }

    private static CalculationTrigger Trigger(World world, CascadeQueue queue)
        => new(queue.Jobs, world.Periods(), world.Workflow(), world.Documents(), world.Copies());

    /// <summary>A queue that writes down what it gets, one by one or as a batch.</summary>
    private sealed class CascadeQueue
    {
        public CascadeQueue(HashSet<string> covered, bool inBatch)
        {
            Jobs = Substitute.For<IBackgroundJobScheduler>();
            Jobs.MergesCascadePeriods.Returns(true);
            Jobs.EnqueuesInBatch.Returns(inBatch);
            Jobs.FindQueuedAsync<IRecalculationJob>(default!, default).ReturnsForAnyArgs(
                call => Task.FromResult(covered.Contains(call.ArgAt<string>(0)) ? "waiting" : null));
            Jobs.FindQueuedManyAsync<IRecalculationJob>(default!, default).ReturnsForAnyArgs(
                call => Task.FromResult<IReadOnlyDictionary<string, string>>(
                    call.ArgAt<IReadOnlyCollection<string>>(0).Where(covered.Contains).Distinct().ToDictionary(t => t, _ => "waiting")));
            Jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(default!, default, default, default, default).ReturnsForAnyArgs(
                call => Task.FromResult(Write(call.ArgAt<string>(0), call.ArgAt<object?>(1), call.ArgAt<TimeSpan>(2), call.ArgAt<int?>(4))));
            Jobs.EnqueueCoalescedManyAsync<IRecalculationJob>(default!, default, default, default).ReturnsForAnyArgs(
                call => Task.FromResult<IReadOnlyList<string>>(
                    [.. call.ArgAt<IReadOnlyList<(string TargetKey, object? Payload)>>(0)
                        .Select(item => Write(item.TargetKey, item.Payload, call.ArgAt<TimeSpan?>(3) ?? TimeSpan.Zero, call.ArgAt<int?>(2)))]));
        }

        public IBackgroundJobScheduler Jobs { get; }

        public List<string> Queued { get; } = [];

        private string Write(string target, object? payload, TimeSpan delay, int? author)
        {
            Queued.Add($"{target}|{delay}|{author}|{JsonSerializer.Serialize(payload, JsonSerializerOptions.Web)}");
            return $"IRecalculationJob~{target}";
        }
    }
}

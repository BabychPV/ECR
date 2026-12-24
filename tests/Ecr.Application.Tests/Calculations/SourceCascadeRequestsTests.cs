using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// perf-cascade-enqueue-list: recalculations of many documents are asked for in portions, and a document that cannot be queued does not
/// take the others with it.
/// </summary>
[Trait("Requirement", "perf-cascade-enqueue-list")]
public sealed class SourceCascadeRequestsTests
{
    /// <summary>The number of calls follows the portions; every document and every one of its months is asked for once.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData(1, 1)]
    [InlineData(SourceCascadeRequests.PortionSize, 1)]
    [InlineData(SourceCascadeRequests.PortionSize + 1, 2)]
    public async Task Documents_are_asked_for_in_portions(int documents, int calls)
    {
        var trigger = new BatchTrigger();

        var queued = await RunAsync(trigger, documents);

        Assert.Equal(calls, trigger.BatchCalls);
        Assert.Empty(trigger.Single);
        Assert.Equal(documents * 2, queued.Sum(q => q.Periods.Count));
        Assert.Equal(documents * 2, trigger.Queued.Distinct().Count());
        Assert.Equal(documents * 2, trigger.Queued.Count);
    }

    /// <summary>A portion that fails is asked for document by document: only the one at fault is left out and named.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task A_document_that_cannot_be_queued_does_not_stop_the_others()
    {
        const int Documents = SourceCascadeRequests.PortionSize + 5;
        var trigger = new BatchTrigger { Broken = 7 };
        var failed = new List<long>();
        var portions = new List<int>();

        var queued = await RunAsync(trigger, Documents, failed, portions);

        Assert.Equal([7L], failed);
        Assert.Equal([SourceCascadeRequests.PortionSize], portions);
        Assert.Equal(2, trigger.BatchCalls);
        Assert.Equal(SourceCascadeRequests.PortionSize, trigger.Single.Count);
        Assert.Equal((Documents - 1) * 2, queued.Sum(q => q.Periods.Count));
    }

    /// <summary>A queue without batches (in memory) is asked document by document, each of them once, also after a failure.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Without_batches_every_document_is_asked_for_once()
    {
        var trigger = new BatchTrigger { Broken = 2, Batches = false };
        var failed = new List<long>();

        var queued = await RunAsync(trigger, 4, failed);

        Assert.Equal(0, trigger.BatchCalls);
        Assert.Equal([1L, 2L, 3L, 4L], trigger.Single);
        Assert.Equal([2L], failed);
        Assert.Equal(6, queued.Sum(q => q.Periods.Count));
    }

    /// <summary>A cancelled job stops; it does not go on document by document.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task A_cancelled_request_stops()
    {
        var trigger = new BatchTrigger { Cancelled = true };

        await Assert.ThrowsAsync<OperationCanceledException>(() => RunAsync(trigger, 3));

        Assert.Empty(trigger.Single);
    }

    private static Task<IReadOnlyList<SourceCascadeEnqueued>> RunAsync(
        BatchTrigger trigger, int documents, List<long>? failed = null, List<int>? portions = null)
        => SourceCascadeRequests.RequestAsync(
            trigger,
            [.. Enumerable.Range(1, documents).Select(d => new SourceCascadeRequest(d, 2026, [202603, 202604]))],
            sourceHop: 1, CascadeOrigins.SettingsChanged,
            (request, _) => failed?.Add(request.DocumentId),
            (count, _) => portions?.Add(count),
            CancellationToken.None);

    private sealed class BatchTrigger : ICalculationTrigger
    {
        public long? Broken { get; init; }

        public bool Batches { get; init; } = true;

        public bool Cancelled { get; init; }

        public int BatchCalls { get; private set; }

        public List<long> Single { get; } = [];

        public List<CalculationTarget> Queued { get; } = [];

        public bool RequestsCascadesInBatch => Batches;

        public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<CalculationTarget>> FilterRecalculableAsync(
            IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SourceCascadeEnqueued> RequestSourceCascadeAsync(
            long documentId, int year, IReadOnlyCollection<int> periodKeys, int sourceHop, CascadeOrigins origins, CancellationToken ct)
        {
            Single.Add(documentId);
            return documentId == Broken
                ? throw new InvalidOperationException("synthetic")
                : Task.FromResult(new SourceCascadeEnqueued($"job-{documentId}", [.. periodKeys]));
        }

        public Task<IReadOnlyList<SourceCascadeEnqueued>> RequestSourceCascadesAsync(
            IReadOnlyCollection<CalculationTarget> targets, int sourceHop, CascadeOrigins origins, CancellationToken ct)
        {
            BatchCalls++;
            if (Cancelled)
            {
                throw new OperationCanceledException();
            }

            if (targets.Any(t => t.DocumentId == Broken))
            {
                throw new InvalidOperationException("synthetic");
            }

            Queued.AddRange(targets);
            return Task.FromResult<IReadOnlyList<SourceCascadeEnqueued>>(
                [.. targets.GroupBy(t => t.DocumentId).Select(g => new SourceCascadeEnqueued($"job-{g.Key}", [.. g.Select(t => t.PeriodKey.Value)]))]);
        }
    }
}

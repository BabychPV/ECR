// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationBatchPlanTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The order of a batch: who comes first and who waits for whom. Document N has the template N * 10.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
public sealed class RecalculationBatchPlanTests
{
    /// <summary>Three levels and two sources: every reader after all it reads; a document nobody reads fills the places in between.</summary>
    [Fact]
    public void Readers_come_after_all_their_sources_at_any_depth()
    {
        // 1 reads 4 and 5, 5 reads 6; 2 and 3 have nothing to do with it.
        var plan = Plan([1, 2, 3, 4, 5, 6], [], (4, 1), (5, 1), (6, 5));

        Assert.Equal([4, 6, 2, 3, 5, 1], plan.Select(p => p.DocumentId));
        Assert.Equal([4, 5], plan.Single(p => p.DocumentId == 1).Sources);
        Assert.Equal([4, 5, 6], plan.Where(p => p.IsSource).Select(p => p.DocumentId).Order());
    }

    /// <summary>A cycle keeps nobody waiting for itself, but what it reads from outside still comes first.</summary>
    [Fact]
    public void A_cycle_does_not_wait_for_itself()
    {
        var plan = Plan([1, 2, 3], [[10, 20]], (1, 2), (2, 1), (3, 1));

        Assert.Empty(plan.Single(p => p.DocumentId == 2).Sources);
        Assert.Equal([3], plan.Single(p => p.DocumentId == 1).Sources);
    }

    /// <summary>A source outside the batch changes nothing; without a graph the order is by id, as before.</summary>
    [Fact]
    public void A_source_outside_the_batch_is_not_waited_for()
    {
        Assert.All(Plan([1, 2], [], (9, 1)), p => Assert.Empty(p.Sources));
        Assert.Equal([1, 2], Plan([1, 2], [], (9, 1)).Select(p => p.DocumentId));
        Assert.Equal([1, 2], RecalculationBatchOrder.Plan([new(1, 10), new(2, null)], null).Select(p => p.DocumentId));
    }

    private static IReadOnlyList<BatchPlace> Plan(long[] documents, IReadOnlyList<IReadOnlyList<int>> cycles, params (int Source, int Reader)[] edges)
        => RecalculationBatchOrder.Plan(
            [.. documents.Select(d => new BatchDocument(d, (int)d * 10))],
            new DependencyGraphSnapshot(
                "test", [], [], [.. edges.Select(e => new TemplateDependency(e.Source * 10, e.Reader * 10, PeriodScope.Month, true, false))], [], cycles, []));
}

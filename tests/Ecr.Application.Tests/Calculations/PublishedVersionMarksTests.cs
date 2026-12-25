// tests/Ecr.Application.Tests/Calculations/PublishedVersionMarksTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// F46: a calculation that ran while a version was being published may have read the old one. Its months are marked again after the commit, and
/// the mark names the publication.
/// </summary>
public sealed class PublishedVersionMarksTests
{
    private static readonly DateTime At = new(2026, 12, 25, 9, 0, 0, DateTimeKind.Utc);
    private static readonly int[] Tables = [7];

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "sweep-A-3")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Months_of_an_overlapping_calculation_are_marked_again_with_the_same_reason(bool overlaps, bool published)
    {
        var store = Substitute.For<IBindingMonthStore>();
        store.RunOverlapsAsync(Arg.Any<IReadOnlyCollection<int>>(), At, false, Arg.Any<CancellationToken>()).Returns(overlaps);
        IReadOnlyList<CalculatedTableMonth> months = [new(1, 202612, new DateOnly(2026, 12, 31), Approved: false, ProjectId: 3)];

        await OverlappingRunMark.WriteAsync(store, Tables, At, months, _ => Task.FromResult(months), published);

        await store.Received(overlaps && published ? 1 : 0).MarkPublishedAsync(Tables, months, Arg.Any<CancellationToken>());
        await store.Received(overlaps && !published ? 1 : 0).MarkAsync(Tables, months, Arg.Any<CancellationToken>());
    }
}

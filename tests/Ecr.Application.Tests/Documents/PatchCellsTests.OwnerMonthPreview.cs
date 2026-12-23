using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

public sealed partial class PatchCellsTests
{
    /// <summary>
    /// The computed cells in the answer to a save follow the month of their column, as the slice does: <c>Category</c> belongs to
    /// January, September is open.
    /// </summary>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Decision", "Q-17")]
    [InlineData(AnchorPeriod, new[] { "Volume", "Category" })]
    [InlineData(ViewPeriod, new[] { "Volume" })]
    public async Task Computed_cells_after_a_save_follow_the_month_of_their_column(int from, string[] expected)
    {
        RoutedTable(requiredColumnId: FuelColumnId, routing: true);
        _monthRouter!.GetDocumentAsync(700, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(700, AccessBuilder.ProjectId, 2));
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(async _ => DocumentReadScope.For(
                NarrowedReader.Of(from, ViewPeriod), AccessBuilder.ProjectId, await _metadata.GetAsync(2, CancellationToken.None)));
        var preview = Substitute.For<Ecr.Application.Recalculation.IRowLocalPreview>();
        preview.PreviewAsync(
                Arg.Any<TableInstanceRef>(), Arg.Any<IReadOnlyDictionary<string, long>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ComputedCellDto>?>(
                [new ComputedCellDto("7001001", "Volume", 1m), new ComputedCellDto("7001001", "Category", 2m)]));
        _preview = preview;

        var response = await Handler().HandleAsync(MonthRequest(new PatchCell("Volume", 12500m)), CancellationToken.None);

        Assert.Equal(expected, response.ComputedCells!.Select(c => c.ColumnCode));
    }
}

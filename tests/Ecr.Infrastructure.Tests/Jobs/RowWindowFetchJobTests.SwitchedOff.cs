using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A cell that keeps the number of an older time window, where the pass that was to bring the newer one does not look at the cell.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// The number of the newer window met an edit, and before the repeat the source was switched off. Nobody asks it any more, so the coverage journal
    /// says once that the cell keeps the older number; before, nobody was told. The number of the window the row still has is nothing to tell. When
    /// the source is switched on, the row is read.
    /// </summary>
    /// <remarks>Mutation: leave the row of a switched off source as it is, or tell the number without a look at its window.</remarks>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "D43")]
    public async Task The_number_of_an_older_window_is_told_when_the_source_is_switched_off_before_the_repeat(bool sameWindow, int told)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);

        // Before the end of the window, so that the same window is read again.
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: new DateTime(2026, 1, 28, 9, 20, 0, DateTimeKind.Utc));
        if (!sameWindow)
        {
            await AddRowAsync(stand, "R1", LocalStart.AddMinutes(1), LocalStart.AddMinutes(6));
        }

        var asked = 0;
        Assert.Null(await PassAsync(stand, new FakeWindowSource(Result(6m)), _ => RowIsBeingChanged(), () => asked++));
        Assert.Equal(1, asked);
        await ExecuteAsync($"UPDATE ext.SourceEntity SET IsActive = 0 WHERE Id = {stand.SourceEntityId}");
        var off = new FakeWindowSource(Result(7m));
        Assert.Null(await PassAsync(stand, off, null, () => asked++));
        Assert.Null(await PassAsync(stand, off, null, () => asked++));

        Assert.Empty(off.Requests);
        Assert.Equal(1, asked);
        Assert.Equal(5m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(told, (await StaleEventsAsync(stand)).Count);

        await ExecuteAsync($"UPDATE ext.SourceEntity SET IsActive = 1 WHERE Id = {stand.SourceEntityId}");
        Assert.Null(await PassAsync(stand, new FakeWindowSource(Result(7m)), null, () => asked++));
        Assert.Equal(7m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
        Assert.Equal(told, (await StaleEventsAsync(stand)).Count);
    }

    /// <summary>
    /// A year layout: the number lies in the month of its column (February), the row with its window is looked at in January. The number of the newer
    /// window met an edit and the next pass brings none: the older number is told as in any other table. Before, it was sought in January only,
    /// where the cell is not, and nobody was told.
    /// </summary>
    /// <remarks>Mutation: look the cell up in the table of the row.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "D43")]
    public async Task The_number_of_an_older_window_is_told_when_the_cell_is_kept_in_its_own_month()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget: 2);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var asked = 0;
        Assert.Null(await PassAsync(stand, new FakeWindowSource(Result(5m)), null, () => asked++));
        await using (var db = sql.CreateContext())
        {
            var cell = Assert.Single(await db.CellValues.AsNoTracking().Where(c => c.ColumnDefId == stand.VolumeColumn).ToListAsync());
            Assert.Equal((202602, 5m), (cell.PeriodKeyValue, cell.ValueNumeric));
        }

        await AddRowAsync(stand, "R1", LocalStart.AddMinutes(1), LocalStart.AddMinutes(6));
        Assert.Null(await PassAsync(stand, new FakeWindowSource(Result(6m)), _ => RowIsBeingChanged(), () => asked++));
        Assert.Equal(1, asked);
        Assert.Empty(await StaleEventsAsync(stand));
        Assert.Null(await PassAsync(stand, new FakeWindowSource(Result(null, percentGood: 0m)), null, () => asked++));

        Assert.Equal(RowWindowValueStatus.NoData, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
        Assert.Contains("\"R1\"", Assert.Single(await StaleEventsAsync(stand)).Details, StringComparison.Ordinal);
    }
}

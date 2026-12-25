using Ecr.Domain.Entities.External;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A row that has no time window any more.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// The start and the end of a row are cleared after its number was read: the record of the cell says once that there is no window, and the
    /// coverage journal says once that the number in the cell is of the older one. The same when the row has no source either. A row that was
    /// deleted leaves its record as it was.
    /// </summary>
    /// <remarks>Mutation: leave out the look for rows without cells in <c>LoadRowsAsync</c>, or the check that the row is still there.</remarks>
    [Theory]
    [InlineData("cleared")]
    [InlineData("cleared, no source")]
    [InlineData("deleted")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "D43")]
    public async Task A_cleared_window_is_recorded_once(string what)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);

        await ExecuteAsync(
            "DELETE v FROM doc.CellValue v JOIN doc.TableRow r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId "
            + $"WHERE r.PeriodKey = 202601 AND r.TableInstanceId = {stand.InstanceId} AND v.ColumnDefId IN ({stand.StartColumn}, {stand.EndColumn})");
        if (what == "deleted")
        {
            await ExecuteAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = 202601 AND TableInstanceId = {stand.InstanceId}");
        }
        else if (what == "cleared, no source")
        {
            await ExecuteAsync(
                "UPDATE s SET SelectorValue = N'FL-9' FROM ext.RowWindowSource s JOIN ext.RowWindowMap m ON m.Id = s.RowWindowMapId "
                + $"WHERE m.TargetColumnDefId = {stand.VolumeColumn}");
        }

        await RunAsync(stand, source, now: Now.AddHours(1));
        await RunAsync(stand, source, now: Now.AddHours(2));

        Assert.Single(source.Requests);
        (RowWindowValueStatus, bool)[] expected = what == "deleted"
            ? [(RowWindowValueStatus.Fetched, true)]
            : [(RowWindowValueStatus.Fetched, false), (RowWindowValueStatus.InvalidWindow, true)];
        Assert.Equal(expected, (await ValuesAsync(stand)).OrderBy(v => v.Id).Select(v => (v.Status, v.IsCurrent)));
        Assert.Equal(what == "deleted" ? 0 : 1, (await StaleEventsAsync(stand)).Count);
        Assert.Equal(5m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
    }
}

// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.TypeAndMonth.cs
using System.Globalization;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>N-3: an event that changes its type (template) and its month in one step keeps its one row, whichever template is read first.</summary>
public sealed partial class SourceEventSyncJobTests
{
    /// <summary>
    /// An event of January with a volume of 10 becomes an event of February, of the same type (the control) or of a sibling template of the
    /// same table. The rule for a changed month: the row stays where it is and the journal of coverage says so (<c>eventPeriodChanged</c>).
    /// A second row in February would count the volume twice.
    /// </summary>
    /// <param name="otherType">The type changes together with the month.</param>
    /// <param name="siblingFirst">Which of the two templates is synchronised first after the change.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-N-3")]
    public async Task Event_that_changes_its_type_and_its_month_at_once_keeps_its_one_row(bool otherType, bool siblingFirst)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1));
            var source = new FakeEventSource();
            source.ByTemplate[sibling.Code] = Read();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, volume: 10m), other);
            await RunAsync(stand, source);
            Assert.Equal(["EF-E1", "EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));

            // 28 January -> 2 February; both months are open and both days lie in the window that is read.
            var moved = Ev("E1", Start.AddDays(5), End.AddDays(5), volume: 10m);
            source.ByTemplate[stand.EntityCode] = otherType ? Read(other) : Read(moved, other);
            source.ByTemplate[sibling.Code] = otherType ? Read(moved) : Read();
            int[] order = siblingFirst
                ? [sibling.EntityId, stand.EntityId, sibling.EntityId]
                : [stand.EntityId, sibling.EntityId, stand.EntityId];
            foreach (var entityId in order)
            {
                await RunAsync(stand, source, entityId: entityId);
            }

            var months = (await RowsAsync(stand))
                .Where(r => r.RowKey == "EF-E1")
                .Select(r => r.TableInstanceId == stand.JanuaryInstanceId ? "January" : "February")
                .Order(StringComparer.Ordinal)
                .ToList();
            var volume = await ScalarAsync(
                "SELECT SUM(v.ValueNumeric) FROM doc.CellValue AS v JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId "
                + $"WHERE r.TableInstanceId IN ({stand.JanuaryInstanceId}, {stand.FebruaryInstanceId}) AND r.IsDeleted = 0 AND r.RowKey = N'EF-E1' "
                + $"AND v.ColumnDefId = {stand.VolumeColumn}");
            var told = await ScalarAsync(
                "SELECT COUNT(*) FROM itg.CollectionCoverage "
                + $"WHERE SourceEntityId IN ({stand.EntityId}, {sibling.EntityId}) AND Details LIKE N'%eventPeriodChanged%'");
            var linked = (await LinksAsync(stand)).Concat(await LinksOfMapAsync(sibling.MapId)).Count(l => l.SourceEventId == "E1" && l.RowKey is not null);
            Assert.True(
                months.Count == 1,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"One event with a volume of 10 must have one row. It has {months.Count}: {string.Join(", ", months)}; their volume is {volume:0.##}; "
                    + $"links to them: {linked}; notes in the journal of coverage: {told}."));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }
}

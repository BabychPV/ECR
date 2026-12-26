// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.TypeAndMonth.cs
using System.Globalization;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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

    /// <summary>What keeps the row in January.</summary>
    public enum JanuaryRow
    {
        /// <summary>The sheet of January is approved.</summary>
        Approved,

        /// <summary>January is closed.</summary>
        Closed,

        /// <summary>A person has typed 42 instead of 10.</summary>
        Typed,
    }

    /// <summary>
    /// Type and month change at once, and the January row must stay as it is to the byte: no second row, and the journal of coverage says
    /// that the event starts in another month, where its row is and what to do.
    /// </summary>
    /// <param name="january">What keeps the row.</param>
    /// <param name="siblingFirst">Which of the two templates is synchronised first after the change.</param>
    [Theory]
    [InlineData(JanuaryRow.Approved, false)]
    [InlineData(JanuaryRow.Approved, true)]
    [InlineData(JanuaryRow.Closed, false)]
    [InlineData(JanuaryRow.Closed, true)]
    [InlineData(JanuaryRow.Typed, false)]
    [InlineData(JanuaryRow.Typed, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-N-3")]
    public async Task Row_of_an_event_that_moved_away_is_not_touched(JanuaryRow january, bool siblingFirst)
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
            await KeepJanuaryAsync(stand, january);
            var before = await RowVersionAsync(stand, "EF-E1");

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start.AddDays(5), End.AddDays(5), volume: 20m));
            int[] order = siblingFirst
                ? [sibling.EntityId, stand.EntityId, sibling.EntityId]
                : [stand.EntityId, sibling.EntityId, stand.EntityId];
            foreach (var entityId in order)
            {
                await RunAsync(stand, source, entityId: entityId);
            }

            Assert.Equal("EF-E1 in January", await RowsOfE1Async(stand));
            Assert.Equal(before, await RowVersionAsync(stand, "EF-E1"));
            Assert.Equal(january == JanuaryRow.Typed ? 42m : 10m, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
            Assert.Equal(1L, await PeriodNotesAsync(sibling));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// The type changes first; only the old template is synchronised. Then the month changes, and the other template is synchronised only
    /// now: it must still find the row.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-N-3")]
    public async Task Row_is_found_when_the_other_template_is_synchronised_only_at_the_next_run()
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

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, volume: 10m));
            await RunAsync(stand, source);
            await RunAsync(stand, source);

            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start.AddDays(5), End.AddDays(5), volume: 10m));
            await RunAsync(stand, source);
            await RunAsync(stand, source, entityId: sibling.EntityId);
            await RunAsync(stand, source);

            Assert.Equal("EF-E1 in January", await RowsOfE1Async(stand));
            Assert.Equal(1L, await PeriodNotesAsync(sibling));
            Assert.Equal(["E2"], (await LinksAsync(stand)).Select(l => l.SourceEventId));
            Assert.Equal("EF-E1", Assert.Single(await LinksOfMapAsync(sibling.MapId)).RowKey);
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// The event is deleted in the source after its type changed: its row goes like that of any deleted event, whether the other template
    /// was synchronised in between or not.
    /// </summary>
    /// <param name="siblingRan">The other template was synchronised before the deletion.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-N-3")]
    public async Task Row_goes_when_the_event_is_deleted_after_its_type_changed(bool siblingRan)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            var (other, third) = (Ev("E2", Start.AddHours(1), End.AddHours(1)), Ev("E3", Start.AddHours(2), End.AddHours(2)));
            var source = new FakeEventSource();
            source.ByTemplate[sibling.Code] = Read(third);
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, volume: 10m), other);
            await RunAsync(stand, source);
            await RunAsync(stand, source, entityId: sibling.EntityId);

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, volume: 10m), third);
            await RunAsync(stand, source);
            if (siblingRan)
            {
                await RunAsync(stand, source, entityId: sibling.EntityId);
            }

            source.ByTemplate[sibling.Code] = Read(third);
            await RunAsync(stand, source, entityId: sibling.EntityId);
            await RunAsync(stand, source);

            Assert.Equal(["EF-E2", "EF-E3"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            Assert.DoesNotContain(
                (await LinksAsync(stand)).Concat(await LinksOfMapAsync(sibling.MapId)), l => l.SourceEventId == "E1");
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// E1 (10) moved to the sibling template and its link still waits there; a new event N1 (5) of the old template has the same start and
    /// name. They are two events: two rows, and no volume is lost.
    /// </summary>
    /// <param name="atOnce">N1 comes in the same run in which E1 is gone from the old template; otherwise in the next one.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-N-3")]
    public async Task New_event_with_the_start_of_a_moved_one_gets_a_row_of_its_own(bool atOnce)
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

            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, volume: 10m));
            if (!atOnce)
            {
                source.ByTemplate[stand.EntityCode] = Read(other);
                await RunAsync(stand, source);
            }

            source.ByTemplate[stand.EntityCode] = Read(Ev("N1", Start, End, volume: 5m), other);
            foreach (var entityId in new[] { stand.EntityId, sibling.EntityId, stand.EntityId })
            {
                await RunAsync(stand, source, entityId: entityId);
            }

            var rows = string.Join(", ", (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            Assert.True(rows == "EF-E1, EF-E2, EF-N1", $"E1 (10) and N1 (5) are two events, one of them has lost its volume. The table has: {rows}.");
            Assert.Equal(10m, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
            Assert.Equal(5m, (await CellsAsync(stand, "EF-N1"))[stand.VolumeColumn].Numeric);
            Assert.Equal(["E2", "N1"], (await LinksAsync(stand)).Select(l => l.SourceEventId).Order(StringComparer.Ordinal));
            Assert.Equal("EF-E1", Assert.Single(await LinksOfMapAsync(sibling.MapId)).RowKey);
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// The event moved to a sibling template whose mapping rejects it by its filter: nobody updates its row any more, and the row still
    /// counts. A person must be told, whichever template is synchronised.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-N-3")]
    public async Task Row_of_an_event_that_the_other_template_rejects_is_reported()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            await using (var db = sql.CreateContext())
            {
                var map = await db.SourceEventMaps.SingleAsync(m => m.Id == sibling.MapId);
                map.SetFilter("Category", SourceEventAttributeScope.Event, "Flare");
                await db.SaveChangesAsync();
            }

            var other = Ev("E2", Start.AddHours(1), End.AddHours(1));
            var source = new FakeEventSource();
            source.ByTemplate[sibling.Code] = Read();
            source.ByTemplate[stand.EntityCode] = Read(Ev("REJECTED-1", Start, End, volume: 10m), other);
            await RunAsync(stand, source);

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Ev("REJECTED-1", Start, End, category: "Vent", volume: 25m));
            foreach (var entityId in new[] { stand.EntityId, sibling.EntityId, stand.EntityId })
            {
                await RunAsync(stand, source, entityId: entityId);
            }

            var volume = (await CellsAsync(stand, "EF-REJECTED-1"))[stand.VolumeColumn].Numeric;
            var told = await ScalarAsync(
                "SELECT COUNT(*) FROM itg.CollectionCoverage "
                + $"WHERE SourceEntityId IN ({stand.EntityId}, {sibling.EntityId}) AND Details LIKE N'%REJECTED-1%'");
            Assert.True(
                told is > 0,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The source has 25 for the event, its row still counts {volume:0.##} and nobody updates it; notes about the event: {told}."));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>Commands of the three runs after events changed their type (<see cref="SourceEventHandOverPriceTests"/>).</summary>
    /// <param name="events">Events that change.</param>
    /// <param name="otherMonth">Their month changes too.</param>
    /// <returns>Commands of the old template, of the other one and of the old one again; rows of the events at the end.</returns>
    internal async Task<(int[] Commands, int Rows)> HandOverPriceAsync(int events, bool otherMonth)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            SourceEvent[] Moving(int days) =>
            [
                .. Enumerable.Range(0, events).Select(i => Ev(
                    string.Create(CultureInfo.InvariantCulture, $"M{i}"),
                    Start.AddDays(days).AddSeconds(i), End.AddDays(days).AddSeconds(i), volume: 10m)),
            ];
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1));
            var source = new FakeEventSource();
            source.ByTemplate[sibling.Code] = Read();
            source.ByTemplate[stand.EntityCode] = Read([.. Moving(0), other]);
            await RunAsync(stand, source);
            Assert.Equal(events + 1, (await RowsAsync(stand)).Count);

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Moving(otherMonth ? 5 : 0));
            var commands = new List<int>();
            foreach (var entityId in new[] { stand.EntityId, sibling.EntityId, stand.EntityId })
            {
                using var counter = new SqlClientCommandCounter();
                await RunAsync(stand, source, entityId: entityId);
                counter.AssertObserved();
                commands.Add(counter.Tally.Snapshot().Total);
            }

            return ([.. commands], (await RowsAsync(stand)).Count - 1);
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    private async Task KeepJanuaryAsync(Stand stand, JanuaryRow january)
    {
        switch (january)
        {
            case JanuaryRow.Typed:
                await HumanWriteAsync(stand, "EF-E1", new PatchCell(stand.VolumeCode, 42m));
                break;
            case JanuaryRow.Closed:
                await ExecuteAsync(
                    $"UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {stand.ProjectId} AND PeriodKey = 202601");
                break;
            default:
                await using (var db = sql.CreateContext())
                {
                    var sheetDefId = Convert.ToInt32(
                        await ScalarAsync($"SELECT SheetDefId FROM cfg.TableDef WHERE Id = {stand.TableDefId}"), CultureInfo.InvariantCulture);
                    var state = new ApprovalState(stand.DocumentId, sheetDefId, 202601);
                    state.Submit(stand.HumanId, Now);
                    state.Approve(stand.HumanId, Now);
                    db.ApprovalStates.Add(state);
                    await db.SaveChangesAsync();
                }

                break;
        }
    }

    private async Task<string> RowsOfE1Async(Stand stand)
        => string.Join(", ", (await RowsAsync(stand))
            .Where(r => r.RowKey == "EF-E1")
            .Select(r => $"{r.RowKey} in {(r.TableInstanceId == stand.JanuaryInstanceId ? "January" : "February")}")
            .Order(StringComparer.Ordinal));

    private async Task<long> PeriodNotesAsync(Sibling sibling)
        => (long)(await ScalarAsync(
            $"SELECT COUNT_BIG(*) FROM itg.CollectionCoverage WHERE SourceEntityId = {sibling.EntityId} AND Details LIKE N'%eventPeriodChanged%'"))!;
}

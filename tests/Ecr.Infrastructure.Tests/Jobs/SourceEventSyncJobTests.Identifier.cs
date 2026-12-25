// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.Identifier.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-source-event-identifier: the identifier of an event is not its identity. The source may give the same event a new one, move it to
/// another template of the same table, or correct its start; the event keeps its one row, and the others are synchronised as usual.
/// </summary>
public sealed partial class SourceEventSyncJobTests
{
    /// <summary>
    /// The event was re-created with a new identifier: its link follows, its row keeps the key of the first identifier. Then the event
    /// moves to a sibling template of the same table. S4 covers the move with an unchanged identifier, where both mappings build the
    /// same row key.
    /// </summary>
    /// <param name="siblingFirst">Which of the two templates is synchronised first after the move.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-event-identifier")]
    public async Task Recreated_event_that_moves_to_a_sibling_template_keeps_its_one_row(bool siblingFirst)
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

            source.ByTemplate[stand.EntityCode] = Read(Ev("N1", Start, End, volume: 10m), other);
            await RunAsync(stand, source);
            Assert.Equal(["EF-E1", "EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            await HumanWriteAsync(stand, "EF-E1", new PatchCell(stand.VolumeCode, 42m));

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Ev("N1", Start, End.AddMinutes(1), volume: 20m));
            int[] order = siblingFirst ? [sibling.EntityId, stand.EntityId] : [stand.EntityId, sibling.EntityId, stand.EntityId];
            foreach (var entityId in order)
            {
                await RunAsync(stand, source, entityId: entityId);
            }

            var rows = string.Join(", ", (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            Assert.True(rows == "EF-E1, EF-E2", $"Two events must have two rows, or one of them is counted twice. The table has: {rows}.");

            // The row lives on: it follows the event, and what a person typed is still there.
            var cells = await CellsAsync(stand, "EF-E1");
            Assert.Equal(new DateTime(2026, 1, 28, 14, 25, 50), cells[stand.EndColumn].Date);
            Assert.Equal(42m, cells[stand.VolumeColumn].Numeric);
            Assert.Equal(["E2"], (await LinksAsync(stand)).Select(l => l.SourceEventId));
            var link = Assert.Single(await LinksOfMapAsync(sibling.MapId));
            Assert.Equal(("N1", "EF-E1"), (link.SourceEventId, link.RowKey));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// Two events of one equipment; the source corrects the start of the second one to the start of the first. The key "start + equipment"
    /// (<c>UX_SEL_NaturalKey</c>) cannot tell them apart any more, and all links of the mapping are saved together.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-event-identifier")]
    public async Task Start_corrected_to_the_start_of_another_event_does_not_stop_the_synchronisation()
    {
        await using var stand = await ArrangeAsync();
        var first = Ev("E1", Start, End) with { PrimaryElementPath = "Unit A" };
        var second = Ev("E2", Start.AddHours(1), End.AddHours(1)) with { PrimaryElementPath = "Unit A" };
        var source = new FakeEventSource(first, second);
        await RunAsync(stand, source);
        Assert.Equal(["UNIT A", "UNIT A"], (await LinksAsync(stand)).Select(l => l.PrimaryElement));

        var third = Ev("E3", Start.AddHours(3), End.AddHours(3)) with { PrimaryElementPath = "Unit A" };
        source.Result = Read(first, second with { StartUtc = Start }, third);
        for (var run = 1; run <= 2; run++)
        {
            var error = await Record.ExceptionAsync(() => RunAsync(stand, source));
            Assert.True(error is null, $"Run {run}: one event stopped the synchronisation of all. {error?.GetBaseException().Message}");
        }

        var links = (await LinksAsync(stand)).OrderBy(l => l.SourceEventId, StringComparer.Ordinal).ToList();
        Assert.Equal(["E1", "E2", "E3"], links.Select(l => l.SourceEventId));
        Assert.Equal([Start, Start, Start.AddHours(3)], links.Select(l => l.StartUtc));
        Assert.Equal(["EF-E1", "EF-E2", "EF-E3"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
        Assert.Equal(new DateTime(2026, 1, 28, 14, 9, 20), (await CellsAsync(stand, "EF-E2"))[stand.StartColumn].Date);
    }

    private static SourceEventResult Read(params SourceEvent[] events) => new(events, false, null);
}

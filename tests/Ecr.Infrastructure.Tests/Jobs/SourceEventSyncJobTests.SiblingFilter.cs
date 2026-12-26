// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.SiblingFilter.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F105: several templates of one source fill the same table and their mappings have filters. An event is led by the first template whose
/// mapping takes it, not by the first template that has it; an event that none of them takes any more is reported once.
/// </summary>
public sealed partial class SourceEventSyncJobTests
{
    private const string TakenCategory = "V8";
    private const string OtherCategory = "V9";

    /// <summary>The template of the higher rank has the event too, but its mapping rejects it: the other template has to write it.</summary>
    /// <param name="siblingFirst">Which of the two templates is synchronised first.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Event_that_the_first_template_rejects_is_written_by_the_other(bool siblingFirst)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, HigherPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, OtherCategory);
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, category: TakenCategory, volume: 10m));
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, category: TakenCategory, volume: 10m));

            await RunInTurnAsync(stand, sibling, source, siblingFirst);

            var rows = string.Join(", ", (await RowsAsync(stand)).Select(r => r.RowKey));
            Assert.True(rows == "EF-E1", $"One of the two templates takes the event, so it must have one row. The table has: [{rows}].");
            Assert.Equal(10m, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
            Assert.Empty(await NotesAsync(stand, sibling, "eventNoTemplateTakes"));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// Both templates have the event. The filter of the first one changes so that it rejects the event, and later back: the one row goes to
    /// the other template and back, it always has the last value of the source, and there is nothing to report.
    /// </summary>
    /// <param name="siblingFirst">Which of the two templates is synchronised first after each change.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Row_follows_the_filter_when_the_filter_changes_later(bool siblingFirst)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, HigherPriority);
        try
        {
            var source = new FakeEventSource();
            await StepAsync(TakenCategory, 10m, "the first template");
            await StepAsync(OtherCategory, 25m, "the other template");
            await StepAsync(TakenCategory, 30m, "the first template");
            Assert.Empty(await NotesAsync(stand, sibling, "eventNoTemplateTakes"));

            async Task StepAsync(string filter, decimal volume, string leader)
            {
                await FilterByCategoryAsync(sibling.MapId, filter);
                source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, category: TakenCategory, volume: volume));
                source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, category: TakenCategory, volume: volume));
                await RunInTurnAsync(stand, sibling, source, siblingFirst);

                Assert.Equal(["EF-E1"], (await RowsAsync(stand)).Select(r => r.RowKey));
                var written = (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric;
                Assert.True(written == volume, $"The filter is {filter}: the source has {volume}, the row has {written}.");
                var leaders = (await LinksOfMapAsync(sibling.MapId)).Select(_ => "the first template")
                    .Concat((await LinksAsync(stand)).Select(_ => "the other template"));
                Assert.Equal([leader], leaders);
            }
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>The control: both mappings take the event. It has one row, led by the template of the higher rank, and nothing is reported.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Event_that_both_templates_take_has_one_row()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, HigherPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, TakenCategory);
            await FilterByCategoryAsync(stand.MapId, TakenCategory);
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, category: TakenCategory, volume: 10m));
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, category: TakenCategory, volume: 10m));

            await RunInTurnAsync(stand, sibling, source, siblingFirst: false);

            Assert.Equal(["EF-E1"], (await RowsAsync(stand)).Select(r => r.RowKey));
            Assert.Single(await LinksOfMapAsync(sibling.MapId));
            Assert.Empty(await LinksAsync(stand));
            Assert.Empty(await NotesAsync(stand, sibling, "eventNoTemplateTakes"));
            Assert.Empty(await NotesAsync(stand, sibling, "eventTemplateOverlap"));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// No mapping of the table takes the event any more: it moved to a template whose mapping rejects it, or both have it and both reject it.
    /// The row keeps its values, and the journal says so once, however often the two are synchronised: which row, which template with which
    /// filter. When the filter lets the event in, its row is updated again.
    /// </summary>
    /// <param name="siblingFirst">Which of the two templates is synchronised first.</param>
    /// <param name="inBoth">The old template still has the event, its mapping rejects it too.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Event_that_no_template_takes_is_reported_once(bool siblingFirst, bool inBoth)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, TakenCategory);
            await FilterByCategoryAsync(stand.MapId, TakenCategory);
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1), category: TakenCategory);
            var source = new FakeEventSource();
            source.ByTemplate[sibling.Code] = Read();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, category: TakenCategory, volume: 10m), other);
            await RunAsync(stand, source);

            var changed = Ev("E1", Start, End, category: OtherCategory, volume: 25m);
            source.ByTemplate[stand.EntityCode] = inBoth ? Read(changed, other) : Read(other);
            source.ByTemplate[sibling.Code] = Read(changed);
            await RunInTurnAsync(stand, sibling, source, siblingFirst);
            await RunInTurnAsync(stand, sibling, source, siblingFirst);

            Assert.Equal(["EF-E1", "EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            var kept = (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric;
            Assert.Equal(10m, kept);
            var notes = await NotesAsync(stand, sibling, "eventNoTemplateTakes");
            Assert.True(notes.Count == 1, $"The source has 25, the row keeps {kept}, nobody updates it. Notes, one expected: {notes.Count}.");
            foreach (var part in new[] { "E1", "EF-E1", sibling.Code, "Category", TakenCategory })
            {
                Assert.Contains(part, notes[0], StringComparison.Ordinal);
            }

            await FilterByCategoryAsync(sibling.MapId, OtherCategory);
            await RunInTurnAsync(stand, sibling, source, siblingFirst);
            Assert.Equal(["EF-E1", "EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            Assert.Equal(25m, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
            Assert.Equal("EF-E1", Assert.Single(await LinksOfMapAsync(sibling.MapId)).RowKey);
            Assert.Equal(["E2"], (await LinksAsync(stand)).Select(l => l.SourceEventId));
            Assert.Single(await NotesAsync(stand, sibling, "eventNoTemplateTakes"));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>The attribute of the filter was not read: nobody knows whether the mapping takes the event, so there is nothing to report.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Event_whose_filter_attribute_was_not_read_is_not_reported()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, TakenCategory);
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1));
            var source = new FakeEventSource();
            source.ByTemplate[sibling.Code] = Read();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, volume: 10m), other);
            await RunAsync(stand, source);

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, volume: 25m));
            await RunInTurnAsync(stand, sibling, source, siblingFirst: false);

            Assert.Equal(["EF-E1", "EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            Assert.Empty(await NotesAsync(stand, sibling, "eventNoTemplateTakes"));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// The template of the higher rank has the event without the attribute of its filter (renamed in the source, or empty): it does not write
    /// it, so the other one has to. When the attribute is back the first template takes the row over, and there is one row all the time.
    /// </summary>
    /// <param name="siblingFirst">Which of the two templates is synchronised first after each change.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Event_without_the_filter_attribute_in_the_first_template_is_written_by_the_other(bool siblingFirst)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, HigherPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, TakenCategory);
            var source = new FakeEventSource();
            foreach (var (category, volume, firstLeads) in new[] { ((string?)null, 10m, false), (TakenCategory, 25m, true), ((string?)null, 30m, false) })
            {
                source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, category: category, volume: volume));
                source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, category: category, volume: volume));
                await RunInTurnAsync(stand, sibling, source, siblingFirst);

                var rows = string.Join(", ", (await RowsAsync(stand)).Select(r => r.RowKey));
                Assert.True(rows == "EF-E1", $"Category {category ?? "not read"}: one row expected, the table has [{rows}].");
                Assert.Equal(volume, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
                Assert.Equal(firstLeads ? 1 : 0, (await LinksOfMapAsync(sibling.MapId)).Count);
                Assert.Equal(firstLeads ? 0 : 1, (await LinksAsync(stand)).Count);
            }
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// Nobody takes the event: a note. The filter is changed and its row is updated again; the filter is changed back: that is news, and a
    /// second note is made.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Row_that_had_a_leader_meanwhile_is_reported_again()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, TakenCategory);
            await FilterByCategoryAsync(stand.MapId, TakenCategory);
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, category: TakenCategory, volume: 10m));
            source.ByTemplate[sibling.Code] = Read();
            await RunAsync(stand, source);

            var changed = Ev("E1", Start, End, category: OtherCategory, volume: 25m);
            source.ByTemplate[stand.EntityCode] = Read(changed);
            source.ByTemplate[sibling.Code] = Read(changed);
            await StepAsync(TakenCategory, volume: 10m, notes: 1);
            await StepAsync(OtherCategory, volume: 25m, notes: 1);
            await StepAsync(TakenCategory, volume: 25m, notes: 2);

            // The journal has the time of the container, so the runs must have the present time too.
            async Task StepAsync(string filter, decimal volume, int notes)
            {
                await FilterByCategoryAsync(stand.MapId, filter);
                for (var run = 0; run < 2; run++)
                {
                    await RunAsync(stand, source, now: DateTime.UtcNow);
                    await RunAsync(stand, source, entityId: sibling.EntityId, now: DateTime.UtcNow);
                }

                Assert.Equal(volume, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
                var told = (await NotesAsync(stand, sibling, "eventNoTemplateTakes")).Count;
                Assert.True(told == notes, $"The filter is {filter}: {notes} notes expected so far, there are {told}.");
            }
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// A filter that rejects many events at once: one line per month with their number, once; and no new line when some of them have a
    /// leader again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Many_events_that_no_template_takes_are_one_line_per_month()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, TakenCategory);
            SourceEvent[] Many(string category) =>
            [
                .. Enumerable.Range(0, 8).Select(i => Ev($"J{i}", Start.AddSeconds(i), End.AddSeconds(i), category: category)),
                .. Enumerable.Range(0, 7).Select(i => Ev($"F{i}", Start.AddDays(5).AddSeconds(i), End.AddDays(5).AddSeconds(i), category: category)),
            ];
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1), category: TakenCategory);
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read([.. Many(TakenCategory), other]);
            source.ByTemplate[sibling.Code] = Read();
            await RunAsync(stand, source);
            Assert.Equal(16, (await RowsAsync(stand)).Count);

            source.ByTemplate[stand.EntityCode] = Read(other);
            source.ByTemplate[sibling.Code] = Read(Many(OtherCategory));
            await RunInTurnAsync(stand, sibling, source, siblingFirst: false);
            await AssertLinesAsync();

            source.ByTemplate[sibling.Code] = Read([.. Many(TakenCategory).Take(6), .. Many(OtherCategory).Skip(6)]);
            await RunInTurnAsync(stand, sibling, source, siblingFirst: false);
            Assert.Equal(6, (await LinksOfMapAsync(sibling.MapId)).Count);
            await AssertLinesAsync();

            async Task AssertLinesAsync()
            {
                Assert.Empty(await NotesAsync(stand, sibling, "eventNoTemplateTakes"));
                var lines = await NotesAsync(stand, sibling, "eventsNoTemplateTakes");
                Assert.True(lines.Count == 2, $"One line for January and one for February expected, there are {lines.Count}.");
                Assert.Single(lines, l => l.Contains("\"count\":\"8\"", StringComparison.Ordinal));
                Assert.Single(lines, l => l.Contains("\"count\":\"7\"", StringComparison.Ordinal));
            }
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>The values differ, but the mapping of the other template rejects the event: it is not taken twice, and no choice is reported.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Other_values_in_a_template_that_rejects_the_event_are_not_an_overlap()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            await FilterByCategoryAsync(sibling.MapId, TakenCategory);
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, category: TakenCategory, volume: 10m));
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, category: OtherCategory, volume: 20m));
            await RunAsync(stand, source);

            Assert.Equal(10m, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
            Assert.Empty(await NotesAsync(stand, sibling, "eventTemplateOverlap"));
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// The source template fills two tables, the template of the higher rank only one of them: the event of both leaves the first table to
    /// that template and is still written into the second one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F105")]
    public async Task Template_that_does_not_fill_a_table_does_not_take_its_events()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, HigherPriority);
        try
        {
            var secondInstance = await AddSecondTableAsync(stand);
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, volume: 10m));
            source.ByTemplate[sibling.Code] = Read(Ev("E1", Start, End, volume: 10m));

            await RunInTurnAsync(stand, sibling, source, siblingFirst: true);

            Assert.Equal(["EF-E1"], (await RowsAsync(stand)).Select(r => r.RowKey));
            Assert.Equal("EF-E1", Assert.Single(await LinksOfMapAsync(sibling.MapId)).RowKey);
            var second = await ScalarAsync(
                $"SELECT COUNT(*) FROM doc.TableRow WHERE TableInstanceId = {secondInstance} AND IsDeleted = 0 AND RowKey = N'EF-E1'");
            Assert.True(second is 1, $"Only this template fills the second table. Rows of the event there: {second}.");
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>What a synchronisation of the template costs with other templates of the same table (<see cref="SourceEventSiblingFilterPriceTests"/>).</summary>
    /// <param name="events">Events of the template.</param>
    /// <param name="siblings">Other templates of the table; each mapping has a filter.</param>
    /// <returns>
    /// Commands of the process and logical reads of the session of the job: nothing changed; the events moved to the other templates, whose
    /// mappings reject them; the same once more. Then the notes about them.
    /// </returns>
    internal async Task<(List<(int Commands, long Pages)> Runs, int Notes)> SiblingFilterPriceAsync(int events, int siblings)
    {
        await using var stand = await ArrangeAsync();
        var others = new List<Sibling>();
        try
        {
            var source = new FakeEventSource();
            for (var i = 0; i < siblings; i++)
            {
                var sibling = await AddSiblingAsync(stand, $"{LowerPriority}{i}");
                others.Add(sibling);
                await FilterByCategoryAsync(sibling.MapId, TakenCategory);
                source.ByTemplate[sibling.Code] = Read();
            }

            SourceEvent[] Many(string category) =>
            [
                .. Enumerable.Range(0, events)
                    .Select(i => Ev($"P{i}", Start.AddSeconds(i), End.AddSeconds(i), category: category, volume: 10m)),
            ];
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1), category: TakenCategory);
            source.ByTemplate[stand.EntityCode] = Read([.. Many(TakenCategory), other]);
            await RunAsync(stand, source);
            await RunAsync(stand, source);
            Assert.Equal(events + 1, (await RowsAsync(stand)).Count);

            var runs = new List<(int, long)> { await MeasuredRunAsync(stand, source) };
            source.ByTemplate[stand.EntityCode] = Read(other);
            foreach (var sibling in others)
            {
                source.ByTemplate[sibling.Code] = Read(Many(OtherCategory));
            }

            runs.Add(await MeasuredRunAsync(stand, source));
            runs.Add(await MeasuredRunAsync(stand, source));
            Assert.Equal(events + 1, (await RowsAsync(stand)).Count);
            return (runs, (await NotesAsync(stand, others[0], "NoTemplateTakes")).Count);
        }
        finally
        {
            foreach (var sibling in others)
            {
                await DeactivateAsync(sibling.EntityId);
            }
        }
    }

    /// <summary>One run with the connection of its context open all the time, so that the session keeps its count of logical reads.</summary>
    private async Task<(int Commands, long Pages)> MeasuredRunAsync(Stand stand, FakeEventSource source)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = Substitute.For<Domain.Abstractions.IClock>();
        clock.UtcNow.Returns(Now);
        var db = services.GetRequiredService<EcrDbContext>();
        await db.Database.OpenConnectionAsync();
        var job = new SourceEventSyncJob(
            db, [source], services.GetRequiredService<ICellPatcher>(), services.GetRequiredService<ICoverageJournal>(),
            services.GetRequiredService<IntegrationActor>(), clock, null, null, null);

        var before = await PagesAsync();
        int commands;
        using (var counter = new SqlClientCommandCounter())
        {
            await job.ExecuteAsync(
                new SourceEventSyncRequest(stand.EntityId, From, Now), Substitute.For<IJobProgress>(), CancellationToken.None);
            counter.AssertObserved();
            commands = counter.Tally.Snapshot().Total;
        }

        return (commands, await PagesAsync() - before);

        async Task<long> PagesAsync()
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();
    }

    /// <summary>One of the two, the other one and the first again.</summary>
    private async Task RunInTurnAsync(Stand stand, Sibling sibling, FakeEventSource source, bool siblingFirst)
    {
        int[] order = siblingFirst
            ? [sibling.EntityId, stand.EntityId, sibling.EntityId]
            : [stand.EntityId, sibling.EntityId, stand.EntityId];
        foreach (var entityId in order)
        {
            await RunAsync(stand, source, entityId: entityId);
        }
    }

    private async Task FilterByCategoryAsync(int mapId, string value)
    {
        await using var db = sql.CreateContext();
        var map = await db.SourceEventMaps.SingleAsync(m => m.Id == mapId);
        map.SetFilter("Category", SourceEventAttributeScope.Event, value);
        await db.SaveChangesAsync();
    }

    /// <summary>Notes of the journal of coverage of both templates that contain the text.</summary>
    private async Task<List<string>> NotesAsync(Stand stand, Sibling sibling, string text)
    {
        await using var db = sql.CreateContext();
        var (own, other) = (stand.EntityId, sibling.EntityId);
        return await db.CollectionCoverages.AsNoTracking()
            .Where(c => (c.SourceEntityId == own || c.SourceEntityId == other) && c.Details != null && c.Details.Contains(text))
            .Select(c => c.Details!)
            .ToListAsync();
    }

    /// <summary>Another table on the sheet, filled by the template of the stand only.</summary>
    /// <returns>Its instance of January.</returns>
    private async Task<long> AddSecondTableAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var sheetDefId = await db.TableDefs.Where(t => t.Id == stand.TableDefId).Select(t => t.SheetDefId).SingleAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var table = new TableDef(
            sheetDefId, EcrCode.Create($"T2_{tag}"), Name("Second"), 2000, TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();

        var start = new ColumnDef(table.Id, EcrCode.Create($"S2_{tag}"), Name("Start"), 1, CellDataType.Date);
        var end = new ColumnDef(table.Id, EcrCode.Create($"F2_{tag}"), Name("End"), 2, CellDataType.Date);
        var name = new ColumnDef(table.Id, EcrCode.Create($"N2_{tag}"), Name("Name"), 3, CellDataType.String);
        var volume = new ColumnDef(table.Id, EcrCode.Create($"V2_{tag}"), Name("Volume"), 4, CellDataType.Decimal);
        db.ColumnDefs.AddRange(start, end, name, volume);
        var instanceId = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(202601), instanceId, stand.DocumentId, table.Id, Now));
        await db.SaveChangesAsync();

        db.SourceEventMaps.Add(SourceEventMap.Create(
            stand.EntityId,
            stand.DocumentId,
            table,
            [
                new(start, SourceEventMap.StartAttribute),
                new(end, SourceEventMap.EndAttribute),
                new(name, SourceEventMap.NameAttribute),
                new(volume, "Volume"),
            ],
            SourceEventVolumeMode.EventAttribute));
        await db.SaveChangesAsync();
        return instanceId;
    }
}

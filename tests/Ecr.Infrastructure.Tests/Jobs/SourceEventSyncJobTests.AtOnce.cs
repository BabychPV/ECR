// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.AtOnce.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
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
/// F106: two synchronisations of one source at once. The queue runs one job of a target at a time, but an ordinary run and one with a
/// confirmed removal have different targets, and so have two templates that fill the same table. Here the second run does all its work
/// between the reading and the writing of the first one.
/// </summary>
public sealed partial class SourceEventSyncJobTests
{
    /// <summary>
    /// A new event, and the ordinary run and the one with a confirmed removal of the same template write it at once. It must have one row
    /// with a link to it, and neither run may fail.
    /// </summary>
    /// <param name="otherMonth">The event moves to the next month between the two readings.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task Two_runs_of_one_template_at_once_make_one_row_and_do_not_fail(bool otherMonth)
    {
        Assert.NotEqual(SourceEventSyncTarget.Of(1), SourceEventSyncTarget.OfConfirmed(1));
        await using var stand = await ArrangeAsync();
        var days = otherMonth ? 5 : 0;
        var source = new FakeEventSource(Ev("E1", Start, End, volume: 10m));

        var failure = await Record.ExceptionAsync(() => RunInterruptedAsync(stand, source, stand.EntityId, async () =>
        {
            source.Result = Read(Ev("E1", Start.AddDays(days), End.AddDays(days), volume: 10m));
            await RunAsync(stand, source, options: ShortWait);
        }));
        await RunAsync(stand, source);

        var rows = await RowsOfE1Async(stand);
        var links = (await LinksAsync(stand)).Count(l => l.RowKey is not null);
        Assert.True(
            failure is null && links == 1 && !rows.Contains(',', StringComparison.Ordinal),
            $"Rows of the event: [{rows}], links: {links}, the first run: {failure?.GetType().Name ?? "finished"} "
            + $"{failure?.InnerException?.Message}");
    }

    /// <summary>
    /// Two templates of one table are synchronised at once, and between the two readings a new event moves from one to the other, alone or
    /// together with its month. After both have run once more it must have one row: with the last value of the source, or, when the month has
    /// changed too, in its first month with the value it had there and one note about the change.
    /// </summary>
    /// <param name="otherMonth">The month changes together with the template.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task Two_templates_at_once_make_one_row_of_an_event_that_moves_between_them(bool otherMonth)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            var days = otherMonth ? 5 : 0;
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1));
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, volume: 10m), other);
            source.ByTemplate[sibling.Code] = Read();

            var failure = await Record.ExceptionAsync(() => RunInterruptedAsync(stand, source, stand.EntityId, async () =>
            {
                source.ByTemplate[stand.EntityCode] = Read(other);
                source.ByTemplate[sibling.Code] = Read(Ev("E1", Start.AddDays(days), End.AddDays(days), volume: 25m));
                await RunAsync(stand, source, entityId: sibling.EntityId, options: ShortWait);
            }));
            await RunAsync(stand, source, entityId: sibling.EntityId);
            await RunAsync(stand, source);

            var rows = await RowsOfE1Async(stand);
            var volume = await ScalarAsync(
                "SELECT SUM(v.ValueNumeric) FROM doc.CellValue AS v JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId "
                + $"WHERE r.TableInstanceId IN ({stand.JanuaryInstanceId}, {stand.FebruaryInstanceId}) AND r.IsDeleted = 0 AND r.RowKey = N'EF-E1' "
                + $"AND v.ColumnDefId = {stand.VolumeColumn}");
            var moved = await PeriodNotesAsync(sibling);
            Assert.True(
                failure is null && !rows.Contains(',', StringComparison.Ordinal)
                && (otherMonth ? rows == "EF-E1 in January" && volume is 10m && moved == 1 : volume is 25m && moved == 0),
                $"Rows of the event: [{rows}], their volume: {volume}, notes about its month: {moved}, notes about two rows: "
                + $"{(await NotesAsync(stand, sibling, "eventTwoRows")).Count}, the first run: {failure?.GetType().Name ?? "finished"}.");
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// A run that began later has read and written the event while this one was still reading. The older value may not come over the newer
    /// one, whether the same template has written it or the one the event has moved to; another event that only this run has is written.
    /// </summary>
    /// <param name="moved">The event has moved to the other template meanwhile.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task An_older_reading_does_not_replace_the_value_of_a_newer_one(bool moved)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            var first = Ev("E1", Start, End, volume: 5m);
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(first);
            source.ByTemplate[sibling.Code] = Read();
            await RunAsync(stand, source, now: Now.AddMinutes(-10));

            // The slow run reads the other template last; between that and its writing the other run does everything.
            source.ByTemplate[stand.EntityCode] = Read(
                Ev("E1", Start, End, volume: 10m), Ev("E2", Start.AddHours(1), End.AddHours(1), volume: 7m));
            source.AfterRead = (sibling.Code, async () =>
            {
                var newest = Ev("E1", Start, End, volume: 25m);
                source.ByTemplate[stand.EntityCode] = moved ? Read(Ev("E3", Start.AddHours(2), End.AddHours(2))) : Read(newest);
                source.ByTemplate[sibling.Code] = moved ? Read(newest) : Read();
                await RunAsync(stand, source, entityId: moved ? sibling.EntityId : stand.EntityId, now: Now.AddMinutes(1));
            });
            await RunAsync(stand, source, now: Now);

            var newer = (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric;
            var own = (await CellsAsync(stand, "EF-E2")).GetValueOrDefault(stand.VolumeColumn)?.Numeric;
            Assert.True(
                newer is 25m && own is 7m,
                $"The newer reading has 25 for the event, its row shows {newer}; the event only the slow run has shows {own} instead of 7.");
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// A slow reading beside a quick one of another template: what the quick run has just written is of other events, so the slow one writes
    /// its own. Judged by the whole table it would never write anything.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task A_slow_run_writes_its_events_beside_a_quick_run_of_another_template()
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, volume: 10m));
            source.ByTemplate[sibling.Code] = Read(Ev("S1", Start.AddHours(1), End.AddHours(1), volume: 3m));
            source.AfterRead = (sibling.Code, () => RunAsync(stand, source, entityId: sibling.EntityId, now: Now.AddMinutes(1)));

            await RunAsync(stand, source, now: Now);

            Assert.Equal(["EF-E1", "EF-S1"], (await RowsAsync(stand)).Select(r => r.RowKey).Order(StringComparer.Ordinal));
            Assert.Equal(10m, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>
    /// A run that cannot have the table of a mapping comes again and does not fail. The repeat names every month the mapping has, so that a
    /// refresh of any of them waits for it, and keeps the removals a person has confirmed: nobody has used them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task A_run_that_finds_the_table_taken_comes_again_for_all_its_months_with_what_was_confirmed()
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("E1", Start, End, volume: 10m));
        var repeats = new List<(string Target, SourceEventSyncRequest Request)>();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedDelayedAsync<ISourceEventSyncJob>(default!, default, default, default, default).ReturnsForAnyArgs(call =>
        {
            repeats.Add((call.ArgAt<string>(0), (SourceEventSyncRequest)call.ArgAt<object>(1)));
            return Task.FromResult("repeat");
        });

        await RunInterruptedAsync(
            stand, source, stand.EntityId,
            () => RunAsync(stand, source, confirm: [new(stand.MapId, 3)], options: ShortWait, jobs: jobs));

        var told = string.Join("; ", repeats.Select(r =>
            $"{r.Target}: {string.Join(", ", (r.Request.Busy ?? []).Select(b => b.PeriodKey).Order())}, "
            + $"confirmed {r.Request.ConfirmRemoval} {string.Join(", ", (r.Request.ConfirmedRemovals ?? []).Select(c => $"{c.MapId}:{c.Candidates}"))}"));
        Assert.Equal($"{SourceEventSyncTarget.OfConfirmed(stand.EntityId)}: 202601, 202602, confirmed True {stand.MapId}:3", told);
        Assert.Equal("EF-E1", Assert.Single(await RowsAsync(stand)).RowKey);
    }

    /// <summary>
    /// A mapping that got no turn has not been read to the end: the bound of the changes stays where it was, and the repeat reads everything,
    /// also after a run that read changes only. Otherwise what this run has not written would never be read again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task A_run_whose_mapping_got_no_turn_leaves_the_bound_of_changes_and_its_repeat_reads_everything()
    {
        await using var stand = await ArrangeAsync();
        await using (var db = sql.CreateContext())
        {
            var entity = await db.SourceEntities.SingleAsync(e => e.Id == stand.EntityId);
            entity.ConfigureColumns(
                SourceReadMethod.Sql,
                "SELECT ID, StartTime, Modified, Volume FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified",
                [
                    ("ID", SourceColumnRole.Key, "EventId", "Guid"),
                    ("StartTime", SourceColumnRole.Start, "StartTime", "DateTime"),
                    ("Modified", SourceColumnRole.ChangedAt, "Modified", "DateTime"),
                    ("Volume", SourceColumnRole.Value, "Volume", "Double"),
                ]);
            db.CollectionSchedules.Add(new CollectionSchedule(stand.EntityId, "0 * * * *"));
            await db.SaveChangesAsync();
        }

        var source = new FakeEventSource(Ev("E1", Start, End, volume: 10m) with { ModifiedUtc = Start });
        var repeats = new List<SourceEventSyncRequest>();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedDelayedAsync<ISourceEventSyncJob>(default!, default, default, default, default).ReturnsForAnyArgs(call =>
        {
            repeats.Add((SourceEventSyncRequest)call.ArgAt<object>(1));
            return Task.FromResult("repeat");
        });

        DateTime? afterFull = null;
        await RunInterruptedAsync(stand, source, stand.EntityId, async () =>
        {
            await RunAsync(stand, source, options: ShortWait, jobs: jobs);
            afterFull = await WatermarkAsync(stand);
            await RunAsync(stand, source, changedSince: Start, options: ShortWait, jobs: jobs);
        });

        Assert.Null(afterFull);
        Assert.Equal(2, repeats.Count);
        Assert.All(repeats, r => Assert.Null(r.ChangedSinceUtc));

        // The run that had the table has read and written everything, so it moves the bound.
        Assert.Equal(Now - SourceEventSyncJob.FullReadClockMargin, await WatermarkAsync(stand));
    }

    /// <summary>A person saves a cell of the table while a synchronisation is between its planning and its writing: nobody waits.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task A_person_saves_a_cell_while_a_run_has_the_table()
    {
        await using var stand = await ArrangeAsync();
        var known = Ev("E0", Start.AddHours(1), End.AddHours(1), volume: 7m);
        var source = new FakeEventSource(known);
        await RunAsync(stand, source);
        source.Result = Read(known, Ev("E1", Start, End, volume: 10m));

        await RunInterruptedAsync(
            stand, source, stand.EntityId, () => HumanWriteAsync(stand, "EF-E0", new PatchCell(stand.VolumeCode, 42m)));

        Assert.Equal(42m, (await CellsAsync(stand, "EF-E0"))[stand.VolumeColumn].Numeric);
        Assert.Equal(10m, (await CellsAsync(stand, "EF-E1"))[stand.VolumeColumn].Numeric);
    }

    /// <summary>The second run is nested in the first one here, so it can only wait in vain.</summary>
    private static SourceEventSyncOptions ShortWait { get; } = new() { RowsLockWait = TimeSpan.FromMilliseconds(200) };

    /// <summary>One run of the template; <paramref name="between"/> happens once, after it has read the source and the links and before it writes.</summary>
    private async Task RunInterruptedAsync(Stand stand, FakeEventSource source, int entityId, Func<Task> between)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        var job = new SourceEventSyncJob(
            services.GetRequiredService<EcrDbContext>(), [source], new InterruptedPatcher(services.GetRequiredService<ICellPatcher>(), between),
            services.GetRequiredService<ICoverageJournal>(), services.GetRequiredService<IntegrationActor>(), clock, null, null, null);
        await job.ExecuteAsync(new SourceEventSyncRequest(entityId, From, Now), Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>Does something once before the first rows are written.</summary>
    private sealed class InterruptedPatcher(ICellPatcher inner, Func<Task> between) : ICellPatcher
    {
        private Func<Task>? _between = between;

        public Task<IntegrationWriteResult> ApplyIntegrationAsync(
            long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationCellValue> cells, CancellationToken ct)
            => inner.ApplyIntegrationAsync(documentId, tableInstanceId, periodKey, cells, ct);

        public async Task<IntegrationWriteResult> ApplyIntegrationRowsAsync(
            long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationRowUpsert> rows, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _between, null) is { } once)
            {
                await once();
            }

            return await inner.ApplyIntegrationRowsAsync(documentId, tableInstanceId, periodKey, rows, ct);
        }
    }
}

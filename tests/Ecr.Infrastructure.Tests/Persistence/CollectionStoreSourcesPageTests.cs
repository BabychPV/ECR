// tests/Ecr.Infrastructure.Tests/Persistence/CollectionStoreSourcesPageTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F294: what the list of the sources page needs in one answer: the reason of a failed read, a true gap, where the values go.</summary>
/// <remarks>The entities are inactive, as in the neighbours: the shared base must not get entities somebody collects.</remarks>
[Collection("SqlServer")]
[Trait("Finding", "F294")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class CollectionStoreSourcesPageTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 20, 0, DateTimeKind.Utc);

    [Fact]
    public async Task A_failed_read_says_why_and_a_successful_one_says_nothing()
    {
        await using var db = sql.CreateContext();
        var failed = await ArrangeAsync(db);
        var succeeded = await ArrangeAsync(db);
        var store = new CollectionStore(db, new TestClock(Now));
        await store.FinishRunAsync(await Run(store, failed), "Failed", 0, "reason of the run", CancellationToken.None);
        await store.FinishRunAsync(await Run(store, succeeded), "Succeeded", 5, null, CancellationToken.None);

        var rows = await store.ListSourceEntitiesAsync(CancellationToken.None);

        Assert.Equal("reason of the run", Single(rows, failed).LastRun!.ErrorMessage);
        Assert.Null(Single(rows, succeeded).LastRun!.ErrorMessage);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(80, false)] // the read of 12:00 may still be running: 20 minutes past it
    [InlineData(140, true)] // the read of 11:00 did not come at all
    public async Task The_time_until_the_next_scheduled_read_is_no_gap(int minutesSinceLastRead, bool gap)
    {
        await using var db = sql.CreateContext();
        var id = await ArrangeAsync(db, cron: "0 0 * * * ?");
        var last = Now.AddMinutes(-minutesSinceLastRead);
        var store = new CollectionStore(db, new TestClock(Now));
        await store.WriteCoverageAsync(await Run(store, id), id, [new TimeInterval(Now.AddDays(-60), last)], CancellationToken.None);

        Assert.Equal(gap ? last : null, Single(await store.ListSourceEntitiesAsync(CancellationToken.None), id).OldestGap);
    }

    [Theory]
    [InlineData("Succeeded", false)]
    [InlineData("Failed", true)]
    [InlineData("Degraded", true)]
    public async Task Read_by_hand_the_time_since_the_last_read_is_a_gap_only_when_that_read_did_not_succeed_and_with_a_switched_off_schedule_always(
        string status, bool gap)
    {
        await using var db = sql.CreateContext();
        var byHand = await ArrangeAsync(db);
        var paused = await ArrangeAsync(db, cron: "0 0 * * * ?", enabled: false);
        var last = Now.AddMinutes(-20);
        var store = new CollectionStore(db, new TestClock(Now));
        foreach (var id in new[] { byHand, paused })
        {
            var run = await Run(store, id);
            await store.WriteCoverageAsync(run, id, [new TimeInterval(Now.AddDays(-60), last)], CancellationToken.None);
            await store.FinishRunAsync(run, status, 5, null, CancellationToken.None);
        }

        var rows = await store.ListSourceEntitiesAsync(CancellationToken.None);

        Assert.Equal(gap ? last : null, Single(rows, byHand).OldestGap);
        Assert.False(Single(rows, byHand).ScheduleOff);
        Assert.Equal((last, true), (Single(rows, paused).OldestGap, Single(rows, paused).ScheduleOff));
        Assert.Null(Single(rows, byHand).GapOverDays);
    }

    /// <summary>Health takes the same list: after somebody switched a schedule off it must not say that everything is collected.</summary>
    [Fact]
    public async Task What_is_not_read_as_points_stops_at_its_last_read_when_the_schedule_is_switched_off()
    {
        await using var db = sql.CreateContext();
        var byHand = await ArrangeAsync(db, kind: SourceEntityKind.TemplateView);
        var paused = await ArrangeAsync(db, cron: "0 0 * * * ?", enabled: false, kind: SourceEntityKind.TemplateView);
        var store = new CollectionStore(db, new TestClock(Now));
        foreach (var id in new[] { byHand, paused })
        {
            await store.FinishRunAsync(await Run(store, id), "Succeeded", 5, null, CancellationToken.None);
        }

        var rows = await store.ListSourceEntitiesAsync(CancellationToken.None);

        Assert.Null(Single(rows, byHand).OldestGap);
        Assert.NotNull(Single(rows, paused).LastRun?.FinishedAt);
        Assert.Equal((Single(rows, paused).LastRun?.FinishedAt, true), (Single(rows, paused).OldestGap, Single(rows, paused).ScheduleOff));
    }

    [Fact]
    public async Task A_schedule_the_scheduler_refused_promises_reads_that_never_come()
    {
        await using var db = sql.CreateContext();
        var id = await ArrangeAsync(db, cron: "0 0 * * * ?");
        (await db.CollectionSchedules.SingleAsync(s => s.SourceEntityId == id)).MarkInvalid("refused", Now);
        await db.SaveChangesAsync();
        var last = Now.AddMinutes(-20);
        var store = new CollectionStore(db, new TestClock(Now));
        var run = await Run(store, id);
        await store.WriteCoverageAsync(run, id, [new TimeInterval(Now.AddDays(-60), last)], CancellationToken.None);
        await store.FinishRunAsync(run, "Succeeded", 5, null, CancellationToken.None);

        Assert.Equal(last, Single(await store.ListSourceEntitiesAsync(CancellationToken.None), id).OldestGap);
    }

    [Fact]
    public async Task A_stopped_deletion_of_events_is_told_apart_from_a_gap_in_the_reading()
    {
        await using var db = sql.CreateContext();
        var id = await ArrangeAsync(db, kind: SourceEntityKind.EventTemplate);
        var store = new CollectionStore(db, new TestClock(Now));
        var run = await Run(store, id);
        await store.FinishRunAsync(run, "Succeeded", 5, null, CancellationToken.None);
        var at = Now.AddHours(-2);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.CollectionCoverage (SourceEntityId, CoveredFrom, CoveredTo, CollectionRunId, Status, Details)
            VALUES ({id}, {at}, {at}, {run}, {CollectionCoverage.SourceDataRefused}, {"coverageEvents.eventRemovalLimit"});
            """);

        var row = Single(await store.ListSourceEntitiesAsync(CancellationToken.None), id);

        Assert.Equal((at, true, (int?)null), (row.OldestGap, row.RemovalBlocked, row.GapOverDays));
    }

    [Fact]
    public async Task A_hole_before_the_last_read_is_a_gap_without_a_schedule_too()
    {
        await using var db = sql.CreateContext();
        var id = await ArrangeAsync(db);
        var store = new CollectionStore(db, new TestClock(Now));
        var run = await Run(store, id);
        await store.WriteCoverageAsync(
            run, id,
            [new TimeInterval(Now.AddDays(-60), Now.AddDays(-2)), new TimeInterval(Now.AddDays(-1), Now.AddMinutes(-20))], CancellationToken.None);
        await store.FinishRunAsync(run, "Succeeded", 5, null, CancellationToken.None);

        var row = Single(await store.ListSourceEntitiesAsync(CancellationToken.None), id);

        Assert.Equal((Now.AddDays(-2), false), (row.OldestGap, row.RemovalBlocked));
    }

    [Fact]
    public async Task A_hole_before_the_last_read_is_a_gap_on_any_schedule()
    {
        await using var db = sql.CreateContext();
        var id = await ArrangeAsync(db, cron: "0 0 * * * ?");
        var store = new CollectionStore(db, new TestClock(Now));
        await store.WriteCoverageAsync(
            await Run(store, id), id,
            [new TimeInterval(Now.AddDays(-60), Now.AddDays(-2)), new TimeInterval(Now.AddDays(-1), Now.AddMinutes(-20))], CancellationToken.None);

        Assert.Equal(Now.AddDays(-2), Single(await store.ListSourceEntitiesAsync(CancellationToken.None), id).OldestGap);
    }

    [Fact]
    public async Task A_gap_older_than_the_look_back_says_so_and_what_is_not_read_as_points_has_none()
    {
        await using var db = sql.CreateContext();
        var points = await ArrangeAsync(db);
        var view = await ArrangeAsync(db, kind: SourceEntityKind.TemplateView);
        var never = await ArrangeAsync(db);
        var store = new CollectionStore(db, new TestClock(Now));
        await store.FinishRunAsync(await Run(store, points), "Failed", 0, "reason", CancellationToken.None);
        await store.FinishRunAsync(await Run(store, view), "Failed", 0, "reason", CancellationToken.None);

        var rows = await store.ListSourceEntitiesAsync(CancellationToken.None);

        Assert.Equal(Now.AddDays(-45), Single(rows, points).OldestGap);
        Assert.Equal(45, Single(rows, points).GapOverDays);
        Assert.Null(Single(rows, view).OldestGap);
        Assert.Null(Single(rows, view).GapOverDays);

        // Never read is a state of its own, not a gap as well.
        Assert.Null(Single(rows, never).LastRun);
        Assert.Null(Single(rows, never).OldestGap);
        Assert.Null(Single(rows, never).GapOverDays);
    }

    [Fact]
    [Trait("Finding", "F359")]
    [Trait("Finding", "F369")]
    public async Task A_stream_that_was_read_is_told_from_one_whose_last_try_failed()
    {
        await using var db = sql.CreateContext();
        var read = await ArrangeAsync(db, kind: SourceEntityKind.TemplateView);
        var refused = await ArrangeAsync(db, kind: SourceEntityKind.TemplateView);
        var later = await ArrangeAsync(db, kind: SourceEntityKind.TemplateView);
        var untouched = await ArrangeAsync(db, kind: SourceEntityKind.TemplateView);
        var succeeded = new CalcSubjectSyncState(await AddCalculationAsync(db, $"C{Guid.NewGuid():N}"[..12], read, null));
        succeeded.Succeeded("range", null, false, 1, 0, 0, 0, 0, null, Now);
        var failed = new CalcSubjectSyncState(await AddCalculationAsync(db, $"C{Guid.NewGuid():N}"[..12], refused, null));
        failed.Failed("reason", Now);
        // Read once, then a try that failed: the state keeps the time of the try alone.
        var both = new CalcSubjectSyncState(await AddCalculationAsync(db, $"C{Guid.NewGuid():N}"[..12], later, null));
        both.Succeeded("range", null, false, 1, 0, 0, 0, 0, null, Now.AddHours(-5));
        both.Failed("reason", Now.AddHours(-1));
        db.CalcSubjectSyncStates.AddRange(succeeded, failed, both);
        await db.SaveChangesAsync();

        var rows = await new CollectionStore(db, new TestClock(Now)).ListSourceEntitiesAsync(CancellationToken.None);

        (DateTime? At, bool Failed) Of(int id) => (Single(rows, id).ReadElsewhereAt, Single(rows, id).ReadElsewhereFailed);
        Assert.Equal((Now, false), Of(read));
        Assert.Equal((Now, true), Of(refused));
        Assert.Equal((Now.AddHours(-1), true), Of(later));
        Assert.Equal((null, false), Of(untouched));
    }

    [Fact]
    public async Task Targets_name_the_calculation_with_its_methodology_and_the_registry()
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var calculated = await ArrangeAsync(db);
        var registered = await ArrangeAsync(db);
        var nothing = await ArrangeAsync(db);
        var methodology = new Methodology(EcrCode.Create($"M{tag}"), Name("method"));
        var registry = new RegistryDef(EcrCode.Create($"R{tag}"), Name("Stacks"), isTemporal: false);
        db.AddRange(methodology, registry);
        await db.SaveChangesAsync();
        var calculation = await AddCalculationAsync(db, $"C{tag}", calculated, methodology.Id);
        (await db.SourceEntities.SingleAsync(e => e.Id == registered)).BindRegistry(registry.Id);
        await db.SaveChangesAsync();

        var targets = await new CollectionStore(db, new TestClock(Now)).ListSourceEntityTargetsAsync(CancellationToken.None);

        Assert.Equal(
            new SourceEntityTarget(SourceEntityTargetKind.Calculation, calculation, $"C{tag}", null, methodology.Id, $"M{tag}"), targets[calculated]);
        var target = targets[registered];
        Assert.Equal(SourceEntityTargetKind.Registry, target.Kind);
        Assert.Equal((registry.Id, $"R{tag}", "Stacks"), (target.Id!.Value, target.Code, target.NameL10n!.Values["en"]));
        Assert.False(targets.ContainsKey(nothing));
    }

    [Fact]
    public async Task The_list_takes_as_many_commands_for_ten_connections_as_for_one()
    {
        var counter = new CommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var store = new CollectionStore(db, new TestClock(Now));

        async Task<int> OpenAsync()
        {
            counter.Take();
            await store.ListSourceEntitiesAsync(CancellationToken.None);
            await store.ListSourceEntityTargetsAsync(CancellationToken.None);
            return counter.Take();
        }

        async Task AddAsync()
        {
            var id = await ArrangeAsync(db, cron: "0 0 * * * ?");
            await store.FinishRunAsync(await Run(store, id), "Failed", 0, "reason", CancellationToken.None);
            await AddCalculationAsync(db, $"C{Guid.NewGuid():N}"[..12], id, null);
        }

        await AddAsync();
        var one = await OpenAsync();
        for (var i = 0; i < 9; i++)
        {
            await AddAsync();
        }

        Assert.InRange(one, 1, 9);
        Assert.Equal(one, await OpenAsync());
    }

    private static Task<long> Run(CollectionStore store, int entityId)
        => store.StartRunAsync(entityId, Now.AddHours(-1), Now, false, null, CancellationToken.None);

    private static SourceEntityStatus Single(IReadOnlyList<SourceEntityStatus> rows, int id) => Assert.Single(rows, s => s.Id == id);

    private static LocalizedText Name(string en) => new(new Dictionary<string, string> { ["en"] = en });

    private static async Task<int> AddCalculationAsync(EcrDbContext db, string code, int entityId, int? methodologyId)
    {
        var dataSourceId = await db.SourceEntities.Where(e => e.Id == entityId).Select(e => e.DataSourceId).SingleAsync();
        var calculation = new CalcSubject(
            code, code, dataSourceId, string.Empty, "EventId", "StartTime", methodologyId, CalcSubjectGrain.Event,
            stream: new CalcSubjectStreamSettings(entityId, "EventId", null, null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null));
        db.CalcSubjects.Add(calculation);
        await db.SaveChangesAsync();
        return calculation.Id;
    }

    private static async Task<int> ArrangeAsync(
        EcrDbContext db, string? cron = null, bool enabled = true, SourceEntityKind kind = SourceEntityKind.Element)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var dataSource = new DataSource(EcrCode.Create($"Src{tag}"), Name("F294"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync();

        var entity = new SourceEntity(dataSource.Id, $"F294{tag}", RegistrySourceKind.External, kind: kind);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        if (cron is not null)
        {
            var schedule = new CollectionSchedule(entity.Id, cron);
            if (!enabled)
            {
                schedule.Disable();
            }

            db.CollectionSchedules.Add(schedule);
            await db.SaveChangesAsync();
        }

        return entity.Id;
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int count;

        public int Take() => Interlocked.Exchange(ref count, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return ValueTask.FromResult(result);
        }
    }
}

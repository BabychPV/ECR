// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeSharedValueNewestMonthTests.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Ports;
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
/// A value without a month is ONE cell for the whole year sheet, and every open month folds its own points into it. The number of
/// the newest open month that has data stays there, whatever order the jobs of the months run in.
/// </summary>
/// <remarks>
/// Mutation: drop the call of <c>LeaveSharedToNewestMonthAsync</c>: the last job of the order wins and the year sheet cases go red.
/// </remarks>
[Collection("SqlServer")]
public sealed class MaterializeSharedValueNewestMonthTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 4, 15, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("202601,202602", 20)]
    [InlineData("202602,202601", 20)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_newest_month_with_data_stays_in_any_order(string order, int expected)
    {
        await using var stand = await ArrangeAsync(yearSheet: true);
        await PointsAsync(stand, (1, 10m), (2, 20m));

        Assert.Equal(expected, (await RunAsync(stand, order)).Value);
    }

    /// <summary>An open month that brought nothing does not keep the older number out.</summary>
    [Theory]
    [InlineData("202601,202602,202603")]
    [InlineData("202603,202602,202601")]
    [InlineData("202602,202603,202601")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_newer_month_without_data_leaves_the_older_number(string order)
    {
        await using var stand = await ArrangeAsync(yearSheet: true);
        await PointsAsync(stand, (1, 10m), (2, 20m));

        Assert.Equal(20m, (await RunAsync(stand, order)).Value);
    }

    /// <summary>Points of the newer month that the source has removed are not data: its job must not clear the older number.</summary>
    [Theory]
    [InlineData("202601,202602")]
    [InlineData("202602,202601")]
    [InlineData("202602")] // only the month that lost its points is asked: it puts the number of the next month with data itself
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_newer_month_whose_points_were_removed_leaves_the_older_number(string order)
    {
        await using var stand = await ArrangeAsync(yearSheet: true);
        await PointsAsync(stand, (1, 10m), (2, 20m));
        Assert.Equal(1, await new CollectionStore(stand.Db, new TestClock(Now)).DeleteMissingRawPointsAsync(
            stand.EntityId, stand.Field, At(2).AddDays(-5), At(2).AddDays(5), [], CancellationToken.None));

        Assert.Equal(10m, (await RunAsync(stand, order)).Value);
    }

    /// <summary>
    /// The number of a closed month stays when an older month is reopened; a month that has not started yet has shown nothing.
    /// </summary>
    [Theory]
    [InlineData(PeriodState.Closed, null)]
    [InlineData(PeriodState.Scheduled, 10)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_closed_newer_month_with_data_keeps_its_number(PeriodState state, int? expected)
    {
        await using var stand = await ArrangeAsync(yearSheet: true);
        await PointsAsync(stand, (1, 10m), (2, 20m));
        await stand.Db.Periods.Where(p => p.ProjectId == stand.Chain.ProjectId && p.PeriodKeyValue == 202602)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, state));

        Assert.Equal(expected, (await RunAsync(stand, "202601")).Value);
    }

    /// <summary>Nothing forbids two mappings on one cell: the one with the higher number wins, always, and the journal names both.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Two_mappings_on_one_cell_write_one_value_and_are_named(bool yearSheet)
    {
        await using var stand = await ArrangeAsync(yearSheet);
        await PointsAsync(stand, (1, 10m));
        var first = await stand.Db.EntityFieldMaps.AsNoTracking().SingleAsync(m => m.SourceEntityId == stand.EntityId);
        var second = EntityFieldMap.ToColumn(stand.EntityId, $"Second_{stand.Field}", first.TargetColumnDefId!.Value);
        second.SetMaterialization(first.TargetRowKey!, AggregationKind.Sum);
        var other = EntityFieldMap.ToColumn(stand.EntityId, $"Other_{stand.Field}", first.TargetColumnDefId.Value);
        other.SetMaterialization("OTHER-ROW", AggregationKind.Sum);
        stand.Db.EntityFieldMaps.AddRange(second, other);
        await stand.Db.SaveChangesAsync();
        var store = new CollectionStore(stand.Db, new TestClock(Now));
        var run = await store.StartRunAsync(stand.EntityId, At(1).AddDays(-5), At(4), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(
            run, stand.EntityId,
            [
                new SourceDataPoint(second.SourceField, At(1), 77m, null, null, "Good"),
                new SourceDataPoint(other.SourceField, At(1), 5m, null, null, "Good"),
            ],
            CancellationToken.None);

        var result = await RunAsync(stand, "202601");

        Assert.Equal([5m, 77m], result.Written.Select(w => w.Value).Order());
        var named = Assert.Single(result.Events, e => e.Details!.Contains(CoverageDetails.DoubleMappingKey, StringComparison.Ordinal));
        Assert.True(JobProgressMessageCodec.TryDecode(named.Details, out var envelope));
        var column = await stand.Db.ColumnDefs.Where(c => c.Id == first.TargetColumnDefId).Select(c => c.Code).SingleAsync();
        Assert.Equal($"{first.TargetRowKey}:{column}", envelope.Params!["cell"]);
        Assert.Equal($"{stand.Field} (№{first.Id}), {second.SourceField} (№{second.Id})", envelope.Params["mappings"]);
        Assert.Equal($"{second.SourceField} (№{second.Id})", envelope.Params["used"]);
    }

    /// <summary>
    /// One job writes a table of all documents. The newer month has data, but only one of the documents has that month: it leaves
    /// the value to it, the other one gets the number of the older month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_document_without_the_newer_month_gets_the_number_of_the_older_one()
    {
        await using var stand = await ArrangeAsync(yearSheet: true);
        await PointsAsync(stand, (1, 10m), (2, 20m));
        var second = await SecondDocumentAsync(stand);

        var tableDefId = await stand.Db.TableInstances.AsNoTracking()
            .Where(i => i.Id == stand.Chain.TableInstanceId).Select(i => i.TableDefId).SingleAsync();
        var written = new List<(long Instance, decimal? Value)>();
        var patcher = Substitute.For<ICellPatcher>();
        patcher.ApplyIntegrationBatchAsync(Arg.Any<IReadOnlyList<IntegrationInstanceWrite>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var items = (IReadOnlyList<IntegrationInstanceWrite>)call[0];
                written.AddRange(items.SelectMany(i => i.Cells.Select(c => (i.TableInstanceId, c.Value))));
                return (IReadOnlyList<IntegrationBatchOutcome>)[.. items.Select(i => new IntegrationBatchOutcome(new IntegrationWriteResult(i.Cells.Count, []), null))];
            });
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var job = new MaterializeCollectedDataJob(
            db, patcher, Substitute.For<ICoverageJournal>(),
            new IntegrationActor(db, new Ecr.Application.Common.JobActorScope()),
            recalculation: null, clock: new TestClock(Now));
        await job.ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId, 202601,
                new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc),
                TableDefId: tableDefId),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);

        Assert.Equal([(second, 10m)], written);
    }

    /// <summary>A document of the same project that has January only.</summary>
    private async Task<long> SecondDocumentAsync(Stand stand)
    {
        var first = await stand.Db.Documents.AsNoTracking().SingleAsync(d => d.Id == stand.Chain.DocumentId);
        var document = new Document(first.ProjectId, $"{first.BusinessKey}-2", first.CreatedByUserId, first.CreatedAt, first.TemplateId);
        stand.Db.Documents.Add(document);
        await stand.Db.SaveChangesAsync();
        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        await stand.Db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT PeriodKey, {instance}, {document.Id}, TableDefId, CreatedAt, ModifiedAt
              FROM doc.TableInstance WHERE PeriodKey = 202601 AND Id = {stand.Chain.TableInstanceId}
            """);
        return instance;
    }

    /// <summary>A sheet with a copy per month has no shared values: every month writes its own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_month_sheet_keeps_a_number_per_month()
    {
        await using var stand = await ArrangeAsync(yearSheet: false);
        await PointsAsync(stand, (1, 10m), (2, 20m));

        var run = await RunAsync(stand, "202602,202601");

        Assert.Equal([(202602, 20m), (202601, 10m)], run.Written);
    }

    /// <summary>The older month asks which month is newest with the same number of commands for one mapping and for many.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Without_newer_data_the_question_is_two_commands_whatever_the_number_of_mappings()
    {
        await using var stand = await ArrangeAsync(yearSheet: true);
        await PointsAsync(stand, (1, 10m));
        var year = (await RunAsync(stand, "202601")).Commands;
        await stand.Db.TemplateVersions.Where(v => v.Id == stand.VersionId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.PerMonthCopies));
        var month = (await RunAsync(stand, "202601")).Commands;

        Assert.InRange(year - month, 0, 2);
    }

    /// <summary>
    /// The shared number waits for the return of an approved month, and January has no data. It goes on waiting while another month of
    /// the year has data for it, and is settled when the source has none in the whole year.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task A_shared_number_waits_while_any_month_of_the_year_has_data(bool data)
    {
        await using var stand = await ArrangeAsync(yearSheet: true);
        if (data)
        {
            await PointsAsync(stand, (2, 20m));
        }

        var chain = stand.Chain;
        await stand.Db.Database.ExecuteSqlAsync($"""
            INSERT ext.WaitingCellValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value, Reason,
                                         BlockersJson, BlockersHash, SourceEntityId, MapId, Since, LastSeenAt)
            SELECT 202601, {chain.TableInstanceId}, m.TargetRowKey, m.TargetColumnDefId, 1, {chain.DocumentId}, {chain.TableDefId}, N'20', 1,
                   N'[]', CAST(HASHBYTES('SHA2_256', N'[]') AS binary(32)), m.SourceEntityId, m.Id, '2026-04-01', '2026-04-01'
              FROM ext.EntityFieldMap AS m WHERE m.SourceEntityId = {stand.EntityId}
            """);

        _ = await RunAsync(stand, "202601");
        Assert.Equal(data ? 1 : 0, await stand.Db.WaitingCellValues.CountAsync(w => w.DocumentId == chain.DocumentId));
    }

    /// <summary>
    /// One job writes the table of all documents: a cell without data any more stops waiting in each of them, and a conflict in several
    /// documents brings the same job for the table once, not for one document.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-held-back-values")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_job_for_a_table_settles_and_comes_again_for_every_document(bool conflict)
    {
        await using var stand = await ArrangeAsync(yearSheet: false);
        var chain = stand.Chain;
        _ = await SecondDocumentAsync(stand);
        if (conflict)
        {
            await PointsAsync(stand, (1, 10m));
        }

        await stand.Db.Database.ExecuteSqlAsync($"""
            INSERT ext.WaitingCellValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value, Reason,
                                         BlockersJson, BlockersHash, SourceEntityId, MapId, Since, LastSeenAt)
            SELECT i.PeriodKey, i.Id, m.TargetRowKey, m.TargetColumnDefId, 1, i.DocumentId, i.TableDefId, N'20', 1,
                   N'[]', CAST(HASHBYTES('SHA2_256', N'[]') AS binary(32)), m.SourceEntityId, m.Id, '2026-04-01', '2026-04-01'
              FROM ext.EntityFieldMap AS m
              JOIN doc.TableInstance AS i ON i.TableDefId = {chain.TableDefId} AND i.PeriodKey = 202601
             WHERE m.SourceEntityId = {stand.EntityId}
            """);
        var before = await stand.Db.WaitingCellValues.CountAsync(w => w.SourceEntityId == stand.EntityId);
        Assert.True(before >= 2, $"{before} waiting");

        var patcher = Substitute.For<ICellPatcher>();
        patcher.ApplyIntegrationBatchAsync(Arg.Any<IReadOnlyList<IntegrationInstanceWrite>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<IntegrationBatchOutcome>)[.. ((IReadOnlyList<IntegrationInstanceWrite>)call[0])
                .Select(_ => new IntegrationBatchOutcome(new IntegrationWriteResult(0, [], WriteConflicts: ["ROW:C"]), null))]);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var job = new MaterializeCollectedDataJob(
            db, patcher, Substitute.For<ICoverageJournal>(), new IntegrationActor(db, new Ecr.Application.Common.JobActorScope()),
            recalculation: null, clock: new TestClock(Now),
            waiting: new WaitingValueRecorder(
                new WaitingValueStore(db), Substitute.For<ISheetEditGate>(), new UnitOfWork(db), new TestClock(Now)),
            jobs: jobs);
        await job.ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, chain.ProjectId, chain.DocumentId, chain.TableInstanceId, 202601,
                new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc),
                TableDefId: chain.TableDefId),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);

        Assert.Equal(conflict ? before : 0, await stand.Db.WaitingCellValues.CountAsync(w => w.SourceEntityId == stand.EntityId));
        await jobs.Received(conflict ? 1 : 0).EnqueueCoalescedDelayedAsync<IMaterializeCollectedDataJob>(
            Arg.Is<string>(k => k.Contains($"-t{chain.TableDefId}-", StringComparison.Ordinal)),
            Arg.Is<object?>(p => p is MaterializeTask && ((MaterializeTask)p).TableDefId == chain.TableDefId),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        Assert.Equal(conflict ? 1 : 0, jobs.ReceivedCalls().Count());
    }

    private static DateTime At(int month) => new(2026, month, 10, 0, 0, 0, DateTimeKind.Utc);

    private static async Task PointsAsync(Stand stand, params (int Month, decimal Value)[] values)
    {
        var store = new CollectionStore(stand.Db, new TestClock(Now));
        var run = await store.StartRunAsync(stand.EntityId, At(1).AddDays(-5), At(4), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(
            run, stand.EntityId, [.. values.Select(v => new SourceDataPoint(stand.Field, At(v.Month), v.Value, null, null, "Good"))],
            CancellationToken.None);
    }

    /// <summary>
    /// The row of a mapped cell was changed at every attempt of the write: the same job comes again later. Without that a refresh a person asked
    /// for ended well and the number did not come; an ordinary collection brings only the months of its own window.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-refresh-button-and-hold")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_mapped_cell_changed_at_every_attempt_is_written_by_a_later_job(bool conflict)
    {
        await using var stand = await ArrangeAsync(yearSheet: false);
        await PointsAsync(stand, (1, 10m));
        var patcher = Substitute.For<ICellPatcher>();
        patcher
            .ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns(conflict ? new IntegrationWriteResult(0, [], WriteConflicts: ["ROW:C"]) : new IntegrationWriteResult(1, []));
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var services = new ServiceCollection();
        services.AddSingleton(jobs);
        await using var provider = services.BuildServiceProvider();
        var job = ActivatorUtilities.CreateInstance<MaterializeCollectedDataJob>(
            provider, db, patcher, Substitute.For<ICoverageJournal>(), new IntegrationActor(db, new Ecr.Application.Common.JobActorScope()),
            new TestClock(Now));
        var task = new MaterializeTask(
            stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Instances[202601], 202601,
            new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc));
        await job.ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None);

        _ = await patcher.Received(1).ApplyIntegrationAsync(
            Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>());
        await jobs.Received(conflict ? 1 : 0).EnqueueCoalescedDelayedAsync<IMaterializeCollectedDataJob>(
            Arg.Any<string>(), Arg.Is<object?>(p => p is MaterializeTask && ((MaterializeTask)p).TableInstanceId == task.TableInstanceId), Arg.Is<TimeSpan>(d => d > TimeSpan.Zero), Arg.Any<CancellationToken>(),
            Arg.Any<int?>());
    }

    /// <summary>Runs the jobs of the months one after another; the last value written into the cell is the one that stays.</summary>
    private async Task<(decimal? Value, List<(int Month, decimal? Value)> Written, int Commands, List<CoverageEvent> Events)> RunAsync(Stand stand, string order)
    {
        var written = new List<(int Month, decimal? Value)>();
        var patcher = Substitute.For<ICellPatcher>();
        patcher
            .ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var cells = (IReadOnlyList<IntegrationCellValue>)call[3];
                written.AddRange(cells.Select(c => (((PeriodKey)call[2]).Value, c.Value)));
                return new IntegrationWriteResult(cells.Count, []);
            });

        var events = new List<CoverageEvent>();
        var journal = Substitute.For<ICoverageJournal>();
        journal.RecordManyAsync(Arg.Do<IReadOnlyList<CoverageEvent>>(events.AddRange), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .AddInterceptors(counter)
            .Options);
        foreach (var month in order.Split(',').Select(int.Parse))
        {
            var job = new MaterializeCollectedDataJob(
                db, patcher, journal,
                new IntegrationActor(db, new Ecr.Application.Common.JobActorScope()),
                recalculation: null, clock: new TestClock(Now),
                waiting: new WaitingValueRecorder(
                    new WaitingValueStore(db), Substitute.For<ISheetEditGate>(), new UnitOfWork(db), new TestClock(Now)));
            await job.ExecuteAsync(
                new MaterializeTask(
                    stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Instances[month], month,
                    new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc)),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
        }

        return (written.Count == 0 ? null : written[^1].Value, written, counter.Tally.Snapshot().Total, events);
    }

    private async Task<Stand> ArrangeAsync(bool yearSheet)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        var february = await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202602));
        var march = await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202603));
        var db = builder.CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == chain.ProjectId).ToListAsync())
        {
            period.TransitionTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        var versionId = await db.SheetDefs.Where(s => s.Id == chain.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
        if (yearSheet)
        {
            await db.TemplateVersions.Where(v => v.Id == versionId)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        }

        var tag = Guid.NewGuid().ToString("N")[..8];
        var source = new DataSource(
            EcrCode.Create($"Src{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Newest month" }),
            ExternalTransport.PiSqlClient, "pi-sql.example", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"Ent{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == chain.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        var map = EntityFieldMap.ToColumn(entity.Id, $"Flow_{tag}", chain.ColumnDefIds[1]);
        map.SetMaterialization(rowKey, AggregationKind.Sum);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();

        return new Stand(db, chain, versionId, entity.Id, $"Flow_{tag}", new Dictionary<int, long>
        {
            [202601] = chain.TableInstanceId, [202602] = february.TableInstanceId, [202603] = march.TableInstanceId,
        });
    }

    private sealed record Stand(
        EcrDbContext Db, TestDocument Chain, int VersionId, int EntityId, string Field, Dictionary<int, long> Instances) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Db.RawDataPoints.Where(p => p.SourceEntityId == EntityId).ExecuteDeleteAsync();
            await Db.DisposeAsync();
        }
    }
}

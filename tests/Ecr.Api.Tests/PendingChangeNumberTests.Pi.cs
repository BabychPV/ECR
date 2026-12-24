using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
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

namespace Ecr.Api.Tests;

/// <summary>Values that come from a source: collected points, cell bindings, row windows, source events.</summary>
/// <remarks>
/// All of them write cells through the same patcher, which queues the formula recalculation in the transaction of the write; what is
/// queued after the commit is the recalculation of the document (<see cref="IRecalculationJob"/>), by a call of each job of its own.
/// </remarks>
public sealed partial class PendingChangeNumberTests
{
    /// <summary>31 days of the site (+05:00) in UTC.</summary>
    private static readonly DateTime JanuaryFrom = new(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(Middle.Formula)]
    [InlineData(Middle.Methodology)]
    [InlineData(Middle.MethodologyOfHeavyDocument)]
    public async Task Collected_points(Middle kind)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 2);
        await using var db = Context();
        var (row, column) = await FirstCellAsync(db, doc, doc.ColumnDefIds[1]);
        var entity = await SourceEntityAsync(db);
        var map = EntityFieldMap.ToColumn(entity.Id, "Value", doc.ColumnDefIds[1]);
        map.SetMaterialization(row, AggregationKind.Sum);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();
        await PointsAsync(db, entity.Id, "Value", JanuaryFrom.AddDays(10), [3m, 4m]);
        var w = await FinishAsync(doc, kind, t => $"{t}.[{row}].[{column}]", $"row.{column}", 5m);

        await AssertApprovedNumberAsync(
            w, typeof(IRecalculationJob), app => RunJobAsync<IMaterializeCollectedDataJob>(app, January31(entity.Id, doc)), 7m);
    }

    [Theory]
    [InlineData(Middle.Formula)]
    [InlineData(Middle.Methodology)]
    [InlineData(Middle.MethodologyOfHeavyDocument)]
    public async Task Cell_bindings(Middle kind)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 2, monthColumns: 12);
        await using var db = Context();
        var target = doc.MonthColumnDefIds[0];
        var (row, column) = await FirstCellAsync(db, doc, target);
        var entity = await SourceEntityAsync(db);
        var map = EntityFieldMap.ToColumn(entity.Id, "Flow", target);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();
        db.CellSourceBindings.Add(CellSourceBinding.Create(
            map.Id, doc.TableDefId, target, row, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth, allowManualOverride: true,
            await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(), Before));
        await db.SaveChangesAsync();
        await PointsAsync(db, entity.Id, "Flow", JanuaryFrom, Enumerable.Repeat(1m, 24 * 31));
        var w = await FinishAsync(doc, kind, t => $"{t}.[{row}].[{column}]", $"row.{column}", 5m);

        await AssertApprovedNumberAsync(
            w, typeof(IRecalculationJob), app => RunJobAsync<IMaterializeCollectedDataJob>(app, January31(entity.Id, doc)), 744m);
    }

    [Theory]
    [InlineData(Middle.Formula)]
    [InlineData(Middle.Methodology)]
    [InlineData(Middle.MethodologyOfHeavyDocument)]
    public async Task Row_windows(Middle kind)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic);
        await using var db = Context();
        var (start, end) = await DateColumnsAsync(db, doc);
        var volume = await db.ColumnDefs.SingleAsync(c => c.Id == doc.ColumnDefIds[1]);
        var entity = await SourceEntityAsync(db);
        var unit = await db.Units.AsNoTracking().Where(u => u.Code == "Sm3").Select(u => u.Id).SingleAsync();
        var map = RowWindowMap.Create(volume, start, end, null, RowWindowSummaryKind.Total, isStep: false, unit);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();
        map.AddSource(null, entity.Id, "tag.total", await db.Units.AsNoTracking().Where(u => u.Code == "Sm3_per_h").Select(u => u.Id).SingleAsync());

        // Two rows with a window; the first one has a number already.
        var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None);
        for (var i = 0; i < 2; i++)
        {
            db.TableRows.Add(new TableRow(January, first + i, doc.TableInstanceId, RowKey.Create($"W{i + 1}"), i + 1, Before));
            db.CellValues.Add(Date(first + i, start.Id, new DateTime(2026, 1, 20, 14 + i, 0, 0)));
            db.CellValues.Add(Date(first + i, end.Id, new DateTime(2026, 1, 20, 14 + i, 30, 0)));
        }

        db.CellValues.Add(new CellValue(new CellAddress(January, first, volume.Id), doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
        await db.SaveChangesAsync();
        var w = await FinishAsync(doc, kind, Sum(volume.Code), $"row.{volume.Code}", 5m);
        await SetActiveAsync(db, entity.Id, true);
        try
        {
            await AssertApprovedNumberAsync(
                w, typeof(IRecalculationJob),
                app => RunWithSourceAsync<RowWindowFetchJob>(
                    app, new FakeSource { Window = new WindowResult(28_800m, null, 4, 100m, WindowComputedBy.Local, [], null) },
                    new RowWindowFetchRequest(doc.TableInstanceId, PeriodKeyValue)),
                16m);
        }
        finally
        {
            await SetActiveAsync(db, entity.Id, false);
        }

        CellValue Date(long row, int column, DateTime value)
            => new(new CellAddress(January, row, column), doc.TableDefId, new CellValueData { ValueDate = value });
    }

    /// <remarks>
    /// The recalculation after a removal is queued in the transaction of the removal: a queue that fails takes the removal back, the
    /// rows stay (12), and the next synchronization removes them.
    /// </remarks>
    [Theory]
    [InlineData(Middle.Formula, false)]
    [InlineData(Middle.Methodology, false)]
    [InlineData(Middle.MethodologyOfHeavyDocument, false)]
    [InlineData(Middle.Formula, true)]
    [InlineData(Middle.Methodology, true)]
    [InlineData(Middle.MethodologyOfHeavyDocument, true)]
    public async Task Source_events(Middle kind, bool removed)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic);
        await using var db = Context();
        var (start, end) = await DateColumnsAsync(db, doc);
        var entity = await SourceEntityAsync(db);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId).ToDictionaryAsync(c => c.Id);
        var volume = columns[doc.ColumnDefIds[1]].Code;
        db.SourceEventMaps.Add(SourceEventMap.Create(
            entity.Id, doc.DocumentId, await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId),
            [
                new(columns[start.Id], SourceEventMap.StartAttribute),
                new(columns[end.Id], SourceEventMap.EndAttribute),
                new(columns[doc.ColumnDefIds[0]], SourceEventMap.NameAttribute),
                new(columns[doc.ColumnDefIds[1]], "Volume"),
            ],
            SourceEventVolumeMode.EventAttribute));
        await db.SaveChangesAsync();
        var w = await FinishAsync(doc, kind, Sum(volume), $"row.{volume}", 0m);
        await SetActiveAsync(db, entity.Id, true);
        try
        {
            SourceEvent[] all = [Event("E1", 9, 3m), Event("E2", 11, 4m), Event("E3", 13, 5m)];
            var request = new SourceEventSyncRequest(
                entity.Id, new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 2, 5, 9, 0, 0, DateTimeKind.Utc), false, null);
            if (removed)
            {
                using var app = WorkingHost(Middle.Methodology);
                using var client = app.CreateClient();
                await RunWithSourceAsync<SourceEventSyncJob>(app, new FakeSource { Events = all }, request);
                await SettledAsync(db);
                await RecalculateAsync(app, w);
                await SettledAsync(db);
                Assert.Equal(12m, await NumberAsync(db, w));
            }

            await AssertApprovedNumberAsync(
                w, typeof(IRecalculationJob),
                app => RunWithSourceAsync<SourceEventSyncJob>(app, new FakeSource { Events = removed ? all[1..] : all }, request),
                12m, submitAfter: true);
            Assert.Equal(3, await db.TableRows.CountAsync(
                r => r.PeriodKeyValue == PeriodKeyValue && r.TableInstanceId == doc.TableInstanceId && !r.IsDeleted));
        }
        finally
        {
            await SetActiveAsync(db, entity.Id, false);
        }

        SourceEvent Event(string id, int hour, decimal value)
        {
            var at = new DateTime(2026, 1, 28, hour, 0, 0, DateTimeKind.Utc);
            return new SourceEvent(
                id, entity.Code, "Event " + id, at, at.AddMinutes(30), at.AddMinutes(30), null, null,
                [new SourceEventAttribute("Volume", SourceEventAttributeScope.Event, value, null, null)]);
        }
    }

    /// <summary>
    /// Nothing fails: the synchronization itself queues one recalculation of the month, although it writes several events, and leaves
    /// nothing for later. The same events once more change no value: nothing is stored and nothing is queued.
    /// </summary>
    [Fact]
    public async Task One_synchronization_queues_one_recalculation_and_the_same_values_none()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 0, rowMode: TableRowMode.Dynamic);
        await using var db = Context();
        var (start, end) = await DateColumnsAsync(db, doc);
        var entity = await SourceEntityAsync(db);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId).ToDictionaryAsync(c => c.Id);
        db.SourceEventMaps.Add(SourceEventMap.Create(
            entity.Id, doc.DocumentId, await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId),
            [
                new(columns[start.Id], SourceEventMap.StartAttribute),
                new(columns[end.Id], SourceEventMap.EndAttribute),
                new(columns[doc.ColumnDefIds[0]], SourceEventMap.NameAttribute),
                new(columns[doc.ColumnDefIds[1]], "Volume"),
            ],
            SourceEventVolumeMode.EventAttribute));
        await db.SaveChangesAsync();
        await FinishAsync(doc, Middle.Methodology, Sum(columns[doc.ColumnDefIds[1]].Code), $"row.{columns[doc.ColumnDefIds[1]].Code}", 0m);
        await SetActiveAsync(db, entity.Id, true);
        try
        {
            var from = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
            var request = new SourceEventSyncRequest(entity.Id, from, new DateTime(2026, 2, 5, 9, 0, 0, DateTimeKind.Utc), false, null);
            SourceEvent[] events =
            [
                .. Enumerable.Range(1, 3).Select(n => new SourceEvent(
                    $"E{n}", entity.Code, $"Event {n}", from.AddHours(n), from.AddHours(n).AddMinutes(30), from.AddHours(n).AddMinutes(30), null, null,
                    [new SourceEventAttribute("Volume", SourceEventAttributeScope.Event, (decimal)n, null, null)])),
            ];
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await RunWithSourceAsync<SourceEventSyncJob>(app, new FakeSource { Events = events }, request);

            var first = await JobsOfAsync(db, doc);
            output.WriteLine(string.Join("; ", first));
            Assert.Single(first, k => k.StartsWith("IRecalculationJob~", StringComparison.Ordinal));
            Assert.DoesNotContain(first, k => k.Contains("ProjectMonths", StringComparison.Ordinal));
            Assert.Equal(0, await db.RecalcOutbox.CountAsync(i => i.DispatchedAt == null));
            var stored = await db.RecalcOutbox.CountAsync();

            await RunWithSourceAsync<SourceEventSyncJob>(app, new FakeSource { Events = events }, request);

            Assert.Equal(stored, await db.RecalcOutbox.CountAsync());
            Assert.Equal(first, await JobsOfAsync(db, doc));
        }
        finally
        {
            await SetActiveAsync(db, entity.Id, false);
        }

        using var working = WorkingHost(Middle.Methodology);
        using var client = working.CreateClient();
        await SettledAsync(db);
    }

    private static Func<string, string> Sum(string column) => t => $"SUM({t}.[WHERE [{column}] >= 0].[{column}])";

    private static MaterializeTask January31(int entityId, TestDocument doc)
        => new(entityId, doc.ProjectId, doc.DocumentId, doc.TableInstanceId, PeriodKeyValue, JanuaryFrom, JanuaryFrom.AddDays(31));

    /// <summary>Key of the first row and code of the column; the cell holds 5.</summary>
    private static async Task<(string Row, string Column)> FirstCellAsync(EcrDbContext db, TestDocument doc, int columnId)
    {
        db.CellValues.Add(new CellValue(
            new CellAddress(January, doc.RowIds[0], columnId), doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
        await db.SaveChangesAsync();
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == PeriodKeyValue && r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        return (row, await ColumnCodeAsync(db, columnId));
    }

    private static async Task<(ColumnDef Start, ColumnDef End)> DateColumnsAsync(EcrDbContext db, TestDocument doc)
    {
        var start = new ColumnDef(doc.TableDefId, EcrCode.Create("D_START"), Name("Start"), 10, CellDataType.Date);
        var end = new ColumnDef(doc.TableDefId, EcrCode.Create("D_END"), Name("End"), 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync();
        return (start, end);
    }

    private static async Task<SourceEntity> SourceEntityAsync(EcrDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var source = new DataSource(EcrCode.Create($"PcnSrc{tag}"), Name("Source"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"PcnEnt{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private static Task<int> SetActiveAsync(EcrDbContext db, int entityId, bool active)
        => db.Database.ExecuteSqlAsync($"UPDATE ext.SourceEntity SET IsActive = {active} WHERE Id = {entityId}");

    /// <summary>Hourly points as the collection stores them.</summary>
    private static async Task PointsAsync(EcrDbContext db, int entityId, string field, DateTime from, IEnumerable<decimal> values)
    {
        var points = values.Select((v, i) => new SourceDataPoint(field, from.AddHours(i), v, null, null, "Good")).ToList();
        var store = new CollectionStore(db, new TestClock(DateTime.UtcNow));
        var run = await store.StartRunAsync(entityId, from, from.AddHours(points.Count), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(run, entityId, points, CancellationToken.None);
    }

    /// <summary>The job from the container with a fake source; the month of the test is the present of the job.</summary>
    private static async Task RunWithSourceAsync<TJob>(EcrApiFactory app, FakeSource source, object payload)
        where TJob : IBackgroundJob
    {
        await using var scope = app.Services.CreateAsyncScope();
        await ActivatorUtilities
            .CreateInstance<TJob>(
                scope.ServiceProvider, new IExternalDataSource[] { source },
                (IClock)new TestClock(new DateTime(2026, 2, 5, 9, 0, 0, DateTimeKind.Utc)))
            .ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    private sealed class FakeSource : IExternalDataSource
    {
        public WindowResult? Window { get; init; }

        public IReadOnlyList<SourceEvent> Events { get; init; } = [];

        public ExternalTransport Transport => ExternalTransport.PiWebApi;

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<SourceEventResult> ReadEventsAsync(SourceEventQuery query, CancellationToken ct)
            => Task.FromResult(new SourceEventResult(Events, false, null));

        public Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct) => Task.FromResult(Window!);
    }
}

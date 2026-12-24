// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthCollection.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// B2 (знахідка 16): після переносу «з місяця X» збір із джерел у ЩЕ ВІДКРИТИЙ місяць до X пише в колонки СТАРОЇ версії
/// (екземпляр періоду лишився на ній), а в місяць ≥ X — нової; повторний прогін нічого не дублює.
/// </summary>
/// <remarks>
/// ⚠ Світ — як у <c>DocumentVersionMigrationTests.FromMonth.cs</c>: документ на v1 за 209909 і 209910 (обидва Open),
/// відображення збору заведене ДО переносу на колонку v1, перенос «з 209910» справжнім HTTP переписує його на колонку v2
/// (як у бойовому переносі). Далі — справжні задачі з контейнера застосунку: добір адресатів і заведення екземплярів
/// (<see cref="MaterializationScheduler"/>), матеріалізація, синк подій (джерело подій — підробка).
/// <para>
/// Мутаційні докази (локально): (1) прибрати гілку <c>foreign</c> у <c>MaterializationTargets.FindAsync</c> — задачі за
/// 209909 немає, червоніє матеріалізація; (2) у <c>MaterializeCollectedDataJob</c> не перекладати колонку
/// (<c>targets</c> = колонка мапінгу) — патчер відмовляє/не пише в 209909; (3) у <c>SourceEventSyncJob.SyncMapAsync</c>
/// лишити екземпляри лише таблиці мапінгу — подія вересня не має екземпляра, рядка EF-… у 209909 немає.
/// </para>
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private static readonly DateTime CollectionTo = new(2099, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2-16")]
    public async Task З_місяця_збір_у_відкритий_місяць_до_X_пише_в_колонку_старої_версії_а_від_X_нової()
        => await MaterializeAcrossFromMonthAsync(Target.AddsC4Only, renames: null).ConfigureAwait(true);

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2-16")]
    public async Task З_місяця_збір_у_перейменовану_колонку_до_X_знаходить_стару_колонку_родоводом()
    {
        var s = await MaterializeAcrossFromMonthAsync(Target.ColumnRenamed, ColumnOnlyRenames).ConfigureAwait(true);

        // Предмет: колонку перейменовано у v2 (C2 → C2X), шляхи різні — ціль знайдено лише родоводом перейменувань.
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var codes = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.Id == s.Doc.ColumnDefIds[1] || c.Id == s.TargetColumns["C2"])
            .Select(c => c.Code).ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, codes.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2-16")]
    public async Task З_місяця_подія_джерела_до_X_лягає_в_таблицю_старої_версії_а_від_X_нової_без_дублів()
    {
        var s = await ArrangeAsync(Target.KeepsMixedMode, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        var months = await AddMonthsAsync(s, 209910).ConfigureAwait(true);
        await OpenBothMonthsAsync(s).ConfigureAwait(true);

        var (mapId, fieldId) = await AddEventMapAsync(s.Doc.DocumentId, s.Doc.TableDefId, s.Doc.ColumnDefIds[1]).ConfigureAwait(true);
        int entityId;
        string entityCode;
        await using (var db0 = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            entityId = await db0.SourceEventMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(true);
            entityCode = await db0.SourceEntities.AsNoTracking().Where(e => e.Id == entityId).Select(e => e.Code).SingleAsync().ConfigureAwait(true);
        }

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        await MigrateFromAsync(app, s, 209910, renames: null).ConfigureAwait(true);
        Assert.Equal((s.TargetTableDefId, s.TargetColumns["C2"]), await EventMapStateAsync(mapId, fieldId).ConfigureAwait(true));

        var source = new FakeFromMonthEventSource(
            Event("E1", entityCode, new DateTime(2099, 9, 10, 10, 0, 0, DateTimeKind.Utc), 11m),
            Event("E2", entityCode, new DateTime(2099, 10, 10, 10, 0, 0, DateTimeKind.Utc), 22m));

        // ⚠ Активна сутність — лише на час прогону: спільна база, а активне джерело без збору фарбує здоров'я джерел.
        await SetEntityActiveAsync(entityId, active: true).ConfigureAwait(true);
        try
        {
            // Без явного початку: вікно звірки — від найранішого ВІДКРИТОГО періоду з екземпляром (209909 — стара версія).
            await SyncEventsAsync(app, source, entityId).ConfigureAwait(true);
            await SyncEventsAsync(app, source, entityId).ConfigureAwait(true);
        }
        finally
        {
            await SetEntityActiveAsync(entityId, active: false).ConfigureAwait(true);
        }

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var september = await EventRowsAsync(db, 209909, s.Doc.TableInstanceId, s.Doc.ColumnDefIds[1]).ConfigureAwait(true);
        var october = await EventRowsAsync(db, 209910, months[0].TableInstanceId, s.TargetColumns["C2"]).ConfigureAwait(true);

        // Вересень (до X): рядок події в екземплярі v1, значення — у колонці v1; жовтень (X) — v2. Повтор не дублює.
        Assert.Equal([("EF-E1", (decimal?)11m)], september);
        Assert.Equal([("EF-E2", (decimal?)22m)], october);

        var links = await db.SourceEventLinks.AsNoTracking().Where(l => l.SourceEventMapId == mapId)
            .Select(l => new { l.SourceEventId, l.Status, l.PeriodKey, l.TableInstanceId }).ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, links.Count);
        Assert.Contains(links, l => l.SourceEventId == "E1" && l.Status == SourceEventLinkStatus.Synced && l.PeriodKey == 209909
                                    && l.TableInstanceId == s.Doc.TableInstanceId);
        Assert.Contains(links, l => l.SourceEventId == "E2" && l.Status == SourceEventLinkStatus.Synced && l.PeriodKey == 209910
                                    && l.TableInstanceId == months[0].TableInstanceId);
    }

    /// <summary>
    /// Збір у два відкриті місяці навколо X: адресати — обидва екземпляри (209909 — v1, 209910 — v2), матеріалізація пише
    /// суму вересня в колонку v1, жовтня — в колонку v2; другий прогін — ті самі значення без нових комірок.
    /// </summary>
    private async Task<Scenario> MaterializeAcrossFromMonthAsync(Target target, Func<Scenario, object[]>? renames)
    {
        var s = await ArrangeAsync(target, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(false);
        var months = await AddMonthsAsync(s, 209910).ConfigureAwait(false);
        var bounds = await OpenBothMonthsAsync(s).ConfigureAwait(false);

        var mapId = await AddMappingAsync(s.Doc.ColumnDefIds[1], rowKey: $"R1_{s.Tag}").ConfigureAwait(false);
        int entityId;
        await using (var db0 = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            entityId = await db0.EntityFieldMaps.AsNoTracking().Where(m => m.Id == mapId).Select(m => m.SourceEntityId).SingleAsync().ConfigureAwait(false);
            var store = new CollectionStore(db0, new TestClock(CollectionTo));
            var run = await store.StartRunAsync(entityId, bounds[209909].AddDays(-1), CollectionTo, false, null, CancellationToken.None).ConfigureAwait(false);
            await store.UpsertRawPointsAsync(
                    run,
                    entityId,
                    [
                        new SourceDataPoint("Value", bounds[209909].AddDays(10), 5m, null, null, "Good"),
                        new SourceDataPoint("Value", bounds[209909].AddDays(11), 7m, null, null, "Good"),
                        new SourceDataPoint("Value", bounds[209910].AddDays(10), 3m, null, null, "Good"),
                    ],
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        try
        {
            using var flag = FromMonthOn();
            using var app = new EcrApiFactory(sql);
            await MigrateFromAsync(app, s, 209910, renames?.Invoke(s)).ConfigureAwait(false);
            Assert.Equal(s.TargetColumns["C2"], await MappingColumnAsync(mapId).ConfigureAwait(false));   // перенос переписав мапінг на v2

            for (var pass = 1; pass <= 2; pass++)
            {
                var tasks = await TargetsAsync(app, s.Doc.ProjectId).ConfigureAwait(false);
                var mine = tasks.Where(t => t.SourceEntityId == entityId).ToList();
                Assert.Equal(
                    [(209909, s.Doc.TableInstanceId), (209910, months[0].TableInstanceId)],
                    mine.Select(t => (t.PeriodKey, t.TableInstanceId)).Order().ToList());

                foreach (var task in mine)
                {
                    using var scope = app.Services.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>()
                        .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None)
                        .ConfigureAwait(false);
                }

                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                Assert.Equal(12m, await SingleNumberAsync(db, 209909, s.Doc.RowIds[0], s.Doc.ColumnDefIds[1]).ConfigureAwait(false));
                Assert.Equal(3m, await SingleNumberAsync(db, 209910, months[0].RowIds[0], s.TargetColumns["C2"]).ConfigureAwait(false));

                // Комірка вересня — на таблиці v1 (екземпляр періоду), не на колонці мапінгу v2.
                Assert.False(await db.CellValues.AsNoTracking()
                    .AnyAsync(c => c.PeriodKeyValue == 209909 && c.ColumnDefId == s.TargetColumns["C2"]).ConfigureAwait(false));
            }
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync().ConfigureAwait(false);
        }

        return s;
    }

    /// <summary>Відкриває обидва місяці (активує проєкт); повертає початок кожного періоду в UTC (опівніч дати початку).</summary>
    private async Task<Dictionary<int, DateTime>> OpenBothMonthsAsync(Scenario s)
    {
        await OpenForEditingAsync(s).ConfigureAwait(false);   // активує проєкт і відкриває 209909
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var policy = await db.PeriodPolicies.FirstAsync().ConfigureAwait(false);
        var october = await db.Periods.FirstAsync(p => p.ProjectId == s.Doc.ProjectId && p.PeriodKeyValue == 209910).ConfigureAwait(false);
        october.RecomputeBoundaries(policy, AtyrauZone);
        october.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return await db.Periods.AsNoTracking()
            .Where(p => p.ProjectId == s.Doc.ProjectId && (p.PeriodKeyValue == 209909 || p.PeriodKeyValue == 209910))
            .ToDictionaryAsync(p => p.PeriodKeyValue, p => p.PeriodStart.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
            .ConfigureAwait(false);
    }

    private static async Task MigrateFromAsync(EcrApiFactory app, Scenario s, int fromPeriodKey, object? renames)
    {
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
        var moved = await PostRangeAsync(client, s, dryRun: false, "FromMonth", fromPeriodKey, renames: renames).ConfigureAwait(false);
        var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
    }

    /// <summary>Адресати матеріалізації з переходу періодів — справжній добір і заведення екземплярів.</summary>
    private static async Task<List<MaterializeTask>> TargetsAsync(EcrApiFactory app, int projectId)
    {
        var tasks = new List<MaterializeTask>();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IMaterializeCollectedDataJob>(default!, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                tasks.Add((MaterializeTask)call[1]!);
                return Task.FromResult("job");
            });

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
        var rows = scope.ServiceProvider.GetRequiredService<IRowStore>();
        await new MaterializationScheduler(db, jobs, rows)
            .EnqueueAfterTransitionAsync(projectId, [209909, 209910], CancellationToken.None)
            .ConfigureAwait(false);
        return tasks;
    }

    private static async Task<decimal?> SingleNumberAsync(EcrDbContext db, int periodKey, long rowId, int columnId)
    {
        var cells = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == periodKey && c.TableRowId == rowId && c.ColumnDefId == columnId)
            .Select(c => c.ValueNumeric)
            .ToListAsync().ConfigureAwait(false);
        return Assert.Single(cells);
    }

    private async Task SetEntityActiveAsync(int entityId, bool active)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var flagValue = active ? 1 : 0;
        await db.Database.ExecuteSqlAsync($"UPDATE ext.SourceEntity SET IsActive = {flagValue} WHERE Id = {entityId}").ConfigureAwait(false);
    }

    private static async Task SyncEventsAsync(EcrApiFactory app, IExternalDataSource source, int entityId)
    {
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var job = new SourceEventSyncJob(
            sp.GetRequiredService<EcrDbContext>(),
            [source],
            sp.GetRequiredService<ICellPatcher>(),
            sp.GetRequiredService<ICoverageJournal>(),
            sp.GetRequiredService<IntegrationActor>(),
            sp.GetRequiredService<IClock>());
        await job.ExecuteAsync(new SourceEventSyncRequest(entityId, ToUtc: CollectionTo), Substitute.For<IJobProgress>(), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static async Task<List<(string RowKey, decimal? Value)>> EventRowsAsync(
        EcrDbContext db, int periodKey, long instanceId, int columnId)
    {
        var rows = await (
                from r in db.TableRows.AsNoTracking()
                where r.PeriodKeyValue == periodKey && r.TableInstanceId == instanceId && r.RowKeyValue.StartsWith("EF-") && !r.IsDeleted
                select new
                {
                    r.RowKeyValue,
                    Value = db.CellValues
                        .Where(c => c.PeriodKeyValue == periodKey && c.TableRowId == r.Id && c.ColumnDefId == columnId)
                        .Select(c => c.ValueNumeric)
                        .FirstOrDefault(),
                })
            .ToListAsync().ConfigureAwait(false);
        return [.. rows.Select(r => (r.RowKeyValue, r.Value)).Order()];
    }

    private static SourceEvent Event(string id, string template, DateTime start, decimal value)
        => new(id, template, "Flare " + id, start, start.AddHours(1), start.AddHours(1), null, null,
            [new SourceEventAttribute("Attr", SourceEventAttributeScope.Event, value, null, null)]);

    /// <summary>Підробка джерела подій: ті самі події на кожне читання (вікно — за перетином).</summary>
    private sealed class FakeFromMonthEventSource(params SourceEvent[] events) : IExternalDataSource
    {
        public ExternalTransport Transport => ExternalTransport.PiWebApi;

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SourceEventResult> ReadEventsAsync(SourceEventQuery query, CancellationToken ct)
            => Task.FromResult(new SourceEventResult(
                [.. events.Where(e => e.StartUtc < query.ToUtc && (e.EndUtc ?? DateTime.MaxValue) >= query.FromUtc)], false, null));
    }
}

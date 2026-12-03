// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobOwnerPeriodReadersOldYearVersionTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ B2 L4: прохід читачів після прогону власника бере таблиці й прив'язки версії РОКУ власника, а не чинної версії
/// документа. Шаблон оновлено «з 2099-01» (v2 — чинна), 2098 лишається на v1: прогін лише періоду 209802 (власник місячної
/// колонки) ставить прохід читачам того самого року (209801, 209803), чиї екземпляри лежать на таблиці v1.
/// </summary>
/// <remarks>
/// Стенд — як <see cref="RecalculationJobOwnerPeriodReadersTests"/> (справжні БД, <see cref="MonthColumnRouter"/> і
/// <see cref="RecalculationJob"/>, фейк оркестратора), плюс друга версія шаблону й шкала версій проєкту
/// (<c>doc.ProjectTemplateVersion</c>: v1 з 209801, v2 з 209901; <c>Project.TemplateVersionId</c> = v2).
/// Мутаційний доказ: у <c>RecalculationJob.ComputedRoutingOfYearAsync</c> брати <c>GetDocumentAsync(documentId, ct)</c>
/// (чинну версію) — v2 не має таблиць із прив'язками, проходів немає, тест червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class RecalculationJobOwnerPeriodReadersOldYearVersionTests(SqlServerFixture sql)
{
    private const int OldYear = 2098;
    private const int NewYear = 2099;
    private static readonly DateTime Now = new(2026, 11, 17, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B2")]
    public async Task Власник_у_році_на_старій_версії_ставить_прохід_читачам_того_ж_року()
    {
        var world = await ArrangeAsync();

        // Передумова стенду: версія періоду 2098 — v1, чинна (без періоду) — v2.
        await using (var db = world.Builder.CreateContext())
        {
            var router = new MonthColumnRouter(db, Substitute.For<IConfiguration>(), Registry());
            Assert.Equal(
                world.Doc.TemplateVersionId,
                (await router.GetDocumentAsync(world.Doc.DocumentId, new PeriodKey(Period(2)), CancellationToken.None))!.TemplateVersionId);
            Assert.Equal(
                world.NewVersionId,
                (await router.GetDocumentAsync(world.Doc.DocumentId, CancellationToken.None))!.TemplateVersionId);
        }

        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var runner = new Runner();
        await RunAsync(world, scheduler, runner, new RecalculationRequest(
            ProjectId: world.Doc.ProjectId,
            DocumentId: world.Doc.DocumentId,
            PeriodKey: Period(2),
            TriggeredByUserId: 7));

        Assert.Equal([Period(2)], runner.Periods);
        foreach (var reader in new[] { 1, 3 })
        {
            await scheduler.Received(1).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.TargetOf(world.Doc.DocumentId, new PeriodKey(Period(reader))),
                Arg.Is<object?>(p => p is RecalculationRequest
                                     && ((RecalculationRequest)p).ForeignOwnerPass
                                     && ((RecalculationRequest)p).PeriodKey == Period(reader)),
                Arg.Any<CancellationToken>(),
                Arg.Any<int?>());
        }

        await scheduler.ReceivedWithAnyArgs(2).EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default, default);
    }

    // ───── стенд ─────

    private static ITemplateLayoutRegistry Registry()
    {
        var registry = Substitute.For<ITemplateLayoutRegistry>();
        registry.HasAny.Returns(true);
        registry.IsYearVersion(Arg.Any<int>()).Returns(true);
        registry.IsYearSheet(Arg.Any<int>()).Returns(true);
        return registry;
    }

    private static async Task RunAsync(World world, IBackgroundJobScheduler scheduler, Runner runner, RecalculationRequest request)
    {
        await using var db = world.Builder.CreateContext();
        var clock = new TestClock(Now);
        var job = new RecalculationJob(
            db,
            runner,
            RunHandler(db, clock),
            FormulaService(),
            clock,
            jobs: scheduler,
            audit: new AuditWriter(db),
            monthRouter: new MonthColumnRouter(db, Substitute.For<IConfiguration>(), Registry()))
        {
            CompletionBusyDelay = TimeSpan.Zero,
        };

        await job.ExecuteAsync(request, new NoOpProgress(), CancellationToken.None);
    }

    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 0, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        for (var month = 2; month <= 3; month++)
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Period(month)));
        }

        await using var db = builder.CreateContext();
        foreach (var month in new[] { 1, 2, 3 })
        {
            var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Period(month));
            period.AdvanceTo(PeriodState.Open, Now);
        }

        // Місячні колонки таблиці v1 — Calculated; читач — методологія, що читає таблицю і прив'язана до неї.
        var columnIds = doc.MonthColumnDefIds.ToList();
        await db.ColumnDefs.Where(c => columnIds.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Calculated));
        await db.SaveChangesAsync();

        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId);
        var methodology = new Methodology(EcrCode.Create("RDO_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()), Name("reader"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now);
        version.Publish(2, "test", new DateOnly(2098, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, table.Code));
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, columnIds[0], methodology.Id, "Z", "{}"));
        await db.SaveChangesAsync();

        // Нова версія шаблону (той самий код аркуша, таблиць із прив'язками немає) — чинна з 2099-01; 2098 — на v1.
        var newVersion = new TemplateVersion(doc.TemplateId, "2.0.0." + doc.TemplateVersionId, 1, Now, doc.TemplateVersionId);
        db.TemplateVersions.Add(newVersion);
        await db.SaveChangesAsync();
        db.SheetDefs.Add(new SheetDef(newVersion.Id, EcrCode.Create(doc.SheetCode), Name("sheet v2"), 1));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, (OldYear * 100) + 1, doc.TemplateVersionId),
            new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, (NewYear * 100) + 1, newVersion.Id));
        await db.SaveChangesAsync();
        await db.Projects.Where(p => p.Id == doc.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.TemplateVersionId, newVersion.Id));

        return new World(builder, doc, newVersion.Id);
    }

    private static RunCalculationHandler RunHandler(EcrDbContext db, TestClock clock)
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);

    private static Ecr.Application.Recalculation.RecalculationService FormulaService()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(Now),
            Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }

    private static int Period(int month) => (OldYear * 100) + month;

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc, int NewVersionId);

    /// <summary>Фейк оркестратора: нічого не рахує, лише записує періоди прогону.</summary>
    private sealed class Runner : ICalculationRunner
    {
        public List<int> Periods { get; } = [];

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            Periods.Add(periodKey.Value);
            return Task.FromResult(new ModuleProfile());
        }
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}

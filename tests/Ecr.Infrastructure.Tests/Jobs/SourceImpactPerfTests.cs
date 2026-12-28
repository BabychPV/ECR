// tests/Ecr.Infrastructure.Tests/Jobs/SourceImpactPerfTests.cs
using System.Diagnostics;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ D-581 (огляд M1): ціна оцінки впливу на ~200 документах-споживачах HSE400 (один шаблон, 12 відкритих місяців 2099, ребро
/// «місяць», формула <c>[Period:-1]</c> — план кожного споживача має пізніших читачів). Вимір: звернення до SQL і час для GET
/// (з планом каскаду) і для перевірки в транзакції Approve/Reopen (лише факти політики, без плану). Стелі — храповик.
/// </summary>
/// <remarks>
/// Числа — у D-581 і у виводі тесту. МУТАЦІЯ (локально): шлях транзакції з планом (5-аргументний <c>AssessAsync</c> → план) —
/// червоний рядок «перевірка».
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Perf", "SourceImpact200")]
public sealed class SourceImpactPerfTests(SqlServerFixture sql, ITestOutputHelper output) : DbJobQueueTestsBase(sql)
{
    private const int Consumers = 200;

    /// <summary>Стеля звернень перевірки в транзакції (без плану): сталі запити + по одному на набір версій.</summary>
    private const int CheckCeiling = 60;

    /// <summary>Стеля звернень GET (з планом каскаду кожного документа-споживача).</summary>
    private const int GetCeiling = 2_000;

    /// <summary>
    /// Pages the check inside the approval may read for 200 consumers with 6 tables in 12 months. The version of the template asked per table
    /// cost 112,639 pages; asked once per project, template and month about 35,000.
    /// </summary>
    private const long CheckPagesCeiling = 60_000;

    private static readonly DateTime Now = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Оцінка_впливу_на_200_споживачів_GET_і_перевірка_в_транзакції()
    {
        var world = new SourceDependencyWorld(Sql);
        var (registryId, code) = world.Link();
        var source = await world.DocumentAsync([.. Enumerable.Range(1, 12)]);
        var first = await world.DocumentAsync([.. Enumerable.Range(1, 12)], code);
        var bindingId = await world.BindingAsync(source.TemplateId, registryId, DocumentSourceState.ApprovedOnly);
        await ArrangeAsync(source, first, bindingId);

        var (getTrips, getMs, get, _) = await MeasureAsync(source, withPlan: true);
        var (checkTrips, checkMs, check, checkCost) = await MeasureAsync(source, withPlan: false);

        output.WriteLine(
            $"D-581 M1: consumers={Consumers}; GET (plan) SQL round trips={getTrips}, {getMs} ms, listed={get.Consumers.Count}, " +
            $"recalculated={get.Consumers.Count(c => c.WillRecalculate)}; check (policy only) SQL round trips={checkTrips}, {checkMs} ms, " +
            $"listed={check.Consumers.Count}; hash equal={get.Hash == check.Hash}");

        // The check inside the approval with more tables in every consumer: what the server reads and computes for the same answer.
        await AddTablesAsync(first, source.ProjectId, 5);
        await MeasureAsync(source, withPlan: false); // Pays for the plans of the grown tables.
        var (tablesTrips, tablesMs, tables, tablesCost) = await MeasureAsync(source, withPlan: false);
        output.WriteLine(
            $"source-impact-versions: check, consumers={Consumers}, 12 months; 1 table: {checkCost}, {checkMs} ms; " +
            $"6 tables: {tablesCost}, {tablesMs} ms, round trips={tablesTrips}");
        Assert.True(tablesCost.Reads <= CheckPagesCeiling, $"check pages {tablesCost} > {CheckPagesCeiling}");

        // Five more tables per consumer: less than one page for each table instance added.
        Assert.True(tablesCost.Reads - checkCost.Reads < Consumers * 12 * 5, $"1 table {checkCost}; 6 tables {tablesCost}");
        Assert.Equal(check.Hash, tables.Hash);
        Assert.Equal(checkTrips, tablesTrips);

        Assert.Equal(get.Hash, check.Hash);
        Assert.Equal(Consumers * 10, get.Consumers.Count(c => c.WillRecalculate)); // березень + 9 пізніших читачів [Period:-1]
        Assert.True(checkTrips <= CheckCeiling, $"check round trips {checkTrips} > {CheckCeiling}");
        Assert.True(getTrips <= GetCeiling, $"GET round trips {getTrips} > {GetCeiling}");

        // The approved months of the same consumers: the other caller that asks for the versions of many months.
        List<long> documents;
        await using (var db = Sql.CreateContext())
        {
            documents = await db.Documents.Where(d => d.ProjectId == source.ProjectId && d.TemplateId == first.TemplateId)
                .OrderBy(d => d.Id).Select(d => d.Id).ToListAsync();
        }

        foreach (var documentId in documents)
        {
            await world.SetSheetAsync(first with { DocumentId = documentId }, 5, DocumentStatus.Approved);
        }

        var (oneTrips, oneFound, oneCost) = await ApprovedMonthsAsync(documents.Take(1));
        var (allTrips, allFound, allCost) = await ApprovedMonthsAsync(documents);
        output.WriteLine(
            $"approved months: 1 document: found={oneFound}, round trips={oneTrips}, {oneCost}; " +
            $"{Consumers} documents: found={allFound}, round trips={allTrips}, {allCost}");
        Assert.Equal(1, oneFound);
        Assert.Equal(Consumers, allFound);
        Assert.Equal(oneTrips, allTrips);
    }

    /// <summary>The pages without those of compiling.</summary>
    private async Task<(int Trips, int Found, string Cost)> ApprovedMonthsAsync(IEnumerable<long> documents)
    {
        List<(long, int)> months = [.. documents.SelectMany(d => Enumerable.Range(1, 12).Select(m => (d, SourceDependencyWorld.Period(m))))];
        await using var db = Sql.CreateContext();
        await db.Database.OpenConnectionAsync();
        var connection = (Microsoft.Data.SqlClient.SqlConnection)db.Database.GetDbConnection();
        var cpu = 0L;
        var (reads, (found, trips)) = await PagesOf.SmallestAsync(db, async () =>
        {
            var cpuBefore = await CpuAsync(connection);
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();
            var answer = await FullyApprovedMonths.FindAsync(db, months, CancellationToken.None);
            var sent = (int)(long)connection.RetrieveStatistics()["ServerRoundtrips"]!;
            connection.StatisticsEnabled = false;
            cpu = await CpuAsync(connection) - cpuBefore;
            return (answer.Count, sent);
        });
        return (trips, found, $"logical reads={reads}, cpu={cpu} ms");
    }

    private async Task<(int Trips, long Ms, SourceImpact Impact, SessionCost Cost)> MeasureAsync(TestDocument source, bool withPlan)
    {
        await using var db = Sql.CreateContext();
        await db.Database.OpenConnectionAsync();
        var connection = (Microsoft.Data.SqlClient.SqlConnection)db.Database.GetDbConnection();
        var graph = SourceDependencyWorld.Graph(db);
        await graph.GetAsync(CancellationToken.None); // знімок графа — кеш процесу, у вимір не входить
        var watch = new Stopwatch();
        var cpu = 0L;
        var (reads, (impact, trips)) = await PagesOf.SmallestAsync(db, async () =>
        {
            db.ChangeTracker.Clear();
            var jobs = new DbBackgroundJobScheduler(
                new DbJobQueue(db, new SystemClock()), new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()), new JobQueueSignal());
            var assessor = new SourceImpactAssessor(
                db, graph,
                new RecalculationJob(db, new NoopRunner(), RunHandler(), FormulaService(), new TestClock(Now)),
                new CalculationTrigger(jobs, new PeriodStore(db), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db)),
                periodStore: new PeriodStore(db, new TestClock(Now)));
            var cpuBefore = await CpuAsync(connection);
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();
            watch.Restart();
            var period = SourceDependencyWorld.Period(3);
            var found = withPlan
                ? await assessor.AssessAsync(source.DocumentId, source.SheetDefId, period, SourceApprovalChange.Approved, null, CancellationToken.None)
                : await assessor.AssessAsync(source.DocumentId, source.SheetDefId, period, SourceApprovalChange.Approved, CancellationToken.None);
            watch.Stop();
            var sent = (int)(long)connection.RetrieveStatistics()["ServerRoundtrips"]!;
            connection.StatisticsEnabled = false;
            cpu = await CpuAsync(connection) - cpuBefore;
            return (found, sent);
        });
        return (trips, watch.ElapsedMilliseconds, impact, new SessionCost(reads, cpu));
    }

    private sealed record SessionCost(long Reads, long CpuMs)
    {
        public override string ToString() => $"logical reads={Reads}, cpu={CpuMs} ms";
    }

    /// <summary>CPU of the session so far, as the server counts it.</summary>
    private static async Task<long> CpuAsync(Microsoft.Data.SqlClient.SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(s.cpu_time AS bigint) FROM sys.dm_exec_sessions s WHERE s.session_id = @@SPID;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>More tables on the sheet of the consumer template, with an instance for every month of every consumer.</summary>
    private async Task AddTablesAsync(TestDocument first, int projectId, int count)
    {
        await using var db = Sql.CreateContext();
        var documents = await db.Documents.Where(d => d.ProjectId == projectId && d.TemplateId == first.TemplateId).Select(d => d.Id).ToListAsync();
        Assert.Equal(Consumers, documents.Count);
        var loader = new BulkCellLoader(Sql.ConnectionString, 1000);
        for (var i = 1; i <= count; i++)
        {
            var code = $"SIP_{i}";
            var table = new TableDef(
                first.SheetDefId, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), 100 + i,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var next = await loader.ReserveIdsAsync("doc.TableInstanceSeq", documents.Count * 12, CancellationToken.None);
            foreach (var documentId in documents)
            {
                for (var m = 1; m <= 12; m++)
                {
                    db.TableInstances.Add(new TableInstance(new PeriodKey(SourceDependencyWorld.Period(m)), next++, documentId, table.Id, Now));
                }
            }

            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>Таблиця складу на аркуші джерела; [Period:-1] у шаблоні споживача; ще 199 документів того самого шаблону.</summary>
    private async Task ArrangeAsync(TestDocument source, TestDocument first, int bindingId)
    {
        await using var db = Sql.CreateContext();
        await db.Templates.Where(b => b.Id == bindingId)
            .ExecuteUpdateAsync(b => b.SetProperty(x => x.SourcePolicy, DocumentSourcePolicy.Warn));
        var stream = new TableDef(
            source.SheetDefId, EcrCode.Create("FG_Flare"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "FG_Flare" }), 50,
            TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        db.TableDefs.Add(stream);
        await db.SaveChangesAsync();
        var loader = new BulkCellLoader(Sql.ConnectionString, 1000);
        db.TableInstances.Add(new TableInstance(
            new PeriodKey(SourceDependencyWorld.Period(3)), await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None),
            source.DocumentId, stream.Id, Now));

        await db.ColumnDefs.Where(c => c.Id == first.ColumnDefIds[1])
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Formula));
        var formula = new FormulaDef(first.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(first.ColumnDefIds[2]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(formula.Id, 0, first.TableDefId, "R1", first.ColumnDefIds[1], null, -1, 0));
        await db.SaveChangesAsync();

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        for (var i = 1; i < Consumers; i++)
        {
            var document = new Document(source.ProjectId, $"SIPD{tag}{i}", 1, Now, first.TemplateId);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            var firstId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 12, CancellationToken.None);
            for (var m = 1; m <= 12; m++)
            {
                db.TableInstances.Add(new TableInstance(
                    new PeriodKey(SourceDependencyWorld.Period(m)), firstId + m - 1, document.Id, first.TableDefId, Now));
            }

            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
    }

    private static RecalculationService FormulaService()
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
            Substitute.For<ICellStore>(), rows, Substitute.For<IPeriodStore>(), Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(), Substitute.For<IFormulaEngine>(), units, Substitute.For<IRegistryStore>(),
            header, Substitute.For<IAuditWriter>(), new TestClock(Now), Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }

    private static RunCalculationHandler RunHandler()
        => new(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), Substitute.For<ICalculationResultStore>(),
            Substitute.For<IBackgroundJobScheduler>(), Substitute.For<IUnitOfWork>(),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(), Substitute.For<ICurrentUser>(), new TestClock(Now));

    private sealed class NoopRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }
}

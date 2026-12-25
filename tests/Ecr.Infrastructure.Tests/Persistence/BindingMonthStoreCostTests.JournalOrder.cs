// tests/Ecr.Infrastructure.Tests/Persistence/BindingMonthStoreCostTests.JournalOrder.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-mark-order: what the order of changes and runs costs an edit, a mark, a run and the question before a submission, in a project of one
/// document and of 1,000 with twelve calculated months each.
/// </summary>
public sealed partial class BindingMonthStoreCostTests
{
    private const int MonthsOfOrder = 12;

    [Fact]
    [Trait("Requirement", "fx-mark-order")]
    public async Task Order_of_changes_and_runs_costs_the_same_in_a_large_project()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        for (var month = 1; month <= MonthsOfOrder; month++)
        {
            await builder.AddPeriodAsync(chain, new PeriodKey((chain.PeriodKey.Value / 100 * 100) + month));
        }

        try
        {
            await OtherYearsPortionAsync(chain, 1);
            await NameTemplatesAsync();
            var one = await OrderPricesAsync(chain);
            for (var portion = 0; portion < 9; portion++)
            {
                await OtherYearsPortionAsync(chain, 100);
            }

            await OtherYearsPortionAsync(chain, 99);
            await NameTemplatesAsync();
            var thousand = await OrderPricesAsync(chain);

            foreach (var (name, price) in one)
            {
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name}: 1 document {price.Commands} round trips, {price.Pages} pages; 1,000 documents {thousand[name].Commands} round trips, {thousand[name].Pages} pages"));
            }

            Assert.All(one, p => Assert.Equal(p.Value.Commands, thousand[p.Key].Commands));
            Assert.All(one, p => Assert.InRange(thousand[p.Key].Pages, 1, p.Value.Pages + (4 * MonthsOfOrder * DeeperIndexes)));
        }
        finally
        {
            await RemoveYearsAsync(chain);
        }
    }

    private async Task<Dictionary<string, (int Commands, long Pages)>> OrderPricesAsync(TestDocument chain)
    {
        long document;
        await using (var find = sql.CreateContext())
        {
            document = await find.Documents.Where(d => d.ProjectId == chain.ProjectId).MaxAsync(d => d.Id);
        }

        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(sql.ConnectionString, o => o.CommandTimeout(SetUpSeconds)).Options);
        await db.Database.OpenConnectionAsync();
        var counter = new OrderCommands(db);
        var prices = new Dictionary<string, (int, long)>();
        var clock = new SystemClock();
        var period = chain.PeriodKey;
        var sheet = new OutOfDateMarks.SheetMonth(document, period.Value, chain.SheetDefId);

        // Twice: the first time counts what the server reads to make its plans.
        for (var pass = 0; pass < 2; pass++)
        {
            await PriceAsync("edit: journal of one cell", () => InTransactionAsync(() => new AuditWriter(db).WriteCellChangesAsync(
                [Cell(CellChangeOrigins.UserEdit)], CancellationToken.None)));
            await PriceAsync("recalculation: journal of one cell", () => InTransactionAsync(() => new AuditWriter(db).WriteCellChangesAsync(
                [Cell(CellChangeOrigins.Recalculation)], CancellationToken.None)));
            await PriceAsync("edit: journal of one row", () => InTransactionAsync(() => new RowChangeAudit(db).WriteRowChangesAsync(
                [new RowChangeRecord(
                    clock.UtcNow, document, period.Value, chain.TableInstanceId, chain.TableDefId, 1, "R", RowChangeAction.Added, 1,
                    CellChangeOrigins.UserEdit, null)],
                CancellationToken.None)));
            await PriceAsync("mark of one sheet", () => InTransactionAsync(() => OutOfDateMarks.MarkAsync(
                db, clock, chain.ProjectId, [sheet], CellChangeOrigins.CalculationSettings, CancellationToken.None)));
            await PriceAsync("before a submission: is the month up to date", () => new MethodologyStore(db).GetCalculationFreshnessAsync(
                document, period.Value, null, CancellationToken.None));
            await PriceAsync("run of one month without formulas and methodologies", () => EmptyRunAsync(db, chain.ProjectId, document, period.Value));
        }

        return prices;

        CellChangeRecord Cell(string origin) => new(
            clock.UtcNow, new CellAddress(period, 1, chain.ColumnDefIds[^1]), document, "R", null, "1", 1, origin, false, null);

        async Task InTransactionAsync(Func<Task> act)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await act();
            await transaction.CommitAsync();
        }

        async Task PriceAsync(string name, Func<Task> act)
        {
            var pages = await OrderPagesAsync(db);
            counter.Begin();
            await act();
            var commands = counter.Count;
            prices[name] = (commands, await OrderPagesAsync(db) - pages);
        }
    }

    private static Task<long> OrderPagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    /// <summary>
    /// The statements the server was sent, those that go past the context (the journal) included: the client counts every round trip.
    /// </summary>
    private sealed class OrderCommands
    {
        private readonly SqlConnection _connection;
        private long _from;

        public OrderCommands(EcrDbContext db)
        {
            _connection = (SqlConnection)db.Database.GetDbConnection();
            _connection.StatisticsEnabled = true;
        }

        public void Begin() => _from = Trips;

        public int Count => (int)(Trips - _from);

        private long Trips => (long)_connection.RetrieveStatistics()["ServerRoundtrips"]!;
    }

    private static async Task EmptyRunAsync(EcrDbContext db, int projectId, long documentId, int period)
    {
        var clock = new SystemClock();
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));
        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ExpressionValue>());
        var formulas = new RecalculationService(
            Substitute.For<ICellStore>(), rows, Substitute.For<IPeriodStore>(), Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(), Substitute.For<IFormulaEngine>(), units, Substitute.For<IRegistryStore>(), header,
            Substitute.For<IAuditWriter>(), clock, Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
        var runs = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(db), Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(), clock);
        await new RecalculationJob(db, new NothingRunner(), runs, formulas, clock).ExecuteAsync(
            new RecalculationRequest(projectId, documentId, period, TriggeredByUserId: 1), new NoProgress(), CancellationToken.None);
        db.ChangeTracker.Clear();
    }

    private sealed class NothingRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress,
            CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    private sealed class NoProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}

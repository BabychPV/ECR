// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationAtomicVisibilityTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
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

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-atomic-visibility (AC-2, AC-3; human decision 21.12): while a recalculation runs, a reader sees the full
/// previous state; the new formulas become visible together with the methodology results in one switch per period;
/// cancel or failure mid-run leaves the previous state, never a mix.
/// </summary>
/// <remarks>
/// The probe is the methodology phase itself (<see cref="ICalculationRunner"/>): formulas are computed by then. Two
/// readers look at the formula cell at that moment - another connection (an API reader: must see the old value) and the
/// cell port inside the job's execution context (a methodology input: must see the new value). The formula is
/// <c>OUT = [IN] * k</c>; the template, period and k are chosen per test so no value is shared between cases.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class RecalculationAtomicVisibilityTests(SqlServerFixture sql)
{
    private const int FormulaId = 952_100;
    private const decimal Stale = -1m;

    private static readonly DateTime Now = new(2070, 6, 15, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Mid_run_reader_sees_the_previous_state_and_the_switch_publishes_formulas_with_methodologies()
    {
        var world = await ArrangeAsync(periodKey: 202601, input: 5m, factor: 2m);
        var probe = new ProbeRunner(world, ProbeMode.Complete);

        await RunAsync(world, probe, CancellationToken.None);

        // Mid-run (formulas computed, methodologies running): no mixed state for another reader...
        Assert.Equal(Stale, probe.VisibleToOthers);

        // ...while the methodology phase already reads the new formula value through the cell port.
        Assert.Equal(10m, probe.SeenByMethodology);

        // After the switch: the new formula value is published.
        Assert.Equal(10m, await OutputAsync(world));
        Assert.Equal(1, await CurrentRunsAsync(world));
    }

    [Fact]
    public async Task Failure_in_the_methodology_phase_leaves_the_previous_formula_values()
    {
        var world = await ArrangeAsync(periodKey: 202603, input: 7m, factor: 3m);
        var probe = new ProbeRunner(world, ProbeMode.Fail);

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(world, probe, CancellationToken.None));

        Assert.Equal(21m, probe.SeenByMethodology);
        Assert.Equal(Stale, await OutputAsync(world));
        Assert.Equal(0, await RecalculationAuditAsync(world));
        Assert.Equal(0, await CurrentRunsAsync(world));
    }

    [Fact]
    public async Task Cancel_in_the_methodology_phase_leaves_the_previous_formula_values()
    {
        var world = await ArrangeAsync(periodKey: 202605, input: 4m, factor: 5m);
        using var cancel = new CancellationTokenSource();
        var probe = new ProbeRunner(world, ProbeMode.Cancel, cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(world, probe, cancel.Token));

        Assert.Equal(20m, probe.SeenByMethodology);
        Assert.Equal(Stale, await OutputAsync(world));
        Assert.Equal(0, await RecalculationAuditAsync(world));
        Assert.Equal(0, await CurrentRunsAsync(world));
    }

    /// <summary>
    /// AC-U (human decision 21.12: a year switches month by month): a three-month year whose methodology phase fails in
    /// month two - month one is new (formulas and results), months two and three keep the previous state. Both modes: the
    /// database queue chain (one step per month) and the in-process run without the queue (Quartz).
    /// </summary>
    /// <param name="databaseQueue">Run as a database-queue chain; <c>false</c> - without the queue.</param>
    /// <param name="january">First month of the test's own year.</param>
    [Theory]
    [InlineData(false, 202701)]
    [InlineData(true, 202801)]
    public async Task Year_failing_in_month_two_leaves_month_one_new_and_later_months_previous(bool databaseQueue, int january)
    {
        var world = await ArrangeAsync(periodKey: january, input: 3m, factor: 4m);
        var months = new List<(int PeriodKey, long RowId)> { (january, world.Doc.RowIds[0]) };
        foreach (var period in new[] { january + 1, january + 2 })
        {
            var instance = await world.Builder.AddPeriodInstanceAsync(world.Doc, new PeriodKey(period));
            await ExecuteAsync(
                "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
                $"({period}, {instance.RowIds[0]}, {world.Doc.ColumnDefIds[1]}, {world.Doc.TableDefId}, 3, 0, 0), " +
                $"({period}, {instance.RowIds[0]}, {world.Doc.ColumnDefIds[2]}, {world.Doc.TableDefId}, {Stale}, 1, 0);");
            months.Add((period, instance.RowIds[0]));
        }

        var probe = new YearProbeRunner(world, months, failAt: january + 1);
        var steps = await RunYearAsync(world, probe, databaseQueue);

        // At month two's methodology phase another reader saw month one switched and month two still previous.
        Assert.Equal([12m, Stale], probe.VisibleAtFailure);
        Assert.Equal(databaseQueue ? 2 : 1, steps);

        var outputs = new List<decimal?>();
        foreach (var (period, rowId) in months)
        {
            outputs.Add(await OutputAsync(world, period, rowId));
        }

        Assert.Equal([12m, Stale, Stale], outputs);
        Assert.Equal(1, await CurrentRunsAsync(world));
        Assert.Equal(0, await CountAsync(
            $"SELECT COUNT(*) FROM calc.CalculationRun WHERE DocumentId = {world.Doc.DocumentId} AND PeriodKey > {january} " +
            $"AND Status = N'{Ecr.Domain.Entities.Calculations.CalculationRun.CurrentStatus}'"));
    }

    /// <summary>
    /// Review MED-1: without the database queue (Quartz) a year that fails in month two is retried (or deferred) by
    /// re-running the same job with the payload it was queued with. The re-run resumes from month two - month one is
    /// switched already and is not computed again - and ends with all three months new. Before: from January again.
    /// </summary>
    [Fact]
    public async Task Quartz_rerun_of_a_year_failed_in_month_two_resumes_from_month_two()
    {
        const int january = 202901;
        var world = await ArrangeAsync(periodKey: january, input: 3m, factor: 4m);
        var months = new List<(int PeriodKey, long RowId)> { (january, world.Doc.RowIds[0]) };
        foreach (var period in new[] { january + 1, january + 2 })
        {
            var instance = await world.Builder.AddPeriodInstanceAsync(world.Doc, new PeriodKey(period));
            await ExecuteAsync(
                "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
                $"({period}, {instance.RowIds[0]}, {world.Doc.ColumnDefIds[1]}, {world.Doc.TableDefId}, 3, 0, 0), " +
                $"({period}, {instance.RowIds[0]}, {world.Doc.ColumnDefIds[2]}, {world.Doc.TableDefId}, {Stale}, 1, 0);");
            months.Add((period, instance.RowIds[0]));
        }

        var runner = new FailOnceRunner(failAt: january + 1);
        var progress = new Progress();
        var queued = new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7)
        {
            Year = january / 100,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunOnceAsync(world, runner, queued, progress));
        await RunOnceAsync(world, runner, queued, progress);

        Assert.Equal([january, january + 1, january + 1, january + 2], runner.Months);
        var outputs = new List<decimal?>();
        foreach (var (period, rowId) in months)
        {
            outputs.Add(await OutputAsync(world, period, rowId));
        }

        Assert.Equal([12m, 12m, 12m], outputs);
    }

    /// <summary>One execution of the job (no database queue) with the given progress (its job id).</summary>
    private static async Task RunOnceAsync(World world, ICalculationRunner runner, object payload, Progress progress)
    {
        await using var db = world.Builder.CreateContext();
        var clock = new TestClock(Now);
        var job = new RecalculationJob(db, runner, Runs(db, clock), Formulas(db, world, clock), clock, audit: new AuditWriter(db));
        await job.ExecuteAsync(payload, progress, CancellationToken.None);
    }

    /// <summary>Runs the year; returns the number of executions (database-queue steps; one without the queue).</summary>
    private static async Task<int> RunYearAsync(World world, ICalculationRunner runner, bool databaseQueue)
    {
        IJobQueue? queue = null;
        IJobLeaseContext? lease = null;
        if (databaseQueue)
        {
            queue = Substitute.For<IJobQueue>();
            queue.SupportsContinuation.Returns(true);
            queue.ListQueuedForDocumentAsync(default, default)
                .ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<QueuedDocumentJob>>([]));
            queue.TryContinueInPlaceAsync(default!, default!, default, default, default).ReturnsForAnyArgs(default(InPlaceDecision));
            lease = new FixedLease(new JobClaimToken($"IRecalculationJob-atomic-{Guid.NewGuid():N}", Guid.NewGuid()));
        }

        object payload = new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7)
        {
            Year = world.PeriodKey / 100,
        };
        for (var steps = 1; ; steps++)
        {
            await using var db = world.Builder.CreateContext();
            var clock = new TestClock(Now);
            var job = new RecalculationJob(
                db, runner, Runs(db, clock), Formulas(db, world, clock), clock, audit: new AuditWriter(db), lease: lease, queue: queue);
            try
            {
                await job.ExecuteAsync(payload, new Progress(), CancellationToken.None);
                Assert.Fail("month two must fail");
            }
            catch (JobContinuedException next) when (databaseQueue)
            {
                payload = next.PayloadJson;
            }
            catch (InvalidOperationException)
            {
                return steps;
            }
        }
    }

    private async Task<World> ArrangeAsync(int periodKey, decimal input, decimal factor)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: periodKey, columnCount: 3, rowCount: 1);
        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
            $"({periodKey}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, {input}, 0, 0), " +
            $"({periodKey}, {doc.RowIds[0]}, {doc.ColumnDefIds[2]}, {doc.TableDefId}, {Stale}, 1, 0);");

        return new World(builder, doc, periodKey, $"[IN] * {factor}", sql.ConnectionString);
    }

    private static async Task RunAsync(World world, ICalculationRunner runner, CancellationToken ct)
    {
        await using var db = world.Builder.CreateContext();
        var clock = new TestClock(Now);
        var job = new RecalculationJob(db, runner, Runs(db, clock), Formulas(db, world, clock), clock, audit: new AuditWriter(db));

        await job.ExecuteAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.PeriodKey, TriggeredByUserId: 7),
            new Progress(),
            ct);
    }

    private static RunCalculationHandler Runs(EcrDbContext db, TestClock clock)
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);

    private static RecalculationService Formulas(EcrDbContext db, World world, TestClock clock)
    {
        var doc = world.Doc;
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(doc.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = new PeriodKey(call.ArgAt<int>(1));
                return Task.FromResult<PeriodBounds?>(new PeriodBounds(
                    new DateOnly(key.Year, key.Sequence, 1),
                    new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));
            });
        periods.FindPeriodStateAsync(doc.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PeriodState?>(PeriodState.Open));

        var versions = Substitute.For<ITemplateVersionStore>();
        versions.ListFormulaDependenciesAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(
        [
            FormulaDependency.ForFormula(
                FormulaId, dependsOnKind: 0, doc.TableDefId, rowKey: null, doc.ColumnDefIds[1],
                filterJson: null, periodOffset: null, sortOrder: 0),
        ]);

        return new RecalculationService(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), periods, Metadata(world), versions,
            new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers, new AuditWriter(db), clock,
            new UnitOfWork(db), new SheetEditGate(db));
    }

    private static IMetadataCache Metadata(World world)
    {
        var doc = world.Doc;
        var text = Column(doc, 1, "TXT", CellDataType.String);
        var input = Column(doc, 2, "IN", CellDataType.Decimal);
        var output = Column(doc, 3, "OUT", CellDataType.Decimal);

        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"), Text("Sheet"), 1);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(sheet, doc.SheetDefId);
        var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TB{doc.TableDefId}"), Text("Table"), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(table, doc.TableDefId);
        table.AddColumn(text);
        table.AddColumn(input);
        table.AddColumn(output);

        var formula = new FormulaDef(table.Id, FormulaScope.Column, world.Expression, ExpressionDialect.Template);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(formula, FormulaId);
        formula.AssignColumn(output.Id);
        table.AddFormula(formula);
        sheet.AddTable(table);

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef> { [text.Id] = text, [input.Id] = input, [output.Id] = output },
            RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        return metadata;
    }

    private static ColumnDef Column(TestDocument doc, int ordinal, string code, CellDataType type)
    {
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create(code), Text(code), ordinal, type);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(column, doc.ColumnDefIds[ordinal - 1]);
        return column;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private Task<decimal?> OutputAsync(World world) => OutputAsync(world, world.PeriodKey, world.Doc.RowIds[0]);

    private Task<decimal?> OutputAsync(World world, int periodKey, long rowId)
        => ReadOutputAsync(sql.ConnectionString, world, periodKey, rowId);

    private static async Task<decimal?> ReadOutputAsync(string connectionString, World world, int periodKey, long rowId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {periodKey} AND TableRowId = {rowId} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[2]}";
        var result = await command.ExecuteScalarAsync(CancellationToken.None);
        return result is null or DBNull ? null : (decimal)result;
    }

    private Task<int> RecalculationAuditAsync(World world)
        => CountAsync(
            $"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {world.Doc.DocumentId} AND Origin = N'Recalculation'");

    private Task<int> CurrentRunsAsync(World world)
        => CountAsync(
            $"SELECT COUNT(*) FROM calc.CalculationRun WHERE DocumentId = {world.Doc.DocumentId} " +
            $"AND PeriodKey = {world.PeriodKey} AND Status = N'{Ecr.Domain.Entities.Calculations.CalculationRun.CurrentStatus}'");

    private async Task<int> CountAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc, int PeriodKey, string Expression, string ConnectionString);

    private enum ProbeMode
    {
        Complete,
        Fail,
        Cancel,
    }

    /// <summary>The methodology phase: looks at the formula cell, then completes, fails or cancels.</summary>
    private sealed class ProbeRunner(World world, ProbeMode mode, CancellationTokenSource? cancel = null) : ICalculationRunner
    {
        public decimal? VisibleToOthers { get; private set; }

        public decimal? SeenByMethodology { get; private set; }

        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            // Another reader (separate connection, no job context).
            await using (var connection = new SqlConnection(world.ConnectionString))
            {
                await connection.OpenAsync(CancellationToken.None);
                await using var command = connection.CreateCommand();
                command.CommandText =
                    $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {world.PeriodKey} " +
                    $"AND TableRowId = {world.Doc.RowIds[0]} AND ColumnDefId = {world.Doc.ColumnDefIds[2]}";
                VisibleToOthers = (decimal?)await command.ExecuteScalarAsync(CancellationToken.None);
            }

            // A methodology input: the cell port in the job's execution context.
            await using (var db = world.Builder.CreateContext())
            {
                var slice = await new NormalizedCellStore(db).ReadSliceAsync(
                    world.Doc.TableInstanceId, new PeriodKey(world.PeriodKey), CancellationToken.None);
                SeenByMethodology = slice
                    .SingleOrDefault(c => c.Address.TableRowId == world.Doc.RowIds[0]
                                          && c.Address.ColumnDefId == world.Doc.ColumnDefIds[2])
                    ?.Value.ValueNumeric;
            }

            switch (mode)
            {
                case ProbeMode.Fail:
                    throw new InvalidOperationException("methodology failed (test)");
                case ProbeMode.Cancel:
                    await cancel!.CancelAsync();
                    ct.ThrowIfCancellationRequested();
                    break;
            }

            return new ModuleProfile();
        }
    }

    /// <summary>The methodology phase of a year: in <paramref name="failAt"/> looks at months one and two, then fails.</summary>
    private sealed class YearProbeRunner(World world, IReadOnlyList<(int PeriodKey, long RowId)> months, int failAt)
        : ICalculationRunner
    {
        public List<decimal?> VisibleAtFailure { get; } = [];

        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            if (periodKey.Value != failAt)
            {
                return new ModuleProfile();
            }

            foreach (var (period, rowId) in months.Take(2))
            {
                VisibleAtFailure.Add(await ReadOutputAsync(world.ConnectionString, world, period, rowId));
            }

            throw new InvalidOperationException("methodology failed in month two (test)");
        }
    }

    private sealed class FixedLease(JobClaimToken claim) : IJobLeaseContext
    {
        public JobClaimToken? Current { get; } = claim;
    }

    /// <summary>The methodology phase: records each month it runs for; fails the first time in <paramref name="failAt"/>.</summary>
    private sealed class FailOnceRunner(int failAt) : ICalculationRunner
    {
        private bool _failed;

        public List<int> Months { get; } = [];

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            Months.Add(periodKey.Value);
            if (periodKey.Value == failAt && !_failed)
            {
                _failed = true;
                throw new InvalidOperationException("methodology failed once in month two (test)");
            }

            return Task.FromResult(new ModuleProfile());
        }
    }

    private sealed class Progress : IJobProgress, IJobIdentity
    {
        public string JobId { get; } = $"IRecalculationJob-atomic-{Guid.NewGuid():N}";

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}

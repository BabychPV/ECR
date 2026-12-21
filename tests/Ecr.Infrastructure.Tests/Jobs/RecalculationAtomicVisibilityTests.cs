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
public sealed class RecalculationAtomicVisibilityTests(SqlServerFixture sql)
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
        var runs = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);
        var job = new RecalculationJob(db, runner, runs, Formulas(db, world, clock), clock, audit: new AuditWriter(db));

        await job.ExecuteAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.PeriodKey, TriggeredByUserId: 7),
            new Progress(),
            ct);
    }

    private static RecalculationService Formulas(EcrDbContext db, World world, TestClock clock)
    {
        var doc = world.Doc;
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        var key = new PeriodKey(world.PeriodKey);
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(doc.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(
                new DateOnly(key.Year, key.Sequence, 1),
                new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));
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

    private async Task<decimal?> OutputAsync(World world)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {world.PeriodKey} AND TableRowId = {world.Doc.RowIds[0]} " +
            $"AND ColumnDefId = {world.Doc.ColumnDefIds[2]}";
        var result = await command.ExecuteScalarAsync();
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

    private sealed class Progress : IJobProgress, IJobIdentity
    {
        public string JobId { get; } = $"IRecalculationJob-atomic-{Guid.NewGuid():N}";

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}

// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationSwitchIntegrityTests.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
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
/// integ-recalc-atomic-visibility, L review 21.12: the period switch that writes the deferred formulas together with the
/// methodology results - its lock order (MED-2), a sheet approved between computation and switch (MED-3), a switch refused
/// as superseded (LOW-3) and the pending size limit (LOW-1). Real <see cref="RecalculationJob"/> over SQL; the methodology
/// phase is a hook (<see cref="ICalculationRunner"/>) that acts at the moment formulas are computed but not written.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "integ-recalc-atomic-visibility")]
public sealed class RecalculationSwitchIntegrityTests(SqlServerFixture sql)
{
    private const int FormulaId = 952_300;
    private const int UserId = 7;
    private const decimal Stale = -1m;

    private static readonly DateTime Now = new(2070, 6, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// MED-2: a submit holds the document structure (shared) and asks for its sheet exclusively; a version move waits for the
    /// structure exclusively; the switch must queue for the structure holding NO sheet lock (AN-139: structure, then sheets;
    /// X6-02: wait only while holding nothing). Before the fix the switch held its sheet (methodology guard) and then queued
    /// for the structure behind the move: submit -> switch -> move -> submit, a 1205 cycle or a wait to the timeout.
    /// </summary>
    [Fact]
    public async Task Switch_queues_for_the_structure_holding_no_sheet_lock()
    {
        var world = await ArrangeAsync(periodKey: 202607, input: 6m, factor: 7m);
        await AddBindingAsync(world);
        var doc = world.Doc;

        await using var submit = world.Builder.CreateContext();
        await using var submitTransaction = await submit.Database.BeginTransactionAsync();
        await new SheetEditGate(submit).EnterStructureAsync(doc.DocumentId, exclusive: false, CancellationToken.None);

        var moveSession = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var move = Task.Run(async () =>
        {
            await using var db = world.Builder.CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            moveSession.SetResult(await SessionAsync(db));
            await new SheetEditGate(db).EnterStructureAsync(doc.DocumentId, exclusive: true, CancellationToken.None);
            await transaction.RollbackAsync();
        });
        var moveSpid = await moveSession.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(await WaitUntilWaitingAsync(moveSpid), "The version move did not queue for the structure.");

        var runner = new HookRunner(world, () => Task.CompletedTask);
        var jobSession = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = Task.Run(() => RunAsync(world, runner, CancellationToken.None, gate: true, session: jobSession));
        try
        {
            var switchSpid = await jobSession.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(await WaitUntilWaitingAsync(switchSpid), "The switch did not queue for the structure.");
            Assert.NotNull(runner.SeenByMethodology);

            Assert.Equal(0, await GrantedSheetLocksAsync(switchSpid));

            // No cycle: the submit gets its sheet at once.
            await new SheetEditGate(submit)
                .EnterSubmitAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await submitTransaction.RollbackAsync();
            await move.WaitAsync(TimeSpan.FromSeconds(60));
            await job.WaitAsync(TimeSpan.FromSeconds(90));
        }

        Assert.Equal(42m, await OutputAsync(world));
        Assert.Equal(1, await CurrentRunsAsync(world));
    }

    /// <summary>
    /// MED-3: the methodology read the submitted sheet's new formula value (overlay); the sheet is approved before the switch,
    /// so that value would never be written (approved sheets are not written) while the results computed from it would be:
    /// a mixed state. The switch is refused (recalcStateChanged) - previous formulas and results stay; the retry plans with the
    /// sheet approved, so its methodologies read the stored value.
    /// </summary>
    [Fact]
    public async Task Sheet_approved_between_compute_and_switch_refuses_the_switch()
    {
        var world = await ArrangeAsync(periodKey: 202609, input: 3m, factor: 11m);
        await SubmitAsync(world, approve: false);
        var runner = new HookRunner(world, () => SubmitAsync(world, approve: true));

        var error = await Record.ExceptionAsync(() => RunAsync(world, runner, CancellationToken.None));

        Assert.Equal(33m, runner.SeenByMethodology);
        var conflict = Assert.IsType<ConcurrencyConflictException>(error);
        Assert.Equal("ECR-CALC-0409", conflict.ErrorCode);

        // Text, not numbers: the stored reason of a job keeps only strings (JobFailureText.ForStored).
        Assert.Equal(world.Doc.DocumentId.ToString(CultureInfo.InvariantCulture), conflict.Details?["documentId"]);
        Assert.Equal(world.PeriodKey.ToString(CultureInfo.InvariantCulture), conflict.Details?["periodKey"]);
        Assert.Equal(Stale, await OutputAsync(world));
        Assert.Equal(0, await CurrentRunsAsync(world));
    }

    /// <summary>
    /// LOW-3: a newer run of the document became current while this one computed - its switch is refused as superseded and
    /// must not write its (older) formulas over the newer state.
    /// </summary>
    [Fact]
    public async Task Switch_refused_as_superseded_writes_no_formulas()
    {
        var world = await ArrangeAsync(periodKey: 202611, input: 2m, factor: 13m);
        var runner = new HookRunner(world, () => AddNewerCurrentRunAsync(world));

        await RunAsync(world, runner, CancellationToken.None);

        Assert.Equal(26m, runner.SeenByMethodology);
        Assert.Equal(Stale, await OutputAsync(world));
        Assert.Equal(0, await RecalculationAuditAsync(world));
    }

    /// <summary>LOW-1 (DESIGN 2): pending formulas over <c>PendingFormulaMaxCells</c> fail the step; nothing is written.</summary>
    [Fact]
    public async Task Pending_formulas_over_the_limit_fail_closed()
    {
        var world = await ArrangeAsync(periodKey: 202612, input: 9m, factor: 17m);

        var error = await Record.ExceptionAsync(
            () => RunAsync(world, new HookRunner(world, () => Task.CompletedTask), CancellationToken.None, maxPendingCells: 0));

        // The person who started it reads the reason and the setting, not "unexpected error"; a repeat would end the same.
        var failure = Assert.IsType<BusinessRuleException>(error);
        Assert.Equal("err.ECR-CALC-0422.recalcTooLarge", failure.Details?["messageKey"]);
        Assert.Equal("0", failure.Details?["max"]);
        Assert.Contains("Recalculation:PendingFormulaMaxCells", failure.Message, StringComparison.Ordinal);
        Assert.False(JobRetryPolicy.IsWorthRetrying(failure));
        Assert.Equal(Stale, await OutputAsync(world));
        Assert.Equal(0, await CurrentRunsAsync(world));
    }

    private async Task<World> ArrangeAsync(int periodKey, decimal input, decimal factor)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: periodKey, columnCount: 3, rowCount: 1);
        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
            $"({periodKey}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, {input.ToString(CultureInfo.InvariantCulture)}, 0, 0), " +
            $"({periodKey}, {doc.RowIds[0]}, {doc.ColumnDefIds[2]}, {doc.TableDefId}, {Stale.ToString(CultureInfo.InvariantCulture)}, 1, 0);");

        return new World(builder, doc, periodKey, $"[IN] * {factor.ToString(CultureInfo.InvariantCulture)}", sql.ConnectionString);
    }

    private static async Task RunAsync(
        World world, ICalculationRunner runner, CancellationToken ct, bool gate = false, int? maxPendingCells = null,
        TaskCompletionSource<int>? session = null)
    {
        await using var db = world.Builder.CreateContext();
        if (session is not null)
        {
            // One connection for the whole job, so its session id is the switch's.
            await db.Database.OpenConnectionAsync(ct);
            session.SetResult(await SessionAsync(db));
        }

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
        var job = new RecalculationJob(
            db, runner, runs, Formulas(db, world, clock), clock, audit: new AuditWriter(db),
            sheetGate: gate ? new SheetEditGate(db) : null)
        {
            PendingFormulaMaxCells = maxPendingCells ?? RecalculationJob.DefaultPendingFormulaMaxCells,
        };

        await job.ExecuteAsync(
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, world.PeriodKey, TriggeredByUserId: UserId),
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

    /// <summary>A published methodology bound to the document table: its sheet becomes a guard of the switch.</summary>
    private static async Task AddBindingAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"RSI{Guid.NewGuid():N}"[..16]), Text("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        db.CalculationBindings.Add(new CalculationBinding(
            world.Doc.TableDefId, world.Doc.ColumnDefIds[0], methodology.Id, "out", "{}"));
        db.MethodologyVersions.Add(new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now));
        await db.SaveChangesAsync();
    }

    /// <summary>Submits the sheet (once), and approves it when asked.</summary>
    private static async Task SubmitAsync(World world, bool approve)
    {
        await using var db = world.Builder.CreateContext();
        var state = await db.ApprovalStates.SingleOrDefaultAsync(a => a.DocumentId == world.Doc.DocumentId
                                                                      && a.SheetDefId == world.Doc.SheetDefId
                                                                      && a.PeriodKey == world.PeriodKey
                                                                      && a.SheetCopyId == null);
        if (state is null)
        {
            state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, world.PeriodKey);
            state.Submit(UserId, Now.AddMinutes(-5));
            db.ApprovalStates.Add(state);
        }

        if (approve)
        {
            state.Approve(UserId, Now);
        }

        await db.SaveChangesAsync();
    }

    private static async Task AddNewerCurrentRunAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var run = new CalculationRun(world.Doc.ProjectId, world.PeriodKey, UserId, Now, world.Doc.DocumentId);
        run.Complete("Succeeded", Now, "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
    }

    private static async Task<int> SessionAsync(EcrDbContext db)
        => await db.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync();

    /// <summary>Waits until the session waits for an application lock; <c>false</c> after 30 s.</summary>
    private async Task<bool> WaitUntilWaitingAsync(int session)
    {
        // Polls the condition (the lock wait in sys.dm_tran_locks) every 25 ms up to the deadline.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        do
        {
            if (await CountAsync(
                    "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' " +
                    $"AND resource_database_id = DB_ID() AND request_session_id = {session}") > 0)
            {
                return true;
            }
        }
        while (DateTime.UtcNow < deadline && await poll.WaitForNextTickAsync());

        return false;
    }

    private Task<int> GrantedSheetLocksAsync(int session)
        => CountAsync(
            "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'GRANT' " +
            $"AND resource_database_id = DB_ID() AND request_session_id = {session} AND resource_description LIKE '%sheet-ed%'");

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
            $"AND PeriodKey = {world.PeriodKey} AND Status = N'{CalculationRun.CurrentStatus}'");

    private async Task<int> CountAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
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

    /// <summary>The methodology phase: reads the formula cell through the cell port (the overlay), then runs the hook.</summary>
    private sealed class HookRunner(World world, Func<Task> hook) : ICalculationRunner
    {
        public decimal? SeenByMethodology { get; private set; }

        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            await using (var db = world.Builder.CreateContext())
            {
                var slice = await new NormalizedCellStore(db).ReadSliceAsync(
                    world.Doc.TableInstanceId, new PeriodKey(world.PeriodKey), CancellationToken.None);
                SeenByMethodology = slice
                    .SingleOrDefault(c => c.Address.TableRowId == world.Doc.RowIds[0]
                                          && c.Address.ColumnDefId == world.Doc.ColumnDefIds[2])
                    ?.Value.ValueNumeric;
            }

            await hook();
            return new ModuleProfile();
        }
    }

    private sealed class Progress : IJobProgress, IJobIdentity
    {
        public string JobId { get; } = $"IRecalculationJob-switch-{Guid.NewGuid():N}";

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}

using System.Globalization;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// Database queue mode (live): a month is approved, or its period closed, while its recalculation runs - claimed, leased
/// and fenced as by the worker, through the real container. A formula cell must not change AFTER that event.
/// </summary>
/// <remarks>
/// The event reads the cell itself: the value a person approved (or closed with) is what the cell holds at that moment, and
/// that value has to stay. A number written BEFORE the event is not an overwrite. The project is active and its window has
/// ended (a closed month inside an open window is recalculated by design).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class RecalculationMonthLockedMidRunSqlTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Year = 2096;
    private const int Months = 3;
    private const int Rows = 2;
    private const int Target = 2;

    private static readonly DateTime Now = new(Year, 1, 15, 9, 0, 0, DateTimeKind.Utc);

    private sealed record World(
        TestDocumentBuilder Builder,
        TestDocument Doc,
        IReadOnlyDictionary<int, IReadOnlyList<long>> Rows,
        IReadOnlyDictionary<int, int> Formulas);

    /// <summary>The four cases in both chain shapes: one month per claim and several months in one claim.</summary>
    /// <param name="approve">Approve the sheet; <c>false</c> - close the period.</param>
    /// <param name="afterFormulas">After the month's formula phase (before the switch); <c>false</c> - before it.</param>
    /// <param name="budget">Step budget: 0 - one month per claim, large - the whole year in one claim.</param>
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 600_000)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 600_000)]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 600_000)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 600_000)]
    public async Task Formula_cell_does_not_change_after_the_month_is_approved_or_closed(bool approve, bool afterFormulas, int budget)
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await PressAsync(provider, world, budget, new Hook((_, _) => false, () => Task.CompletedTask));
        var first = await FormulaAsync(world, Target);
        Assert.Equal(Target * 3m, first);
        await EditInputAsync(world, Target, 1000m);

        decimal? atEvent = null;
        DateTime eventAt = default;
        var hook = new Hook((step, done) => step == Target && done == afterFormulas, async () =>
        {
            await (approve ? ApproveAsync(world) : CloseAsync(world));
            atEvent = await FormulaAsync(world, Target);
            eventAt = await SqlNowAsync();
        });
        var outcome = await PressAsync(provider, world, budget, hook);

        var end = await FormulaAsync(world, Target);
        var endAt = await SqlNowAsync();
        var results = await ResultAsync(world, Target);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{(approve ? "approve" : "close")} {(afterFormulas ? "after" : "before")} formulas, budget {budget}: before {first:0}, "
            + $"at event ({eventAt:HH:mm:ss.fff}) {atEvent:0}, end ({endAt:HH:mm:ss.fff}) {end:0}; job: {outcome}; "
            + $"results {results}"));
        Assert.True(hook.Fired);
        Assert.Equal(atEvent, end);
    }

    /// <summary>
    /// The rule of what may be written stays as it was: a closed month inside an OPEN project window is recalculated; a
    /// project that started archiving is not.
    /// </summary>
    /// <param name="archive">Archiving starts; <c>false</c> - the period closes, the window is open.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_inside_an_open_window_does_not_stop_the_write_and_archiving_does(bool archive)
    {
        var world = await ArrangeAsync();
        await ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE doc.Project SET PeriodStart = '{Year}-01-01', PeriodEnd = '{Year}-12-31', WindowOffsetDays = 30 WHERE Id = {world.Doc.ProjectId}"));
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await PressAsync(provider, world, 0, new Hook((_, _) => false, () => Task.CompletedTask));
        await EditInputAsync(world, Target, 1000m);

        var hook = new Hook((step, done) => step == Target && !done, async () => await (archive
            ? ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE doc.Project SET IsArchiving = 1 WHERE Id = {world.Doc.ProjectId}"))
            : CloseAsync(world)));
        var outcome = await PressAsync(provider, world, 0, hook);
        output.WriteLine($"archive {archive}: {outcome}, end {await FormulaAsync(world, Target)}");

        Assert.True(hook.Fired);
        Assert.Equal(archive ? Target * 3m : 3000m, await FormulaAsync(world, Target));
    }

    /// <summary>
    /// While the formula cells are being written, closing the period waits for the commit (here: its lock times out), and
    /// another writer of the same period does not (the lock is shared). The lock is on exactly ONE period row: another month of
    /// the same project and the same month of another project can be locked exclusively at once.
    /// </summary>
    [Fact]
    public async Task Closing_waits_for_the_formula_write_and_another_writer_does_not()
    {
        var world = await ArrangeAsync();
        var other = await ArrangeAsync();
        Assert.NotEqual(world.Doc.ProjectId, other.Doc.ProjectId);
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var row = PeriodRow(world, Target);
        var tries = new List<(string Kind, int Error)>();
        var watching = false;
        using (new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (watching && command.CommandText is { } text && text.Contains("MERGE doc.CellValue", StringComparison.OrdinalIgnoreCase)
                && command.Transaction is not null)
            {
                watching = false;
                tries.Add(("close", TryNow(ExclusiveLock(row))));
                tries.Add(("other month", TryNow(ExclusiveLock(PeriodRow(world, Target + 1)))));
                tries.Add(("other project", TryNow(ExclusiveLock(PeriodRow(other, Target)))));
                tries.Add(("write", TryNow($"SELECT 1 FROM doc.Period WITH (REPEATABLEREAD, ROWLOCK) {row}")));
            }

            return false;
        }))
        {
            await PressAsync(provider, world, 0, new Hook((step, done) => step == Target && !done, () =>
            {
                watching = true;
                return Task.CompletedTask;
            }));
        }

        output.WriteLine(string.Join("; ", tries));
        Assert.Equal([("close", 1222), ("other month", 0), ("other project", 0), ("write", 0)], tries);
    }

    private static string PeriodRow(World world, int month)
        => string.Create(CultureInfo.InvariantCulture, $"WHERE ProjectId = {world.Doc.ProjectId} AND PeriodKey = {Period(month)}");

    /// <summary>Takes the period row as closing does; fails if there is no such row (an empty lock would prove nothing).</summary>
    private static string ExclusiveLock(string row)
        => $"UPDATE doc.Period WITH (UPDLOCK, ROWLOCK) SET State = State {row}; IF @@ROWCOUNT <> 1 THROW 50000, N'no period row', 1";

    /// <summary>Runs a statement in its own transaction without waiting for locks; the SQL error number or 0.</summary>
    private int TryNow(string statement)
    {
        using var connection = new SqlConnection(sql.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SET LOCK_TIMEOUT 200; BEGIN TRANSACTION; " + statement + "; ROLLBACK;";
        try
        {
            command.ExecuteNonQuery();
            return 0;
        }
        catch (SqlException refused)
        {
            return refused.Number;
        }
    }

    /// <summary>Enqueues the whole-document press and runs it as the worker: claim, lease bound, fenced complete/continue.</summary>
    private static async Task<string> PressAsync(ServiceProvider provider, World world, int budget, Hook hook)
    {
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            var scheduler = new DbBackgroundJobScheduler(
                scope.ServiceProvider.GetRequiredService<IJobQueue>(),
                new QuartzJobScheduler(null, new JobProgressStore(db), new Ecr.Infrastructure.SystemClock()), new JobQueueSignal());
            await scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearScopedTargetOf(world.Doc.DocumentId, Year, null),
                new
                {
                    world.Doc.DocumentId, SheetDefId = (int?)null, PeriodKey = (int?)null, Year, TriggeredByUserId = 7,
                    ForceFull = true, ScreenPeriods = new[] { Period(1) },
                },
                CancellationToken.None,
                7);
        }

        for (var claims = 0; ; claims++)
        {
            await using var scope = provider.CreateAsyncScope();
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
            var claimed = await queue.ClaimAsync([JobLanes.Recalc], "test/locked-month", JobQueueLimits.DefaultLease, CancellationToken.None);
            if (claimed is null)
            {
                return $"done, {claims} claims";
            }

            scope.ServiceProvider.GetRequiredService<JobLeaseContext>().Bind(claimed.Claim);
            var job = (RecalculationJob)scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
            typeof(RecalculationJob).GetProperty(nameof(RecalculationJob.StepBudgetMs))!.SetValue(job, budget);
            typeof(RecalculationJob).GetProperty(nameof(RecalculationJob.YieldToQueuedAfterMs))!.SetValue(job, 0);
            try
            {
                await job.ExecuteAsync(claimed.PayloadJson, hook, CancellationToken.None);
                Assert.True(await queue.CompleteAsync(claimed.Claim, CancellationToken.None));
            }
            catch (JobContinuedException next)
            {
                Assert.True(await queue.ContinueAsync(
                    claimed.Claim, next.PayloadJson, next.Delay, next.SettleThrough, CancellationToken.None));
            }
            catch (JobDeferredException deferred) when (!deferred.Message.Contains("stalled", StringComparison.OrdinalIgnoreCase))
            {
                // The sheet was busy: the worker would run the job again later. A deadlock or a timeout ("stalled") goes out.
                Assert.True(await queue.CompleteAsync(claimed.Claim, CancellationToken.None));
                return "deferred";
            }
            catch (Exception refused) when (refused is ConcurrencyConflictException or BusinessRuleException)
            {
                Assert.True(await queue.CompleteAsync(claimed.Claim, CancellationToken.None));
                return $"refused {JobRetryPolicy.ErrorCodeOf(refused)}";
            }
        }
    }

    private ServiceProvider Provider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private Task<object?> EditInputAsync(World world, int month, decimal value)
        => ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE v SET ValueNumeric = {value} FROM doc.CellValue AS v JOIN cfg.ColumnDef AS c ON c.Id = v.ColumnDefId "
            + $"WHERE v.PeriodKey = {Period(month)} AND v.TableRowId = {world.Rows[month][0]} AND c.Code = N'{Code("IN", month)}'; "
            + $"IF @@ROWCOUNT <> 1 THROW 50000, N'no input cell', 1;"));

    private Task<object?> ApproveAsync(World world)
        => ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ApprovedByUserId) VALUES "
            + $"({world.Doc.DocumentId}, {world.Doc.SheetDefId}, {Period(Target)}, {(byte)DocumentStatus.Approved}, SYSUTCDATETIME(), 1);"));

    private static async Task CloseAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var key = Period(Target);
        (await db.Periods.SingleAsync(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == key))
            .AdvanceTo(PeriodState.Closed, Now);
        await db.SaveChangesAsync();
    }

    private Task<object?> ExecuteAsync(string statement) => ScalarAsync(statement);

    private async Task<DateTime> SqlNowAsync() => (DateTime)(await ScalarAsync("SELECT SYSUTCDATETIME()"))!;

    private async Task<object?> ScalarAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        return await command.ExecuteScalarAsync();
    }

    /// <summary>Runs an action once at a point of the chain; the month's step is counted by the formula phase messages.</summary>
    private sealed class Hook(Func<int, bool, bool> when, Func<Task> action) : IJobProgress
    {
        private int _step;

        public bool Fired { get; private set; }

        public async Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            var done = message?.Contains("jobs.recalcFormulasDone", StringComparison.Ordinal) == true;
            if (!done && message?.Contains("jobs.recalcFormulas", StringComparison.Ordinal) != true)
            {
                return;
            }

            _step += done ? 0 : 1;
            if (!Fired && when(_step, done))
            {
                Fired = true;
                await action();
            }
        }
    }

    /// <summary>The formula column's stored value in its owner month (first row).</summary>
    private async Task<decimal?> FormulaAsync(World world, int month)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(
            CultureInfo.InvariantCulture,
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {Period(month)} AND TableRowId = {world.Rows[month][0]} " +
            $"AND ColumnDefId = {world.Formulas[month]}");
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? null : (decimal)result;
    }

    /// <summary>The month's current results of its methodology, ordered: <c>Mm|v1,v2,..</c>.</summary>
    private static async Task<string> ResultAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var rows = await new CalculationResultStore(db, new TestClock(Now))
            .ReadCurrentAsync(world.Doc.DocumentId, Period(month), default);
        var code = Code("M", month);
        return code + "|" + string.Join(
            ",",
            rows.Where(r => r.OutputCode == code).Select(r => r.Value).Order()
                .Select(v => v.ToString("0.####", CultureInfo.InvariantCulture)));
    }

    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: Rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 0);

        var rows = new Dictionary<int, IReadOnlyList<long>> { [1] = doc.RowIds };
        for (var p = 2; p <= Months; p++)
        {
            rows[p] = (await builder.AddPeriodInstanceAsync(doc, Key(p))).RowIds;
        }

        var inputs = new Dictionary<int, int>();
        var formulas = new Dictionary<int, int>();
        var results = new Dictionary<int, int>();
        string tableCode;
        int unitId;
        await using (var db = builder.CreateContext())
        {
            foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
            {
                period.AdvanceTo(PeriodState.Open, Now);
            }

            (await db.Projects.SingleAsync(p => p.Id == doc.ProjectId)).Activate(Now);

            var table = await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId);
            tableCode = table.Code;
            var columns = new List<ColumnDef>();
            for (var m = 1; m <= Months; m++)
            {
                foreach (var (prefix, ordinal, type) in new[]
                         {
                             ("IN", 10, CellDataType.Decimal), ("F", 30, CellDataType.Decimal), ("X", 50, CellDataType.Calculated),
                         })
                {
                    var column = new ColumnDef(table.Id, EcrCode.Create(Code(prefix, m)), Name(prefix), ordinal + m, type);
                    column.SetMonth(true, (byte)m);
                    columns.Add(column);
                }
            }

            db.ColumnDefs.AddRange(columns);
            await db.SaveChangesAsync();

            for (var m = 1; m <= Months; m++)
            {
                inputs[m] = columns.Single(c => c.Code == Code("IN", m)).Id;
                formulas[m] = columns.Single(c => c.Code == Code("F", m)).Id;
                results[m] = columns.Single(c => c.Code == Code("X", m)).Id;
                var formula = new FormulaDef(table.Id, FormulaScope.Column, $"[{Code("IN", m)}] * 3", ExpressionDialect.Template);
                formula.AssignColumn(formulas[m]);
                db.FormulaDefs.Add(formula);
                for (var r = 0; r < Rows; r++)
                {
                    db.CellValues.Add(new CellValue(
                        new CellAddress(Key(m), rows[m][r], inputs[m]), doc.TableDefId,
                        new CellValueData { ValueNumeric = m + (r * 100) }));
                }
            }

            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}");
        }

        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        for (var m = 1; m <= Months; m++)
        {
            var code = Code("M", m);
            await PublishAsync(
                builder, doc, unitId, string.Create(CultureInfo.InvariantCulture, $"Q{tag}{m:00}"),
                string.Create(CultureInfo.InvariantCulture, $"rows from {tableCode};\noutput {code}: kg = row.F[{m}] * 2;"),
                code, results[m]);
        }

        return new World(builder, doc, rows, formulas);
    }

    /// <summary>Publishes a script version: text through the domain, output, binding and read tables directly.</summary>
    private static async Task PublishAsync(
        TestDocumentBuilder builder, TestDocument doc, int unitId, string key, string text, string outputCode, int columnId)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        await using var db = builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create("SC" + key), Name("script"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, Ecr.Domain.Enums.TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var outputRow = new MethodologyOutput(version.Id, EcrCode.Create(outputCode), unitId, 1);
        outputRow.SetPerSubstance(false);
        db.MethodologyOutputs.Add(outputRow);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, columnId, methodology.Id, outputCode, "{}"));
        foreach (var code in compiled.Script!.ReadTables)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, code));
        }

        await db.SaveChangesAsync();
    }

    private static string Code(string prefix, int month) => prefix + "_M" + month.ToString("00", CultureInfo.InvariantCulture);

    private static int Period(int month) => (Year * 100) + month;

    private static PeriodKey Key(int month) => new(Period(month));

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}

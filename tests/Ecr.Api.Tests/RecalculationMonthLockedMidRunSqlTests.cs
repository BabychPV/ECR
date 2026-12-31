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

    /// <summary>Not a budget: the job without the database queue (Quartz) - the whole year in one execution.</summary>
    private const int Quartz = -1;

    /// <summary>
    /// The four cases with one month per claim, several months in one claim, and without the database queue (Quartz). What the
    /// month held at the event stays - cell and results; a refused run names the document and the month; the repeat ends
    /// without the month and still computes the next one.
    /// </summary>
    /// <param name="approve">Approve the sheet; <c>false</c> - close the period.</param>
    /// <param name="afterFormulas">After the month's formula phase (before the switch); <c>false</c> - before it.</param>
    /// <param name="budget">Step budget: 0 - one month per claim, large - the whole year in one claim; <see cref="Quartz"/>.</param>
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 600_000)]
    [InlineData(false, false, Quartz)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 600_000)]
    [InlineData(false, true, Quartz)]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 600_000)]
    [InlineData(true, false, Quartz)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 600_000)]
    [InlineData(true, true, Quartz)]
    public async Task Month_approved_or_closed_mid_run_keeps_its_cells_and_results(bool approve, bool afterFormulas, int budget)
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await PressAsync(provider, world, budget, Hook.None);
        var first = await FormulaAsync(world, Target);
        Assert.Equal(Target * 3m, first);
        await EditInputAsync(world, Target, 1000m);
        await EditInputAsync(world, Target + 1, 1000m);

        decimal? atEvent = null;
        string? resultsAtEvent = null;
        DateTime eventAt = default;
        var hook = new Hook(At(budget, afterFormulas), async () =>
        {
            await (approve ? ApproveAsync(world) : CloseAsync(world));
            atEvent = await FormulaAsync(world, Target);
            resultsAtEvent = await ResultAsync(world, Target);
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
        Assert.Equal(resultsAtEvent, results);
        if (approve && !afterFormulas)
        {
            Assert.StartsWith("done", outcome, StringComparison.Ordinal);
        }
        else
        {
            AssertRefused(world, outcome);
        }

        await AssertRepeatEndsWithoutTheMonthAsync(provider, world, budget, atEvent, resultsAtEvent);
    }

    /// <summary>
    /// The switch of the results waits for the month's sheet (somebody submits it), and the month is closed meanwhile: the
    /// results stay the ones it was closed with. The period used to be read before the wait.
    /// </summary>
    /// <param name="budget">Step budget or <see cref="Quartz"/>.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(600_000)]
    [InlineData(Quartz)]
    public async Task Month_closed_while_the_switch_waits_for_its_sheet_keeps_its_results(int budget)
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await PressAsync(provider, world, budget, Hook.None);
        var before = await ResultAsync(world, Target);
        await EditInputAsync(world, Target, 1000m);
        await EditInputAsync(world, Target + 1, 1000m);

        Task<decimal?>? closing = null;
        var hook = new Hook(At(budget, afterFormulas: true), async () =>
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = Task.Run(() => CloseWhileTheSheetIsHeldAsync(world, held));
            await Task.WhenAny(held.Task, closing);
        });
        var outcome = await PressAsync(provider, world, budget, hook);
        Assert.NotNull(closing);
        var atClosing = await closing;

        output.WriteLine($"budget {budget}: {outcome}; cell at closing {atClosing}, end {await FormulaAsync(world, Target)}; "
            + $"results before {before}, end {await ResultAsync(world, Target)}");
        Assert.Equal(atClosing, await FormulaAsync(world, Target));
        Assert.Equal(before, await ResultAsync(world, Target));
        AssertRefused(world, outcome);
        await AssertRepeatEndsWithoutTheMonthAsync(provider, world, budget, atClosing, before);
    }

    /// <summary>When the hook fires: the target month's step; without the database queue the year is one step.</summary>
    private static Func<int, bool, bool> At(int budget, bool afterFormulas)
        => (step, done) => step == (budget == Quartz ? 1 : Target) && done == afterFormulas;

    /// <summary>The stored reason of the job: the state conflict with the document and the month in it.</summary>
    private static void AssertRefused(World world, string outcome)
    {
        Assert.StartsWith("refused ECR-CALC-0409", outcome, StringComparison.Ordinal);
        Assert.Contains("recalcStateChanged", outcome, StringComparison.Ordinal);
        Assert.Contains("\"" + world.Doc.DocumentId.ToString(CultureInfo.InvariantCulture) + "\"", outcome, StringComparison.Ordinal);
        Assert.Contains("\"" + Period(Target).ToString(CultureInfo.InvariantCulture) + "\"", outcome, StringComparison.Ordinal);
    }

    private async Task AssertRepeatEndsWithoutTheMonthAsync(
        ServiceProvider provider, World world, int budget, decimal? cell, string? results)
    {
        Assert.StartsWith("done", await PressAsync(provider, world, budget, Hook.None), StringComparison.Ordinal);
        Assert.Equal(cell, await FormulaAsync(world, Target));
        Assert.Equal(results, await ResultAsync(world, Target));
        Assert.Equal(3000m, await FormulaAsync(world, Target + 1));
        Assert.Contains("6000", await ResultAsync(world, Target + 1), StringComparison.Ordinal);
    }

    /// <summary>
    /// Holds the month's sheet exclusively, as a submit does, closes the period once somebody waits for the sheet, and lets go.
    /// </summary>
    /// <param name="world">The world.</param>
    /// <param name="held">Set once the sheet is held.</param>
    /// <param name="tries">
    /// Receives whether the period can be locked while the switch waits for the sheet (the SQL error, 0 - yes); if it cannot,
    /// the period is not closed (closing would wait for the switch, and the switch for this sheet).
    /// </param>
    /// <returns>The formula cell at the closing.</returns>
    private async Task<decimal?> CloseWhileTheSheetIsHeldAsync(World world, TaskCompletionSource held, List<int>? tries = null)
    {
        await using var db = world.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await new SheetEditGate(db).EnterSubmitAsync(world.Doc.DocumentId, world.Doc.SheetDefId, Key(Target), CancellationToken.None);
        held.SetResult();
        for (var i = 0; ; i++)
        {
            Assert.True(i < 200, "nobody waited for the sheet");
            if ((int)(await ScalarAsync(
                    "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' "
                    + "AND resource_database_id = DB_ID()"))! > 0)
            {
                break;
            }

            await Task.Delay(50);
        }

        tries?.Add(TryNow(ExclusiveLock(PeriodRow(world, Target))));
        if (tries is null || tries[^1] == 0)
        {
            await CloseAsync(world);
        }

        var cell = await FormulaAsync(world, Target);
        await transaction.RollbackAsync();
        return cell;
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
        if (archive)
        {
            // Its own text, not "closed, the job will repeat".
            Assert.Contains("projectArchived", outcome, StringComparison.Ordinal);
        }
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

    /// <summary>
    /// A closed month open for ONE document: closing that exception by hand changes only its own row, so the write holds it too.
    /// </summary>
    [Fact]
    public async Task Closing_the_exception_of_one_document_waits_for_the_formula_write()
    {
        var world = await ArrangeAsync();
        await CloseAsync(world);
        await using (var db = world.Builder.CreateContext())
        {
            var name = $"lm_{Guid.NewGuid():N}"[..20];
            var user = new Ecr.Domain.Entities.Security.User(name, name, AuthProvider.Local);
            user.SetPassword(new Ecr.Infrastructure.Security.PasswordHasher().Hash("Locked-Month-Exception-2026!"));
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
                world.Doc.DocumentId, Period(Target), Now.AddDays(3), "this document only", user.Id, Now));
            await db.SaveChangesAsync();
        }

        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var close = string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE doc.DocumentPeriodReopen WITH (ROWLOCK) SET ClosedAt = SYSUTCDATETIME(), CloseReason = N'manual' WHERE DocumentId = {world.Doc.DocumentId} AND PeriodKey = {Period(Target)} AND ClosedAt IS NULL; IF @@ROWCOUNT <> 1 THROW 50000, N'no exception row', 1");
        var tries = new List<int>();
        var watching = false;
        string outcome;
        using (new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (watching && command.CommandText is { } text && text.Contains("MERGE doc.CellValue", StringComparison.OrdinalIgnoreCase)
                && command.Transaction is not null)
            {
                watching = false;
                tries.Add(TryNow(close));
            }

            return false;
        }))
        {
            outcome = await PressAsync(provider, world, 0, new Hook(At(0, afterFormulas: false), () =>
            {
                watching = true;
                return Task.CompletedTask;
            }));
        }

        output.WriteLine($"{outcome}: {string.Join(", ", tries)}");
        Assert.StartsWith("done", outcome, StringComparison.Ordinal);
        Assert.Equal([1222], tries);
        Assert.Equal(Target * 3m, await FormulaAsync(world, Target));
        Assert.Equal(0, TryNow(close));
    }

    /// <summary>A writer that may write a closed month anyway (own edit, submit, administrator) keeps no lock: closing goes on.</summary>
    /// <param name="allowClosed">The writer may write a closed month.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Period_is_held_only_where_closing_would_stop_the_write(bool allowClosed)
    {
        var world = await ArrangeAsync();
        await using var db = world.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var denial = await new PeriodStore(db, new TestClock(Now))
            .HoldForRecalculationAsync(world.Doc.DocumentId, Period(Target), allowClosed, CancellationToken.None);

        Assert.Equal(Ecr.Application.Calculations.RecalculationWriteDenial.None, denial);
        Assert.Equal(allowClosed ? 0 : 1222, TryNow(ExclusiveLock(PeriodRow(world, Target))));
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
        if (budget == Quartz)
        {
            // Quartz: no claim and no lease - the job runs the payload it was queued with.
            await using var scope = provider.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(
                    new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7) { Year = Year },
                    hook,
                    CancellationToken.None);
                return "done, quartz";
            }
            catch (Exception refused) when (refused is ConcurrencyConflictException or BusinessRuleException)
            {
                return Refusal(refused);
            }
        }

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
                return Refusal(refused);
            }
        }
    }

    /// <summary>What the job list stores for a refused run: the code and the reason.</summary>
    private static string Refusal(Exception refused)
        => $"refused {JobRetryPolicy.ErrorCodeOf(refused)} {JobRetryPolicy.FailureText(refused, "test")}";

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

        public static Hook None => new((_, _) => false, () => Task.CompletedTask);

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

    /// <param name="methodologies">
    /// <c>false</c> - formulas only: the month's run has no sheet of a methodology to guard, so the formula write is the first
    /// one in the switch to take the sheet.
    /// </param>
    private async Task<World> ArrangeAsync(bool methodologies = true)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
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
        for (var m = 1; methodologies && m <= Months; m++)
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

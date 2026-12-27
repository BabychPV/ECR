using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Review MED-1(b), coordinator review 22.12: the in-process chain reads the year-level state once - what happens to an edit,
/// an approval or a closed period that arrives WHILE the chain runs.
/// </summary>
public sealed partial class RecalculationQuartzYearRunSqlTests
{
    /// <summary>
    /// The press repeated after an edit made while the chain was at month five: without the database queue it is a job of its
    /// own (nothing merges into a running chain), so it takes its own start, watermark and caches - both the month computed
    /// before the edit and the one computed after it end with the new number, not stale, and nothing is queued again. Until
    /// then no month shows an old number as up to date.
    /// </summary>
    [Fact]
    public async Task Edit_during_the_chain_and_a_new_press_end_with_new_numbers_that_are_not_stale()
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var clock = (TestClock)provider.GetRequiredService<IClock>();
        await RunAsync(provider, YearRequest(world));

        clock.Advance(TimeSpan.FromMinutes(10));
        var press = new HookProgress((step, formulasDone) => step == 5 && !formulasDone, async () =>
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await EditInputAsync(world, 2, 1000m, clock.UtcNow);
            await EditInputAsync(world, 8, 2000m, clock.UtcNow);
            clock.Advance(TimeSpan.FromMinutes(1));
        });
        await RunAsync(provider, YearRequest(world), press);
        Assert.True(press.Fired);

        foreach (var (month, value) in new[] { (2, 1000m), (8, 2000m) })
        {
            var stale = await IsStaleAsync(provider, world, month);
            var number = await FormulaAsync(world, month);
            output.WriteLine($"after the chain: month {month} formula {number} stale {stale}");
            Assert.True(stale || number == value * 3m, $"month {month}: old number {number} shown as up to date");
        }

        Assert.Equal(6m, await FormulaAsync(world, 2));

        clock.Advance(TimeSpan.FromMinutes(10));
        await using var scope = provider.CreateAsyncScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>();
        await scope.ServiceProvider.GetRequiredService<IRecalculationJob>()
            .ExecuteAsync(YearRequest(world), new HookProgress((_, _) => false, () => Task.CompletedTask), CancellationToken.None);

        foreach (var (month, value) in new[] { (2, 1000m), (8, 2000m) })
        {
            Assert.Equal(value * 3m, await FormulaAsync(world, month));
            Assert.Contains((value * 6m).ToString("0.####", CultureInfo.InvariantCulture), await ResultAsync(world, month), StringComparison.Ordinal);
            Assert.False(await IsStaleAsync(provider, world, month), $"month {month} is stale after a correct calculation");
        }

        Assert.DoesNotContain(
            scheduler.ReceivedCalls(), c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal));
    }

    /// <summary>
    /// Month six is approved (or its period closed) while the chain runs - after month one, or after month six computed its
    /// formulas but before its switch. Neither its formula cells nor its results change: the switch refuses inside its
    /// transaction (<c>recalcStateChanged</c>), the retry of the job resumes from month six with the state read again, skips
    /// it (an approved sheet goes to the log) and finishes the year.
    /// </summary>
    /// <param name="approve">Approve the sheet; <c>false</c> - close the period.</param>
    /// <param name="atStep">Chain step during which it happens.</param>
    /// <param name="formulasDone">After the formulas of that step.</param>
    [Theory]
    [InlineData(true, 2, false)]
    [InlineData(true, 6, true)]
    [InlineData(false, 2, false)]
    [InlineData(false, 6, true)]
    public async Task Month_approved_or_closed_during_the_chain_keeps_its_cells_and_results(bool approve, int atStep, bool formulasDone)
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var clock = (TestClock)provider.GetRequiredService<IClock>();
        await RunAsync(provider, YearRequest(world));
        var before = await ResultAsync(world, 6);

        // New inputs: a recalculation of month six would change both its formula and its results.
        clock.Advance(TimeSpan.FromMinutes(10));
        foreach (var month in new[] { 5, 6, 7 })
        {
            await EditInputAsync(world, month, 1000m, clock.UtcNow);
        }

        clock.Advance(TimeSpan.FromMinutes(10));
        var press = new HookProgress(
            (step, done) => step == atStep && done == formulasDone,
            () => approve ? ApproveAsync(world, 6) : CloseAsync(world, 6));

        // As the Quartz adapter does: a state conflict is retried with the same job id and payload.
        var attempts = 0;
        for (var finished = false; !finished;)
        {
            attempts++;
            try
            {
                await RunAsync(provider, YearRequest(world), press);
                finished = true;
            }
            catch (ConcurrencyConflictException conflict) when (attempts < 3)
            {
                output.WriteLine($"attempt {attempts}: {conflict.ErrorCode} {conflict.Message}");
                Assert.True(Ecr.Infrastructure.Jobs.JobRetryPolicy.ShouldRetry(0, conflict));

                // The refused attempt left nothing of month six behind.
                Assert.Equal(18m, await FormulaAsync(world, 6));
                Assert.Equal(before, await ResultAsync(world, 6));
            }
        }

        Assert.True(press.Fired);
        output.WriteLine($"attempts: {attempts}");
        Assert.Equal(18m, await FormulaAsync(world, 6));
        Assert.Equal(before, await ResultAsync(world, 6));
        foreach (var month in new[] { 5, 7 })
        {
            Assert.Equal(3000m, await FormulaAsync(world, month));
            Assert.Contains("6000", await ResultAsync(world, month), StringComparison.Ordinal);
        }

        if (approve)
        {
            await using var db = world.Builder.CreateContext();
            Assert.Equal(1, await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM aud.StructureChange
                 WHERE EntityType = {RecalculationSkips.AuditEntityType} AND Operation = {RecalculationSkips.AuditSkippedApproved}
                   AND CorrelationId = {RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, Period(6), null)}
                """).SingleAsync());
        }
    }

    /// <summary>
    /// The first calculation of the year is at January when the methodology of March is switched off. March has no run yet, so the change marks nobody:
    /// March has to be calculated without the methodology.
    /// </summary>
    /// <remarks>Mutation: keep the bindings of the first month for the whole chain - March has results of the methodology and looks current.</remarks>
    [Fact]
    [Trait("Finding", "G09")]
    public async Task Binding_changed_during_the_first_calculation_of_a_year_counts_for_the_later_months()
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var press = new HookProgress((step, formulasDone) => step == 1 && formulasDone, () => ExecuteAsync(
            """
            UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = @table AND OutputCode = @output;
            IF @@ROWCOUNT <> 1 THROW 50000, N'no binding', 1;
            """,
            ("@table", world.Doc.TableDefId), ("@output", Code("M", 3))));

        await RunAsync(provider, YearRequest(world), press);

        Assert.True(press.Fired);
        Assert.Equal(Code("M", 3) + "|", await ResultAsync(world, 3));
        Assert.Equal(ExpectedResults(4), await ResultAsync(world, 4));
    }

    /// <summary>
    /// The same change together with two others: the ids of the bindings switched on have the same sum of squares as the id of the one switched off.
    /// </summary>
    /// <remarks>Mutation: compare a sum over the ids instead of the bindings - March has results of the methodology.</remarks>
    [Fact]
    [Trait("Finding", "G09")]
    public async Task Bindings_changed_with_an_equal_sum_of_squared_ids_count_for_the_later_months()
    {
        var world = await ArrangeAsync();
        await ExecuteAsync(SquareSumBindings.ArrangeSql, ("@table", world.Doc.TableDefId), ("@output", Code("M", 3)));
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        var press = new HookProgress((step, formulasDone) => step == 1 && formulasDone, () => ExecuteAsync(
            SquareSumBindings.SwitchSql, ("@table", world.Doc.TableDefId), ("@output", Code("M", 3))));

        await RunAsync(provider, YearRequest(world), press);

        Assert.True(press.Fired);
        Assert.Equal(Code("M", 3) + "|", await ResultAsync(world, 3));
        Assert.Equal(ExpectedResults(4), await ResultAsync(world, 4));
    }

    private static async Task RunAsync(ServiceProvider provider, object payload, IJobProgress progress)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(payload, progress, CancellationToken.None);
    }

    private static async Task<bool> IsStaleAsync(ServiceProvider provider, World world, int month)
    {
        await using var scope = provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IMethodologyStore>()
            .GetCalculationFreshnessAsync(world.Doc.DocumentId, Period(month), null, CancellationToken.None)).IsStale;
    }

    /// <summary>A user edit of the month's input (first row): the cell and its journal entry.</summary>
    private Task EditInputAsync(World world, int month, decimal value, DateTime at)
        => ExecuteAsync(
            """
            DECLARE @column int = (SELECT Id FROM cfg.ColumnDef WHERE TableDefId = @table AND Code = @code);
            UPDATE doc.CellValue SET ValueNumeric = @value WHERE PeriodKey = @period AND TableRowId = @row AND ColumnDefId = @column;
            IF @@ROWCOUNT <> 1 THROW 50000, N'no input cell', 1;
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES (@at, @period, @document, @row, N'R1', @column, N'0', N'1', 1, N'UserEdit', 0);
            """,
            ("@table", world.Doc.TableDefId), ("@code", Code("IN", month)), ("@value", value), ("@period", Period(month)),
            ("@row", world.Rows[month][0]), ("@document", world.Doc.DocumentId), ("@at", at));

    private Task ApproveAsync(World world, int month)
        => ExecuteAsync(
            """
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ApprovedByUserId)
            VALUES (@document, @sheet, @period, @status, SYSUTCDATETIME(), 1);
            """,
            ("@document", world.Doc.DocumentId), ("@sheet", world.Doc.SheetDefId), ("@period", Period(month)),
            ("@status", (byte)DocumentStatus.Approved));

    private static async Task CloseAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var key = Period(month);
        var period = await db.Periods.SingleAsync(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == key);
        period.AdvanceTo(PeriodState.Closed, Now);
        await db.SaveChangesAsync();
    }

    private async Task ExecuteAsync(string statement, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Runs an action once at a point of the chain; the chain step is counted by the formula phase messages.</summary>
    private sealed class HookProgress(Func<int, bool, bool> when, Func<Task> action) : IJobProgress, IJobIdentity
    {
        private int _step;

        public string JobId { get; } = $"IRecalculationJob-midchain-{Guid.NewGuid():N}";

        public bool Fired { get; private set; }

        public async Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            var done = message?.Contains("jobs.recalcFormulasDone", StringComparison.Ordinal) == true;
            if (!done && message?.Contains("jobs.recalcFormulas", StringComparison.Ordinal) != true)
            {
                return;
            }

            if (!done)
            {
                _step++;
            }

            if (!Fired && when(_step, done))
            {
                Fired = true;
                await action();
            }
        }
    }
}

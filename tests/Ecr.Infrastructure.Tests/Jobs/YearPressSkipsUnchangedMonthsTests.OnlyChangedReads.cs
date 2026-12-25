// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.OnlyChangedReads.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// perf-chain-only-months-that-read-changes: a later month is recalculated only if a number it reads has changed. Measured on a copy:
/// one edit of January recalculated 12 months of each of 50 readers, and in 550 of the 600 runs no number changed.
/// </summary>
/// <remarks>
/// A month too many is a cost, a month too few is a wrong number: every "unknown" row here must recalculate. The changes are rows of
/// <c>aud.CellChange</c> (what the formula recalculation writes) or results of the stand-in methodology.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private const string OnlyChangedReads = "perf-chain-only-months-that-read-changes";

    /// <summary>What to do with later months that read no change; the shipped value watches and plans as before.</summary>
    private RecalculationJob.UnreadChanges _laterMonths = RecalculationJob.UnreadChanges.Watch;

    /// <summary>March changed a computed column nobody reads in another month: only March runs, and the next press finds nothing behind.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_change_nobody_reads_recalculates_only_its_month()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));

        Assert.Equal([202603], await CascadeAsync(builder, document, Press, 202603));

        // The months left out are neither behind nor recalculated by the next press.
        Assert.Equal([202601], (await PressAsync(builder, document, screen: 202601, Press.AddHours(1))).Steps);
    }

    /// <summary>
    /// The price: one edit of January, every later month reads January, but not the number that changed. One run, not one for each open month;
    /// and the same with the changed number read: all of them, none is left out.
    /// </summary>
    [Theory]
    [InlineData(false, new[] { 202601 })]
    [InlineData(true, new[] { 202601, 202602, 202603, 202604, 202605, 202606 })]
    [Trait("Requirement", OnlyChangedReads)]
    [Trait("AC", "AC-P")]
    public async Task An_edit_of_january_costs_the_runs_of_the_months_that_read_it(bool readsTheChange, int[] expected)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var (changed, other) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, readsTheChange ? changed : other, kind: 5, offset: 1);
        await RecalculatedAsync(document, 202601, changed, Baseline.AddMinutes(1));

        Assert.Equal(expected, await CascadeAsync(builder, document, Press, 202601));
    }

    /// <summary>
    /// The numbers of all months are the same with and without leaving months out. April to June are calculated from the current number of
    /// March, so a month left out wrongly keeps the number made from the old one.
    /// </summary>
    /// <param name="shift">How much March changes; 0 - its run gives the same number.</param>
    /// <param name="calculated">The months calculated when months may be left out.</param>
    [Theory]
    [InlineData(1, new[] { 202603, 202604, 202605, 202606 })]
    [InlineData(0, new[] { 202603 })]
    [Trait("Requirement", OnlyChangedReads)]
    [Trait("AC", "AC-D")]
    public async Task The_numbers_are_the_same_with_and_without_leaving_months_out(int shift, int[] calculated)
    {
        var numbers = new Dictionary<RecalculationJob.UnreadChanges, List<string>>();
        foreach (var mode in new[] { RecalculationJob.UnreadChanges.Off, RecalculationJob.UnreadChanges.Skip })
        {
            _laterMonths = mode;
            var (builder, document) = await ArrangeAsync();
            await MakeComputedAsync(document.ColumnDefIds[1]);
            await ReadsAsync(document, document.ColumnDefIds[1], kind: 5, offset: 3);
            var of = 0;
            _runnerFactory = at => new FromMarchRunner(builder, _methodologyVersionId, _unitId, at, () => of);

            // Every month once with today's numbers, then March changes (or not).
            await CascadeAsync(builder, document, Press, Months);
            of = shift;
            var steps = await CascadeAsync(builder, document, Press.AddMinutes(20), 202603);

            Assert.Equal(mode == RecalculationJob.UnreadChanges.Skip ? calculated : [202603, 202604, 202605, 202606], steps);
            await using var db = Sql.CreateContext();
            numbers[mode] = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.SqlQuery<string>(db.Database, $"""
                    SELECT CONCAT(r.PeriodKey, N':', r.SourceRowKey, N':', r.OutputCode, N'=', CAST(r.Value AS decimal(18, 4))) AS Value
                      FROM calc.CalculationResult AS r
                      JOIN calc.CalculationRun AS c ON c.Id = r.CalculationRunId AND c.Status = N'Current'
                     WHERE r.DocumentId = {document.DocumentId}
                    """));
            numbers[mode].Sort(StringComparer.Ordinal);
        }

        Assert.Equal(Months.Length, numbers[RecalculationJob.UnreadChanges.Skip].Count);
        Assert.Contains(numbers[RecalculationJob.UnreadChanges.Skip], n => n.StartsWith("202606:", StringComparison.Ordinal) && n.EndsWith($"={(3 + shift) * 100 + 6}.0000", StringComparison.Ordinal));
        Assert.Equal(numbers[RecalculationJob.UnreadChanges.Off], numbers[RecalculationJob.UnreadChanges.Skip]);
    }

    /// <summary>The number of April to June is made from the current number of March, the others have their own.</summary>
    private sealed class FromMarchRunner(TestDocumentBuilder builder, int versionId, int unitId, DateTime at, Func<int> shift) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, CancellationToken ct)
        {
            await using var db = builder.CreateContext();
            var march = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.SqlQuery<decimal>(db.Database, $"""
                    SELECT CAST(r.Value AS decimal(18, 4)) AS Value
                      FROM calc.CalculationResult AS r
                      JOIN calc.CalculationRun AS c ON c.Id = r.CalculationRunId AND c.Status = N'Current'
                     WHERE r.DocumentId = {documentId} AND r.PeriodKey = 202603
                    """), ct);
            var value = periodKey.Sequence > 3
                ? (march.Single() * 100) + periodKey.Sequence
                : periodKey.Sequence + (periodKey.Sequence == 3 ? shift() : 0);
            await new Ecr.Infrastructure.Persistence.CalculationResultStore(db, new TestClock(at)).WriteResultsAsync(
                calculationRunId,
                [new CalculationOutput(documentId, "R-1", [new CalculationOutputValue(versionId, null, "tons", value, unitId)], [])],
                ct);
            await db.SaveChangesAsync(ct);
            return new ModuleProfile();
        }
    }

    /// <summary>
    /// April is marked "a number this month reads changed in another month": it is out of date, so a cascade that finds nothing it reads
    /// calculates it all the same. The mark on March itself is no change of March: its readers do not follow.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_marked_month_is_always_calculated_and_a_mark_is_no_change()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);
        foreach (var month in new[] { 202603, 202604 })
        {
            await using var db = Sql.CreateContext();
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlAsync(db.Database, $"""
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                                           ChangedByUserId, Origin)
                SELECT {Baseline.AddMinutes(1)}, i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, 0, N'', 3, 0, {CellChangeOrigins.ReadByOtherMonth}
                  FROM doc.TableInstance AS i
                 WHERE i.DocumentId = {document.DocumentId} AND i.PeriodKey = {month}
                """);
        }

        Assert.Equal([202603, 202604], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>
    /// The night is judged the morning after by one SELECT over the rows of the jobs (operations runbook, 4.4): how many runs would have been
    /// left out, and how many of those changed a number after all.
    /// </summary>
    [Theory]
    [InlineData(false, 3, 0)]
    [InlineData(true, 2, 1)]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task What_leaving_out_would_have_done_is_kept_in_the_job(bool aprilChanges, int right, int wrong)
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => aprilChanges && period == 202604 ? RecalculatedAsync(document, 202604, changed, at) : Task.CompletedTask);

        await CascadeAsync(builder, document, Press, 202603);

        var kept = await VerdictsAsync();
        Assert.Equal(right, kept.Count(v => v.EndsWith(":right", StringComparison.Ordinal)));
        Assert.Equal(wrong, kept.Count(v => v.EndsWith(":wrong", StringComparison.Ordinal)));
        Assert.Equal(3, kept.Count);
    }

    /// <summary>
    /// Another run of March became current while this one was calculated: with which of the two the results were compared is not known, so
    /// April to June follow although nothing seems to have changed.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_run_that_became_current_meanwhile_makes_the_change_unknown()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);
        var id = document.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await ExecAsync(
            """
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, ModulesProfileJson)
            SELECT r.ProjectId, r.PeriodKey, r.DocumentId, 'Running', r.StartedAt, r.ModulesProfileJson
              FROM calc.CalculationRun AS r
             WHERE r.DocumentId = CAST(@id AS bigint) AND r.PeriodKey = 202603 AND r.Status = 'Current';
            """,
            id);
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => period != 202603
                ? Task.CompletedTask
                : ExecAsync(
                    """
                    DECLARE @before bigint = (SELECT r.Id FROM calc.CalculationRun AS r
                                               WHERE r.DocumentId = CAST(@id AS bigint) AND r.PeriodKey = 202603 AND r.Status = 'Current');
                    DECLARE @meanwhile bigint = (SELECT MIN(r.Id) FROM calc.CalculationRun AS r
                                                  WHERE r.DocumentId = CAST(@id AS bigint) AND r.PeriodKey = 202603 AND r.Status = 'Running');
                    UPDATE calc.CalculationRun SET Status = 'Superseded' WHERE Id = @before;
                    UPDATE m SET Status = 'Current', FinishedAt = b.FinishedAt, CellChangeWatermark = b.CellChangeWatermark,
                                 InputsCellChangeWatermark = b.InputsCellChangeWatermark, FullAsOfUtc = b.FullAsOfUtc
                      FROM calc.CalculationRun AS m JOIN calc.CalculationRun AS b ON b.Id = @before
                     WHERE m.Id = @meanwhile;
                    UPDATE calc.CalculationResult SET CalculationRunId = @meanwhile WHERE CalculationRunId = @before AND PeriodKey = 202603;
                    """,
                    id));

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>
    /// A sheet approved earlier keeps the binding it was approved with, which is no longer active: a changed output counts for that column too.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_changed_result_counts_for_the_column_of_an_inactive_binding()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        await MakeComputedAsync(document.ColumnDefIds[1]);
        var kept = await ComputedColumnAsync(document);
        await ReadsAsync(document, kept, kind: 5, offset: 3);
        await using (var db = Sql.CreateContext())
        {
            var binding = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                db.CalculationBindings.Where(b => b.TableDefId == document.TableDefId));
            db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
                document.TableDefId, kept, binding.MethodologyId, binding.OutputCode, "{}"));
            await db.SaveChangesAsync();
        }

        await ExecAsync(
            "UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE ColumnDefId = CAST(@id AS int);",
            kept.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await CascadeAsync(builder, document, Press, Months);
        Assert.Equal([202603], await CascadeAsync(builder, document, Press.AddMinutes(10), 202603));

        _valueShift = 1;

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press.AddMinutes(20), 202603));
    }

    /// <summary>The run of April took a part of the month over from an older one: it does not prove that April has seen everything.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_run_that_took_older_results_over_does_not_cover_the_month()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);
        await ExecAsync(
            """
            UPDATE calc.CalculationRun SET FullAsOfUtc = DATEADD(DAY, -1, StartedAt)
             WHERE DocumentId = CAST(@id AS bigint) AND PeriodKey = 202604 AND Status = 'Current';
            """,
            document.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal([202603, 202604], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>What watching has kept in the row of the last cascade.</summary>
    private async Task<List<string>> VerdictsAsync()
    {
        await using var db = Sql.CreateContext();
        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.SqlQuery<string>(db.Database, $"""
                SELECT m.[value] AS Value
                  FROM itg.JobProgress AS j
                 CROSS APPLY OPENJSON(CASE WHEN ISJSON(j.Payload) = 1 THEN j.Payload END, '$.chainLaterMonths') AS m
                 WHERE j.JobId = {_lastCascade}
                """));
    }

    private string _lastCascade = string.Empty;

    /// <summary>March was recalculated and nothing changed: nobody follows, although April to June read it.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task An_unchanged_month_of_a_cascade_moves_nobody()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);

        Assert.Equal([202603], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>March changed the column April to June read: all of them follow.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_change_later_months_read_recalculates_them()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var read = await ComputedColumnAsync(document);
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, read, Baseline.AddMinutes(1));

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>
    /// A to B to C: April reads a column of March, May reads another column of April, which April's own run changes; June reads
    /// nothing that changed.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_change_is_followed_from_month_to_month_as_far_as_it_reaches()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var (ofMarch, ofApril) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, ofMarch, kind: 3, offset: -1);
        await ReadsAsync(document, ofApril, kind: 3, offset: -1);
        await RecalculatedAsync(document, 202603, ofMarch, Baseline.AddMinutes(1));
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => period == 202604 ? RecalculatedAsync(document, 202604, ofApril, at) : Task.CompletedTask);

        Assert.Equal([202603, 202604, 202605], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>
    /// March writes its formulas and then its methodology fails for good. The months that read March are carried on by the next job although
    /// the plan never held them: with or without other months left in it. If nobody reads March, nobody runs.
    /// </summary>
    [Theory]
    [InlineData(true, new[] { 202603 }, new[] { 202604, 202605, 202606 })]
    [InlineData(true, new[] { 202603, 202605 }, new[] { 202604, 202605, 202606 })]
    [InlineData(false, new[] { 202603 }, new int[0])]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_month_that_fails_for_good_loses_no_reader(bool readsMarch, int[] edited, int[] expected)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;

        Assert.Equal(expected, await AfterMarchFailsAsync(readsMarch, edited, () => { }));
    }

    /// <summary>Who reads the failed month cannot be asked: every later month is calculated, and the job reports the failure of the month.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_failed_month_whose_readers_are_not_known_moves_every_later_month()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var fault = new FaultOnce("FormulaDependency");
        _interceptor = fault;

        Assert.Equal([202604, 202605, 202606], await AfterMarchFailsAsync(readsMarch: false, [202603], () => fault.Armed = true));
        Assert.True(fault.Hit);
    }

    /// <summary>The months that are current after a cascade in which March changed a number and then failed; the jobs run in the real worker.</summary>
    private async Task<List<int>> AfterMarchFailsAsync(bool readsMarch, int[] edited, Action beforeFailing)
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, other) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, readsMarch ? changed : other, kind: 5, offset: readsMarch ? (short)3 : (short)2);
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period == 202603)
                {
                    await RecalculatedAsync(document, 202603, changed, at);
                    beforeFailing();
                    throw new InsufficientExecutionStackException("test: methodology of the failing month");
                }
            });
        var target = CalculationTrigger.SourceCascadeTargetOf(document.DocumentId, Year);
        string jobId;
        await using (var host = NewHost())
        {
            jobId = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                target, CascadePayload(document, edited), CancellationToken.None);
        }

        await RunWorkerUntilIdleAsync(builder, target);

        Assert.Equal("Failed", (await RowAsync(jobId))!.State);
        await using var db = Sql.CreateContext();
        Assert.Equal(1, await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(
            db.CalculationRuns, r => r.DocumentId == document.DocumentId && r.PeriodKey == 202603 && r.Status == "Failed"));
        return [.. await CurrentPeriodsStartedAtAsync(document.DocumentId, Press)];
    }

    /// <summary>
    /// S1: the year's total is stored in January. May changes, the total reads May, and a later month reads the total: June runs, with
    /// months left out as without.
    /// </summary>
    [Theory]
    [InlineData(RecalculationJob.UnreadChanges.Off)]
    [InlineData(RecalculationJob.UnreadChanges.Skip)]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_change_reaches_a_later_month_through_the_total_of_the_year_in_january(RecalculationJob.UnreadChanges mode)
    {
        _laterMonths = mode;
        var (builder, document) = await ArrangeAsync();
        var changed = await ComputedColumnAsync(document);
        var total = await ReadsAsync(document, changed, kind: 5, offset: 5);
        await ReadsAsync(document, total.Column, kind: 5, offset: 1, readTable: total.Table);
        await RecalculatedAsync(document, 202605, changed, Baseline.AddMinutes(1));

        Assert.Equal([202605, 202606], await CascadeAsync(builder, document, Press, 202605));
    }

    /// <summary>One statement with a text fails, once, as soon as it is armed.</summary>
    private sealed class FaultOnce(string text) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public bool Hit { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed || !command.CommandText.Contains(text, StringComparison.Ordinal))
            {
                return ValueTask.FromResult(result);
            }

            (Armed, Hit) = (false, true);
            throw new InvalidOperationException("test: who reads the month cannot be asked");
        }
    }

    /// <summary>
    /// The chain is gone after March (the process ended, the job was cancelled). A repeated cascade finds March unchanged; the months that
    /// read the first change are still behind and must run.
    /// </summary>
    /// <param name="secondChange">Whether March changed once more in between, in a column nobody reads.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_chain_that_ended_after_the_changed_month_loses_no_reader(bool secondChange)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var (read, unread) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, read, Baseline.AddMinutes(1));

        await using (var host = NewHost())
        {
            var jobId = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                CalculationTrigger.SourceCascadeTargetOf(document.DocumentId, Year), CascadePayload(document, 202603),
                CancellationToken.None);
            var steps = new List<int>();
            await StepAsync(builder, host, Press, steps, null);
            Assert.Equal([202603], steps);
            await ExecAsync("UPDATE itg.JobProgress SET [State] = 'Cancelled' WHERE JobId = @id;", jobId);
        }

        if (secondChange)
        {
            await RecalculatedAsync(document, 202603, unread, Press.AddMinutes(10));
        }

        Assert.Equal(
            [202603, 202604, 202605, 202606],
            await CascadeAsync(builder, document, Press.AddMinutes(20), 202603));
    }

    /// <summary>A changed result counts through the column its output fills: April to June follow only if they read that column.</summary>
    [Theory]
    [InlineData(true, new[] { 202603, 202604, 202605, 202606 })]
    [InlineData(false, new[] { 202603 })]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_changed_result_moves_the_readers_of_its_column(bool readsTheResult, int[] expected)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();

        // Column 1 is filled by the methodology of the stand-in (output "tons"), see ArrangeAsync.
        await MakeComputedAsync(document.ColumnDefIds[1]);
        await ReadsAsync(document, readsTheResult ? document.ColumnDefIds[1] : await ComputedColumnAsync(document), kind: 5, offset: 3);
        _valueShift = 1;

        Assert.Equal(expected, await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>A read of a whole table or range names no column: unknown, so every later month follows any change.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_read_without_a_column_follows_any_change()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var changed = await ComputedColumnAsync(document, month: 3);
        await ReadsAsync(document, column: null, kind: 0, offset: null);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>An entered value counts like a computed one: April reads what a person typed in March, May and June do not.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task An_entered_value_counts_as_a_change()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var entered = await ColumnAsync(document.TableDefId, CellDataType.Decimal, month: null);
        await ReadsAsync(document, entered, kind: 3, offset: -1);
        await CellChangeAsync(document, 202603, entered, CellChangeOrigins.UserEdit, Baseline.AddMinutes(1));

        Assert.Equal([202603, 202604], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>A row was added to, deleted from or moved in March: which numbers that changes is unknown, so the readers follow.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_changed_row_set_is_unknown_and_moves_the_readers()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);
        await using (var db = Sql.CreateContext())
        {
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlAsync(db.Database, $"""
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                                           ChangedByUserId, Origin)
                SELECT {Baseline.AddMinutes(1)}, i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, {document.RowIds[0]}, N'R9', 1, 1, N'UserEdit'
                  FROM doc.TableInstance AS i
                 WHERE i.DocumentId = {document.DocumentId} AND i.PeriodKey = 202603
                """);
        }

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>
    /// Three documents: this one reads another and is read by a third. The third is told about the months that were recalculated, and only
    /// about them: a month left out has the same numbers as before.
    /// </summary>
    [Theory]
    [InlineData(false, new[] { 202603 })]
    [InlineData(true, new[] { 202603, 202604, 202605, 202606 })]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task The_next_document_is_told_only_about_recalculated_months(bool read, int[] expected)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var (changed, other) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read ? changed : other, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        var hook = new RecordingHook();
        _completionHook = hook;

        Assert.Equal(expected, await CascadeAsync(builder, document, Press, 202603));

        Assert.Equal(expected, hook.Told.Where(t => t.DocumentId == document.DocumentId).SelectMany(t => t.Periods).Distinct().Order());
        Assert.All(hook.Told, t => Assert.Equal(1, t.Hop));
    }

    /// <summary>
    /// A to B to C over three documents, with the real queue, graph and hook: a cascade of A recalculates March of B; April to June of B
    /// follow only if they read what changed, and C is asked for exactly the months of B that were recalculated.
    /// </summary>
    [Theory]
    [InlineData(false, new[] { 202603 })]
    [InlineData(true, new[] { 202603, 202604, 202605, 202606 })]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_third_document_follows_the_recalculated_months_of_the_second(bool read, int[] expected)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, second) = await ArrangeAsync();
        var (changed, other) = (await ComputedColumnAsync(second), await ComputedColumnAsync(second));
        await ReadsAsync(second, read ? changed : other, kind: 5, offset: 3);
        await RecalculatedAsync(second, 202603, changed, Baseline.AddMinutes(1));
        var third = await ReaderDocumentAsync(second);
        _completionHook = new QueueingHook(this);

        Assert.Equal(expected, await CascadeAsync(builder, second, Press, 202603));

        // The parent jobs B's finished months left behind, one per month; then what they queue for C.
        var prefix = $"{nameof(IRegistryImpactRecalculationJob)}~src-t{second.TemplateId}-";
        await using var host = NewHost();
        var parents = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            host.Db.JobProgresses.Where(p => p.TargetKey!.StartsWith(prefix)));
        Assert.Equal(expected.Length, parents.Count);
        foreach (var parent in parents)
        {
            await new RegistryImpactRecalculationJob(
                    new RegistryImpactStore(host.Db),
                    new CalculationTrigger(
                        Scheduler(host), new PeriodStore(host.Db), new WorkflowStore(host.Db), new DocumentStore(host.Db),
                        new DocumentSheetCopyStore(host.Db)),
                    graph: SourceDependencyWorld.Graph(host.Db))
                .ExecuteAsync(parent.Payload, new Progress(null), CancellationToken.None);
        }

        var target = $"{nameof(IRecalculationJob)}~{CalculationTrigger.SourceCascadeTargetOf(third.DocumentId, Year)}";
        var queued = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(host.Db.JobProgresses).Where(p => p.TargetKey == target));
        Assert.Equal(expected, System.Text.Json.JsonSerializer.Deserialize<RecalculationRequest>(queued.Payload!, Web)!.CascadePeriods!);
    }

    /// <summary>A document of the same project, with its own template and all months, whose formula reads <paramref name="source"/>.</summary>
    private async Task<TestDocument> ReaderDocumentAsync(TestDocument source)
    {
        await SourceDependencyWorld.MakeSourceAsync(Sql, source.TemplateId);
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var reader = await builder.BuildAsync();
        foreach (var month in Months.Skip(1))
        {
            await builder.AddPeriodInstanceAsync(reader, new PeriodKey(month));
        }

        await using (var db = Sql.CreateContext())
        {
            var code = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code));
            var formula = new FormulaDef(
                reader.TableDefId, FormulaScope.Column, $"DOCVALUE('{code}', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
            formula.AssignColumn(reader.ColumnDefIds[1]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
        }

        await SourceDependencyWorld.MoveAsync(Sql, reader.DocumentId, source.ProjectId);
        await using var periods = Sql.CreateContext();
        foreach (var period in await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                     periods.Periods.Where(p => p.ProjectId == source.ProjectId)))
        {
            period.AdvanceTo(PeriodState.Open, Baseline);
        }

        await periods.SaveChangesAsync();
        return reader;
    }

    /// <summary>The product's hook, each time with a connection of its own.</summary>
    private sealed class QueueingHook(YearPressSkipsUnchangedMonthsTests test) : IRecalculationCompletionHook
    {
        public async Task OnSucceededAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, CancellationToken ct)
        {
            await using var host = test.NewHost();
            await new SourceDocumentChangeHook(host.Db, Scheduler(host)).OnSucceededAsync(periodsByDocument, sourceHop, ct);
        }

        public Task OnCellsEditedAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// The shipped mode plans as before and says what leaving out would have done. April to June are in today's plan although nobody reads
    /// the column March changed; when the run of April then does change a number, leaving it out would have been wrong, and that is an error in the log
    /// that names the document, the month and the column.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task Watching_plans_as_before_and_reports_a_wrong_skip(bool aprilChanges)
    {
        var (builder, document) = await ArrangeAsync();
        Assert.Equal(RecalculationJob.UnreadChanges.Watch, _laterMonths);
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => aprilChanges && period == 202604 ? RecalculatedAsync(document, 202604, changed, at) : Task.CompletedTask);
        var log = new RecordingLogger();
        _logger = log;

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));

        var errors = log.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Text).ToList();
        var summary = Assert.Single(log.Entries, e => e.Level != LogLevel.Error && e.Text.StartsWith("Later months:", StringComparison.Ordinal)).Text;
        if (aprilChanges)
        {
            var error = Assert.Single(errors);
            Assert.Contains($"document {document.DocumentId}, month 202604", error, StringComparison.Ordinal);
            Assert.Contains(changed.ToString(System.Globalization.CultureInfo.InvariantCulture), error, StringComparison.Ordinal);
            Assert.Contains("numbers did not change: 202605,202606;", summary, StringComparison.Ordinal);
            Assert.Contains("CHANGED: 202604;", summary, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(errors);
            Assert.Contains("numbers did not change: 202604,202605,202606;", summary, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The last run of April to June calculated one sheet only: it proves nothing about the rest of the month, so a change of March made
    /// before it is still open.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_run_of_one_sheet_does_not_prove_that_the_month_saw_the_change()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var read = await ComputedColumnAsync(document);
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, read, Baseline.AddMinutes(1));
        await using (var host = NewHost())
        {
            var jobId = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                CalculationTrigger.SourceCascadeTargetOf(document.DocumentId, Year), CascadePayload(document, 202603),
                CancellationToken.None);
            var steps = new List<int>();
            await StepAsync(builder, host, Press, steps, null);
            Assert.Equal([202603], steps);
            await ExecAsync("UPDATE itg.JobProgress SET [State] = 'Cancelled' WHERE JobId = @id;", jobId);
        }

        var sheet = await PressAsync(builder, document, screen: 202604, Press.AddMinutes(5), sheet: document.SheetDefId);
        Assert.Contains(202604, sheet.Steps);

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press.AddMinutes(20), 202603));
    }

    /// <summary>
    /// February was written after its own run and has no newer one yet; April to June read that column. Watching a cascade of March must
    /// not call leaving them out right.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_month_written_after_its_run_counts_as_changed()
    {
        var (builder, document) = await ArrangeAsync();
        var read = await ComputedColumnAsync(document);
        await ReadsAsync(document, read, kind: 5, offset: 2);
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);
        await RecalculatedAsync(document, 202602, read, Baseline.AddMinutes(1));
        var log = new RecordingLogger();
        _logger = log;

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));

        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains(log.Entries, e => e.Text.Contains("needed for another reason: 202604,202605,202606.", StringComparison.Ordinal));
    }

    /// <summary>
    /// One row for every way a formula names a number of another month, from the text of the formula through the product's own extraction to
    /// the plan: the number it reads changes in March, and the months that read it must follow. In the second half another column of the same
    /// table changes, and nobody follows, except after a row condition: its columns are not in the graph, so any column counts.
    /// </summary>
    [Theory]
    [InlineData("condition", new[] { 202603, 202604 }, new[] { 202603, 202604 })]
    [InlineData("range", new[] { 202603, 202604, 202605, 202606 }, new[] { 202603 })]
    [InlineData("offset", new[] { 202603, 202604 }, new[] { 202603 })]
    [InlineData("absolute", new[] { 202603, 202604, 202605, 202606 }, new[] { 202603 })]
    [InlineData("month column", new[] { 202603, 202604, 202605, 202606 }, new[] { 202603 })]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task Every_form_of_a_read_is_followed(string form, int[] whenRead, int[] whenOther)
    {
        foreach (var (readChanges, expected) in new[] { (true, whenRead), (false, whenOther) })
        {
            _laterMonths = RecalculationJob.UnreadChanges.Skip;
            var (builder, document) = await ArrangeAsync();
            var (read, other) = await FormulaOfFormAsync(document, form);
            await RecalculatedAsync(document, 202603, readChanges ? read : other, Baseline.AddMinutes(1));

            Assert.Equal(expected, await CascadeAsync(builder, document, Press, 202603));

            // Watching says the same about the same months: a night of it proves something about leaving out.
            _laterMonths = RecalculationJob.UnreadChanges.Watch;
            var (watched, same) = await ArrangeAsync();
            (read, other) = await FormulaOfFormAsync(same, form);
            await RecalculatedAsync(same, 202603, readChanges ? read : other, Baseline.AddMinutes(1));
            var planned = await CascadeAsync(watched, same, Press, 202603);
            Assert.Equal(
                planned.Except(expected).Select(month => $"{month}:right"),
                (await VerdictsAsync()).Where(v => !v.EndsWith(":read", StringComparison.Ordinal)));
        }
    }

    /// <summary>A formula of the given form over a table of its own; its dependencies are the product's.</summary>
    /// <returns>The column whose change it reads and another one of the same table.</returns>
    private async Task<(int Read, int Other)> FormulaOfFormAsync(TestDocument document, string form)
    {
        await using var db = Sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8];
        LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });
        var source = new TableDef(
            document.SheetDefId, EcrCode.Create($"SRC_{tag}"), Name("source"), 3, TableLayoutKind.Static,
            form == "condition" ? TableRowMode.Dynamic : TableRowMode.Fixed);
        var target = new TableDef(
            document.SheetDefId, EcrCode.Create($"TGT_{tag}"), Name("target"), 4, TableLayoutKind.Static, TableRowMode.Fixed);
        db.TableDefs.AddRange(source, target);
        await db.SaveChangesAsync();

        var amount = new ColumnDef(source.Id, EcrCode.Create("XVAL"), Name("x"), 1, CellDataType.Formula);
        var second = new ColumnDef(source.Id, EcrCode.Create("YVAL"), Name("y"), 2, CellDataType.Formula);
        var march = new ColumnDef(source.Id, EcrCode.Create("XVAL_M03"), Name("x of March"), 3, CellDataType.Formula);
        march.SetMonth(true, 3);
        var result = new ColumnDef(target.Id, EcrCode.Create("RVAL"), Name("r"), 1, CellDataType.Formula);
        db.ColumnDefs.AddRange(amount, second, march, result);
        if (form != "condition")
        {
            db.RowDefs.AddRange(
                new RowDef(source.Id, RowKey.Create("A1"), 1, Name("a1"), RowKind.Item),
                new RowDef(source.Id, RowKey.Create("A2"), 2, Name("a2"), RowKind.Item));
        }

        db.RowDefs.Add(new RowDef(target.Id, RowKey.Create("T1"), 1, Name("t1"), RowKind.Item));
        await db.SaveChangesAsync();

        var table = $"[{source.Code}]";
        var formula = new FormulaDef(
            target.Id,
            FormulaScope.Column,
            form switch
            {
                "condition" => $"SUM([Period:-1].{table}.[WHERE [YVAL] = 1].[XVAL])",
                "range" => $"SUM([Period:#3].{table}.[A1:A2].[XVAL])",
                "offset" => $"[Period:-1].{table}.[A1].[XVAL]",
                "absolute" => $"[Period:#3].{table}.[A1].[XVAL]",
                _ => $"{table}.[A1].[XVAL_M03]",
            },
            ExpressionDialect.Template);
        formula.AssignColumn(result.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();

        await using var stored = Sql.CreateContext();
        var version = await new TemplateVersionStore(stored).GetWithStructureAsync(document.TemplateVersionId, CancellationToken.None);
        var edges = Ecr.Application.Templates.PublishChecks
            .Dependencies(version, new RealFormulaEngine())
            .Where(e => e.FormulaDefId == formula.Id).ToList();
        Assert.NotEmpty(edges);
        db.FormulaDependencies.AddRange(edges);
        await db.SaveChangesAsync();

        return form switch
        {
            "condition" => (second.Id, amount.Id),
            "month column" => (march.Id, second.Id),
            _ => (amount.Id, second.Id),
        };
    }

    /// <summary>
    /// A person types into March while its run is calculating: the run had read the old value, and its end is after the edit. The next run of
    /// March must still name the column, or the months that read it keep the old number for ever.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_value_typed_while_the_month_was_calculated_is_not_lost()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var typed = await ComputedColumnAsync(document);
        await ReadsAsync(document, typed, kind: 5, offset: 3);
        Assert.Equal([202603], await CascadeAsync(builder, document, Press, 202603));

        // The edit, and the end of the run as it is taken when the edit came before it: the last id of the journal.
        await CellChangeAsync(document, 202603, typed, CellChangeOrigins.UserEdit, Press);
        await ExecAsync(
            """
            UPDATE calc.CalculationRun
               SET CellChangeWatermark = (SELECT MAX(c.Id) FROM aud.CellChange AS c)
             WHERE DocumentId = CAST(@id AS bigint) AND PeriodKey = 202603 AND Status = 'Current';
            """,
            document.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press.AddMinutes(20), 202603));
    }

    /// <summary>
    /// The result of the methodology is bound to another column, its number stays the same: who reads the new column must follow, although no
    /// result changed.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_result_that_moved_to_another_column_is_unknown_and_moves_the_readers()
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var moved = await ComputedColumnAsync(document);
        await ReadsAsync(document, moved, kind: 5, offset: 3);
        await using (var db = Sql.CreateContext())
        {
            var binding = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                db.CalculationBindings.Where(b => b.TableDefId == document.TableDefId));
            db.CalculationBindings.Remove(binding);
            db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
                document.TableDefId, moved, binding.MethodologyId, binding.OutputCode, "{}"));
            await db.SaveChangesAsync();
        }

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));
    }

    /// <summary>
    /// April is waiting for a calculation of its own value when a cascade of March comes by. Its numbers change, but because of that value:
    /// leaving it out of this cascade would have been right, and an error here would make the errors worthless.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task Watching_does_not_blame_the_rule_for_the_months_own_edit()
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        await CellChangeAsync(document, 202604, MonthColumn(document, 4), CellChangeOrigins.UserEdit, Baseline.AddMinutes(1));
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => period == 202604 ? RecalculatedAsync(document, 202604, changed, at) : Task.CompletedTask);
        var log = new RecordingLogger();
        _logger = log;

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));

        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(log.Entries, e => e.Text.Contains("needed for another reason: 202604.", StringComparison.Ordinal));
    }

    /// <summary>
    /// March of the source document has other numbers since March of this one saw it; a cascade of February comes by first. That March changes
    /// is no error of the rule - and the state to compare with is the one its previous run saw, not the one its new run has just recorded.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task Watching_does_not_blame_the_rule_for_the_months_own_source()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 2);
        await RecalculatedAsync(document, 202602, changed, SeenSource.AddMinutes(1));
        await SourceRunAsync(sources[0], 2.5m, SeenSource.AddMinutes(1));
        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => period == 202603 ? RecalculatedAsync(document, 202603, changed, at) : Task.CompletedTask);
        var log = new RecordingLogger();
        _logger = log;

        Assert.Equal([202602, 202603, 202604, 202605, 202606], await CascadeAsync(builder, document, SeenSource.AddMinutes(5), 202602));

        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(log.Entries, e => e.Text.Contains("needed for another reason: 202603.", StringComparison.Ordinal));
    }

    /// <summary>A fault of the watching itself: one warning, the months are calculated and current, and the skipping stays off.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_fault_of_the_watching_touches_no_month()
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        _beforeWatching = month => throw new InvalidOperationException($"test: watching {month}");
        var log = new RecordingLogger();
        _logger = log;

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));

        Assert.Equal(Months, await CurrentPeriodsAsync(document.DocumentId));
        Assert.Equal(3, log.Entries.Count(e => e.Level == LogLevel.Warning && e.Text.Contains("was not decided", StringComparison.Ordinal)));
        Assert.Contains(
            log.Entries, e => e.Text.Contains("not known whether they changed: 202604,202605,202606;", StringComparison.Ordinal));
    }

    private Action<int>? _beforeWatching;

    /// <summary>
    /// A statement that only the watching needs runs into the time limit, before the inputs are read or inside the switch of the month: the
    /// months are calculated and switched all the same, and what is missing is "not known", which keeps the skipping off.
    /// </summary>
    [Theory]
    [InlineData("WITH used AS")]
    [InlineData("SELECT DISTINCT TOP (@p0) c.ColumnDefId AS Value")]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task A_timeout_of_a_statement_of_the_watching_fails_no_month(string statement)
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        var slow = new Statements(statement, makeSlow: true);
        _interceptor = slow;
        var log = new RecordingLogger();
        _logger = log;

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));

        Assert.True(slow.Seen >= 4, $"the statement was asked {slow.Seen} times");
        Assert.Equal(Months, await CurrentPeriodsAsync(document.DocumentId));
        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("not known what", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, e => e.Text.Contains("numbers did not change: 2026", StringComparison.Ordinal));
    }

    /// <summary>The old and the new results of a month are compared once in its switch, whoever asks: the comparison grows with the month.</summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task The_results_of_a_month_are_compared_once()
    {
        var (builder, document) = await ArrangeAsync();
        await ReadsAsync(document, await ComputedColumnAsync(document), kind: 5, offset: 3);
        var compared = new Statements("EXCEPT SELECT * FROM actual", makeSlow: false);
        _interceptor = compared;

        Assert.Equal([202603, 202604, 202605, 202606], await CascadeAsync(builder, document, Press, 202603));

        Assert.Equal(4, compared.Seen);
    }

    private Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? _interceptor;

    /// <summary>Counts the statements that contain a text and, if asked, lets them run into the time limit of the client.</summary>
    private sealed class Statements(string text, bool makeSlow) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Seen { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(text, StringComparison.Ordinal))
            {
                Seen++;
                if (makeSlow)
                {
                    command.CommandTimeout = 1;
                    command.CommandText = "WAITFOR DELAY '00:00:20'; " + command.CommandText;
                }
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// The press that calculates only what has changed is watched too: April to June are behind March by "month reads month", nobody reads
    /// what March changed, and the run of April changes a number all the same.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    public async Task Watching_covers_the_press_that_calculates_only_what_changed()
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        await using (var host = NewHost())
        {
            var jobId = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                CalculationTrigger.SourceCascadeTargetOf(document.DocumentId, Year), CascadePayload(document, 202603),
                CancellationToken.None);
            await StepAsync(builder, host, Press, [], null);
            await ExecAsync("UPDATE itg.JobProgress SET [State] = 'Cancelled' WHERE JobId = @id;", jobId);
        }

        _runnerFactory = at => new ChangingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            period => period == 202604 ? RecalculatedAsync(document, 202604, changed, at) : Task.CompletedTask);
        var log = new RecordingLogger();
        _logger = log;

        Assert.Equal([202601, 202604, 202605, 202606], (await PressAsync(builder, document, screen: 202601, Press.AddHours(1))).Steps);

        var error = Assert.Single(log.Entries, e => e.Level == LogLevel.Error).Text;
        Assert.Contains($"document {document.DocumentId}, month 202604", error, StringComparison.Ordinal);
        Assert.Contains(
            log.Entries, e => e.Text.Contains("numbers did not change: 202605,202606;", StringComparison.Ordinal));
    }

    /// <summary>One cascade over <paramref name="periods"/> until its job is done; the months that got a new run, in order.</summary>
    private async Task<List<int>> CascadeAsync(TestDocumentBuilder builder, TestDocument document, DateTime at, params int[] periods)
    {
        await using var host = NewHost();
        var jobId = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            CalculationTrigger.SourceCascadeTargetOf(document.DocumentId, Year), CascadePayload(document, periods), CancellationToken.None);
        _lastCascade = jobId;
        var steps = new List<int>();
        while (await StepAsync(builder, host, at, steps, null))
        {
        }

        Assert.Equal("Succeeded", (await RowAsync(jobId))!.State);
        return steps;
    }

    /// <summary>A computed cell of the month rewritten by the formula recalculation.</summary>
    private Task RecalculatedAsync(TestDocument document, int period, int columnDefId, DateTime at)
        => CellChangeAsync(document, period, columnDefId, CellChangeOrigins.Recalculation, at);

    private async Task<int> ComputedColumnAsync(TestDocument document, byte? month = null)
        => await ColumnAsync(document.TableDefId, CellDataType.Formula, month);

    private async Task MakeComputedAsync(int columnDefId)
        => await ExecAsync("UPDATE cfg.ColumnDef SET DataType = 8 WHERE Id = CAST(@id AS int);", columnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>A formula that reads <paramref name="column"/> (<c>null</c> - the whole table) of another month.</summary>
    /// <param name="document">Document.</param>
    /// <param name="column">The column read.</param>
    /// <param name="kind">Kind of the dependency (5 - the month named by <paramref name="offset"/>, 3 - relative).</param>
    /// <param name="offset">Offset or number of the month.</param>
    /// <param name="targetMonth">The formula belongs to the month column of this month; <c>null</c> - to a column of every month.</param>
    /// <param name="readTable">The table of <paramref name="column"/>; <c>null</c> - the table of the document.</param>
    /// <returns>Where the formula writes.</returns>
    private async Task<(int Table, int Column)> ReadsAsync(
        TestDocument document, int? column, byte kind, short? offset, byte? targetMonth = null, int? readTable = null)
    {
        // The formula is in a table without month columns unless it belongs to one of them: such a formula runs in every month.
        var table = document.TableDefId;
        if (targetMonth is null)
        {
            await using var tables = Sql.CreateContext();
            var plain = new TableDef(
                document.SheetDefId, EcrCode.Create($"RD_{Guid.NewGuid().ToString("N")[..8]}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "reader" }), 2, TableLayoutKind.Static, TableRowMode.Fixed);
            tables.TableDefs.Add(plain);
            await tables.SaveChangesAsync();
            table = plain.Id;
        }

        var target = await ColumnAsync(table, CellDataType.Formula, targetMonth);
        await using var db = Sql.CreateContext();
        var formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(target);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(formula.Id, kind, readTable ?? document.TableDefId, null, column, null, offset, 0));
        await db.SaveChangesAsync();
        return (table, target);
    }

    /// <summary>The job's log, when a test reads it.</summary>
    private ILogger<RecalculationJob>? _logger;

    private sealed class RecordingLogger : ILogger<RecalculationJob>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>What the documents that read this one are queued from.</summary>
    private IRecalculationCompletionHook? _completionHook;

    private sealed class RecordingHook : IRecalculationCompletionHook
    {
        public List<(long DocumentId, int[] Periods, int Hop)> Told { get; } = [];

        public Task OnSucceededAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, CancellationToken ct)
        {
            Told.AddRange(periodsByDocument.Select(p => (p.Key, p.Value, sourceHop)));
            return Task.CompletedTask;
        }

        public Task OnCellsEditedAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>The stand-in methodology, and what the month's own run changes besides its results.</summary>
    private sealed class ChangingRunner(ICalculationRunner inner, Func<int, Task> change) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, CancellationToken ct)
        {
            await change(periodKey.Value);
            return await inner.RunAsync(calculationRunId, documentId, periodKey, bindings, progress, ct);
        }
    }
}

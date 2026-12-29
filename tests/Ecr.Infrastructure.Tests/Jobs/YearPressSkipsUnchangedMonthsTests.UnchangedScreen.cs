// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.UnchangedScreen.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// S1 (SQL profile 19.12, <c>perf\RECALC-SQL-PROFILE-1219.md</c>): a month press with no input changes also recalculated every
/// later reader of its computed numbers (June — 7 months, 22 s instead of about 4 s). The screen month is always computed, but
/// later readers are woken only by a REAL change: an input change (the plan) or a change of the step's numbers (methodology
/// results or formula cells after the run). A real change still wakes them (lesson 457: "change A → B recalculated").
/// </summary>
/// <remarks>
/// MUTATIONS: put the screen month back into the closure sources in <c>ChangedMonthsAsync</c> — red
/// <see cref="Натискання_місяця_без_змін_не_будить_пізніших_читачів"/>; extend with readers in the step without checking whether
/// the numbers changed — the same test is red; skip the step result-change check — red
/// <see cref="Змінені_числа_місяця_на_екрані_будять_пізніших_читачів"/>.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>Shift of the values the fake orchestrator writes (methodology numbers change without input changes).</summary>
    private decimal _valueShift;

    [Fact]
    public async Task Натискання_місяця_без_змін_не_будить_пізніших_читачів()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);

        var run = await PressAsync(builder, document, screen: 202603, Press);

        Assert.Equal([202603], run.Steps);
    }

    /// <summary>
    /// Press 2, identical to press 1: the unchanged March run of press 1 is newer by Id than the readers' runs, but its
    /// numbers are not (NumbersChangedRunId) — nothing wakes. After a real input change the readers wake again.
    /// </summary>
    /// <remarks>
    /// MUTATIONS: the planner compares <c>Id</c> instead of <c>NumbersChangedRunId ?? Id</c> — red; the step does not record
    /// NumbersChangedRunId — red.
    /// </remarks>
    [Fact]
    public async Task Повторне_натискання_без_змін_не_будить_пізніших_читачів()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);

        Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press)).Steps);
        Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(5))).Steps);

        await CellChangeAsync(document, 202603, MonthColumn(document, 3), CellChangeOrigins.UserEdit, Press.AddMinutes(10));
        Assert.Equal(
            [202603, 202604, 202605, 202606],
            (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(15))).Steps);
    }

    [Fact]
    public async Task Змінені_числа_місяця_на_екрані_будять_пізніших_читачів()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);
        _valueShift = 1;

        var run = await PressAsync(builder, document, screen: 202603, Press);

        Assert.Equal([202603, 202604, 202605, 202606], run.Steps);
    }

    /// <summary>
    /// S1 review (HIGH): an input edit is followed by the incremental formula recalculation, which already rewrites March. The
    /// March chain step then writes nothing new, yet its numbers differ from the previous run's. The chain is cancelled
    /// after March, and the next press must still wake April.
    /// </summary>
    /// <remarks>
    /// MUTATION: drop the "no cell written after the previous run" condition in <c>MarkNumbersUnchangedAsync</c> — both rows
    /// red (the step points at the old run, and the owner-newer rule never sees March as newer than April). MED: drop the clock
    /// skew from the <c>ChangedAt</c> bound (<c>DATEADD(second, 0, …)</c>) — the "-2" row is red.
    /// </remarks>
    /// <param name="minutes">
    /// When the writes are stamped relative to the baseline run's end: after it, or 2 minutes before it (the clock of another
    /// host lags) while still written after the run (Id above its watermark) — inside the skew window.
    /// </param>
    [Theory]
    [InlineData(1)]
    [InlineData(-2)]
    public async Task Інкрементний_перерахунок_до_кроку_не_робить_місяць_незміненим(int minutes)
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);

        // The edit and its incremental formula recalculation, both written after the baseline March run.
        await CellChangeAsync(document, 202603, MonthColumn(document, 3), CellChangeOrigins.UserEdit, Baseline.AddMinutes(minutes));
        await CellChangeAsync(
            document, 202603, document.ColumnDefIds[2], CellChangeOrigins.Recalculation, Baseline.AddMinutes(minutes));

        await using (var host = NewHost())
        {
            var jobId = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
                PressPayload(document, 202603, full: false), CancellationToken.None, Presser);
            var steps = new List<int>();
            await StepAsync(builder, host, Press, steps, null);
            Assert.Equal([202603], steps);
            await ExecAsync("UPDATE itg.JobProgress SET [State] = 'Cancelled' WHERE JobId = @id;", jobId);
        }

        var next = await PressAsync(builder, document, screen: 202601, Press.AddHours(1));

        Assert.Equal([202601, 202604, 202605, 202606], next.Steps);
    }

    /// <summary>
    /// S1 re-check (HIGH): a submit-recalculation write runs without the document lock, so its Id can be at or below the
    /// watermark of the March run that finished in parallel. It must still block the "unchanged" mark of the next March step,
    /// so that a chain cancelled after March leaves April to be woken by the next press.
    /// </summary>
    /// <remarks>
    /// MUTATION: drop the submit-recalculation branch in <c>MarkNumbersUnchangedAsync</c> — red. The entry is written as the product writes it: the origin of
    /// every recalculation, and the submission told by the correlation.
    /// </remarks>
    [Fact]
    public async Task Запис_перерахунку_подання_до_межі_прогону_не_робить_місяць_незміненим()
    {
        // Written before the baseline March run (Id at or below its watermark), 10 minutes before its end.
        var (builder, document) = await ArrangeAsync(beforeBaseline: d => CellChangeAsync(
            d, 202603, d.ColumnDefIds[2], CellChangeOrigins.Recalculation, Baseline.AddMinutes(-10),
            CellChangeOrigins.SubmitRecalculationCorrelation));
        await CrossReadAsync(document, kind: 5, offset: 3);

        await using (var host = NewHost())
        {
            var jobId = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
                PressPayload(document, 202603, full: false), CancellationToken.None, Presser);
            var steps = new List<int>();
            await StepAsync(builder, host, Press, steps, null);
            Assert.Equal(202603, steps[0]);
            await ExecAsync("UPDATE itg.JobProgress SET [State] = 'Cancelled' WHERE JobId = @id;", jobId);
        }

        var next = await PressAsync(builder, document, screen: 202601, Press.AddHours(1));

        Assert.Equal([202601, 202604, 202605, 202606], next.Steps);
    }

    /// <summary>
    /// fx-s1 (live b91, 20.12): after each press, the owner fan-out ran a single-period reader pass (<c>ForeignOwnerPass</c>)
    /// for March. That run was never marked unchanged, so its numbers counted as newer than every reader's run, and the next
    /// press woke all the readers again (10 of 12 months, about 14 s per press). An unchanged reader pass keeps the previous
    /// numbers.
    /// </summary>
    /// <remarks>
    /// MUTATION: the S1 mark only for chain steps (drop the single-period branch in <c>RecalculationJob</c>) — red, the second
    /// press wakes April..June.
    /// </remarks>
    [Fact]
    public async Task Прохід_читача_без_змін_не_будить_пізніших_на_наступному_натисканні()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);

        Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press)).Steps);

        await using (var host = NewHost())
        {
            await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.TargetOf(document.DocumentId, new PeriodKey(202603)),
                new { document.DocumentId, PeriodKey = 202603, TriggeredByUserId = Presser, ForeignOwnerPass = true },
                CancellationToken.None, Presser);
            var steps = new List<int>();
            Assert.True(await StepAsync(builder, host, Press.AddMinutes(1), steps, null));
            Assert.Equal([202603], steps);
        }

        Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(5))).Steps);
    }

    /// <summary>
    /// fx-s1 review LOW: the reader pass that DOES change March's numbers is not marked unchanged — the next press wakes the
    /// later readers (its own March step reproduces the pass's numbers, so only the pass can wake them).
    /// </summary>
    /// <remarks>MUTATION: mark the reader pass without checking the result change — red, the press stays at March.</remarks>
    [Fact]
    public async Task Прохід_читача_зі_зміною_чисел_будить_пізніших_на_наступному_натисканні()
    {
        var (builder, document) = await ArrangeAsync();
        await CrossReadAsync(document, kind: 5, offset: 3);

        Assert.Equal([202603], (await PressAsync(builder, document, screen: 202603, Press)).Steps);

        _valueShift = 1;
        await using (var host = NewHost())
        {
            await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.TargetOf(document.DocumentId, new PeriodKey(202603)),
                new { document.DocumentId, PeriodKey = 202603, TriggeredByUserId = Presser, ForeignOwnerPass = true },
                CancellationToken.None, Presser);
            var steps = new List<int>();
            Assert.True(await StepAsync(builder, host, Press.AddMinutes(1), steps, null));
            Assert.Equal([202603], steps);
        }

        Assert.Equal(
            [202603, 202604, 202605, 202606],
            (await PressAsync(builder, document, screen: 202603, Press.AddMinutes(5))).Steps);
    }

    /// <summary>
    /// fx-s1 review MED (1000 users): the owner fan-out skips the job document's periods whose run reproduced the previous
    /// numbers; other documents and unmarked periods keep their scope.
    /// </summary>
    /// <remarks>MUTATION: <c>ChangedOwnerScope</c> returns the scope unchanged — red.</remarks>
    [Fact]
    public void Незмінений_період_власника_не_ставить_проходів_читачам()
    {
        var scope = new Dictionary<long, int[]> { [96] = [202601, 202602], [98] = [202601] };

        var changed = RecalculationJob.ChangedOwnerScope(scope, 96, new HashSet<int> { 202601 });

        Assert.Equal([202602], changed[96]);
        Assert.Equal([202601], changed[98]);
        Assert.Same(scope, RecalculationJob.ChangedOwnerScope(scope, 96, new HashSet<int>()));
        Assert.Equal([202601, 202602], scope[96]);
    }
}

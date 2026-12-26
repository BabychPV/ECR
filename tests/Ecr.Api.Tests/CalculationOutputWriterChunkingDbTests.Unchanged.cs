using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>H20: which rows count as the same as those of the present run, by the store itself.</summary>
public sealed partial class CalculationOutputWriterChunkingDbTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData("nothing", true)]
    [InlineData("trailing zeros", true)]
    [InlineData("beyond the stored digits", true)]
    [InlineData("end of a long text", true)]
    [InlineData("value", false)]
    [InlineData("last stored digit", false)]
    [InlineData("output", false)]
    [InlineData("row", false)]
    [InlineData("kind", false)]
    [InlineData("input value", false)]
    [InlineData("input text", false)]
    [InlineData("input unit", false)]
    [InlineData("one more value", false)]
    public async Task Only_a_row_that_is_stored_the_same_is_kept(string change, bool kept)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);

        Assert.Equal(kept, await KeepAsync(f, present, next, [Changed(Row(f), change)], CalculationResultStore.DefaultMaxComparedRows));
    }

    /// <summary>Two results and two inputs: a limit of four compares them, a limit of three does not.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData(4, true)]
    [InlineData(3, false)]
    [InlineData(1, false)]
    public async Task A_month_with_more_rows_than_are_compared_is_written(int limit, bool kept)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);

        Assert.Equal(kept, await KeepAsync(f, present, next, [Row(f)], limit));
    }

    /// <summary>The same row twice in the present run answers for two rows and not for a third.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    public async Task A_row_of_the_present_run_answers_once()
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f), Row(f)]);

        using (CalculationJobCache.Begin())
        {
            await using var db = f.Builder.CreateContext();
            var store = new CalculationResultStore(db, new TestClock(Now));
            await store.CompareWithPresentAsync(next, present, CancellationToken.None);

            Assert.False(await store.KeepUnchangedAsync(next, [Row(f), Row(f), Row(f)], TraceLevel.Full, CancellationToken.None));
            Assert.True(await store.KeepUnchangedAsync(next, [Row(f), Row(f)], TraceLevel.Full, CancellationToken.None));
            Assert.False(await store.KeepUnchangedAsync(next, [Row(f)], TraceLevel.Full, CancellationToken.None));
        }
    }

    /// <summary>
    /// Another methodology reads the results of this calculation, which lie in the present run only. That run holds more rows than one reading may
    /// give, and most of them are gone from this calculation: it gets all that are left, or a refusal, and never a part of them.
    /// </summary>
    /// <remarks>MUTATION: the rows of the present run are read up to the ceiling of the reading, as those of the new one - red in the first row.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData("DE", true)]
    [InlineData("ABCDE", false)]
    public async Task What_the_present_run_holds_for_this_one_is_read_whole_or_refused(string left, bool given)
    {
        var f = await ArrangeAsync();
        CalculationOutput Of(string codes) => new(
            f.DocumentId, "R001", [.. codes.Select(c => new CalculationOutputValue(f.VersionId, null, c.ToString(), c, f.UnitId))], []);
        var (present, next) = await PresentAndNextAsync(f, [Of("ABCDE")]);
        using var job = CalculationJobCache.Begin();
        await using var db = f.Builder.CreateContext();
        var store = new CalculationResultStore(db, new TestClock(Now), readCeiling: 2);
        await store.CompareWithPresentAsync(next, present, CancellationToken.None);
        Assert.True(await store.KeepUnchangedAsync(next, [Of(left)], TraceLevel.Full, CancellationToken.None));

        var filter = new CurrentResultFilter([], ["A", "B", "C", "D", "E"], [f.VersionId]);
        if (given)
        {
            var rows = await store.ReadRunAsync(next, f.DocumentId, f.PeriodKey, filter, CancellationToken.None);
            Assert.Equal(left, string.Concat(rows.Select(r => r.OutputCode)));
        }
        else
        {
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(
                () => store.ReadRunAsync(next, f.DocumentId, f.PeriodKey, filter, CancellationToken.None));
            Assert.Equal("ECR-CALC-0422", refused.ErrorCode);
        }
    }

    /// <summary>A calculation of the month that failed after the present run keeps its place in the order of the runs: the next one gets a run of its own.</summary>
    /// <remarks>MUTATION: the condition on failed runs is gone from <c>MayStayAsync</c> - red in the first row.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_failed_calculation_of_the_month_lets_the_next_one_have_its_own_run(bool sameMonth, bool stays)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);
        await using (var db = f.Builder.CreateContext())
        {
            var failed = new CalculationRun(
                f.ProjectId, sameMonth ? f.PeriodKey : f.PeriodKey + 1, triggeredByUserId: null, Now.AddSeconds(30), documentId: f.DocumentId);
            db.CalculationRuns.Add(failed);
            await db.SaveChangesAsync();
            failed.Complete("Failed", Now.AddSeconds(40), profileJson: null, errorMessage: "synthetic");
            await db.SaveChangesAsync();
        }

        Assert.Equal((stays, stays), await SettleAsync(f, present, next));
    }

    /// <summary>
    /// The numbers are the same, but the sources have changed since the present run: a kept check of the document tells by the number of the run
    /// whether it is older than the source, so the calculation gets a run of its own with all the rows.
    /// </summary>
    /// <remarks>MUTATION: the state of the sources is not compared (<c>THEN 2 ELSE 2</c>) - red in the three rows with another state.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData(null, null, true)]
    [InlineData("""{"s":"A"}""", """{"s":"A"}""", true)]
    [InlineData("""{"s":"A"}""", """{"s":"a"}""", false)]
    [InlineData(null, """{"s":"A"}""", false)]
    [InlineData("""{"s":"A"}""", null, false)]
    public async Task A_present_run_with_another_state_of_the_sources_does_not_stay(string? presentState, string? nextState, bool stays)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);
        await using (var db = f.Builder.CreateContext())
        {
            await db.CalculationRuns.Where(r => r.Id == present).ExecuteUpdateAsync(s => s.SetProperty(r => r.SourceStateJson, presentState));
            await db.CalculationRuns.Where(r => r.Id == next).ExecuteUpdateAsync(s => s.SetProperty(r => r.SourceStateJson, nextState));
        }

        Assert.Equal((true, stays), await SettleAsync(f, present, next));
        Assert.Equal(stays ? 0 : 4, await RowsOfAsync(f, next));
    }

    /// <summary>
    /// A sheet of the month is submitted or approved. There is no event of it near the present run (an old one, or one that was not kept): the state
    /// alone holds the run, whether it was so before the comparison or came to be so while the month was calculated.
    /// </summary>
    /// <remarks>MUTATION: the condition on <c>wf.ApprovalState</c> is gone from <c>MayStayAsync</c> - red in the four rows of a held sheet.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData(DocumentStatus.Draft, true, true, true)]
    [InlineData(DocumentStatus.Submitted, true, false, false)]
    [InlineData(DocumentStatus.Approved, true, false, false)]
    [InlineData(DocumentStatus.Draft, false, true, true)]
    [InlineData(DocumentStatus.Submitted, false, true, false)]
    [InlineData(DocumentStatus.Approved, false, true, false)]
    public async Task A_run_under_a_submitted_or_approved_sheet_does_not_stay(DocumentStatus status, bool before, bool kept, bool stays)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);
        if (before)
        {
            await SheetAsync(f, status);
        }

        var settled = await SettleAsync(f, present, next, meanwhile: () => before ? Task.CompletedTask : SheetAsync(f, status));

        Assert.Equal((kept, stays), settled);
        await using var db = f.Builder.CreateContext();
        Assert.Equal(0, await db.ApprovalEvents.CountAsync(e => e.DocumentId == f.DocumentId));
    }

    /// <summary>
    /// The project has made more calculations since the present run than are looked through for a failed one: the month is written as without the
    /// comparison. The present run itself and two runs of other months are three.
    /// </summary>
    /// <remarks>MUTATION: <c>s.Nr &gt; {MaxRunsSince}</c> is gone from <c>MayStayAsync</c> - red in the second row.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public async Task A_run_with_too_many_calculations_of_the_project_since_does_not_stay(int limit, bool kept)
    {
        var f = await ArrangeAsync();
        var (present, next) = await PresentAndNextAsync(f, [Row(f)]);
        await using var db = f.Builder.CreateContext();
        for (var i = 1; i <= 2; i++)
        {
            var other = new CalculationRun(f.ProjectId, f.PeriodKey + i, triggeredByUserId: null, Now.AddSeconds(30), documentId: f.DocumentId);
            db.CalculationRuns.Add(other);
            await db.SaveChangesAsync();
            other.Complete("Failed", Now.AddSeconds(40), profileJson: null, errorMessage: "synthetic");
            await db.SaveChangesAsync();
        }

        using var job = CalculationJobCache.Begin();
        var store = new CalculationResultStore(db, new TestClock(Now)) { MaxRunsSince = limit };
        await store.CompareWithPresentAsync(next, present, CancellationToken.None);

        Assert.Equal(kept, await store.KeepUnchangedAsync(next, [Row(f)], TraceLevel.Full, CancellationToken.None));
    }

    /// <summary>
    /// A job of a year compares month after month: what was read of one must not stay in memory until the job ends. Twenty calculations of a month
    /// with as many rows as are compared at most, in one job.
    /// </summary>
    /// <remarks>
    /// MUTATION: <c>PresentRows.Kept</c> does not let its collections go - red. The memory of one comparison is only printed: the runner calculates other
    /// tests beside this one.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    public async Task Twenty_comparisons_of_the_largest_month_keep_no_memory()
    {
        var measured = await MeasureLargestMonthAsync(cycles: 20);
        output.WriteLine(measured.ToString());

        Assert.True(measured.Left < CalculationResultStore.DefaultMaxComparedRows * 200L, measured.ToString());
        Assert.Fail(measured.ToString());
    }

    /// <param name="Rows">Results and inputs of the month.</param>
    /// <param name="Cycles">Calculations in one job.</param>
    /// <param name="Held">Bytes of the heap while a comparison waits for the switch.</param>
    /// <param name="Allocated">Bytes allocated by one calculation.</param>
    /// <param name="Left">Bytes of the heap more after all of them than after the first one, the job still at work.</param>
    private sealed record MonthMemory(int Rows, int Cycles, long Held, long Allocated, long Left)
    {
        public override string ToString()
            => string.Create(
                CultureInfo.InvariantCulture,
                $"{Rows} rows: {Held:N0} bytes held by one comparison, {Allocated:N0} bytes allocated by one, {Left:N0} bytes left after {Cycles}");
    }

    private async Task<MonthMemory> MeasureLargestMonthAsync(int cycles)
    {
        // With the four rows of Row(f): exactly the limit.
        const int generated = (CalculationResultStore.DefaultMaxComparedRows / 2) - 2;
        var f = await ArrangeAsync();
        var (present, first) = await PresentAndNextAsync(f, [Row(f)]);
        await DeleteRunAsync(f, first);
        try
        {
            await FillAsync(f, present, generated);
            List<CalculationOutput> outputs =
            [
                Row(f),
                .. Enumerable.Range(0, generated).Chunk(10).Select(numbers => new CalculationOutput(
                    f.DocumentId,
                    string.Create(CultureInfo.InvariantCulture, $"R{numbers[0] / 10:00000}"),
                    [.. numbers.Select(n => new CalculationOutputValue(f.VersionId, null, $"V{n % 10}", n * 0.25m, f.UnitId))],
                    [],
                    [.. numbers.Select(n => new CalculationArgument($"X{n % 10}", n * 0.25m, "a text of an input", f.UnitId))])),
            ];
            Assert.Equal(CalculationResultStore.DefaultMaxComparedRows, outputs.Sum(o => o.Values.Count + o.Inputs!.Count));

            using var job = CalculationJobCache.Begin();
            _ = await CompareOnceAsync(f, present, outputs, measure: false);
            var before = await HeapAsync();
            var allocated = GC.GetTotalAllocatedBytes();
            for (var i = 1; i < cycles; i++)
            {
                _ = await CompareOnceAsync(f, present, outputs, measure: false);
            }

            allocated = (GC.GetTotalAllocatedBytes() - allocated) / (cycles - 1);
            var after = await HeapAsync();
            var held = await CompareOnceAsync(f, present, outputs, measure: true) - after;
            return new MonthMemory(CalculationResultStore.DefaultMaxComparedRows, cycles, held, allocated, after - before);
        }
        finally
        {
            await using var db = f.Builder.CreateContext();
            await db.CalculationInputs.Where(i => i.PeriodKey == f.PeriodKey && i.CalculationRunId == present).ExecuteDeleteAsync();
            await db.CalculationResults.Where(r => r.PeriodKey == f.PeriodKey && r.CalculationRunId == present).ExecuteDeleteAsync();
        }
    }

    /// <summary>One calculation that gives the rows of the present run; the heap while they are held, if it is asked for.</summary>
    private static async Task<long> CompareOnceAsync(Fixture f, long present, List<CalculationOutput> outputs, bool measure)
    {
        long next;
        await using (var db = f.Builder.CreateContext())
        {
            var run = new CalculationRun(f.ProjectId, f.PeriodKey, triggeredByUserId: null, Now.AddMinutes(1), documentId: f.DocumentId);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            next = run.Id;
        }

        long heap;
        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalculationResultStore(db, new TestClock(Now));
            await store.CompareWithPresentAsync(next, present, CancellationToken.None);
            Assert.True(await store.KeepUnchangedAsync(next, outputs, TraceLevel.Full, CancellationToken.None));
            heap = measure ? await HeapAsync() : 0;
            Assert.True(await store.SettleUnchangedAsync(next, _ => Task.FromResult(true), CancellationToken.None));
        }

        await DeleteRunAsync(f, next);
        return heap;
    }

    /// <summary>The least of several measurements: other tests of the process allocate meanwhile.</summary>
    private static async Task<long> HeapAsync()
    {
        var least = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            least = Math.Min(least, GC.GetTotalMemory(forceFullCollection: true));
            await Task.Delay(50);
        }

        return least;
    }

    private static async Task DeleteRunAsync(Fixture f, long run)
    {
        await using var db = f.Builder.CreateContext();
        Assert.Equal(1, await db.CalculationRuns.Where(r => r.Id == run).ExecuteDeleteAsync());
    }

    /// <summary>Results and inputs of the present run, <paramref name="count"/> of each, ten to a row of the document.</summary>
    private static async Task FillAsync(Fixture f, long present, int count)
    {
        await using var db = f.Builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(3));
        var written = await db.Database.ExecuteSqlAsync(
            $"""
             DECLARE @n TABLE (n int NOT NULL PRIMARY KEY);
             INSERT INTO @n (n)
             SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
             INSERT INTO calc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, Kind)
             SELECT {f.PeriodKey}, NEXT VALUE FOR calc.CalculationResultSeq OVER (ORDER BY x.n), {present}, {f.VersionId}, {f.DocumentId},
                    CONCAT(N'R', RIGHT(CONCAT(N'0000', x.n / 10), 5)), CONCAT(N'V', x.n % 10), x.n * 0.25, {f.UnitId}, 0
               FROM @n AS x;
             INSERT INTO calc.CalculationInput (PeriodKey, Id, CalculationRunId, DocumentId, SourceRowKey, ArgumentCode, Value, ValueString, UnitId)
             SELECT {f.PeriodKey}, NEXT VALUE FOR calc.CalculationResultSeq OVER (ORDER BY x.n), {present}, {f.DocumentId},
                    CONCAT(N'R', RIGHT(CONCAT(N'0000', x.n / 10), 5)), CONCAT(N'X', x.n % 10), x.n * 0.25, N'a text of an input', {f.UnitId}
               FROM @n AS x;
             """);
        Assert.Equal(3 * count, written);
    }

    /// <summary>The original of the sheet in this state, without an event.</summary>
    private static async Task SheetAsync(Fixture f, DocumentStatus status)
    {
        await using var db = f.Builder.CreateContext();
        var state = new ApprovalState(f.DocumentId, f.SheetDefId, f.PeriodKey);
        if (status != DocumentStatus.Draft)
        {
            state.Submit(userId: 5, Now);
        }

        if (status == DocumentStatus.Approved)
        {
            state.Approve(userId: 6, Now);
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    /// <summary>A calculation that gives the rows of the present run, up to the switch: whether they were kept and whether that run stays.</summary>
    private static async Task<(bool Kept, bool Stays)> SettleAsync(Fixture f, long present, long next, Func<Task>? meanwhile = null)
    {
        using var job = CalculationJobCache.Begin();
        await using var db = f.Builder.CreateContext();
        var store = new CalculationResultStore(db, new TestClock(Now));
        await store.CompareWithPresentAsync(next, present, CancellationToken.None);
        var kept = await store.KeepUnchangedAsync(next, [Row(f)], TraceLevel.Full, CancellationToken.None);
        if (meanwhile is not null)
        {
            await meanwhile();
        }

        var stays = await store.SettleUnchangedAsync(next, _ => Task.FromResult(true), CancellationToken.None);
        Assert.Equal(stays ? present : (long?)null, await store.PresentRunOfAsync(next, CancellationToken.None));
        return (kept, stays);
    }

    private static async Task<int> RowsOfAsync(Fixture f, long run)
    {
        await using var db = f.Builder.CreateContext();
        return await db.CalculationResults.CountAsync(r => r.CalculationRunId == run)
               + await db.CalculationInputs.CountAsync(i => i.CalculationRunId == run);
    }

    private static async Task<bool> KeepAsync(Fixture f, long present, long next, List<CalculationOutput> outputs, int limit)
    {
        using var job = CalculationJobCache.Begin();
        await using var db = f.Builder.CreateContext();
        var store = new CalculationResultStore(db, new TestClock(Now)) { MaxComparedRows = limit };
        await store.CompareWithPresentAsync(next, present, CancellationToken.None);
        return await store.KeepUnchangedAsync(next, outputs, TraceLevel.Full, CancellationToken.None);
    }

    /// <summary>A present run of the document with these rows, and the run that is calculated next.</summary>
    private static async Task<(long Present, long Next)> PresentAndNextAsync(Fixture f, List<CalculationOutput> outputs)
    {
        await using var db = f.Builder.CreateContext();
        var present = new CalculationRun(f.ProjectId, f.PeriodKey, triggeredByUserId: null, Now, documentId: f.DocumentId);
        db.CalculationRuns.Add(present);
        await db.SaveChangesAsync();

        var store = new CalculationResultStore(db, new TestClock(Now));
        await store.WriteResultsAsync(present.Id, outputs, CancellationToken.None);
        await store.WriteTraceAsync(present.Id, outputs, TraceLevel.Full, CancellationToken.None);
        present.Complete(CalculationRun.CurrentStatus, Now, profileJson: "{}", errorMessage: null);
        var next = new CalculationRun(f.ProjectId, f.PeriodKey, triggeredByUserId: null, Now.AddMinutes(1), documentId: f.DocumentId);
        db.CalculationRuns.Add(next);
        await db.SaveChangesAsync();
        return (present.Id, next.Id);
    }

    private static CalculationOutput Row(Fixture f)
        => new(
            f.DocumentId,
            "R001",
            [
                new CalculationOutputValue(f.VersionId, null, "A", 1.5m, f.UnitId),
                new CalculationOutputValue(f.VersionId, null, "B", 0.1234567890123456m, f.UnitId),
            ],
            [],
            [
                new CalculationArgument("X", 3m, null, f.UnitId),
                new CalculationArgument("T", null, new string('t', 401), null),
            ]);

    private static CalculationOutput Changed(CalculationOutput row, string change)
    {
        var (a, b, x, t) = (row.Values[0], row.Values[1], row.Inputs![0], row.Inputs[1]);
        return change switch
        {
            "nothing" => row,
            "trailing zeros" => row with { Values = [a with { Value = 1.500m }, b], Inputs = [x with { Value = 3.00m }, t] },
            "beyond the stored digits" => row with { Values = [a, b with { Value = 0.12345678901234564m }] },
            "end of a long text" => row with { Inputs = [x, t with { ValueString = new string('t', 400) + "z" }] },
            "value" => row with { Values = [a with { Value = 2m }, b] },
            "last stored digit" => row with { Values = [a, b with { Value = 0.1234567890123457m }] },
            "output" => row with { Values = [a with { OutputCode = "C" }, b] },
            "row" => row with { SourceRowKey = "R002" },
            "kind" => row with { Values = [a with { Kind = CalculationResultKind.Intermediate }, b] },
            "input value" => row with { Inputs = [x with { Value = 4m }, t] },
            "input text" => row with { Inputs = [x, t with { ValueString = "z" }] },
            "input unit" => row with { Inputs = [x with { UnitId = null }, t] },
            "one more value" => row with { Values = [a, b, a with { OutputCode = "D" }] },
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };
    }
}

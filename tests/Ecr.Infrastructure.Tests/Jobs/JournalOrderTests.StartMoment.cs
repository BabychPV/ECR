// tests/Ecr.Infrastructure.Tests/Jobs/JournalOrderTests.StartMoment.cs
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Two rules on one comparison. A run stores its start one millisecond earlier than it was (<see cref="CalculationRun.OfRecalculation"/>),
/// and an entry of the journal that sees a run is never earlier than that start plus one millisecond (<c>JournalOrder</c>). Together they
/// must lose no change around the millisecond of the start, and the very next run, one millisecond later, must take the mark away.
/// </summary>
/// <remarks>The run has a clock that stands still, so that the test chooses the millisecond; the locks and the journal are real.</remarks>
public sealed partial class JournalOrderTests
{
    /// <summary>The run has not read the change, whose moment is around the start.</summary>
    /// <param name="change">What tells about the change.</param>
    /// <param name="offset">Milliseconds from the millisecond of the start; -1 is the start as it is stored.</param>
    /// <param name="ended">The run has ended when the change comes to the journal; otherwise it is still calculating.</param>
    [Theory]
    [InlineData(Change.Cell, -2, false)]
    [InlineData(Change.Cell, -2, true)]
    [InlineData(Change.Cell, -1, false)]
    [InlineData(Change.Cell, -1, true)]
    [InlineData(Change.Cell, 0, false)]
    [InlineData(Change.Cell, 0, true)]
    [InlineData(Change.Row, -1, false)]
    [InlineData(Change.Mark, -1, true)]
    public async Task Unread_change_around_the_start_marks_the_month_until_the_next_run(Change change, int offset, bool ended)
    {
        var w = await WorldAsync();
        var (millisecond, clock) = StandingClock();
        var gate = new Gate();
        var run = Task.Run(() => RunJobAsync(w, gate, clock: clock));
        try
        {
            await ReadAsync(run, gate);
            if (ended)
            {
                gate.Release();
                await run.WaitAsync(Patience);
            }

            await WriteAsync(w, change, millisecond.AddMilliseconds(offset));
        }
        finally
        {
            gate.Release();
        }

        await run.WaitAsync(Patience);
        Assert.Equal(millisecond.AddMilliseconds(-1), await StartedAsync(w, w.Month));
        Assert.Equal((11m, true), await SeenAsync(w));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await RunJobAsync(w, null, clock: clock);
        Assert.Equal((change == Change.Cell ? 31m : 11m, false), await SeenAsync(w));
    }

    /// <summary>
    /// The change is open when the run comes, and the run waits for it: the number has it. Its moment is in the millisecond of the start, so
    /// the month may be marked all the same, but not after the next run.
    /// </summary>
    [Fact]
    public async Task Change_read_after_a_wait_in_the_millisecond_of_the_start_is_quiet_after_the_next_run()
    {
        var w = await WorldAsync();
        var (millisecond, clock) = StandingClock();
        var gate = new Gate();
        await using var open = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, millisecond);
        var run = Task.Run(() => RunJobAsync(w, gate, clock: clock));
        try
        {
            await StandsAsync(run, gate);
            Assert.False(gate.Read.IsCompleted, "The run has read although a save is open.");
        }
        finally
        {
            await open.CommitAsync();
            gate.Release();
        }

        await run.WaitAsync(Patience);
        Assert.Equal(31m, (await SeenAsync(w)).Number);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await RunJobAsync(w, null, clock: clock);
        Assert.Equal((31m, false), await SeenAsync(w));
    }

    /// <summary>
    /// A year in one process gives all its months one start. A month that has not had its turn is marked just before it, while a run with that
    /// start is there already. The entry must keep the moment it was given: put after the start, it would stay when the month is calculated.
    /// </summary>
    [Fact]
    public async Task Mark_just_before_the_start_of_a_year_is_taken_away_by_the_turn_of_its_month()
    {
        var w = await WorldAsync();
        var later = (await w.Builder.AddPeriodInstanceAsync(w.Document, new PeriodKey(w.Month + 1))).PeriodKey.Value;
        await RunJobAsync(w, null, year: true);
        Assert.False(await IsMarkedAsync(w, later));

        var (millisecond, clock) = StandingClock();
        var gate = new Gate();
        var run = Task.Run(() => RunJobAsync(w, gate, year: true, clock: clock));
        try
        {
            await ReadAsync(run, gate);
            await using var db = sql.CreateContext();
            Assert.Equal(1, await OutOfDateMarks.MarkAsync(
                db, clock, w.Document.ProjectId, [new(w.Document.DocumentId, later, w.Document.SheetDefId)],
                CellChangeOrigins.ReadByOtherMonth, CancellationToken.None,
                at: new ReaderMonthMarks.YearInMemory(clock.UtcNow, new HashSet<int> { w.Month }).Before));
            Assert.True(await IsMarkedAsync(w, later), "The month has not had its turn, and nothing says that it is out of date.");
        }
        finally
        {
            gate.Release();
        }

        await run.WaitAsync(Patience);
        Assert.Equal(millisecond.AddMilliseconds(-1), await StartedAsync(w, later));
        Assert.False(await IsMarkedAsync(w, later), "The month was calculated after the mark, and it is still marked.");
    }

    /// <summary>A moment later than every run so far, late in its millisecond, and the clock of the run that stands at it.</summary>
    private static (DateTime Millisecond, TestClock Clock) StandingClock()
    {
        LetTheClockPass();
        var now = Clock.UtcNow;
        var millisecond = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
        return (millisecond, new TestClock(millisecond.AddTicks(9_000)));
    }

    private async Task<bool> IsMarkedAsync(World w, int period)
    {
        await using var db = sql.CreateContext();
        return await StaleResultsQuery.Documents(db, period).AnyAsync(r => r.DocumentId == w.Document.DocumentId);
    }
}

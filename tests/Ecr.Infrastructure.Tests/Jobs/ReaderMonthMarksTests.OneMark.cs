using System.Data.Common;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F378: rows typed one after another, with the recalculation waiting behind them, once wrote the marks of all months for each row. A mark stands until a run
/// starts after it.
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// Two edits, and between them a run of the document begins. The first mark is enough if the run is older. If it is not, the run takes that mark away, so the
    /// second edit marks again, once. The run of any month of the year counts: a chain in one process reads the year with its first month, and the
    /// other months get its start with their rows later. A run that failed before the second edit has changed nothing, so the first mark stands. Mutations:
    /// the runs that go on not asked for - the cases with <c>Running</c> that mark again are red; the month asked for and not the year - those of January
    /// are; a mark of the same moment enough - its case is.
    /// </summary>
    /// <param name="period">Month of the run.</param>
    /// <param name="milliseconds">Start of the run after the first mark.</param>
    /// <param name="status">State of the run at the second edit.</param>
    /// <param name="ofProject">The run is one of the whole project.</param>
    /// <param name="again">The second edit marks again.</param>
    [Theory]
    [Trait("Finding", "F378")]
    [InlineData(Mar, 1, "Running", false, true)]
    [InlineData(Mar, 0, "Running", false, true)]
    [InlineData(Mar, -1, "Running", false, false)]
    [InlineData(Jan, 1, "Running", false, true)]
    [InlineData(Jan, 1, CalculationRun.CurrentStatus, false, true)]
    [InlineData(Jan, -1, "Running", false, false)]
    [InlineData(Mar, 1, "Running", true, true)]
    [InlineData(Mar, 1, "Failed", false, false)]
    public async Task A_mark_stands_until_a_run_starts_after_it(int period, int milliseconds, string status, bool ofProject, bool again)
    {
        var s = await ArrangeAsync();
        await EditAsync(s, s.Common);
        await using (var db = s.Builder.CreateContext())
        {
            var run = new CalculationRun(
                s.Doc.ProjectId, period, triggeredByUserId: null, EditAt.AddMilliseconds(milliseconds), ofProject ? null : s.Doc.DocumentId);
            if (status != "Running")
            {
                run.Complete(status, EditAt.AddMinutes(1), profileJson: null, errorMessage: null);
            }

            if (status == CalculationRun.CurrentStatus)
            {
                await db.CalculationRuns.Where(r => r.DocumentId == s.Doc.DocumentId && r.PeriodKey == period && r.Status == CalculationRun.CurrentStatus)
                    .ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
            }

            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
        }

        await EditAsync(s, s.Common);
        Assert.Equal(again ? [Feb, Feb, Mar, Mar] : LaterMonths, await MarkedAsync(s));

        await EditAsync(s, s.Common);
        Assert.Equal(again ? [Feb, Feb, Mar, Mar] : LaterMonths, await MarkedAsync(s));
        Assert.True(await StaleAsync(s, Mar));
    }

    /// <summary>
    /// The race of an edit with the start of a run, in twenty rounds. A mark stands, a second edit is open and not committed, and a run begins that is later than
    /// the mark. Whoever is first, the run has read the edit or the month is out of date after it. The edit writes what a formula gave, so nothing but
    /// the question about the marks takes the lock of the journal. Mutations: the lock not taken there - the first order is red;
    /// the runs that go on not asked for - the second is.
    /// </summary>
    /// <param name="order">
    /// "edit": the edit has asked for the marks when the run writes its row, and is committed when the run can go no further. "run": the run has read
    /// its inputs when the edit begins, and ends after it. "both": they go on together.
    /// </param>
    [Theory]
    [Trait("Finding", "F378")]
    [InlineData("edit")]
    [InlineData("run")]
    [InlineData("both")]
    public async Task An_edit_that_finds_a_mark_is_read_by_the_run_or_the_month_is_out_of_date(string order)
    {
        var s = await ArrangeAsync();
        for (var round = 1; round <= 20; round++)
        {
            var at = EditAt.AddHours(round);
            await EditAsync(s, s.Common, at: at);
            Assert.True(await StaleAsync(s, Mar));
            var edits = await WrittenByFormulasAsync(s);

            var asked = NewGate();
            var stored = NewGate();
            var read = NewGate();
            var written = NewGate();
            Task<int> run;
            Task edit;
            switch (order)
            {
                case "edit":
                    edit = FormulaEditAsync(s, at, asked, goOn: stored.Task);
                    await asked.Task.WaitAsync(Patience);
                    run = RunOfMarchAsync(s, at.AddSeconds(1), stored, read, goOn: Task.CompletedTask);
                    await stored.Task.WaitAsync(Patience);
                    break;
                case "run":
                    run = RunOfMarchAsync(s, at.AddSeconds(1), stored, read, goOn: written.Task);
                    await read.Task.WaitAsync(Patience);
                    edit = FormulaEditAsync(s, at, asked, goOn: Task.CompletedTask);
                    await edit.WaitAsync(Patience);
                    written.SetResult();
                    break;
                default:
                    edit = Task.Run(() => FormulaEditAsync(s, at, asked, goOn: Task.CompletedTask));
                    run = Task.Run(() => RunOfMarchAsync(s, at.AddSeconds(1), stored, read, goOn: Task.CompletedTask));
                    break;
            }

            await Task.WhenAll(edit, run).WaitAsync(Patience);
            var hasRead = await run > edits;
            Assert.True(
                hasRead || await StaleAsync(s, Mar),
                $"Round {round}, first: {order}. The run has not read the edit, and nothing says that March is out of date.");
            Assert.True(order != "edit" || hasRead, $"Round {round}: the run did not wait for the edit that had not seen it.");
        }
    }

    /// <summary>
    /// The lock of the journal is refused to the question about the marks, so a run may begin unseen: the mark that stands is not trusted, and the edit marks
    /// again. Nothing in the product asks for an exclusive lock; the test does, for as long as the question takes. Mutation: the answer of the lock not looked
    /// at - red.
    /// </summary>
    [Fact]
    [Trait("Finding", "F378")]
    public async Task An_edit_that_is_refused_the_lock_marks_again()
    {
        var s = await ArrangeAsync();
        await EditAsync(s, s.Common);
        Assert.Equal(LaterMonths, await MarkedAsync(s));

        await using var refused = new RefusedToAsk(sql.ConnectionString, s.Doc.DocumentId);
        await using (var db = new EcrDbContext(
                         new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(refused).Options))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var marks = Marks(db, s, metadata: await MetadataAsync(s));
            using (marks.FollowFormulas([Jan]))
            {
                await new AuditWriter(db, readerMonths: marks).WriteCellChangesAsync(
                    [Change(s, s.Common, CellChangeOrigins.Recalculation, EditAt)], CancellationToken.None);
            }

            await transaction.CommitAsync();
        }

        Assert.Equal(1, refused.Times);
        Assert.Equal([Feb, Feb, Mar, Mar], await MarkedAsync(s));

        await FormulaEditAsync(s, EditAt, NewGate(), goOn: Task.CompletedTask);
        Assert.Equal([Feb, Feb, Mar, Mar], await MarkedAsync(s)); // The lock is free: the marks are enough.
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A formula of an edit of January writes the common column. Its transaction is held a little when <paramref name="goOn"/> is not reached yet.</summary>
    private static async Task FormulaEditAsync(Scenario s, DateTime at, TaskCompletionSource asked, Task goOn)
    {
        await using var db = s.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var marks = Marks(db, s, at, metadata: await MetadataAsync(s));
        using (marks.FollowFormulas([Jan]))
        {
            await new AuditWriter(db, readerMonths: marks).WriteCellChangesAsync(
                [Change(s, s.Common, CellChangeOrigins.Recalculation, at)], CancellationToken.None);
        }

        var held = !goOn.IsCompleted;
        asked.SetResult();
        await goOn;
        if (held)
        {
            // The row of the run is there. If the run doesn't wait for this transaction, it reads its inputs now, without the edit.
            await Task.Delay(100);
        }

        await transaction.CommitAsync();
    }

    /// <summary>A run of March as the job does it: the row, the wait for open changes, the inputs, the switch.</summary>
    /// <returns>What it has read: the number of values that formulas have written.</returns>
    private static async Task<int> RunOfMarchAsync(Scenario s, DateTime at, TaskCompletionSource stored, TaskCompletionSource read, Task goOn)
    {
        await using var db = s.Builder.CreateContext();
        var run = new CalculationRun(s.Doc.ProjectId, Mar, triggeredByUserId: null, at, s.Doc.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        stored.SetResult();
        Assert.True(await JournalOrder.WrittenAsync(db, s.Doc.DocumentId, CancellationToken.None), "The edit was open for two seconds.");
        var inputs = await WrittenByFormulasAsync(s);
        read.SetResult();
        await goOn;

        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.CalculationRuns
            .Where(r => r.DocumentId == s.Doc.DocumentId && r.PeriodKey == Mar && r.Status == CalculationRun.CurrentStatus)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
        run.Complete("Succeeded", at.AddSeconds(1), profileJson: null, errorMessage: null);
        run.MakeCurrent();
        await db.SaveChangesAsync();
        await AddResultAsync(db, s, run);
        await transaction.CommitAsync();
        return inputs;
    }

    private static async Task<int> WrittenByFormulasAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM aud.CellChange WHERE DocumentId = {s.Doc.DocumentId} AND Origin = {CellChangeOrigins.Recalculation}").SingleAsync();
    }

    /// <summary>Another session holds the lock of the journal alone while the question about the marks runs, and no longer.</summary>
    private sealed class RefusedToAsk(string connectionString, long documentId) : DbCommandInterceptor, IAsyncDisposable
    {
        private EcrDbContext? _other;

        public int Times { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(" AS began", StringComparison.Ordinal))
            {
                Times++;
                _other = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).Options);
                await _other.Database.BeginTransactionAsync(cancellationToken);
                await _other.Database.ExecuteSqlAsync(
                    $"""
                     DECLARE @held int;
                     EXEC @held = sys.sp_getapplock @Resource = {JournalOrder.Resource(documentId)}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0;
                     IF @held < 0 THROW 50000, N'The test has not got the lock.', 1;
                     """,
                    cancellationToken);
            }

            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await DisposeAsync();
            return result;
        }

        public async ValueTask DisposeAsync()
        {
            if (_other is { } other)
            {
                _other = null;
                await other.DisposeAsync();
            }
        }
    }
}

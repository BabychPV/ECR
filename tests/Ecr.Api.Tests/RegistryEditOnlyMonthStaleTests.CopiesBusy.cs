// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.CopiesBusy.cs
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F94: a copy that can't be written now holds up only itself, and a job that starts again finds everything it still has to write.</summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <summary>
    /// Sheet A, month one: C2 is typed, FX = C2 * the entries of the registry. Month two of A: FY = FX of month one. Two copies of sheet B read FX
    /// of month one, and the first of them is being submitted while C2 goes from 21 to 42. The job puts itself off and runs once more. By then FX is
    /// written and doesn't change any more, so month two has to be told in the first run.
    /// </summary>
    /// <remarks>Mutation: let the busy copy leave the period before the readers of other months are found - month two keeps 21.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public async Task A_copy_that_is_being_submitted_keeps_no_other_month_on_the_old_number()
    {
        var seen = await EditWhileACopyIsSubmittedAsync().ConfigureAwait(true);
        Assert.True(seen.MonthTwo == 2 * Input, $"month two reads {2 * Input} of month one and shows {ShowNumber(seen.MonthTwo)}; {seen}");
        Assert.Equal(OutWithTwoEntries, seen.BusyCopy);
    }

    /// <summary>
    /// A chain of three months: FY = FX of month one, FZ = FY of month two. Month two is reached as a reader: its original is written and committed, then
    /// its copy of sheet B, which reads month one too, is being submitted and the month is put off. By the next run FY of month two is written, so the
    /// third month and the submitted sheet of month two have to hear of it in the first run.
    /// </summary>
    /// <remarks>
    /// Mutation: <c>TellCommittedAsync</c> isn't called where the month is put off - the third month keeps 21, and sheet A of month two has no mark.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public Task A_reader_month_that_is_put_off_for_its_copy_keeps_no_later_month_on_the_old_number()
        => TheThirdMonthFollowsAsync(copyFails: null, markFails: null);

    /// <summary>The same three months; the copy of month two is free, but its write ends in an error after the original of month two is committed.</summary>
    /// <remarks>Mutation: tell what is committed only when the month is put off - the third month keeps 21, and sheet A of month two has no mark.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "Z01-F94")]
    public Task A_reader_month_whose_copy_fails_keeps_no_later_month_on_the_old_number()
        => TheThirdMonthFollowsAsync(copyFails: new StrongBox<bool>(), markFails: null);

    /// <summary>
    /// The same three months; the document lock is lost after the original of month two is committed and before its copy. The third month hears of month
    /// two only then: it is queued like month two itself, and the job that has no lock any more doesn't calculate it.
    /// </summary>
    /// <remarks>Mutation: the job puts off the waiting months before it tells what is committed - it goes on to the third month.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public Task A_reader_month_that_loses_the_lock_before_its_copy_leaves_the_later_month_to_the_queue()
        => TheThirdMonthFollowsAsync(copyFails: new StrongBox<bool>(), markFails: null, lockLost: true);

    /// <summary>The same three months; month two is written, and the mark of its submitted sheet fails once, as when the server picks it as a deadlock victim.</summary>
    /// <remarks>Mutation: tell once - the third month keeps 21, and sheet A of month two has no mark.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G16")]
    public Task A_mark_that_fails_once_keeps_no_later_month_on_the_old_number()
        => TheThirdMonthFollowsAsync(copyFails: null, markFails: new StrongBox<bool>());

    /// <summary>
    /// The same three months; the job is cancelled, or its service stops, once month two is written and before its submitted sheet is marked. Nothing is
    /// queued, but the third month must not show its old number as current, and the approver of month two hears of the new one.
    /// </summary>
    /// <remarks>Mutation: only announce the written months to other documents - the third month has 21 and no mark.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "Z01-F94")]
    public async Task A_job_cancelled_after_a_month_is_written_marks_the_later_month_that_reads_it()
    {
        using var stop = new CancellationTokenSource();
        await TheThirdMonthFollowsAsync(copyFails: null, markFails: new StrongBox<bool>(), stop).ConfigureAwait(true);
    }

    /// <summary>
    /// The same three months; month two is closed for input and its sheets are drafts. Its original is written, then its copy fails. Whoever opens the
    /// month has to read that it was recalculated after input was closed: the job that comes again finds the original unchanged.
    /// </summary>
    /// <remarks>Mutation: write the note only when the whole month has succeeded - there is none.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public Task A_closed_month_whose_copy_fails_says_that_its_original_was_recalculated()
        => TheThirdMonthFollowsAsync(copyFails: new StrongBox<bool>(), markFails: null, closed: true);

    /// <summary>Without a failure the copy of month two is being submitted while the job runs; with one the job fails there.</summary>
    /// <param name="copyFails">The copy of month two cannot be written.</param>
    /// <param name="markFails">The mark of month two fails once.</param>
    /// <param name="stop">Cancels the job where the mark would fail; it isn't run again.</param>
    /// <param name="closed">Month two is closed for input and has no submitted sheet.</param>
    /// <param name="lockLost">The copy cannot be written because the job has lost the document lock.</param>
    private async Task TheThirdMonthFollowsAsync(
        StrongBox<bool>? copyFails, StrongBox<bool>? markFails, CancellationTokenSource? stop = null, bool closed = false, bool lockLost = false)
    {
        var s = await ArrangeAsync(rowCount: 1, indirect: true).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (two, _) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        var year = s.PeriodKey / 100 * 100;
        var third = Enumerable.Range(2, 11).Select(m => year + m).Where(m => m != s.PeriodKey && m != two.PeriodKey).MinBy(m => Math.Abs(m - s.PeriodKey));
        var (three, _) = await AddReaderMonthAsync(s with { PeriodKey = third - 1 }, b).ConfigureAwait(true);
        Assert.Equal(third, three.PeriodKey);
        int last;
        await using (var db = s.Builder.CreateContext())
        {
            var column = new ColumnDef(s.Document.TableDefId, EcrCode.Create("FZ"), Name("FZ"), 5, CellDataType.Formula);
            db.ColumnDefs.Add(column);
            _ = await db.SaveChangesAsync().ConfigureAwait(true);
            last = column.Id;
        }

        using var app = new EcrApiFactory(sql)
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
            ExtraServices = services =>
            {
                if (copyFails is not null)
                {
                    FailingCopies(services, copyFails, lockLost);
                }

                if (markFails is not null)
                {
                    services.AddScoped(sp => MarkThatFailsOnce.Wrap(ActivatorUtilities.CreateInstance<AuditWriter>(sp), markFails, stop));
                }
            },
        };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        var ofOne = MonthRead(s, two, byNumberOfMonth: true);
        await SaveFormulaAsync(
            app, author, s, s.IndirectColumnId!.Value, ofOne + await AddressOfAsync(s, s.FormulaCode).ConfigureAwait(true)).ConfigureAwait(true);
        await SaveFormulaAsync(
            app, author, s, last, MonthRead(two, three, byNumberOfMonth: true) + await AddressOfAsync(s, s.IndirectCode!).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, ofOne).ConfigureAwait(true);
        var busy = await AddCopyAsync(two, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Equal(((decimal?)Input, (decimal?)Input), (await NumberAsync(two, s.IndirectColumnId.Value).ConfigureAwait(true), await NumberAsync(three, last).ConfigureAwait(true)));
        await using (var db = s.Builder.CreateContext())
        {
            if (closed)
            {
                var period = await db.Periods.SingleAsync(p => p.ProjectId == s.Document.ProjectId && p.PeriodKeyValue == two.PeriodKey).ConfigureAwait(true);
                period.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
            }

            var state = new ApprovalState(s.Document.DocumentId, s.Document.SheetDefId, two.PeriodKey);
            state.Submit(userId: 1, DateTime.UtcNow);
            if (!closed)
            {
                db.ApprovalStates.Add(state);
            }

            _ = await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var payload = await StoredEditAsync(s).ConfigureAwait(true);
        if ((copyFails ?? markFails) is { } failing)
        {
            failing.Value = true;
            var written = new ConcurrentQueue<int>();
            CopyThatFails.MonthsOfThisRun.Value = written;
            var error = await Record.ExceptionAsync(() => RunEditAsync(app, payload, stop?.Token ?? CancellationToken.None)).ConfigureAwait(true);
            CopyThatFails.MonthsOfThisRun.Value = null;
            Assert.True(
                copyFails is null ? !failing.Value : lockLost ? error is JobDeferredException : error is InvalidOperationException, $"nothing has failed: {error}");
            if (lockLost)
            {
                // The third month reads month one too and has its turn for that before; what counts is that it has none after month two.
                var afterTheLoss = written.SkipWhile(m => m != two.PeriodKey).Distinct().ToList();
                Assert.Equal([two.PeriodKey], afterTheLoss);
            }

            failing.Value = false;
            Assert.Equal(2 * Input, await NumberAsync(two, s.IndirectColumnId.Value).ConfigureAwait(true));
            if (stop is not null)
            {
                Assert.IsAssignableFrom<OperationCanceledException>(error);
                Assert.Equal((1, 1), (await MarksAsync(two, RecalculationSkips.AuditRecalculatedAfterSubmission).ConfigureAwait(true), await LostSheetsAsync(three).ConfigureAwait(true)));
                return;
            }

            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        }
        else
        {
            await using var submission = s.Builder.CreateContext();
            await using var held = await submission.Database.BeginTransactionAsync().ConfigureAwait(true);
            await new SheetEditGate(submission).EnterCopySubmitAsync(
                s.Document.DocumentId, b.SheetDefId, new PeriodKey(two.PeriodKey), busy.SheetCopyId, CancellationToken.None).ConfigureAwait(true);
            _ = await Assert.ThrowsAsync<JobDeferredException>(() => RunEditAsync(app, payload)).ConfigureAwait(true);
            Assert.Equal(2 * Input, await NumberAsync(two, s.IndirectColumnId.Value).ConfigureAwait(true));
            await held.RollbackAsync().ConfigureAwait(true);
        }

        await RunEditAsync(app, payload).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        Assert.Equal(OutWithTwoEntries, await OutAsync(two, b with { RowId = busy.RowId }).ConfigureAwait(true));
        var number = await NumberAsync(three, last).ConfigureAwait(true);
        var marks = await MarksAsync(
            two, closed ? RecalculationSkips.AuditRecalculatedAfterInputClosed : RecalculationSkips.AuditRecalculatedAfterSubmission).ConfigureAwait(true);
        Assert.True(
            (number, marks) == (2 * Input, 1),
            $"the third month reads {2 * Input} of month two and shows {ShowNumber(number)}; sheet A of month two has {marks} marks, expected 1");

        static async Task<decimal?> NumberAsync(Scenario month, int columnId)
        {
            await using var db = month.Builder.CreateContext();
            return await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == month.PeriodKey && c.ColumnDefId == columnId)
                .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
        }

        // Sheet A is marked: its formulas were not worked out.
        static async Task<int> LostSheetsAsync(Scenario month)
        {
            var (document, table) = (month.Document.DocumentId, month.Document.TableDefId);
            await using var db = month.Builder.CreateContext();
            return (await db.Database.SqlQuery<int>($"""
                SELECT COUNT(DISTINCT TableDefId) AS [Value] FROM aud.RowChange
                 WHERE DocumentId = {document} AND PeriodKey = {month.PeriodKey} AND TableDefId = {table} AND Origin = {CellChangeOrigins.FormulasNotWorkedOut}
                """).ToListAsync().ConfigureAwait(false)).Single();
        }

        static async Task<int> MarksAsync(Scenario month, string operation)
        {
            var (sheet, ofMonth) = (month.Document.SheetDefId, $"%\"periodKey\":{month.PeriodKey}%");
            await using var db = month.Builder.CreateContext();
            return (await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM aud.StructureChange
                 WHERE EntityType = {RecalculationSkips.AuditEntityType} AND EntityId = {sheet}
                   AND Operation = {operation} AND NewJson LIKE {ofMonth}
                """).ToListAsync().ConfigureAwait(false)).Single();
        }
    }

    /// <summary>The copy after the busy one is free, so it has the new number after the first run already.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public async Task A_copy_that_is_being_submitted_does_not_hold_up_the_other_copies()
    {
        var seen = await EditWhileACopyIsSubmittedAsync().ConfigureAwait(true);
        Assert.True(seen.OtherCopyAtOnce == OutWithTwoEntries, $"the other copy after the first run: {ShowNumber(seen.OtherCopyAtOnce)}; {seen}");
    }

    /// <summary>
    /// A copy fails for another reason. The error goes on to the queue, which tries again, and month two gets its number by a job of its own: the
    /// retry has only the typed cell and finds FX unchanged.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public async Task A_copy_that_fails_is_an_error_of_the_job_and_keeps_no_other_month_on_the_old_number()
    {
        var failing = new StrongBox<bool>();
        var s = await ArrangeAsync(rowCount: 1, indirect: true).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (two, _) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql)
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
            ExtraServices = services => FailingCopies(services, failing),
        };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await SaveFormulaAsync(
            app, author, s, s.IndirectColumnId!.Value, MonthRead(s, two, byNumberOfMonth: false) + await AddressOfAsync(s, s.FormulaCode).ConfigureAwait(true))
            .ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        _ = await AddCopyAsync(s, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var payload = await StoredEditAsync(s).ConfigureAwait(true);
        failing.Value = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunEditAsync(app, payload)).ConfigureAwait(true);
        Assert.Equal(CopyThatFails.Text, error.Message);
        failing.Value = false;
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        var number = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == two.PeriodKey && c.ColumnDefId == s.IndirectColumnId)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(true);
        Assert.True(number == 2 * Input, $"month two reads {2 * Input} of month one and shows {ShowNumber(number)}");
    }

    /// <summary>
    /// The copy reads SUM, a rollup of C2. The job starts again after the original was written: nothing changes in the original any more, and no
    /// formula leads from C2 to SUM.
    /// </summary>
    /// <remarks>Mutation: follow only the formulas from the typed cells - the copy keeps the number of the first value.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public async Task A_job_that_starts_again_reaches_the_copy_that_reads_a_rollup()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var sum = await AddRollupAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, reads: sum).ConfigureAwait(true);
        var copyB = b with { RowId = (await AddCopyAsync(s, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(true)).RowId };
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        var payload = await StoredEditAsync(s).ConfigureAwait(true);
        await RunEditAsync(app, payload).ConfigureAwait(true);
        Assert.Equal(OutWithTwoEntries, await OutAsync(s, b).ConfigureAwait(true));
        Assert.Equal(OutWithTwoEntries, await OutAsync(s, copyB).ConfigureAwait(true));

        // As if the server had stopped between the original and the copy.
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.CellValue SET ValueNumeric = {OutWithOneEntry} WHERE PeriodKey = {s.PeriodKey} AND TableRowId = {copyB.RowId} AND ColumnDefId = {b.OutColumnId}")
                .ConfigureAwait(true));
        }

        await RunEditAsync(app, payload).ConfigureAwait(true);
        var number = await OutAsync(s, copyB).ConfigureAwait(true);
        Assert.True(number == OutWithTwoEntries, $"the original shows {OutWithTwoEntries}, its copy {ShowNumber(number)} after the job ran again");
    }

    private async Task<(decimal? MonthTwo, decimal? BusyCopy, decimal? OtherCopy, decimal? OtherCopyAtOnce)> EditWhileACopyIsSubmittedAsync()
    {
        var s = await ArrangeAsync(rowCount: 1, indirect: true).ConfigureAwait(false);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(false);
        var (two, _) = await AddReaderMonthAsync(s, b).ConfigureAwait(false);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(false);
        await SaveFormulaAsync(
            app, author, s, s.IndirectColumnId!.Value, MonthRead(s, two, byNumberOfMonth: false) + await AddressOfAsync(s, s.FormulaCode).ConfigureAwait(false))
            .ConfigureAwait(false);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(false);
        var busy = await AddCopyAsync(s, b.SheetDefId, b.TableDefId, "B1").ConfigureAwait(false);
        var other = await AddCopyAsync(s, b.SheetDefId, b.TableDefId, "B1", 3).ConfigureAwait(false);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(false);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);
        Assert.Equal(Input, await MonthTwoAsync().ConfigureAwait(false));

        var payload = await StoredEditAsync(s).ConfigureAwait(false);
        await using (var submission = s.Builder.CreateContext())
        {
            await using var held = await submission.Database.BeginTransactionAsync().ConfigureAwait(false);
            await new SheetEditGate(submission).EnterCopySubmitAsync(
                s.Document.DocumentId, b.SheetDefId, new PeriodKey(s.PeriodKey), busy.SheetCopyId, CancellationToken.None).ConfigureAwait(false);
            _ = await Assert.ThrowsAsync<JobDeferredException>(() => RunEditAsync(app, payload)).ConfigureAwait(false);
            await held.RollbackAsync().ConfigureAwait(false);
        }

        var atOnce = await OutAsync(s, b with { RowId = other.RowId }).ConfigureAwait(false);
        await RunEditAsync(app, payload).ConfigureAwait(false);
        return (
            await MonthTwoAsync().ConfigureAwait(false), await OutAsync(s, b with { RowId = busy.RowId }).ConfigureAwait(false),
            await OutAsync(s, b with { RowId = other.RowId }).ConfigureAwait(false), atOnce);

        async Task<decimal?> MonthTwoAsync()
        {
            await using var db = s.Builder.CreateContext();
            return await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == two.PeriodKey && c.ColumnDefId == s.IndirectColumnId)
                .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
        }
    }

    private static void FailingCopies(IServiceCollection services, StrongBox<bool> failing, bool lockLost = false)
    {
        var registered = services.Last(d => d.ServiceType == typeof(ISheetEditGate));
        services.Remove(registered);
        services.AddScoped(sp => CopyThatFails.Wrap(
            (ISheetEditGate)(registered.ImplementationFactory?.Invoke(sp)
                             ?? ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!)),
            failing, lockLost));
    }

    /// <summary>The second value of C2 is stored; the job of that edit is run by the test.</summary>
    private static async Task<string> StoredEditAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var column = s.Document.ColumnDefIds[1];
        var row = await StoreAsync(db, s, column).ConfigureAwait(false);
        return JsonSerializer.Serialize(
            new FormulaRecalculationRequest(s.Document.TableInstanceId, s.PeriodKey, [new DirtyCell(row, column)], s.Document.DocumentId));
    }

    private static async Task RunEditAsync(EcrApiFactory app, string payload, CancellationToken ct = default)
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IFormulaRecalculationJob>()
            .ExecuteAsync(payload, Substitute.For<IJobProgress>(), ct).ConfigureAwait(false);
    }

    private static async Task<string> AddressOfAsync(Scenario s, string columnCode)
    {
        await using var db = s.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Id == s.Document.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var row = await db.RowDefs.Where(r => r.TableDefId == s.Document.TableDefId).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        return $"[{s.Document.SheetCode}].[{table}].[{row}].[{columnCode}]";
    }

    /// <summary>A second table of sheet A with one row; its column SUM is the rollup of C2.</summary>
    /// <returns>The address of the number.</returns>
    private static async Task<string> AddRollupAsync(Scenario s)
    {
        var second = await s.Builder.AddTableAsync(s.Document, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 1, rowCount: 1)
            .ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var rowId = second.RowIds[0];
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == s.PeriodKey && r.Id == rowId).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        db.RowDefs.Add(new RowDef(second.TableDefId, RowKey.Create(row), 1, Name(row), RowKind.Item));
        db.ColumnDefs.Add(new ColumnDef(second.TableDefId, EcrCode.Create("SUM"), Name("SUM"), 90, CellDataType.Formula));
        var relation = new TableRelationDef(
            EcrCode.Create(string.Create(CultureInfo.InvariantCulture, $"RL{Guid.NewGuid():N}")[..12].ToUpperInvariant()),
            s.Document.TableDefId, second.TableDefId, TableRelationKind.Rollup, """{"keys":[]}""");
        relation.Update(
            s.Document.TableDefId, second.TableDefId, TableRelationKind.Rollup, relation.MatchJson,
            $$"""{"sourceColumn":"{{s.InputCode}}","targetColumn":"SUM","aggregate":"sum"}""", TableRelationDef.OnSourceChangeRecalc, isActive: true);
        db.Add(relation);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        var table = await db.TableDefs.Where(t => t.Id == second.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        return $"[{s.Document.SheetCode}].[{table}].[{row}].[SUM]";
    }
}

/// <summary>The real journal; once the box says so, the next record of a recalculation is refused.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class MarkThatFailsOnce : DispatchProxy
#pragma warning restore CA1852
{
    private IAuditWriter _inner = null!;
    private StrongBox<bool> _failing = null!;
    private CancellationTokenSource? _stop;

    public static IAuditWriter Wrap(IAuditWriter inner, StrongBox<bool> failing, CancellationTokenSource? stop = null)
    {
        var proxy = Create<IAuditWriter, MarkThatFailsOnce>();
        var self = (MarkThatFailsOnce)(object)proxy;
        self._inner = inner;
        self._failing = failing;
        self._stop = stop;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (_failing.Value && targetMethod.Name is nameof(IAuditWriter.WriteStructureChangeAsync) or nameof(IAuditWriter.WriteStructureChangesAsync))
        {
            _failing.Value = false;
            _stop?.Cancel();
            _stop?.Token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("a mark that fails");
        }

        return targetMethod.Invoke(_inner, args);
    }
}

/// <summary>The real gate; while the box says so, no copy can be entered.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class CopyThatFails : DispatchProxy
#pragma warning restore CA1852
{
    public const string Text = "a copy that fails";

    /// <summary>The months whose sheets were entered by the run of the test itself; jobs of the queue don't see it.</summary>
    public static readonly AsyncLocal<ConcurrentQueue<int>?> MonthsOfThisRun = new();

    private ISheetEditGate _inner = null!;
    private StrongBox<bool> _failing = null!;
    private bool _lockLost;

    public static ISheetEditGate Wrap(ISheetEditGate inner, StrongBox<bool> failing, bool lockLost)
    {
        var proxy = Create<ISheetEditGate, CopyThatFails>();
        var self = (CopyThatFails)(object)proxy;
        self._inner = inner;
        self._failing = failing;
        self._lockLost = lockLost;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (MonthsOfThisRun.Value is { } months)
        {
            foreach (var month in (args ?? []).SelectMany(MonthsOf))
            {
                months.Enqueue(month);
            }
        }

        if (_failing.Value && targetMethod.Name is nameof(ISheetEditGate.EnterCopyEditAsync) or nameof(ISheetEditGate.EnterCopyEditNoWaitAsync))
        {
            throw _lockLost ? new JobDeferredException(TimeSpan.Zero, Text) : new InvalidOperationException(Text);
        }

        return targetMethod.Invoke(_inner, args);
    }

    private static IEnumerable<int> MonthsOf(object? argument) => argument switch
    {
        PeriodKey period => [period.Value],
        IEnumerable<SheetPeriod> sheets => sheets.Select(s => s.PeriodKey),
        _ => [],
    };
}

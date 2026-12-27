// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.FormulasOnly.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-missed-month-looks-current: a document with formulas only. No methodology is bound and no month has a run, and the job of an edit is lost.
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// February was edited and its formulas were not worked out. The month whose number is the old one is out of date: February itself, or March
    /// that takes the value over, open or approved.
    /// </summary>
    [Theory]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    [InlineData(0, null, false, Feb)]
    [InlineData(3, -1, false, Mar)]
    [InlineData(3, -1, true, Mar)]
    public async Task A_lost_job_marks_the_month_of_a_document_with_formulas_only(int kind, int? offset, bool approved, int expected)
    {
        var s = await FormulasOnlyAsync(kind, offset);
        if (approved)
        {
            await ApproveAsync(s, expected);
        }

        Assert.Equal(None, await OutOfDateAsync(s));
        await LoseAsync(s, new FormulaRecalculationRequest(0, Feb, [new DirtyCell(1, s.Common, PeriodKey: Feb)], s.Doc.DocumentId));

        Assert.Equal([expected], await OutOfDateAsync(s));
    }

    /// <summary>
    /// The next edit of the month succeeds. Its job works out the rows of its own edit, whichever row that is, so it leaves the mark and asks for
    /// one recalculation of the month. The run takes the mark away.
    /// </summary>
    /// <param name="row">Row of the next edit: 0 - the one of the lost edit, 1 - another.</param>
    [Theory]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_next_job_asks_for_one_recalculation_and_the_run_takes_the_mark_away(int row)
    {
        var s = await FormulasOnlyAsync(kind: 0, offset: null);
        await LoseAsync(s, new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.Common)]));
        Assert.Equal([Jan], await OutOfDateAsync(s));

        Assert.Equal([Jan], await NextEditAsync(s, row));
        Assert.Equal([Jan], await OutOfDateAsync(s));

        await using (var db = s.Builder.CreateContext())
        {
            var at = DateTime.UtcNow.AddSeconds(5);
            var run = new CalculationRun(s.Doc.ProjectId, Jan, triggeredByUserId: null, at, s.Doc.DocumentId);
            run.Complete("Succeeded", at.AddSeconds(1), profileJson: null, errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
        }

        Assert.Equal(None, await OutOfDateAsync(s));
    }

    /// <summary>The same loss again and again leaves one mark: a formula that fails for good would write one with every edit.</summary>
    [Fact]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    public async Task A_job_that_is_lost_again_writes_no_second_mark()
    {
        var s = await FormulasOnlyAsync(kind: 0, offset: null);
        for (var i = 0; i < 3; i++)
        {
            await LoseAsync(s, new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.Common)]));
        }

        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Database.SqlQuery<int>(
                $"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE DocumentId = {s.Doc.DocumentId} AND Origin = {CellChangeOrigins.FormulasNotWorkedOut}")
            .SingleAsync());
    }

    /// <summary>
    /// The sheet has the mark of an older loss and is being submitted: the submission has read its values and is not committed yet. An edit saved after that
    /// loses its job. The older mark is from before the reading, so it says nothing against the submitted number: the new loss needs a mark of its own, or
    /// the approval would take the old number for a right one. Once the submission is over, one mark is enough again.
    /// </summary>
    /// <param name="ofCopy">A copy of the sheet is submitted, not the original.</param>
    /// <param name="moved">The project has moved from February on: January stands on the version the sheets of the document do not name any more (B14).</param>
    [Theory]
    [Trait("Requirement", "NEW1")]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task A_job_lost_while_the_marked_sheet_is_being_submitted_writes_a_mark_the_approval_sees(bool ofCopy, bool moved = false)
    {
        var s = await FormulasOnlyAsync(kind: 0, offset: null);
        long? copyId = ofCopy ? (await AddCopyAsync(s)).CopyId : null;
        if (moved)
        {
            await MoveFromFebruaryAsync(s);
        }

        var edit = new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.Common)]);
        await LoseAsync(s, edit);
        var older = await LostSinceAsync(s);

        DateTime readAt;
        await using (var db = s.Builder.CreateContext())
        {
            await using var submission = await db.Database.BeginTransactionAsync();
            var gate = new SheetEditGate(db);
            await (copyId is { } copy
                ? gate.EnterCopySubmitAsync(s.Doc.DocumentId, s.Doc.SheetDefId, new PeriodKey(Jan), copy, CancellationToken.None)
                : gate.EnterSubmitAsync(s.Doc.DocumentId, s.Doc.SheetDefId, new PeriodKey(Jan), CancellationToken.None));
            await Task.Delay(20);
            readAt = DateTime.UtcNow;
            await Task.Delay(20);

            await LoseAsync(s, edit);
            await Task.Delay(20);

            var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, Jan, copyId);
            state.Submit(userId: 5, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            await submission.CommitAsync();
        }

        var seen = await LostSinceAsync(s);
        Assert.True(seen > readAt, $"the loss was at {older:O}, the submission read at {readAt:O}, and the approval sees the loss of {seen:O}");

        await Task.Delay(20);
        await LoseAsync(s, edit);
        var afterSubmission = await LostSinceAsync(s);
        Assert.True(afterSubmission > seen, "the submission calculated the sheet after the mark, so the next loss is a new one");
        await LoseAsync(s, edit);
        Assert.Equal(afterSubmission, await LostSinceAsync(s));
    }

    /// <summary>What the approval compares with the moment the submission began to read: when the last loss was marked.</summary>
    private static async Task<DateTime> LostSinceAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var january = await new MethodologyStore(db).GetCalculationFreshnessAsync(s.Doc.DocumentId, Jan, tableDefIds: null, CancellationToken.None);
        return Assert.Single(january.LostFormulaTables).Value;
    }

    /// <summary>
    /// An administrator switched the recalculation after edits off, or the document has more rows than it is allowed for: nothing is asked for,
    /// and the mark stays. Without the setting the same edit asks.
    /// </summary>
    [Theory]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    [InlineData(null, null, true)]
    [InlineData(EditAutoRecalculation.EnabledKey, "false", false)]
    [InlineData(EditAutoRecalculation.MaxRowsKey, "1", false)]
    public async Task The_settings_of_the_recalculation_after_edits_hold_for_a_lost_month_too(string? key, string? value, bool asks)
    {
        var s = await FormulasOnlyAsync(kind: 0, offset: null);
        await LoseAsync(s, new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.Common)]));

        Assert.Equal(asks ? [Jan] : None, await NextEditAsync(s, row: 1, key, value));
        Assert.Equal([Jan], await OutOfDateAsync(s));
    }

    /// <summary>An edit of a month without the mark asks for nothing, and the document and the answer come in one command.</summary>
    [Fact]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    public async Task An_edit_without_a_mark_costs_no_command_more()
    {
        var s = await FormulasOnlyAsync(kind: 0, offset: null);
        Assert.Equal(None, await NextEditAsync(s, row: 0));

        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var (documentId, lost) = await ReaderMonthMarks
            .LostFormulasOfEditAsync(db, s.Doc.TableInstanceId, Jan, documentId: 0, Jan, Mar, CancellationToken.None);
        var asked = await new EditAutoRecalculation(db, Substitute.For<ICalculationTrigger>())
            .OnLostFormulasAsync(documentId, lost, new HashSet<int> { Jan, Feb, Mar }, CancellationToken.None);

        Assert.Equal((s.Doc.DocumentId, 0, 1), (documentId, asked, counter.Count));
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private async Task<Scenario> FormulasOnlyAsync(int kind, int? offset)
    {
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: []);
        await BindAsync(s, 0);
        await AddFormulaAsync(s, s.Common, s.Doc.ColumnDefIds[2], (byte)kind, (short?)offset);
        return s;
    }

    /// <summary>The job ended without its result; it may never have run. The versions are read from the database: the months may stand on two.</summary>
    private static async Task LoseAsync(Scenario s, FormulaRecalculationRequest edit)
    {
        await using var db = s.Builder.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await new FailedFormulaJobMarks(db, Marks(db, s, DateTime.UtcNow, metadata: new MetadataCache(memory, db)))
            .OnNotDoneAsync("lost", JsonSerializer.Serialize(edit), CancellationToken.None);
    }

    private static async Task<List<int>> OutOfDateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var status = new DocumentCalcStatusStore(db);
        var months = new List<int>();
        foreach (var month in new[] { Jan, Feb, Mar })
        {
            if ((await status.StaleMonthsAsync(s.Doc.DocumentId, s.Doc.ProjectId, month, year: null, CancellationToken.None)).Count > 0)
            {
                months.Add(month);
            }
        }

        return months;
    }

    /// <summary>The job of an edit succeeds, under one setting of the recalculation after edits or none.</summary>
    /// <returns>The months it asked a recalculation for.</returns>
    private static async Task<List<int>> NextEditAsync(Scenario s, int row, string? key = null, string? value = null)
    {
        var asked = new List<int>();
        var trigger = Substitute.For<ICalculationTrigger>();
        trigger.RequestAfterEditAsync(Arg.Any<long>(), Arg.Do<PeriodKey>(p => asked.Add(p.Value)), Arg.Any<CancellationToken>())
            .Returns("job");
        var settings = new Dictionary<string, string?>();
        if (key is not null)
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        await using var db = s.Builder.CreateContext();
        await new FormulaRecalculationJob(
                FormulaRecalculationDocumentLockTests.Formulas(db, s.Doc, beforeWrite: null), db,
                editRecalculation: new EditAutoRecalculation(db, trigger, configuration),
                readerMonths: Marks(db, s, DateTime.UtcNow, metadata: await MetadataAsync(s)))
            .ExecuteAsync(
                new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[row], s.Common)]),
                Substitute.For<IJobProgress>(), CancellationToken.None);
        return asked;
    }
}

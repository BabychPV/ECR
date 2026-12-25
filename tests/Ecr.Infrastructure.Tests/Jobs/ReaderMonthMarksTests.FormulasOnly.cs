// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.FormulasOnly.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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
    /// The next edit of the month succeeds. Its job works out the rows of its own edit, so it is not enough that it covers the same month and
    /// table: the mark may go only when the number of the lost edit is worked out as well.
    /// </summary>
    /// <param name="row">Row of the next edit: 0 - the one of the lost edit, 1 - another.</param>
    [Theory]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_next_job_that_succeeds_works_out_what_was_lost_and_takes_the_mark_away(int row)
    {
        var s = await FormulasOnlyAsync(kind: 0, offset: null);
        await using (var db = s.Builder.CreateContext())
        {
            // The output is twice the input; both numbers are of before the edits.
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                 VALUES ({Jan}, {s.Doc.RowIds[0]}, {s.Common}, {s.Doc.TableDefId}, 30, 0, 0),
                        ({Jan}, {s.Doc.RowIds[0]}, {s.Doc.ColumnDefIds[2]}, {s.Doc.TableDefId}, 20, 1, 0),
                        ({Jan}, {s.Doc.RowIds[1]}, {s.Common}, {s.Doc.TableDefId}, 5, 0, 0),
                        ({Jan}, {s.Doc.RowIds[1]}, {s.Doc.ColumnDefIds[2]}, {s.Doc.TableDefId}, 10, 1, 0)
                 """);
        }

        await LoseAsync(s, new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.Common)]));
        var marked = await OutOfDateAsync(s);

        await using (var db = s.Builder.CreateContext())
        {
            await new FormulaRecalculationJob(
                    FormulaRecalculationDocumentLockTests.Formulas(db, s.Doc, beforeWrite: null), db,
                    readerMonths: Marks(db, s, DateTime.UtcNow, metadata: await MetadataAsync(s)))
                .ExecuteAsync(
                    new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[row], s.Common)]),
                    Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        // One comparison, so that a failure shows all three.
        Assert.Equal(
            "marked after the loss: 209601; lost number now: 60; marked at the end: ",
            $"marked after the loss: {string.Join(',', marked)}; lost number now: {await NumberAsync(s, s.Doc.RowIds[0]):0.##}; "
            + $"marked at the end: {string.Join(',', await OutOfDateAsync(s))}");
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private async Task<Scenario> FormulasOnlyAsync(int kind, int? offset)
    {
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: []);
        await BindAsync(s, 0);
        await AddFormulaAsync(s, s.Common, s.Doc.ColumnDefIds[2], (byte)kind, (short?)offset);
        return s;
    }

    /// <summary>The job ended without its result; it may never have run.</summary>
    private static async Task LoseAsync(Scenario s, FormulaRecalculationRequest edit)
    {
        await using var db = s.Builder.CreateContext();
        await new FailedFormulaJobMarks(db, Marks(db, s, DateTime.UtcNow, metadata: await MetadataAsync(s)))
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

    private static async Task<decimal?> NumberAsync(Scenario s, long rowId)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<decimal?>(
                $"""
                 SELECT ValueNumeric AS Value FROM doc.CellValue
                  WHERE PeriodKey = {Jan} AND TableRowId = {rowId} AND ColumnDefId = {s.Doc.ColumnDefIds[2]}
                 """)
            .SingleOrDefaultAsync();
    }
}

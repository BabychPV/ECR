// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.SheetCopies.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-common-column-freshness: the failed edit of a sheet with a copy. A mark belongs to the SHEET in a month, the original and its copies
/// together, as the results do: one run of the month calculates all of them, and "out of date" is asked by sheet.
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// The edit is on the original or on the copy; one of them is approved in March. In February only the copy has a table. Both months are
    /// marked once, another sheet of the document is not, and a run of February takes away only its own mark.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_failed_edit_of_a_sheet_with_a_copy_marks_the_sheet_and_no_other(bool editOfCopy, bool approvedIsCopy)
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        var (copyId, ofCopy) = await AddCopyAsync(s);
        var other = await AddOtherSheetAsync(s);
        await using (var db = s.Builder.CreateContext())
        {
            var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, Mar, approvedIsCopy ? copyId : null);
            state.Submit(userId: 5, RunAt);
            state.Approve(userId: 6, RunAt);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();

            // As the job was queued: the instance says which document it is.
            var edit = new FormulaRecalculationRequest(
                editOfCopy ? ofCopy : s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.MonthColumn)]);
            await new FailedFormulaJobMarks(db, Marks(db, s, metadata: await MetadataAsync(s)))
                .OnNotDoneAsync("copies", JsonSerializer.Serialize(edit), CancellationToken.None);
        }

        Assert.Equal(LaterMonths, await MarkedAsync(s));
        Assert.Equal([s.Doc.SheetDefId], await MarkedSheetsAsync(s));
        Assert.Equal((true, true), (await StaleAsync(s, Feb), await StaleAsync(s, Mar)));
        Assert.Equal((false, false), (await StaleAsync(other, Feb), await StaleAsync(other, Mar)));

        await CalculateAsync(s, Feb, EditAt.AddDays(1));
        Assert.Equal((false, true), (await StaleAsync(s, Feb), await StaleAsync(s, Mar)));
    }

    /// <summary>A copy with its own table in January and March; the table of February belongs to it alone.</summary>
    private async Task<(long CopyId, long OfJanuary)> AddCopyAsync(Scenario s)
    {
        var ids = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 2, CancellationToken.None);
        await using var db = s.Builder.CreateContext();
        var original = await db.DocumentSheets.SingleOrDefaultAsync(
            x => x.DocumentId == s.Doc.DocumentId && x.SheetDefId == s.Doc.SheetDefId && x.CopyOfId == null);
        if (original is null)
        {
            original = new DocumentSheet(s.Doc.DocumentId, s.Doc.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
        }

        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        db.TableInstances.Add(new TableInstance(new PeriodKey(Jan), ids, s.Doc.DocumentId, s.Doc.TableDefId, RunAt, copy.Id));
        db.TableInstances.Add(new TableInstance(new PeriodKey(Mar), ids + 1, s.Doc.DocumentId, s.Doc.TableDefId, RunAt, copy.Id));
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.TableInstance SET SheetCopyId = {copy.Id} WHERE PeriodKey = {Feb} AND DocumentId = {s.Doc.DocumentId} AND TableDefId = {s.Doc.TableDefId}"));
        return (copy.Id, ids);
    }

    /// <summary>Another sheet of the document with a methodology that does not read the edited column.</summary>
    private static async Task<Scenario> AddOtherSheetAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(
            s.Doc.TemplateVersionId, EcrCode.Create("OTHER"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Other" }), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var doc = await s.Builder.AddTableAsync(s.Doc with { SheetDefId = sheet.Id }, TableLayoutKind.MonthsInColumns, monthColumns: 0);
        var version = await AddMethodologyAsync(db);
        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[1], version.MethodologyId, "OUT", "{}"));
        await db.SaveChangesAsync();
        return s with { Doc = doc };
    }

    private static async Task<List<int>> MarkedSheetsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
                $"""
                 SELECT DISTINCT t.SheetDefId AS Value
                   FROM aud.RowChange AS rc
                   JOIN cfg.TableDef AS t ON t.Id = rc.TableDefId
                  WHERE rc.DocumentId = {s.Doc.DocumentId} AND rc.Origin = {CellChangeOrigins.ReadByOtherMonth}
                 """)
            .ToListAsync();
    }
}

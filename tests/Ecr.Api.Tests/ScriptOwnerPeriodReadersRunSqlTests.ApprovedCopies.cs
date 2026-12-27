// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.ApprovedCopies.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A sheet with two copies, each approved on its own. A copy reads its own pages of its sheet and the original nothing of a copy, so a change marks
/// only the approval that reads the page it was made on.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovedCopies = "sweep-B-1";

    /// <summary>What changes on a page after the approval.</summary>
    public enum PageChange
    {
        /// <summary>A typed value.</summary>
        Value,

        /// <summary>A row is deleted.</summary>
        Row,

        /// <summary>The number of a methodology.</summary>
        Number,
    }

    /// <summary>One of the three sheets is approved in March, and the page of February of one of them changes.</summary>
    /// <param name="change">What changes.</param>
    /// <param name="approved">0 - the original, 1 and 2 - its copies.</param>
    /// <param name="changed">The sheet whose page changes.</param>
    [Theory]
    [InlineData(PageChange.Value, 0, 0)]
    [InlineData(PageChange.Value, 0, 1)]
    [InlineData(PageChange.Value, 1, 0)]
    [InlineData(PageChange.Value, 1, 1)]
    [InlineData(PageChange.Value, 1, 2)]
    [InlineData(PageChange.Row, 0, 0)]
    [InlineData(PageChange.Row, 0, 1)]
    [InlineData(PageChange.Row, 1, 0)]
    [InlineData(PageChange.Row, 1, 1)]
    [InlineData(PageChange.Row, 1, 2)]
    [InlineData(PageChange.Number, 0, 0)]
    [InlineData(PageChange.Number, 0, 1)]
    [InlineData(PageChange.Number, 1, 0)]
    [InlineData(PageChange.Number, 1, 1)]
    [InlineData(PageChange.Number, 1, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task A_change_marks_only_the_sheet_that_reads_the_page(PageChange change, int approved, int changed)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        var pages = await SheetsAsync(world, 2, 3);
        await ApproveSheetAsync(world, 3, pages[approved]);
        Assert.Empty(await MarkedAsync(world));

        await ChangePageAsync(world, change, 2, pages, changed);

        int[] marked = approved == changed ? [Period(3)] : [];
        Assert.Equal(marked, await MarkedAsync(world));
    }

    /// <summary>The original and one copy are approved, the other copy is open: what is done on the open one is nobody's business.</summary>
    /// <param name="change">What changes.</param>
    [Theory]
    [InlineData(PageChange.Value)]
    [InlineData(PageChange.Row)]
    [InlineData(PageChange.Number)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task An_open_copy_marks_neither_the_original_nor_the_other_copy(PageChange change)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        var pages = await SheetsAsync(world, 2, 3);
        await ApproveSheetAsync(world, 3, pages[0]);
        await ApproveSheetAsync(world, 3, pages[1]);

        await ChangePageAsync(world, change, 2, pages, changed: 2);

        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>
    /// A year with its months in columns: the approval of the original says which rows are too new for ITS month. A copy has rows of its own, all of them
    /// newer than that approval, and its month is out of date when one of them changes.
    /// </summary>
    /// <param name="change">What changes.</param>
    [Theory]
    [InlineData(PageChange.Value)]
    [InlineData(PageChange.Row)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task A_row_of_a_copy_is_not_late_because_the_original_was_approved_before_it(PageChange change)
    {
        var world = await ArrangeAsync();
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 3);
        var pages = await SheetsAsync(world, 2, 3);
        await ApproveSheetAsync(world, 3, pages[1]);
        Assert.Empty(await MarkedAsync(world));

        await ChangePageAsync(world, change, 2, pages, changed: 1);

        Assert.Equal([Period(3)], await MarkedAsync(world));
    }

    /// <summary>Another sheet is read as its original, whoever reads it: a copy of it changes no number of the reader.</summary>
    /// <param name="change">What changes.</param>
    /// <param name="ofCopy">On the copy of the sheet that is read, not on the original.</param>
    [Theory]
    [InlineData(PageChange.Value, false)]
    [InlineData(PageChange.Value, true)]
    [InlineData(PageChange.Row, false)]
    [InlineData(PageChange.Row, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task A_copy_of_the_sheet_that_is_read_marks_nobody(PageChange change, bool ofCopy)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        await ApproveAsync(world, 2);
        var copy = await CopyOfAsync(world, source, 2);
        var row = ofCopy ? copy.Rows[2] : source.Rows[2];

        if (change == PageChange.Value)
        {
            await CellAsync(world, 2, source.ColumnDefId, "5", "7", minutes: 1, row);
        }
        else
        {
            await DeletedRowAsync(world, 2, row);
        }

        int[] marked = ofCopy ? [] : [Period(2)];
        Assert.Equal(marked, await MarkedAsync(world));
    }

    /// <summary>The pages of a sheet of the document by month.</summary>
    /// <param name="CopyId">Copy; <c>null</c> - the original.</param>
    /// <param name="Instances">Tables.</param>
    /// <param name="Rows">The row of each.</param>
    private sealed record SheetPages(long? CopyId, IReadOnlyDictionary<int, long> Instances, IReadOnlyDictionary<int, long> Rows);

    /// <summary>The original with its two copies, each with a page in the months.</summary>
    private static async Task<List<SheetPages>> SheetsAsync(World world, params int[] months)
    {
        await using var db = world.Builder.CreateContext();
        var original = await OriginalAsync(db, world, world.Doc.SheetDefId);
        return
        [
            new SheetPages(null, world.Instances, world.Rows),
            await AddCopyAsync(db, world, original, world.Doc.TableDefId, 2, months),
            await AddCopyAsync(db, world, original, world.Doc.TableDefId, 3, months),
        ];
    }

    private static async Task<SheetPages> CopyOfAsync(World world, OtherSheet sheet, params int[] months)
    {
        await using var db = world.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Code == sheet.TableCode).Select(t => t.Id).SingleAsync();
        return await AddCopyAsync(db, world, await OriginalAsync(db, world, sheet.SheetDefId), table, 2, months);
    }

    private static async Task<DocumentSheet> OriginalAsync(EcrDbContext db, World world, int sheetDefId)
    {
        var original = new DocumentSheet(world.Doc.DocumentId, sheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        return original;
    }

    private static async Task<SheetPages> AddCopyAsync(
        EcrDbContext db, World world, DocumentSheet original, int tableDefId, short ordinal, int[] months)
    {
        var copy = original.CreateCopy(ordinal);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var (instances, rows) = (new Dictionary<int, long>(), new Dictionary<int, long>());
        foreach (var month in months)
        {
            instances[month] = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            rows[month] = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(Key(month), instances[month], world.Doc.DocumentId, tableDefId, Now, copy.Id));
            db.TableRows.Add(new TableRow(Key(month), rows[month], instances[month], RowKey.Create("COPIED"), 1, Now));
        }

        await db.SaveChangesAsync();
        return new SheetPages(copy.Id, instances, rows);
    }

    private static async Task ApproveSheetAsync(World world, int month, SheetPages sheet)
    {
        await using var db = world.Builder.CreateContext();
        var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(month), sheet.CopyId);
        state.Submit(userId: 5, Now);
        state.Approve(userId: 6, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private static Task ChangePageAsync(World world, PageChange change, int month, List<SheetPages> pages, int changed)
        => change switch
        {
            PageChange.Value => JournalAsync(world, month, "10", "11", minutes: 1, pages[changed].Rows[month]),
            PageChange.Row => DeletedRowAsync(world, month, pages[changed].Rows[month]),
            _ => RecordNewNumbersAsync(world, month, [.. pages.Select(p => p.Instances[month])], pages[changed].Instances[month]),
        };

    /// <summary>The journal says that a row of the page was deleted, as the store writes it: with the table of the document it was in.</summary>
    private static async Task DeletedRowAsync(World world, int month, long row)
    {
        var (at, period, deleted) = (Now.AddMinutes(1), Period(month), (byte)RowChangeAction.Deleted);
        await using var db = world.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             SELECT {at}, i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, r.Id, r.RowKey, {deleted}, 7, N'UserEdit'
               FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              WHERE r.PeriodKey = {period} AND r.Id = {row}
             """));
    }

    /// <summary>The month is calculated again, and the number of one page becomes 20 instead of 10; the run writes down what it changes.</summary>
    private static async Task RecordNewNumbersAsync(World world, int month, long[] instances, long changed)
    {
        var (period, documentId) = (Period(month), world.Doc.DocumentId);
        await using var db = world.Builder.CreateContext();
        var binding = await db.CalculationBindings.AsNoTracking().SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
        var version = await db.MethodologyVersions.Where(v => v.MethodologyId == binding.MethodologyId).Select(v => v.Id).SingleAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await RunOfAsync(Now.AddMinutes(-10), current: true, _ => 10m);
        var run = await RunOfAsync(Now.AddMinutes(1), current: false, i => i == changed ? 20m : 10m);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await MonthNumbers.WriteAsync(
            db, Now.AddMinutes(2), documentId, world.Doc.TemplateVersionId, period, run, userId: null,
            [new MonthNumbers.ResultColumn(world.Doc.TableDefId, binding.ColumnDefId, binding.MethodologyId, "M02")], [], CancellationToken.None);
        await transaction.CommitAsync();
        Assert.Equal(1, await NumbersRecordedAsync(world));

        async Task<long> RunOfAsync(DateTime startedAt, bool current, Func<long, decimal> valueOf)
        {
            var started = new CalculationRun(world.Doc.ProjectId, period, triggeredByUserId: null, startedAt, documentId);
            started.Complete("Succeeded", startedAt.AddSeconds(1), profileJson: null, errorMessage: null);
            if (current)
            {
                started.MakeCurrent();
            }

            db.CalculationRuns.Add(started);
            await db.SaveChangesAsync();
            foreach (var instance in instances)
            {
                var value = valueOf(instance);
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT calc.CalculationResult
                         (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                     VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {started.Id}, {version}, {period}, {documentId}, N'r', N'M02', {value}, {unit}, {instance})
                     """);
            }

            return started.Id;
        }
    }
}

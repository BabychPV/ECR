// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.ApprovedCopies.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A sheet with two copies, each approved on its own. A methodology calculates the tables of the original and none of a copy
/// (<c>RecalculationJobSheetScopeResultsTests.An_approved_copy_has_no_results_of_a_methodology</c>): what one reads marks the original only, and never for a
/// change on the page of a copy. A copy has the formulas of the template, and is marked by what they read.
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

        /// <summary>The number of a methodology, on the original: a copy has none.</summary>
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
    [InlineData(PageChange.Number, 1, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task What_a_methodology_reads_marks_the_original_only(PageChange change, int approved, int changed)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        var pages = await SheetsAsync(world, 2, 3);
        await ApproveSheetAsync(world, 3, pages[approved]);
        Assert.Empty(await MarkedAsync(world));

        await ChangePageAsync(world, change, 2, pages, changed);

        int[] marked = (approved, changed) == (0, 0) ? [Period(3)] : [];
        Assert.Equal(marked, await MarkedAsync(world));
    }

    /// <summary>The original and one copy are approved, the other copy is open: what is done on the open one is nobody's business.</summary>
    /// <param name="change">What changes.</param>
    [Theory]
    [InlineData(PageChange.Value)]
    [InlineData(PageChange.Row)]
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
    /// newer than that approval, and its month is out of date when one of them changes that a formula of the copy reads.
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
        var world = await ArrangeWithoutMethodologyAsync(TemplateLayout.YearWithMonthColumns);
        await AddFormulaAsync(world, "FREAD", month: 3, MonthsBack, -1, world.InputColumns[2]);
        await ApproveWithMarkAsync(world, world.Doc.SheetDefId, 3);
        var pages = await SheetsAsync(world, 2, 3);
        await ApproveSheetAsync(world, 3, pages[1]);
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await ChangePageAsync(world, change, 2, pages, changed: 1);

        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// The number of February changes and comes back, calculated by the real run, in a document whose sheet has copies. The approved March of the original is
    /// marked and the mark goes. An approved copy holds no number made of it and is never marked, with a page of its own in February or without.
    /// </summary>
    /// <param name="ownPage">The copies have a page in February.</param>
    /// <param name="original">March of the original is approved too.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task A_number_that_changes_and_comes_back_marks_no_approved_copy(bool ownPage, bool original)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await CalculateYearAsync(world);
        int[] months = ownPage ? [2, 3] : [3];
        var pages = await SheetsAsync(world, months);
        await ApproveSheetAsync(world, 3, pages[1]);
        if (original)
        {
            await ApproveAsync(world, 3);
        }

        await SetInputAsync(world, month: 2, 30m);
        await JournalAsync(world, month: 2, "10", "30", minutes: 1);
        await PressFebruaryAsync(world);
        int[] marked = original ? [Period(3)] : [];
        Assert.Equal(marked, await MarkedAsync(world));

        await SetInputAsync(world, month: 2, 10m);
        await JournalAsync(world, month: 2, "30", "10", minutes: 11);
        await RunMonthAsync(world, 2, minutes: 20);
        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
        Assert.Empty(await MarkedAsync(world));

        // One record for the column of the month, whatever copies there are: a second kind of record would never be compared with the first.
        await using var db = world.Builder.CreateContext();
        var head = MonthNumbers.Head(world.Doc.DocumentId);
        var records = await db.Database
            .SqlQuery<string>(
                $"SELECT CorrelationId AS Value FROM aud.StructureChange WHERE Operation = {MonthNumbers.Operation} AND CorrelationId LIKE {head} + N'%'")
            .ToListAsync();
        Assert.All(records, r => Assert.Equal(2, r[head.Length..].Split(':').Length));
        long?[] ofCopies = [.. pages.Skip(1).SelectMany(p => p.Instances.Values)];
        Assert.False(await db.CalculationResults.AnyAsync(r => r.DocumentId == world.Doc.DocumentId && ofCopies.Contains(r.TableInstanceId)));
        if (original)
        {
            Assert.Equal((2, 1), (records.Count, records.Distinct().Count()));
        }
    }

    /// <summary>
    /// The methodology of the sheet adds up the numbers of another sheet, and these become other ones. The original is calculated again; its approved copy has
    /// no number made of them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task A_number_of_another_sheet_marks_no_approved_copy()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.PerMonthCopies);
        var (other, source) = await OtherSheetInFebruaryAsync(world, reader: "Sum(Src.Q[period.Month])", dependent: true);
        var pages = await SheetsAsync(world, 2);
        await ApproveSheetAsync(world, 2, pages[1]);

        await PublishVersionAsync(world, source, "Q02", $"rows from {other.Code};\noutput Q02: kg = row.V[period.Month] * 6;");
        await RunMonthAsync(world, 2, minutes: 10);

        Assert.Equal("Z|60", await ReaderValueAsync(world, 2));
        Assert.Empty(await MarkedAsync(world));
    }

    /// <summary>
    /// A formula of the sheet reads a cell of another sheet, which changes in the same month. The approved copy keeps its number and says that it would be
    /// another one today; the original and the open copy get the new number. The document has methodologies, so a recalculation writes formulas and
    /// results in one transaction: the approved copy must not refuse it for the other two.
    /// </summary>
    /// <param name="edit">The job of the edit; otherwise the recalculation of the month.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task A_formula_that_reads_a_changed_sheet_of_the_same_month_marks_the_approved_copy(bool edit)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        await SetInputAsync(world, month: 2, 10m);
        var source = await AddSheetAsync(world);
        var pages = await SheetsAsync(world, 2);
        var column = await AddFormulaOfOtherSheetAsync(world, source);
        await SetSourceAsync(world, source, 5m);
        await RunMonthAsync(world, 2, minutes: 1);
        Assert.Equal("M02|20", await ReaderValueAsync(world, 2, "M02"));
        await AssertNumbersAsync(world, [15m, 15m, 15m], await NumbersAsync());
        await ApproveSheetAsync(world, 2, pages[1]);

        await SetSourceAsync(world, source, 7m);
        await JournalOtherAsync(world, source, 2, "5", "7", minutes: 5);
        if (edit)
        {
            await using var harness = new Harness(sql.ConnectionString, Now.AddMinutes(10));
            await harness.RefreshRegistryAsync();
            var request = new FormulaRecalculationRequest(
                await SourceInstanceAsync(), Period(2), [new DirtyCell(source.Rows[2], source.ColumnDefId)], world.Doc.DocumentId);
            await harness.UseAsync(async services =>
            {
                await services.GetRequiredService<IFormulaRecalculationJob>()
                    .ExecuteAsync(request, new Said(harness.Messages), CancellationToken.None);
                return true;
            });
        }
        else
        {
            await RunMonthAsync(world, 2, minutes: 10);
        }

        await AssertNumbersAsync(world, [21m, 15m, 21m], await NumbersAsync());
        await using var db = world.Builder.CreateContext();
        var marks = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == world.Doc.DocumentId).ToListAsync();
        var mark = Assert.Single(marks);
        Assert.Equal(
            (FormulaError.ApprovedCode, pages[1].CopyId, pages[1].Rows[2], column), (mark.ErrorCode, mark.SheetCopyId, mark.TableRowId, mark.ColumnDefId));

        async Task<long> SourceInstanceAsync()
        {
            await using var context = world.Builder.CreateContext();
            var (period, row) = (Period(2), source.Rows[2]);
            return await context.TableRows.Where(r => r.PeriodKeyValue == period && r.Id == row).Select(r => r.TableInstanceId).SingleAsync();
        }

        async Task<List<decimal?>> NumbersAsync()
        {
            await using var context = world.Builder.CreateContext();
            var period = Period(2);
            var stored = await context.CellValues.AsNoTracking().Where(c => c.PeriodKeyValue == period && c.ColumnDefId == column)
                .ToDictionaryAsync(c => c.TableRowId, c => c.ValueNumeric);
            return [.. pages.Select(p => stored.GetValueOrDefault(p.Rows[2]))];
        }
    }

    /// <summary>
    /// The run of the year reads that February of the copy is approved, and before it writes February the copy is returned to work. February gets its new
    /// number, and March of the same copy, which reads it, is made of that number and not of the old one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task A_copy_returned_during_the_run_gives_its_new_number_to_its_next_month()
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        await SetInputAsync(world, month: 2, 10m);
        var source = await AddSheetAsync(world);
        var pages = await SheetsAsync(world, 2, 3);
        var column = await AddFormulaOfOtherSheetAsync(world, source);
        var next = await AddNumberAsync(world, "FNEXT", month: null, "[Period:-1].[FOTHER] * 2", []);
        await using (var db = world.Builder.CreateContext())
        {
            var formula = await db.FormulaDefs.Where(f => f.ColumnDefId == next).Select(f => f.Id).SingleAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula, MonthsBack, world.Doc.TableDefId, rowKey: null, column, filterJson: null, periodOffset: -1, sortOrder: 0));
            await db.SaveChangesAsync();
        }

        await SetSourceAsync(world, source, 5m);
        await using (var first = new Harness(sql.ConnectionString, Now.AddMinutes(1)))
        {
            await first.RefreshRegistryAsync();
            await first.RunAsync(world, periodKey: null);
        }

        await AssertNumbersAsync(world, [15m, 30m], await NumbersAsync());
        await ApproveSheetAsync(world, 2, pages[1]);
        await SetSourceAsync(world, source, 7m);
        await JournalOtherAsync(world, source, 2, "5", "7", minutes: 5);

        var step = new CrossSheetFormulaRecalculationTests.SheetLockStep(world.Doc.SheetDefId, pages[1].CopyId);
        step.Arm(async () =>
        {
            await using var db = world.Builder.CreateContext();
            var (copyId, period) = (pages[1].CopyId, Period(2));
            var state = await db.ApprovalStates.SingleAsync(
                a => a.DocumentId == world.Doc.DocumentId && a.PeriodKey == period && a.SheetCopyId == copyId);
            state.Reopen(6, "correction", Now.AddMinutes(10));
            await db.SaveChangesAsync();
        });
        await using (var harness = new Harness(
            sql.ConnectionString, Now.AddMinutes(10),
            replace: services => CrossSheetFormulaRecalculationTests.StepAtSheetLock.Register(services, step)))
        {
            await harness.RefreshRegistryAsync();
            await harness.RunAsync(world, periodKey: null);
        }

        Assert.True(step.Fired, "The copy was not returned during the run.");
        await AssertNumbersAsync(world, [21m, 42m], await NumbersAsync());

        async Task<decimal?[]> NumbersAsync()
            => [await NumberAsync(2, column), await NumberAsync(3, next)]; // February and March.

        async Task<decimal?> NumberAsync(int month, int ofColumn)
        {
            await using var db = world.Builder.CreateContext();
            var (period, row) = (Period(month), pages[1].Rows[month]);
            return await db.CellValues.Where(c => c.PeriodKeyValue == period && c.TableRowId == row && c.ColumnDefId == ofColumn)
                .Select(c => c.ValueNumeric).SingleOrDefaultAsync();
        }
    }

    /// <summary>F268: the list before a move follows the same rule. The move changes a value of another sheet that a methodology of this one reads.</summary>
    /// <param name="approved">0 - the original, 1 - a copy.</param>
    /// <param name="named">Whether March is in the list.</param>
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCopies)]
    public async Task The_list_before_a_move_names_no_copy_for_what_a_methodology_reads(int approved, bool named)
    {
        var world = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        var source = await AddSheetAsync(world);
        await ReadOtherSheetAsync(world, source);
        var pages = await SheetsAsync(world, 2, 3);
        await ApproveSheetAsync(world, 3, pages[approved]);
        await using var db = world.Builder.CreateContext();
        await OriginalAsync(db, world, source.SheetDefId);
        var version = world.Doc.TemplateVersionId;
        var sheets = await db.SheetDefs.Where(s => s.TemplateVersionId == version).Select(s => s.Id).ToListAsync();
        var move = new ApprovedMarkQuestion(
            world.Doc.ProjectId, version, version, [Period(1), Period(2), Period(3)], Period(1), [], [], sheets.ToDictionary(s => s),
            new Dictionary<int, int>())
        {
            TemplateId = await db.TemplateVersions.Where(v => v.Id == version).Select(v => v.TemplateId).SingleAsync(),
            Calculated = [new MovedCells(source.ColumnDefId, null)],
        };

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var marked = await ApprovedReadsMark.PlannedAsync(
            db, move, await ApprovedReadsMark.ApprovedOfProjectAsync(db, move.ProjectId, CancellationToken.None), MonthColumnCodes.Default,
            new MetadataCache(memory, db), router: null, CancellationToken.None);

        int[] expected = named ? [Period(3)] : [];
        Assert.Equal(expected, marked.Select(m => m.PeriodKey));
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

    /// <summary>The numbers of formulas. When they are other ones, the message says what the runs ended with and which formulas failed, and with what.</summary>
    private static async Task AssertNumbersAsync(World world, decimal?[] expected, IReadOnlyCollection<decimal?> actual)
    {
        if (actual.SequenceEqual(expected))
        {
            return;
        }

        await using var db = world.Builder.CreateContext();
        var documentId = world.Doc.DocumentId;
        var runs = await db.CalculationRuns.AsNoTracking().Where(r => r.DocumentId == documentId).OrderBy(r => r.Id).ToListAsync();
        var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == documentId).ToListAsync();
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == world.Doc.TableDefId).ToDictionaryAsync(c => c.Id, c => c.Code);
        var said = new List<string> { $"Expected: {Listed(expected)}. Actual: {Listed(actual)}." };
        said.AddRange(runs.Select(r => $"Run {r.Id} of {r.PeriodKey}: {r.Status} {r.ErrorMessage}"));
        said.AddRange(errors.Select(e =>
            $"Formula {columns.GetValueOrDefault(e.ColumnDefId)} in {e.PeriodKey}, row {e.TableRowId}, copy {e.SheetCopyId}: {e.Kind} {e.ErrorCode} {e.InputsJson}"));
        Assert.Fail(string.Join(Environment.NewLine, said));

        static string Listed(IEnumerable<decimal?> numbers) => string.Join(", ", numbers.Select(n => n?.ToString(CultureInfo.InvariantCulture) ?? "none"));
    }

    /// <summary>A formula of the first sheet, for each of its rows: three times the cell of <paramref name="source"/> in the same month.</summary>
    /// <remarks>
    /// A formula may name a row of the template only (<c>ReferenceResolver</c>), and <see cref="AddSheetAsync"/> makes its row in the document alone: a
    /// methodology asks for no more. Without the row in the template the formula is <c>#REF</c>, and nothing is written.
    /// </remarks>
    private static async Task<int> AddFormulaOfOtherSheetAsync(World world, OtherSheet source)
    {
        await using var db = world.Builder.CreateContext();
        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Code == source.TableCode);
        var sheet = await db.SheetDefs.Where(s => s.Id == source.SheetDefId).Select(s => s.Code).SingleAsync();
        var (period, row) = (Period(2), source.Rows[2]);
        var rowKey = await db.TableRows.Where(r => r.PeriodKeyValue == period && r.Id == row).Select(r => r.RowKeyValue).SingleAsync();
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create(rowKey), 1, Name("row"), RowKind.Item));
        await db.SaveChangesAsync();
        return await AddNumberAsync(
            world, "FOTHER", month: null, $"[{sheet}].[{table.Code}].[{rowKey}].[{source.ColumnCode}] * 3", [source.ColumnDefId], from: table.Id);
    }

    /// <summary>The cell of <paramref name="source"/> in February.</summary>
    private static async Task SetSourceAsync(World world, OtherSheet source, decimal value)
    {
        await using var db = world.Builder.CreateContext();
        var (period, row) = (Period(2), source.Rows[2]);
        await db.CellValues.Where(c => c.PeriodKeyValue == period && c.TableRowId == row).ExecuteDeleteAsync();
        var table = await db.TableDefs.Where(t => t.Code == source.TableCode).Select(t => t.Id).SingleAsync();
        db.CellValues.Add(new CellValue(
            new CellAddress(Key(2), row, source.ColumnDefId), table, new CellValueData { ValueNumeric = value }));
        await db.SaveChangesAsync();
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
            _ => RecordNewNumbersAsync(world, month),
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

    /// <summary>The month is calculated again, and its number becomes 20 instead of 10; the run writes down what it changes.</summary>
    private static async Task RecordNewNumbersAsync(World world, int month)
    {
        var (period, documentId, instance) = (Period(month), world.Doc.DocumentId, world.Instances[month]);
        await using var db = world.Builder.CreateContext();
        var binding = await db.CalculationBindings.AsNoTracking().SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
        var version = await db.MethodologyVersions.Where(v => v.MethodologyId == binding.MethodologyId).Select(v => v.Id).SingleAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await RunOfAsync(Now.AddMinutes(-10), current: true, 10m);
        var run = await RunOfAsync(Now.AddMinutes(1), current: false, 20m);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await MonthNumbers.WriteAsync(
            db, Now.AddMinutes(2), documentId, world.Doc.TemplateVersionId, period, run, userId: null,
            [new MonthNumbers.ResultColumn(world.Doc.TableDefId, binding.ColumnDefId, binding.MethodologyId, "M02")], [], CancellationToken.None);
        await transaction.CommitAsync();
        Assert.Equal(1, await NumbersRecordedAsync(world));

        async Task<long> RunOfAsync(DateTime startedAt, bool current, decimal value)
        {
            var started = new CalculationRun(world.Doc.ProjectId, period, triggeredByUserId: null, startedAt, documentId);
            started.Complete("Succeeded", startedAt.AddSeconds(1), profileJson: null, errorMessage: null);
            if (current)
            {
                started.MakeCurrent();
            }

            db.CalculationRuns.Add(started);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT calc.CalculationResult
                     (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                 VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {started.Id}, {version}, {period}, {documentId}, N'r', N'M02', {value}, {unit}, {instance})
                 """);
            return started.Id;
        }
    }
}

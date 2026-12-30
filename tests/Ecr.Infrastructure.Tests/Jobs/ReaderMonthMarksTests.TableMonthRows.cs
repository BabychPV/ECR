// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.TableMonthRows.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A script that counts the rows of a table it reads by name depends on every new row, but on an edit of a row it had only by the columns it names. In each
/// case the marks and the months that are calculated again are the same.
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>January changes in a row that every month was calculated with. Mutation: "not known" stands for any month again - the first seven are red.</summary>
    /// <param name="expression">The script; the changed column is <c>QTY</c> of January.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Count(T)", new int[0])]
    [InlineData("Count(T where T.QTY[period.Month] > 0)", new int[0])]
    [InlineData("Sum(T.QTY[period.Month] / T.QTY[period.Month])", new int[0])]
    [InlineData("Sum(T.QTY[period.Month] where T.QTY[period.Month] / T.OTHER > 1)", new int[0])]
    [InlineData("Sum(T.QTY[period.Month] == 1 ? 1 : 2)", new int[0])]
    [InlineData("Sum(T.Duration)", new int[0])]
    [InlineData("Sum(T.QTY[period.Month - 1] / T.QTY[period.Month])", new[] { Feb })]
    [InlineData("Count(T) + Sum(T.QTY[1])", new[] { Feb, Mar })]
    [InlineData("Count(T where T.QTY[1] > 0)", new[] { Feb, Mar })]
    public async Task An_edit_of_a_row_counts_only_for_the_months_the_script_names(string expression, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, s.Doc.RowIds[0]));
    }

    /// <summary>
    /// The value is typed into a new row. Mutation: a new row that is taken for an old one - the two whole tables are red; every row taken for a new one -
    /// the test above is.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Count(T)", new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month] / T.QTY[period.Month])", new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[2])", new int[0])]
    [InlineData("Sum(T.QTY[period.Month])", new int[0])]
    public async Task A_new_row_counts_for_every_month_that_counts_rows(string expression, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        var row = await AddRowAsync(s, "ADDED", EditAt);

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, row));
    }

    /// <summary>
    /// A month calculated after the row was added has counted it. Mutation: the moment of the run not asked - red. February is calculated before it, March
    /// after it.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_row_the_month_was_calculated_with_is_not_new()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        var row = await AddRowAsync(s, "ADDED", RunAt.AddHours(1));
        await CalculateAsync(s, Mar, RunAt.AddHours(2));

        Assert.Equal(SameMonths([Feb]), await JanuaryChangesAsync(s, row));
    }

    /// <summary>A row was added, but the value is typed into another one: the marks know the row. Mutation: the rows not told to the question - red.</summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_new_row_beside_the_edited_one_marks_nothing()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        await AddRowAsync(s, "ADDED", EditAt);

        Assert.Equal(string.Empty, (await JanuaryChangesAsync(s, s.Doc.RowIds[0])).Marked);
    }

    /// <summary>
    /// A new row has the defaults of the columns nobody typed into, also those of the columns of other months, and nothing is written about them.
    /// Mutation: <c>AddMonth</c> without the defaults - the cases with a month are red.
    /// </summary>
    /// <param name="expression">The script: <c>DEF</c> of February has a default, and so does the common column <c>OTHER</c>.</param>
    /// <param name="added">The value is typed into a new row.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.DEF[2])", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.DEF[period.Month])", true, new[] { Feb })]
    [InlineData("Sum(T.DEF_M02)", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.OTHER)", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.DEF[3])", true, new int[0])]
    [InlineData("Sum(T.DEF[2])", false, new int[0])]
    [InlineData("Sum(T.OTHER)", false, new int[0])]
    public async Task The_defaults_of_a_new_row_count(string expression, bool added, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        await using (var db = s.Builder.CreateContext())
        {
            var column = new ColumnDef(
                s.Doc.TableDefId, EcrCode.Create("DEF_M02"), new LocalizedText(new Dictionary<string, string> { ["en"] = "d" }), 42, CellDataType.Decimal);
            column.SetMonth(true, 2);
            column.SetPresentation("5", displayFormat: null, styleId: null);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            await db.ColumnDefs.Where(c => c.Id == s.Doc.ColumnDefIds[0]).ExecuteUpdateAsync(x => x.SetProperty(c => c.DefaultValue, "5"));
        }

        var row = added ? await AddRowAsync(s, "ADDED", EditAt) : s.Doc.RowIds[0];

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, row));
    }

    /// <summary>A month never calculated has no number that could be old: it gets no mark, and an edit still has it calculated for a script that counts rows.</summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_month_never_calculated_is_calculated_and_not_marked()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn, calculated: [Jan, Mar]);
        await ReadTableByNameAsync(s, "Count(T)");

        Assert.Equal((string.Empty, $"{Feb}"), await JanuaryChangesAsync(s, s.Doc.RowIds[0]));
    }

    /// <summary>
    /// March is approved, and takes January from the table by its name. A row it has marks it; a row added after the approval is no part of it.
    /// Mutation: <c>MarkByTablesAsync</c> without the rows - the added one is red.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="later">The row was added after the approval.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", false)]
    [InlineData("Sum(T.QTY[1])", true)]
    [InlineData("Count(T)", true)]
    public async Task An_approved_month_is_marked_only_for_a_row_it_has(string expression, bool later)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        await ApproveAsync(s, Mar);
        await using (var db = s.Builder.CreateContext())
        {
            var mark = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE wf.ApprovalState SET ApprovedRowMark = {mark} WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Mar}");
        }

        var row = later ? await AddRowAsync(s, "ADDED", EditAt) : s.Doc.RowIds[0];

        Assert.Equal(string.Join(',', later ? [Feb] : LaterMonths), (await JanuaryChangesAsync(s, row)).Marked);
    }

    /// <summary>
    /// The library a script imports reads the table, or a library of that library does. Mutation: <c>OfTablesIn</c> that asks the version alone - the cases
    /// with months are red.
    /// </summary>
    /// <param name="value">The value of the library.</param>
    /// <param name="through">Another library stands between it and the script.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", false, new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[1])", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month - 1])", true, new[] { Feb })]
    [InlineData("Sum(T.QTY[period.Month])", false, new int[0])]
    [InlineData("Sum(T.QTY[period.Month])", true, new int[0])]
    [InlineData("Count(T)", false, new int[0])]
    [InlineData("Count(T)", true, new int[0])]
    public async Task A_library_that_reads_the_table_counts_as_the_script(string value, bool through, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByLibraryAsync(s, value, through);

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, s.Doc.RowIds[0]));
    }

    /// <summary>
    /// March stands on the next version of the template, January and February on the old one: the ids of the table and of its columns differ, the script names
    /// both by their codes. The row was added under the old version.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="added">The value is typed into a new row.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", false, new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month - 2])", false, new[] { Mar })]
    [InlineData("Count(T)", false, new int[0])]
    [InlineData("Count(T)", true, new[] { Feb, Mar })]
    public async Task A_month_on_another_version_of_the_template_is_asked_too(string expression, bool added, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        await MoveAsync(s, Mar);
        var row = added ? await AddRowAsync(s, "ADDED", EditAt) : s.Doc.RowIds[0];

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, row));
    }

    /// <summary>
    /// Whoever approves February is told that January was changed and by whom, if the script takes it from the table; an edit the script does not take is not
    /// named, only the mark is. Mutation: <c>ChangedInputStore.IsRead</c> without the months of tables - the cases with a name are red.
    /// </summary>
    /// <param name="expression">The script.</param>
    /// <param name="added">The value is typed into a new row.</param>
    /// <param name="named">January is named.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Sum(T.QTY[1])", false, true)]
    [InlineData("Sum(T.QTY[period.Month - 1])", false, true)]
    [InlineData("Sum(T.QTY[period.Month])", false, false)]
    [InlineData("Count(T)", false, false)]
    [InlineData("Count(T)", true, true)]
    public async Task The_reason_names_the_month_that_was_taken_from_the_table(string expression, bool added, bool named)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        if (added)
        {
            await AddRowAsync(s, "ADDED", EditAt);
        }

        await EditAsync(s, s.MonthColumn);
        await using var db = s.Builder.CreateContext();
        await OutOfDateMarks.MarkAsync(
            db, new TestClock(EditAt.AddMinutes(1)), s.Doc.ProjectId, [new OutOfDateMarks.SheetMonth(s.Doc.DocumentId, Feb, s.Doc.SheetDefId)],
            CellChangeOrigins.ReadByOtherMonth, CancellationToken.None);
        await db.SaveChangesAsync();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var snapshot = await new MetadataCache(memory, db).GetAsync(s.Doc.TemplateVersionId, CancellationToken.None);
        var methodologyId = await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId).Select(b => b.MethodologyId).SingleAsync();

        var changed = await new ChangedInputStore(db)
            .LastBySheetAsync(s.Doc.DocumentId, Feb, RunAt, tableDefIds: null, [methodologyId], snapshot, CancellationToken.None);

        Assert.Equal(named ? (Jan, 1) : ((int?)null, (int?)null), Assert.Single(changed.Select(c => (c.PeriodKey, c.ByUserId))));
    }

    /// <summary>
    /// A row is deleted: whoever counted the rows counts one less. Of an edited row the script says which columns it takes, of a deleted one it lost all.
    /// Mutation: only added rows are looked for - the first two cases are red; a row that is not found taken for one the month had - the third is.
    /// </summary>
    /// <param name="expression">The script; the deleted row had a value of January.</param>
    /// <param name="forGood">The row is not in the table any more, as after the events of a source are read again; otherwise it is only marked.</param>
    /// <param name="expected">The later months that are out of date.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("Count(T)", false, new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month] / T.QTY[period.Month])", false, new[] { Feb, Mar })]
    [InlineData("Count(T)", true, new[] { Feb, Mar })]
    [InlineData("Sum(T.QTY[period.Month - 1])", false, new[] { Feb })]
    [InlineData("Sum(T.QTY[period.Month])", false, new int[0])]
    public async Task A_deleted_row_counts_for_every_month_that_counts_rows(string expression, bool forGood, int[] expected)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, expression);
        var row = s.Doc.RowIds[0];
        await DeleteRowAsync(s, row, EditAt, forGood);

        Assert.Equal(SameMonths(expected), await JanuaryChangesAsync(s, row));
    }

    /// <summary>A month calculated after the row was deleted has not counted it. February is calculated before it, March after it.</summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_row_deleted_before_the_month_was_calculated_changes_nothing()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        await DeleteRowAsync(s, s.Doc.RowIds[0], RunAt.AddHours(1), forGood: false);
        await CalculateAsync(s, Mar, RunAt.AddHours(2));

        Assert.Equal(SameMonths([Feb]), await JanuaryChangesAsync(s, s.Doc.RowIds[0]));
    }

    /// <summary>
    /// The results of March were carried over: its run started after the row was added, but its numbers are as of a moment before. Mutation: the start of the
    /// run asked, not the moment of its inputs - red.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_row_added_after_the_inputs_of_a_carried_over_result_is_new()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        var row = await AddRowAsync(s, "ADDED", RunAt.AddHours(1));
        await CalculateAsync(s, Feb, RunAt.AddHours(2));
        await CalculateAsync(s, Mar, RunAt.AddHours(2));
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET InputsAsOfUtc = {RunAt} WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Mar} AND Status = N'Current'");
        }

        Assert.Equal(SameMonths([Mar]), await JanuaryChangesAsync(s, row));
    }

    /// <summary>
    /// The writer does not say which rows it wrote, or says one that is not there: any row added since may be the one. If none was added, nothing is new.
    /// Mutation: a row that is not found taken for one the month had - the case with it is red; "not known" that marks always - the cases without a new row.
    /// </summary>
    /// <param name="said">The writer says a row, but the table does not have it.</param>
    /// <param name="added">A row was added after the months were calculated.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task A_change_of_rows_that_are_not_known_counts_if_any_row_is_new(bool said, bool added)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        if (added)
        {
            await AddRowAsync(s, "ADDED", EditAt);
        }

        Assert.Equal(SameMonths(added ? LaterMonths : []), await JanuaryChangesAsync(s, said ? long.MaxValue : null));
    }

    /// <summary>
    /// The row was added under a version of the template that called the table by another name; the document moved on, and the script names the table as it is
    /// called now. Mutation: the table of the journal compared by its own code alone - red.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_row_added_before_the_table_was_renamed_is_new_too()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await using (var db = s.Builder.CreateContext())
        {
            var renamed = $"NEW{Guid.NewGuid():N}"[..20].ToUpperInvariant();
            var (table, columns) = await MoveAsync(s, Jan, Feb, Mar);
            await db.TableDefs.Where(t => t.Id == table).ExecuteUpdateAsync(x => x.SetProperty(t => t.Code, renamed));
            var row = await AddRowAsync(s, "ADDED", EditAt); // The journal names the table of the version that was left.
            s = s with { Doc = s.Doc with { TableDefId = table }, MonthColumn = columns[s.MonthColumn] };
            await ReadTableByNameAsync(s with { Doc = s.Doc with { ColumnDefIds = [.. s.Doc.ColumnDefIds.Select(c => columns[c])] }, Common = columns[s.Common] }, "Count(T)");

            Assert.Equal(SameMonths(LaterMonths), await JanuaryChangesAsync(s, row, await VersionOfAsync(db, table)));
        }

        static Task<int> VersionOfAsync(EcrDbContext db, int table)
            => db.TableDefs.Where(t => t.Id == table).Join(db.SheetDefs, t => t.SheetDefId, x => x.Id, (_, x) => x.TemplateVersionId).SingleAsync();
    }

    /// <summary>
    /// The same, but the table of an entry is gone, as with a removed copy of the sheet: another entry of the table says what it is called today, and if none
    /// does, the row counts. Mutation: a table nobody knows taken for another one - the third case is red. One entry a month would do here, because the only
    /// name is missing then and the row counts; why two are read is shown by
    /// <see cref="A_row_added_before_the_table_was_renamed_is_new_though_a_removed_copy_wrote_last_and_another_month_kept_the_name"/>.
    /// </summary>
    /// <param name="newest">The table of the newest entry is gone.</param>
    /// <param name="oldest">The table of the oldest entry is gone.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_row_added_before_the_table_was_renamed_is_new_though_the_table_of_another_entry_is_gone(bool newest, bool oldest)
    {
        const long Gone = long.MaxValue;
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await using var db = s.Builder.CreateContext();
        var renamed = $"NEW{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var (table, columns) = await MoveAsync(s, Jan, Feb, Mar);
        await db.TableDefs.Where(t => t.Id == table).ExecuteUpdateAsync(x => x.SetProperty(t => t.Code, renamed));
        await AddEntryAsync(s.Doc.DocumentId, oldest ? Gone : s.Doc.TableInstanceId, s.Doc.TableDefId, "OLDEST", EditAt.AddMinutes(-2));
        var row = await AddRowAsync(s, "ADDED", EditAt.AddMinutes(-1));
        await AddEntryAsync(s.Doc.DocumentId, newest ? Gone : s.Doc.TableInstanceId, s.Doc.TableDefId, "NEWEST", EditAt);
        s = s with { Doc = s.Doc with { TableDefId = table }, MonthColumn = columns[s.MonthColumn] };
        await ReadTableByNameAsync(s with { Doc = s.Doc with { ColumnDefIds = [.. s.Doc.ColumnDefIds.Select(c => columns[c])] }, Common = columns[s.Common] }, "Count(T)");
        var version = await db.TableDefs.Where(t => t.Id == table).Join(db.SheetDefs, t => t.SheetDefId, x => x.Id, (_, x) => x.TemplateVersionId).SingleAsync();

        Assert.Equal(SameMonths(LaterMonths), await JanuaryChangesAsync(s, row, version));
    }

    /// <summary>
    /// January moved on, April stands on the version that was left, and the newest and the oldest entry of the table are April's: that table is still called
    /// what the journal says. The entry of January between them tells the new name. Mutation: the entries of a month that moved not looked at - red.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_row_of_a_month_that_moved_is_new_though_the_entries_around_it_are_of_one_that_did_not()
    {
        const int Apr = 209604;
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await using var db = s.Builder.CreateContext();
        var renamed = $"NEW{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var (table, columns) = await MoveAsync(s, Jan, Feb, Mar);
        await db.TableDefs.Where(t => t.Id == table).ExecuteUpdateAsync(x => x.SetProperty(t => t.Code, renamed));
        var april = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(Apr), april, s.Doc.DocumentId, s.Doc.TableDefId, RunAt));
        await db.SaveChangesAsync();
        await AddEntryAsync(s.Doc.DocumentId, april, s.Doc.TableDefId, "OLDEST", EditAt.AddMinutes(-2), Apr);
        var row = await AddRowAsync(s, "ADDED", EditAt.AddMinutes(-1));
        await AddEntryAsync(s.Doc.DocumentId, april, s.Doc.TableDefId, "NEWEST", EditAt, Apr);
        s = s with { Doc = s.Doc with { TableDefId = table }, MonthColumn = columns[s.MonthColumn] };
        await ReadTableByNameAsync(s with { Doc = s.Doc with { ColumnDefIds = [.. s.Doc.ColumnDefIds.Select(c => columns[c])] }, Common = columns[s.Common] }, "Count(T)");
        var version = await db.TableDefs.Where(t => t.Id == table).Join(db.SheetDefs, t => t.SheetDefId, x => x.Id, (_, x) => x.TemplateVersionId).SingleAsync();

        var (marked, _) = await JanuaryChangesAsync(s, row, version);

        Assert.Equal(LaterMonths, marked.Split(',').Select(int.Parse).Where(m => m != Apr));
    }

    /// <summary>
    /// Two rows were added one after the other, and between them another document wrote an entry of the same table and key. March was calculated between them
    /// too, so it has the first row and not the second. It is the entry of the row that decides, whether the two are read together or not. Mutations: the end of
    /// the range asked, or the document not - the first row is red. The recalculation is not told the rows, so it takes the newest one and calculates March
    /// each time: once too often, never once too few.
    /// </summary>
    /// <param name="between">Entries of others between the two rows; up to 200 they are read together.</param>
    /// <param name="first">The value is typed into the first row.</param>
    /// <param name="marked">The later months that are marked.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(1, true, new[] { Feb })]
    [InlineData(1, false, new[] { Feb, Mar })]
    [InlineData(300, true, new[] { Feb })]
    [InlineData(300, false, new[] { Feb, Mar })]
    public async Task The_moment_of_the_row_decides_not_that_of_its_neighbours(int between, bool first, int[] marked)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        var at = RunAt.AddHours(1);
        var one = await AddRowAsync(s, "ONE", at);
        await AddEntryAsync(s.Doc.DocumentId + 1_000_000_000, s.Doc.TableInstanceId, s.Doc.TableDefId, "ONE", at.AddSeconds(7));
        await AddEntriesAsync(s, s.Doc.DocumentId + 1_000_000_000, at.AddSeconds(8), seconds: 0, between - 1);
        var two = await AddRowAsync(s, "TWO", at.AddSeconds(10));
        await CalculateAsync(s, Mar, at.AddSeconds(5));

        Assert.Equal((string.Join(',', marked), string.Join(',', LaterMonths)), await JanuaryChangesAsync(s, first ? one : two));
    }

    /// <summary>
    /// The sheet has a copy. Scripts run for the rows of the original only, and a table they name is that of the original. A row added to the copy does not
    /// make an old row of the original new; one added to the original counts as it does without a copy. A value typed into the new row of the copy marks the
    /// sheet, as every edit of a copy does: once too often, never once too few.
    /// </summary>
    /// <param name="addedToCopy">The row is added to the copy.</param>
    /// <param name="typedIntoIt">The value is typed into that row; otherwise into an old one of the original.</param>
    /// <param name="marked">Whether the later months are marked.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task A_row_added_to_a_copy_of_the_sheet_makes_no_row_of_the_original_new(bool addedToCopy, bool typedIntoIt, bool marked)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        var (_, ofCopy) = await AddCopyAsync(s);
        var added = await AddRowAsync(addedToCopy ? s with { Doc = s.Doc with { TableInstanceId = ofCopy } } : s, "ADDED", EditAt);

        Assert.Equal(
            string.Join(',', marked ? LaterMonths : []), (await JanuaryChangesAsync(s, typedIntoIt ? added : s.Doc.RowIds[0])).Marked);
    }

    /// <summary>
    /// A client adds a row every five seconds for two hours, and in the middle another document imports 60,000 rows. They are not read with the rows of this
    /// one. Mutation: the entries between two moments not counted - more than 1,000 pages, red.
    /// </summary>
    /// <param name="known">The writer says which row it wrote.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_import_of_another_document_among_the_rows_is_not_read(bool known)
    {
        const int Rows = 1_440;
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");

        // A time of its own: the database is kept, and another run of this test has left its import there.
        var from = EditAt.AddDays(10).AddSeconds(Random.Shared.Next(0, 200 * 24 * 3600));
        await AddEntriesAsync(s, s.Doc.DocumentId, from, seconds: 5, Rows / 2);
        await AddEntriesAsync(s, s.Doc.DocumentId + 1_000_000_000, from.AddSeconds((Rows / 2 * 5) - 3), seconds: 0, 60_000);
        await AddEntriesAsync(s, s.Doc.DocumentId, from.AddSeconds(Rows / 2 * 5), seconds: 5, Rows / 2);

        var (data, total, isNew) = await PagesOfQuestionAsync(s, known ? [(Jan, s.Doc.RowIds[0])] : null);
        output.WriteLine($"import of another document, row known {known}: {data} pages of data, {total} in all");

        Assert.Equal(!known, isNew);
        Assert.InRange(data, 1, 500);
    }

    /// <summary>
    /// 5,000 rows were imported after a month was approved, and every later edit asks again. One command, and it reads the entries of the import once, side by
    /// side, not each by its key; the same for rows that a client added one after another. Mutations: the entries looked up one by one - about 15,000 pages, red;
    /// one read for each moment - the case of rows added one by one is red; the tables joined to the entries without <c>HASH</c> - 31,000 pages in all on SQL
    /// Server 2019, red there; SQL Server 2025 chose another plan by itself.
    /// </summary>
    /// <param name="asked">What is asked: whether an old row is new (every entry has to be seen), the one added last, or rows nobody knows.</param>
    /// <param name="oneByOne">The rows were not imported together: each has a moment of its own.</param>
    /// <param name="expected">There is a new row.</param>
    [Theory]
    [Trait("Finding", "table-month-reads")]
    [InlineData("old", false, false)]
    [InlineData("last", false, true)]
    [InlineData("unknown", false, true)]
    [InlineData("old", true, false)]
    [InlineData("last", true, true)]
    [InlineData("unknown", true, true)]
    public async Task An_import_of_many_rows_is_asked_for_in_one_command_and_a_few_pages(string asked, bool oneByOne, bool expected)
    {
        const int Rows = 5_000;
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        var last = await AddRowAsync(s, "LAST", MinuteOf(s));
        await ImportAsync(s, Rows, oneByOne);

        var (data, total, isNew) = await PagesOfQuestionAsync(s, asked switch
        {
            "old" => [(Jan, s.Doc.RowIds[0])],
            "last" => [(Jan, last)],
            _ => null,
        });
        output.WriteLine($"{asked}, one by one {oneByOne}: {data} pages of data, {total} in all");

        Assert.Equal(expected, isNew);
        Assert.InRange(data, 1, 1_000);
        Assert.InRange(total, 1, 1_000 + SetUpPages);
    }

    /// <summary>
    /// Most edits come after few new rows, and there the price is what the command costs before it reads anything. It has a limit of its own, and the rows add
    /// only what is read of them.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task The_question_about_one_new_row_has_a_price_of_its_own_and_many_rows_add_little()
    {
        var totals = new List<long>();
        foreach (var rows in new[] { 1, 50, 5_000 })
        {
            var s = await ArrangeAsync(reads: Reads.OtherColumn);
            await ReadTableByNameAsync(s, "Count(T)");
            await ImportAsync(s, rows, oneByOne: true);
            var (data, total, _) = await PagesOfQuestionAsync(s, [(Jan, s.Doc.RowIds[0])]);
            output.WriteLine($"{rows} new rows: {data} pages of data, {total} in all");
            totals.Add(total);
        }

        Assert.InRange(totals[0], 1, SetUpPages);
        Assert.InRange(totals[1], 1, SetUpPages);
        Assert.InRange(totals[2] - totals[1], long.MinValue, 1_000);
    }

    /// <summary>
    /// A client typed 5,000 rows, one every eleven seconds: nobody wrote between them, so they are read together, however far apart. Mutation: each moment read
    /// by itself (<c>GapEntries</c> = 0) - about 15,000 pages, red.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task Rows_typed_one_by_one_are_read_together_however_far_apart()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        await AddEntriesAsync(s, s.Doc.DocumentId, EditAt.AddDays(300).AddSeconds(Random.Shared.Next(0, 200 * 24 * 3600)), seconds: 11, 5_000);

        var (data, total, isNew) = await PagesOfQuestionAsync(s, [(Jan, s.Doc.RowIds[0])]);
        output.WriteLine($"5,000 rows typed one by one: {data} pages of data, {total} in all");

        Assert.False(isNew);
        Assert.InRange(data, 1, 500);
        Assert.InRange(total, 1, 500 + SetUpPages);
    }

    /// <summary>
    /// Months on two versions: April kept the old one, so its entry still gives the old name. January moved, and there the table was renamed; its newest entry
    /// is of a copy of the sheet that was removed since and gives no name at all. Only the older entry of January, of the sheet itself, tells the new one.
    /// Mutation: the newest entry of a table and month looked at and not the oldest - red. The old name is known then, so nothing says that one is missing.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_row_added_before_the_table_was_renamed_is_new_though_a_removed_copy_wrote_last_and_another_month_kept_the_name()
    {
        const int Apr = 209604;
        const long Gone = long.MaxValue;
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await using var db = s.Builder.CreateContext();
        var renamed = $"NEW{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var (table, columns) = await MoveAsync(s, Jan, Feb, Mar);
        await db.TableDefs.Where(t => t.Id == table).ExecuteUpdateAsync(x => x.SetProperty(t => t.Code, renamed));
        var april = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(Apr), april, s.Doc.DocumentId, s.Doc.TableDefId, RunAt));
        await db.SaveChangesAsync();
        var row = await AddRowAsync(s, "ADDED", EditAt.AddMinutes(-2));
        await AddEntryAsync(s.Doc.DocumentId, Gone, s.Doc.TableDefId, "COPY", EditAt.AddMinutes(-1));
        await AddEntryAsync(s.Doc.DocumentId, april, s.Doc.TableDefId, "APRIL", EditAt, Apr);
        s = s with { Doc = s.Doc with { TableDefId = table }, MonthColumn = columns[s.MonthColumn] };
        await ReadTableByNameAsync(s with { Doc = s.Doc with { ColumnDefIds = [.. s.Doc.ColumnDefIds.Select(c => columns[c])] }, Common = columns[s.Common] }, "Count(T)");
        var version = await db.TableDefs.Where(t => t.Id == table).Join(db.SheetDefs, t => t.SheetDefId, x => x.Id, (_, x) => x.TemplateVersionId).SingleAsync();

        var (marked, _) = await JanuaryChangesAsync(s, row, version);

        Assert.Equal(LaterMonths, marked.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).Where(m => m != Apr));
    }

    /// <summary>
    /// A busy year: 50,000 entries in 41 tables, each at a moment of its own, and an old row is asked for, so every entry of the read table has to be seen.
    /// The server knows nothing of such a document and expects some 50 entries; whatever it expects, each entry is read once and no list of tables anew for
    /// it. One page more for each entry would be 50,000. Mutation: a join to a table variable without <c>HASH</c> - red on SQL Server 2019, which
    /// <c>server-part (core-jobs-…)</c> and <c>lane-affected</c> of CI run; without <c>ECR_TEST_SQL</c> the container is a newer one and proves nothing here.
    /// Not proven: the <c>HASH</c> of the join to the names of today. Without it this test stays green, as 41 tables fit on one page.
    /// </summary>
    [Fact]
    [Trait("Finding", "table-month-reads")]
    public async Task A_busy_year_of_many_tables_is_read_once()
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn);
        await ReadTableByNameAsync(s, "Count(T)");
        await ImportAsync(s, rows: 25_000, oneByOne: true, others: 40);

        var (data, total, isNew) = await PagesOfQuestionAsync(s, [(Jan, s.Doc.RowIds[0])]);
        output.WriteLine($"50,000 entries in 41 tables: {data} pages of data, {total} in all");

        Assert.False(isNew);
        Assert.InRange(total, 1, 3_500 + SetUpPages);
    }

    /// <summary>
    /// The import, and as many rows of tables that the script does not read, each at its own moment, all within a minute. Every document has one of its own:
    /// the tests share one journal, and imports written in the very same milliseconds would be read with this one.
    /// </summary>
    private static async Task ImportAsync(Scenario s, int rows, bool oneByOne, int others = 1)
    {
        var tables = new List<object>();
        for (var i = 0; i < others; i++)
        {
            var other = await s.Builder.AddTableAsync(s.Doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, rowCount: 1);
            tables.Add(new { No = i, Instance = other.TableInstanceId, Def = other.TableDefId });
        }

        var notRead = JsonSerializer.Serialize(tables);
        var at = MinuteOf(s);
        await using var arrange = s.Builder.CreateContext();
        await arrange.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange
                    (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             SELECT IIF(k.Other = 1 OR {oneByOne} = 1, DATEADD(millisecond, {50_000 / rows} * n.N, {at}), {at}), {s.Doc.DocumentId}, {Jan}, IIF(k.Other = 1, o.Instance, {s.Doc.TableInstanceId}),
                    IIF(k.Other = 1, o.Def, {s.Doc.TableDefId}), n.N, CONCAT(N'IMPORTED', n.N),
                    {(byte)RowChangeAction.Added}, 1, {CellChangeOrigins.Import}
               FROM (SELECT TOP ({rows}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              CROSS JOIN (VALUES (0), (1)) AS k(Other)
               JOIN OPENJSON({notRead}) WITH (No int, Instance bigint, Def int) AS o ON o.No = n.N % {others}
              ORDER BY n.N, k.Other
             """);
    }

    private static DateTime MinuteOf(Scenario s) => EditAt.AddMinutes(1 + (s.Doc.DocumentId % 1_000));

    /// <summary>What the command may cost before it reads a row: the server sets up its table variables. Measured: about 900 on SQL Server 2025.</summary>
    private const long SetUpPages = 1_500;

    /// <summary>January changes in these rows: one command asks which rows are new. How many pages of data it reads, how many in all, and whether one is.</summary>
    private async Task<(long Data, long Total, bool IsNew)> PagesOfQuestionAsync(Scenario s, (int, long)[]? rows)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var changed = new ChangedNames();
        await using (var plain = s.Builder.CreateContext())
        {
            var snapshot = await new MetadataCache(memory, plain).GetAsync(s.Doc.TemplateVersionId, CancellationToken.None);
            changed.AddMonth(snapshot, snapshot.ColumnsById[s.MonthColumn], byTable: false);
        }

        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var readers = await MethodologyReaders.LoadAsync(db, s.Doc.DocumentId, Jan / 100, CancellationToken.None);
        counter.Count = 0;
        await AskAsync();
        Assert.Equal(1, counter.Count);
        var (pages, answer) = await PagesOf.SmallestAsync(db, AskAsync);
        var recorder = new PlanRecorder { IsOn = true };
        await using var planned = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options);
        await AddedOrDeletedRows.ReadAsync(planned, readers, [changed], s.Doc.DocumentId, Jan / 100, rows, CancellationToken.None);
        await planned.Database.OpenConnectionAsync();
        var steps = await PlanStep.ReplayAsync((SqlConnection)planned.Database.GetDbConnection(), null, recorder);
        return (steps.Sum(p => p.Pages), pages, readers.OfTablesIn(changed, 2, answer).Count > 0);

        Task<AddedOrDeletedRows> AskAsync()
            => AddedOrDeletedRows.ReadAsync(db, readers, [changed], s.Doc.DocumentId, Jan / 100, rows, CancellationToken.None);
    }

    private static (string Marked, string Calculated) SameMonths(int[] months) => (string.Join(',', months), string.Join(',', months));

    /// <summary>A value of January is typed into the row; <c>null</c> - the writer does not say into which.</summary>
    /// <returns>The other months that are marked, and those that are calculated again.</returns>
    private static async Task<(string Marked, string Calculated)> JanuaryChangesAsync(Scenario s, long? row, int? movedTo = null)
    {
        var layouts = Layouts(s);
        if (movedTo is { } moved)
        {
            layouts.IsYearVersion(moved).Returns(true);
        }

        using var memory = new MemoryCache(new MemoryCacheOptions());
        await using var db = s.Builder.CreateContext();
        var metadata = new MetadataCache(memory, db);
        var marks = new ReaderMonthMarks(db, new TestClock(EditAt), layouts, new ScriptRuntimeStore(db), metadata: metadata);
        using (marks.FollowFormulas([Jan]))
        {
            await (row is { } known
                ? marks.OnMonthInputsAsync([(s.Doc.DocumentId, Jan, s.MonthColumn, known)], CancellationToken.None)
                : marks.OnMonthInputsAsync([(s.Doc.DocumentId, Jan, s.MonthColumn)], CancellationToken.None));
        }

        var calculated = await new EditAutoRecalculation(db, Substitute.For<ICalculationTrigger>(), metadata: metadata, layouts: layouts)
            .WithReaderMonthsAsync(
                s.Doc.DocumentId, [Jan], new HashSet<int> { movedTo ?? s.Doc.TemplateVersionId },
                new Dictionary<int, IReadOnlySet<int>> { [Jan] = new HashSet<int> { s.MonthColumn } }, CancellationToken.None);
        return (string.Join(',', await MarkedAsync(s)), string.Join(',', calculated.Where(m => m != Jan)));
    }

    /// <summary>A row of January, with the entry of the journal that every way of adding one writes.</summary>
    private async Task<long> AddRowAsync(Scenario s, string key, DateTime at)
    {
        var row = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await using var db = s.Builder.CreateContext();
        db.TableRows.Add(new TableRow(new PeriodKey(Jan), row, s.Doc.TableInstanceId, RowKey.Create(key), 99, at));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange
                    (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             VALUES ({at}, {s.Doc.DocumentId}, {Jan}, {s.Doc.TableInstanceId}, {s.Doc.TableDefId}, {row}, {key}, {(byte)RowChangeAction.Added}, 1,
                     {CellChangeOrigins.UserEdit})
             """);
        return row;
    }

    /// <summary>An entry of the journal alone: a row was added, in January if no other month is said.</summary>
    private async Task AddEntryAsync(long documentId, long tableInstanceId, int tableDefId, string key, DateTime at, int month = Jan)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange
                    (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             VALUES ({at}, {documentId}, {month}, {tableInstanceId}, {tableDefId}, 1, {key}, {(byte)RowChangeAction.Added}, 1, {CellChangeOrigins.UserEdit})
             """);
    }

    /// <summary>Entries of rows added in January, a number of seconds apart.</summary>
    private static async Task AddEntriesAsync(Scenario s, long documentId, DateTime first, int seconds, int count)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange
                    (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             SELECT DATEADD(second, {seconds} * (n.N - 1), {first}), {documentId}, {Jan},
                    {s.Doc.TableInstanceId}, {s.Doc.TableDefId}, n.N, CONCAT(N'ROW', n.N), {(byte)RowChangeAction.Added}, 1, {CellChangeOrigins.UserEdit}
               FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              ORDER BY n.N
             """);
    }

    /// <summary>A row of January is deleted, with the entry of the journal that every way of deleting one writes.</summary>
    private static async Task DeleteRowAsync(Scenario s, long row, DateTime at, bool forGood)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO aud.RowChange
                    (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
             SELECT {at}, {s.Doc.DocumentId}, r.PeriodKey, r.TableInstanceId, {s.Doc.TableDefId}, r.Id, r.RowKey, {(byte)RowChangeAction.Deleted}, 1,
                    {CellChangeOrigins.UserEdit}
               FROM doc.TableRow AS r WHERE r.PeriodKey = {Jan} AND r.Id = {row};
             IF {forGood} = 1
             BEGIN
                 DELETE doc.CellValue WHERE PeriodKey = {Jan} AND TableRowId = {row};
                 DELETE doc.TableRow WHERE PeriodKey = {Jan} AND Id = {row};
             END
             ELSE UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {Jan} AND Id = {row};
             """);
    }

    /// <summary>The only methodology of the table names no table itself: a value of its library does. A function of a library cannot: it takes its arguments only.</summary>
    private static async Task ReadTableByLibraryAsync(Scenario s, string value, bool through)
    {
        await using var db = s.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var code = $"RL{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var library = await AddAsync(code, MethodologyKind.Library, $"table T = {table};\nvar Taken = {value};");
        db.MethodologyReadTables.Add(new MethodologyReadTable(library.Id, table));
        if (through)
        {
            var outer = $"RM{Guid.NewGuid():N}"[..20].ToUpperInvariant();
            var between = await AddAsync(outer, MethodologyKind.Library, $"import {code};\nvar Taken = {code}.Taken;");
            db.MethodologyImports.Add(new MethodologyImport(between.Id, library.MethodologyId, between.MethodologyId));
            (code, library) = (outer, between);
        }

        var script = await AddAsync(
            $"RT{Guid.NewGuid():N}"[..20].ToUpperInvariant(), kind: null, $"import {code};\nrows from {table};\noutput OUT : kg = {code}.Taken;");
        db.MethodologyImports.Add(new MethodologyImport(script.Id, library.MethodologyId, script.MethodologyId));
        await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId).ExecuteDeleteAsync();
        db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, s.Doc.ColumnDefIds[2], script.MethodologyId, "OUT", "{}"));
        await db.SaveChangesAsync();

        async Task<MethodologyVersion> AddAsync(string name, MethodologyKind? kind, string text)
        {
            var methodology = new Methodology(EcrCode.Create(name), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            if (kind is { } known)
            {
                methodology.SetKind(known);
            }

            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, RunAt, MethodologyEngine.Script);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "reader months", new DateOnly(2026, 1, 1), testsPassed: true, RunAt);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            return version;
        }
    }
}

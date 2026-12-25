// tests/Ecr.Infrastructure.Tests/Persistence/SubmittedSheetChangesTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-submitted-sheet-source-data: what changed in a sheet since it was submitted — one entry per cell, the submitted value against
/// the present one; the count of changed results and of the rows that wait.
/// </summary>
[Collection("SqlServer")]
public sealed class SubmittedSheetChangesTests(SqlServerFixture sql)
{
    private static readonly DateTime Submitted = new(2021, 5, 12, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task A_cell_is_listed_once_with_the_submitted_value_and_the_present_one()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteAsync(db, doc,
            Cell(doc, 0, 1, -5, "0", "10"), // before the submission: part of what was submitted
            Cell(doc, 0, 1, 1, "10", "11"),
            Cell(doc, 0, 1, 2, "11", "12"),
            Cell(doc, 1, 1, 3, "5", "6"),
            Cell(doc, 1, 1, 4, "6", "5"), // back to the submitted value: not a change
            Cell(doc, 2, 1, 5, null, "7", origin: CellChangeOrigins.Recalculation, reason: null),
            Cell(doc, 2, 0, 1, "1", "2", origin: CellChangeOrigins.Recalculation, reason: null,
                correlation: CellChangeOrigins.SubmitRecalculationCorrelation), // the submission's own recalculation
            Cell(doc, 0, 0, 6, null, "#DIV/0!", origin: "CalcError", reason: null));

        var store = new AuditReader(db);
        var scope = Scope(doc);
        var read = await store.ReadCellsAsync(scope, 50, 100, null, CancellationToken.None);
        var cells = read.Cells;

        Assert.Equal(["->7", "10->12"], cells.Select(c => $"{c.OldValue}->{c.NewValue}"));
        Assert.Equal("SRC-A", cells[1].Reason);
        Assert.Equal((2, null), (read.Count, read.ReadUpTo));

        // The five records of the list and that of the submission's own recalculation: the indexes don't tell it apart, and the count is only
        // compared with itself. The one before the submission and the error of a formula don't count.
        Assert.Equal(6, await store.CountRecordsAsync(scope, CancellationToken.None));

        // Page by page: nothing lost, nothing twice.
        var first = Assert.Single((await store.ReadCellsAsync(scope, 1, 100, null, CancellationToken.None)).Cells);
        var second = Assert.Single((await store.ReadCellsAsync(scope, 1, 100, new JournalPosition(first.ChangedAt, first.Id), CancellationToken.None)).Cells);
        Assert.Equal("7,12", $"{first.NewValue},{second.NewValue}");
        Assert.Empty((await store.ReadCellsAsync(scope, 1, 100, new JournalPosition(second.ChangedAt, second.Id), CancellationToken.None)).Cells);

        // A column the reader doesn't see gives neither an entry nor a count. The one record counted here belongs to the column that is seen:
        // it is the submission's own recalculation, which the list leaves out.
        var hidden = scope with { ColumnDefIds = [doc.ColumnDefIds[0]] };
        Assert.Empty((await store.ReadCellsAsync(hidden, 50, 100, null, CancellationToken.None)).Cells);
        Assert.Equal(0, (await store.ReadCellsAsync(hidden, 50, 100, null, CancellationToken.None)).Count);
        Assert.Equal(1, await store.CountRecordsAsync(hidden, CancellationToken.None));

        // Nor does the original of the sheet show in the list of its copy.
        Assert.Empty((await store.ReadCellsAsync(scope with { SheetCopyId = 1 }, 50, 100, null, CancellationToken.None)).Cells);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Cells_of_a_removed_row_are_not_listed_and_shared_columns_are_read_in_their_own_month()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteAsync(db, doc, Cell(doc, 0, 0, 1, "1", "2"), Cell(doc, 1, 1, 2, "4", "8"));
        await ExecuteAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {doc.RowIds[1]}");
        var store = new AuditReader(db);
        Assert.Equal("2", Assert.Single((await store.ReadCellsAsync(Scope(doc), 50, 100, null, CancellationToken.None)).Cells).NewValue);

        // Read from another month of the year: only the column that is kept in this one.
        var other = Scope(doc) with
        {
            PeriodKey = 202602, SharedColumns = [new CellChangeOwnerColumns(doc.PeriodKey.Value, [doc.ColumnDefIds[0]])],
        };
        Assert.Equal(1, (await store.ReadCellsAsync(other, 50, 100, null, CancellationToken.None)).Count);
        Assert.Equal(1, await store.CountRecordsAsync(other, CancellationToken.None));
        Assert.Equal(2, (await store.ReadMarkAsync(other, 0, CancellationToken.None)).DocumentRecords);
        Assert.Equal(0, (await store.ReadCellsAsync(other with { SharedColumns = null }, 50, 100, null, CancellationToken.None)).Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Window_by_window_every_cell_comes_once_with_its_submitted_value()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteAsync(db, doc,
            Cell(doc, 0, 0, 1, "a", "b"), Cell(doc, 1, 0, 2, "c", "d"), Cell(doc, 0, 0, 3, "b", "e"),
            Cell(doc, 2, 0, 3, "g", "h"), Cell(doc, 2, 0, 4, "h", "g"), Cell(doc, 0, 1, 4, "i", "j"), Cell(doc, 0, 0, 5, "e", "f"));
        var store = new AuditReader(db);
        var seen = new List<string>();
        JournalPosition? after = null;
        var calls = 0;
        do
        {
            var read = await store.ReadCellsAsync(Scope(doc), 50, 2, after, CancellationToken.None);
            Assert.True(read.Count <= 2);
            seen.AddRange(read.Cells.Select(c => $"{c.OldValue}->{c.NewValue}"));
            after = read.ReadUpTo;
            calls++;
        }
        while (after is not null);

        Assert.Equal(["a->f", "i->j", "c->d"], seen);
        Assert.Equal(4, calls);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Changed_results_are_counted_after_the_submission_and_only_from_the_known_row_on()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        state.Submit(1, Submitted);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        var store = new AuditReader(db);
        Assert.Equal(new SubmittedSheetMark(0, 0, 0, 0, 0), await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None));

        // The clock of the worker is behind the one that submitted: the row is still after the submission.
        await NoteAsync(3, Submitted.AddMinutes(-10));
        var first = await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None);
        await NoteAsync(4, Submitted.AddMinutes(1));
        var second = await store.ReadMarkAsync(Scope(doc), first.LastResultNote, CancellationToken.None);

        Assert.Equal(3, first.ResultChanges);
        Assert.Equal(4, second.ResultChanges);
        Assert.True(second.LastResultNote > first.LastResultNote);
        Assert.Equal(7, (await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None)).ResultChanges);

        // Returned to work: nobody approves it, no row.
        state.Reject(1, "again", Submitted.AddMinutes(2));
        await db.SaveChangesAsync();
        await NoteAsync(5, Submitted.AddMinutes(3));
        Assert.Equal(7, (await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None)).ResultChanges);

        Task NoteAsync(int numbers, DateTime now)
            => Ecr.Infrastructure.Jobs.SubmittedSheetResultNote.WriteAsync(
                db, now, doc.PeriodKey.Value,
                new Dictionary<(long, int, long), int> { [(doc.DocumentId, doc.SheetDefId, 0)] = numbers }, CancellationToken.None);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task One_command_per_read_whatever_the_number_of_cells(int cells)
    {
        var (doc, db) = await ArrangeAsync(rows: cells, period: 202502);
        await using var _ = db;
        await WriteAsync(db, doc, [.. Enumerable.Range(0, cells).Select(row => Cell(doc, row, 1, 1, "1", "2"))]);
        var store = new AuditReader(db);
        var own = $"{doc.DocumentId}";

        using var counter = new SqlClientCommandCounter(
            new CommandTally(),
            command => command.Parameters.Contains("@documentId")
                       && Convert.ToString(command.Parameters["@documentId"].Value, System.Globalization.CultureInfo.InvariantCulture) == own);
        var records = await store.CountRecordsAsync(Scope(doc), CancellationToken.None);
        var page = await store.ReadCellsAsync(Scope(doc), 50, 1000, null, CancellationToken.None);
        await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None);

        Assert.Equal((cells, (long)cells), (page.Count, records));
        Assert.Equal(Math.Min(cells, 50), page.Cells.Count);
        Assert.Equal(3, counter.Tally.Snapshot().Total);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task The_mark_counts_the_row_records_of_its_own_tables_and_month_after_the_submission()
    {
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        await WriteRowRecordsAsync(doc, 3);
        await WriteRowRecordsAsync(doc, 1, minutes: -5);            // before the submission
        await WriteRowRecordsAsync(doc, 1, table: int.MaxValue);    // a table of another sheet
        await WriteRowRecordsAsync(doc, 1, period: 202602);         // another month
        await WriteRowRecordsAsync(doc, 1, instance: long.MaxValue); // a sheet copy that is gone
        var store = new AuditReader(db);

        await RowRecordsAsync(Scope(doc), ofTheTables: 4, ofTheSheet: 3);
        await RowRecordsAsync(Scope(doc) with { SheetCopyId = 1 }, ofTheTables: 4, ofTheSheet: 0);
        await RowRecordsAsync(Scope(doc) with { ColumnDefIds = [] }, ofTheTables: 0, ofTheSheet: 0);

        async Task RowRecordsAsync(SubmittedSheetScope scope, long ofTheTables, long ofTheSheet)
        {
            Assert.Equal(ofTheTables, (await store.ReadMarkAsync(scope, 0, CancellationToken.None)).TableRowRecords);
            Assert.Equal(ofTheSheet, await store.CountRowRecordsAsync(scope, CancellationToken.None));
        }
    }

    /// <summary>The plan is made for a sheet with one row record and kept; the sheet with thousands must not pay for it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task The_mark_of_a_sheet_with_thousands_of_row_records_does_not_pay_for_the_plan_of_a_small_one()
    {
        const int records = 6_430;
        var (small, db) = await ArrangeAsync();
        await using var _ = db;
        var (large, other) = await ArrangeAsync();
        await using var __ = other;
        await WriteRowRecordsAsync(small, 1);
        await WriteRowRecordsAsync(large, records);
        var store = new AuditReader(db);
        await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");

        Assert.Equal(1, (await store.ReadMarkAsync(Wide(small), 0, CancellationToken.None)).TableRowRecords);
        var before = await PagesOfTheMarkAsync();
        Assert.Equal(records, (await store.ReadMarkAsync(Wide(large), 0, CancellationToken.None)).TableRowRecords);
        var after = await PagesOfTheMarkAsync();

        // One plan served both, or the test says nothing about a kept one.
        Assert.Equal((1, 2), (after.Plans, after.Runs));

        // The index alone: many records on a page.
        var pages = after.Pages - before.Pages;
        Assert.True(pages <= (records / 20) + 500, $"{pages} pages for {records} row records; {before.Pages} for one");

        // A sheet of the usual width: 60 columns. The numbers beyond those of the document are nobody's.
        static SubmittedSheetScope Wide(TestDocument doc)
            => Scope(doc) with { ColumnDefIds = [.. doc.ColumnDefIds, .. Enumerable.Range(1, 58).Select(i => int.MaxValue - i)] };
    }

    /// <summary>
    /// The tables are found from the records of the document, not from the columns of the sheet: a sheet with thousands of columns, those of
    /// earlier versions among them, reads as much as a narrow one, however much the journal holds of other documents.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(300)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task The_columns_of_the_sheet_cost_no_page_when_its_row_records_are_counted(int records)
    {
        const int narrow = 60;
        const int wide = 5_000;
        var (doc, db) = await ArrangeAsync();
        await using var _ = db;
        var (neighbour, other) = await ArrangeAsync();
        await using var __ = other;
        await WriteRowRecordsAsync(neighbour, 2_000);
        if (records > 0)
        {
            await WriteRowRecordsAsync(doc, records);
        }

        var store = new AuditReader(db);
        long firstMark, firstCount, secondMark, secondCount;
        try
        {
            // The handful of columns of a test database is read whole; the server is told of as many as a real one has.
            await ExecuteAsync("UPDATE STATISTICS cfg.ColumnDef WITH ROWCOUNT = 150000, PAGECOUNT = 5500;");
            await ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");
            (firstMark, firstCount) = await PagesAsync(narrow);
            (secondMark, secondCount) = await PagesAsync(wide);
        }
        finally
        {
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "cfg.ColumnDef");
        }

        // Room for the parts of the journal the server looks into; a look-up per column is two or three pages for each of them.
        Assert.Multiple(
            () => Assert.InRange(firstMark, 1, 1_000),
            () => Assert.InRange(secondMark - firstMark, -200, 200),
            () => Assert.InRange(secondCount - firstCount, -200, 200));

        async Task<(long Mark, long Count)> PagesAsync(int columns)
        {
            var scope = Scope(doc) with
            {
                ColumnDefIds = [.. doc.ColumnDefIds, .. Enumerable.Range(1, columns - doc.ColumnDefIds.Count).Select(i => int.MaxValue - i)],
            };
            var (mark, count) = (await PagesOfTheMarkAsync(), await PagesOfTheMarkAsync(ofTheCount: true));
            Assert.Equal(records, (await store.ReadMarkAsync(scope, 0, CancellationToken.None)).TableRowRecords);
            Assert.Equal(records, await store.CountRowRecordsAsync(scope, CancellationToken.None));
            return ((await PagesOfTheMarkAsync()).Pages - mark.Pages, (await PagesOfTheMarkAsync(ofTheCount: true)).Pages - count.Pages);
        }
    }

    [Theory]
    [InlineData(6, 20)]
    [InlineData(1, 7)]
    [InlineData(50, 11)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Pages_lose_nothing_and_repeat_nothing_when_most_cells_came_back(int size, int window)
    {
        const int rows = 30;
        const int day = 24 * 60;
        var (doc, db) = await ArrangeAsync(rows, period: 202503);
        await using var _ = db;

        // Every month since 2026 is a partition of its own: the submitted value is two of them before the present one.
        var since = new DateTime(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);
        var start = (int)(since - Submitted).TotalMinutes;

        // Three rounds over all the cells, months apart, several cells in one moment (a cell twice in one moment too). Two cells of
        // three end at the submitted value, and those of the newest records come first: whole pages of them are on the way.
        var records = new List<CellChangeRecord>();
        for (var row = 0; row < rows; row++)
        {
            var back = row >= 20 || row % 3 != 0;
            var at = start + 1 + (row / 4);
            records.Add(Cell(doc, row, 0, at, $"s{row}", "x"));
            records.Add(Cell(doc, row, 0, at, "x", "y"));
            records.Add(Cell(doc, row, 0, (40 * day) + at, "y", "z"));
            records.Add(Cell(doc, row, 0, (80 * day) + at, "z", back ? $"s{row}" : $"n{row}"));
            records.Add(Cell(doc, row, 1, (80 * day) + at, "hidden", "changed"));
        }

        // One statement per record: within one, the server is free to number the records of a moment in any order.
        foreach (var record in records)
        {
            await WriteAsync(db, doc, record);
        }

        var store = new AuditReader(db);
        var scope = Scope(doc) with { ColumnDefIds = [doc.ColumnDefIds[0]], SubmittedAt = since };
        var seen = new List<string>();
        JournalPosition? after = null;
        do
        {
            // The way of the screen: one more than the page, the next one starts after the last cell shown.
            var read = await store.ReadCellsAsync(scope, size + 1, window, after, CancellationToken.None);
            var shown = read.Cells.Take(size).ToList();
            Assert.True(read.Count >= read.Cells.Count && read.Count <= window);
            seen.AddRange(shown.Select(c => $"{c.OldValue}->{c.NewValue}"));
            after = read.Cells.Count > size ? new JournalPosition(shown[^1].ChangedAt, shown[^1].Id) : read.ReadUpTo;
        }
        while (after is not null);

        Assert.Equal(["s18->n18", "s15->n15", "s12->n12", "s9->n9", "s6->n6", "s3->n3", "s0->n0"], seen);
    }

    /// <summary>
    /// The price is counted in seeks and in records of the journal looked up, by the counters of the server: they depend neither on
    /// the machine nor on the size of a record.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task A_page_seeks_the_submitted_value_only_for_the_cells_it_needs()
    {
        const int cells = 400;
        const int window = 200;
        const int take = 11;
        var (doc, db) = await ArrangeAsync(rows: cells, period: 202504);
        await using var _ = db;
        await WriteAsync(db, doc, [.. Enumerable.Range(0, cells).Select(row => Cell(doc, row, 1, 1 + row, "1", "2"))]);
        var store = new AuditReader(db);
        var scope = Scope(doc);
        var first = await store.ReadCellsAsync(scope, take, window, null, CancellationToken.None);
        Assert.Equal((window, take), (first.Count, first.Cells.Count));

        // A later page: a cell shown is asked for a newer record (in every month from its own on; the server counts a seek in each)
        // and for an older one (in its month). Twice as many leave room for what the server reads ahead; a seek for every cell of
        // the window is many times more.
        var last = first.Cells[^1];
        var before = await JournalAccessAsync();
        var later = await store.ReadCellsAsync(scope, take, window, new JournalPosition(last.ChangedAt, last.Id), CancellationToken.None);
        var page = await JournalAccessAsync() - before;
        Assert.Equal(take, later.Cells.Count);

        // The first page says how many cells differ, so it asks about each. The same records with a window that holds one more need
        // no seek for a cell: the difference is what the seeks cost. A cell without an older record costs no record of the journal.
        // The window itself may be read by the same index (the server chooses), then with one seek in each month, whatever the cells.
        before = await JournalAccessAsync();
        var whole = await store.ReadCellsAsync(scope, take, cells + 1, null, CancellationToken.None);
        var fits = await JournalAccessAsync() - before;
        before = await JournalAccessAsync();
        var full = await store.ReadCellsAsync(scope, take, cells, null, CancellationToken.None);
        var asked = await JournalAccessAsync() - before;
        Assert.Equal((cells, cells), (whole.Count, full.Count));
        Assert.Multiple(
            () => Assert.InRange(fits.Seeks, 0, fits.Months),
            () => Assert.InRange(page.Seeks, take, 2 * take * (page.Months + 1)),
            () => Assert.InRange(asked.Seeks - fits.Seeks, 1, cells),
            () => Assert.InRange(asked.Lookups - fits.Lookups, 0, take));
    }

    /// <summary>
    /// The window goes by the index of the document's moments, and by one pass over the document's part of the index of a cell, whatever the
    /// statistics say: that the journal is empty, or huge. Asked cell by cell, the second one costs a seek for every column of the sheet in
    /// every month of the journal, and the journal itself holds the records of all documents.
    /// </summary>
    [Theory]
    [InlineData(0, 202505)]
    [InlineData(100_000_000, 202506)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task The_window_costs_the_same_for_one_column_and_for_sixty_whatever_the_statistics_say(int rowsSaid, int period)
    {
        const int cells = 60;
        const int rounds = 10;
        const int records = cells * rounds;
        const int window = 20;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: period, columnCount: 60, rowCount: cells, ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await WriteAsync(db, doc, [.. Enumerable.Range(0, records).Select(i => Cell(doc, i % cells, 0, 1 + i, $"{i / cells}", $"{1 + (i / cells)}"))]);
        var store = new AuditReader(db);
        try
        {
            await ExecuteAsync($"UPDATE STATISTICS aud.CellChange WITH ROWCOUNT = {rowsSaid}, PAGECOUNT = {rowsSaid / 50};");
            foreach (var columns in new[] { 1, 2, 60 })
            {
                var scope = Scope(doc) with { ColumnDefIds = [.. doc.ColumnDefIds.Take(columns)] };
                var before = await JournalAccessAsync();
                var whole = await store.ReadCellsAsync(scope, 1, records + 1, null, CancellationToken.None);
                var all = await JournalAccessAsync() - before;
                before = await JournalAccessAsync();
                var page = await store.ReadCellsAsync(scope, 1, window, null, CancellationToken.None);
                var newest = await JournalAccessAsync() - before;

                Assert.Equal((cells, window), (whole.Count, page.Count));
                Assert.True(all.Months > 12, $"The journal has only {all.Months} months, so the test proves nothing.");

                // Everything is in the window: no seek for a cell, one pass over the document in each month. A full one asks for the older
                // records of its cells, and stops early: the server reads some records ahead, but not the whole journal of the sheet.
                Assert.Equal((columns, 0L), (columns, all.Scans));
                Assert.InRange(all.Seeks, 0, all.Months);
                Assert.Equal((columns, 0L), (columns, newest.Scans));
                Assert.InRange(newest.Seeks, 1, (window + 1) * all.Months);
                Assert.InRange(newest.Lookups, window, records / 2);
            }
        }
        finally
        {
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, "aud.CellChange");
        }
    }

    /// <summary>
    /// The oldest ten records are of the sheet, two thousand newer ones of another sheet of the document and two thousand of another
    /// document. The list and its count find the ten in the indexes: no other record of the journal is looked up, whatever the statistics say.
    /// </summary>
    [Theory]
    [InlineData(0, 202508)]
    [InlineData(100_000_000, 202509)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Changes_of_other_sheets_and_other_documents_cost_no_record_of_the_journal(int rowsSaid, int period)
    {
        const int own = 10;
        const int others = 2000;
        var (doc, db) = await ArrangeAsync(rows: own, period: period);
        await using var _ = db;
        var (neighbour, second) = await ArrangeAsync(rows: own, period: period);
        await second.DisposeAsync();
        await WriteAsync(db, doc, [.. Enumerable.Range(0, own).Select(row => Cell(doc, row, 0, 1, "1", "2"))]);
        await WriteAsync(db, doc, [.. Enumerable.Range(0, others).Select(i => Cell(doc, i % own, 1, 2 + i, "1", "2"))]);
        await WriteAsync(db, neighbour, [.. Enumerable.Range(0, others).Select(i => Cell(neighbour, i % own, 0, 2 + i, "1", "2"))]);
        var store = new AuditReader(db);
        var scope = Scope(doc) with { ColumnDefIds = [doc.ColumnDefIds[0]] };
        try
        {
            await ExecuteAsync($"UPDATE STATISTICS aud.CellChange WITH ROWCOUNT = {rowsSaid}, PAGECOUNT = {rowsSaid / 50};");
            var before = await JournalAccessAsync();
            var records = await store.CountRecordsAsync(scope, CancellationToken.None);
            var count = await JournalAccessAsync() - before;
            before = await JournalAccessAsync();
            var read = await store.ReadCellsAsync(scope, 50, 500, null, CancellationToken.None);
            var list = await JournalAccessAsync() - before;

            Assert.Equal((own, own, own, null), (records, read.Count, read.Cells.Count, read.ReadUpTo));

            // The count needs no record at all; the list each own one once in the window and once with its names, with room for a read ahead.
            Assert.Multiple(
                () => Assert.Equal((0L, 0L), (count.Scans, list.Scans)),
                () => Assert.Equal(0, count.Lookups),
                () => Assert.InRange(list.Lookups, own, 4 * own),
                () => Assert.InRange(count.Seeks, 0, count.Months),
                () => Assert.InRange(list.Seeks, 0, list.Months));
        }
        finally
        {
            await ExecuteAsync("DBCC UPDATEUSAGE (0, 'aud.CellChange') WITH NO_INFOMSGS; UPDATE STATISTICS aud.CellChange;");
        }
    }

    /// <summary>
    /// What the first page reads (the mark, the count of its token, the newest cells), after ten changes and after ten thousand: three commands,
    /// and the records looked up in the journal are those of the window, not all since the submission. A list that is cut says so
    /// (<see cref="SubmittedSheetCells.ReadUpTo"/>).
    /// </summary>
    [Theory]
    [InlineData(10, 10, 202510)]
    [InlineData(10_000, 100, 202511)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-changes-since-first-page")]
    public async Task The_first_page_looks_up_the_records_of_its_window_and_not_all_since_the_submission(int changes, int cells, int period)
    {
        const int rows = 100;
        const int take = 51;
        const int window = Ecr.Application.Audit.SheetChangesSinceSubmission.RecordsPerPage;
        var (doc, db) = await ArrangeAsync(rows, period);
        await using var _ = db;
        await ExecuteAsync($"""
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(second, 1 + n.N, '{Submitted:yyyy-MM-ddTHH:mm:ss}'), {period}, {doc.DocumentId}, CAST(r.[value] AS bigint),
                   CONCAT(N'R', r.[key]), {doc.ColumnDefIds[1]}, CONCAT(N'', n.N / {rows}), CONCAT(N'', 1 + n.N / {rows}), 1, N'Integration'
              FROM (SELECT TOP ({changes}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) - 1 AS N
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              JOIN OPENJSON(N'[{string.Join(',', doc.RowIds)}]') AS r ON CAST(r.[key] AS int) = n.N % {rows};
            """);
        var store = new AuditReader(db);
        var own = $"{doc.DocumentId}";

        var before = await JournalAccessAsync();
        using var counter = new SqlClientCommandCounter(
            new CommandTally(),
            command => command.Parameters.Contains("@documentId")
                       && Convert.ToString(command.Parameters["@documentId"].Value, System.Globalization.CultureInfo.InvariantCulture) == own);
        var mark = await store.ReadMarkAsync(Scope(doc), 0, CancellationToken.None);
        var records = await store.CountRecordsAsync(Scope(doc), CancellationToken.None);
        var page = await store.ReadCellsAsync(Scope(doc), take, window, null, CancellationToken.None);
        var commands = counter.Tally.Snapshot().Total;
        var read = await JournalAccessAsync() - before;

        Assert.Equal(((long)changes, (long)changes, cells), (mark.DocumentRecords, records, page.Count));
        Assert.Equal((Math.Min(cells, take), changes > window), (page.Cells.Count, page.ReadUpTo is not null));
        Assert.Equal(3, commands);

        // Each record of the window once, then the submitted value of its cells and the names of those shown, with room for a read ahead.
        var most = window + (10 * (cells + take));
        Assert.True(read.Lookups <= most, $"{read.Lookups} records of the journal were looked up for one page after {changes} changes; {most} at most.");
    }

    /// <summary>
    /// A sheet that shows the columns of all months of its year: one seek into each month of the year for each month of the journal,
    /// and the newest records of all of them together.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task The_window_over_twelve_months_holds_the_newest_records_and_asks_each_month_once()
    {
        const int months = 12;
        const int window = 5;
        var (doc, db) = await ArrangeAsync(rows: 3, period: 202507);
        await using var _ = db;
        await WriteAsync(db, doc, [.. Enumerable.Range(0, 9).Select(i => Cell(doc, i % 3, 0, 1 + i, $"{i / 3}", $"{1 + (i / 3)}"))]);
        var store = new AuditReader(db);
        var one = Scope(doc) with { ColumnDefIds = [doc.ColumnDefIds[0]] };
        var year = one with
        {
            SharedColumns = [.. Enumerable.Range(1, months).Where(m => m != 7)
                .Select(m => new CellChangeOwnerColumns(202500 + m, [doc.ColumnDefIds[0]]))],
        };
        await store.ReadCellsAsync(year, 1, window, null, CancellationToken.None);

        var before = await MomentSeeksAsync();
        var cells = await store.ReadCellsAsync(year, 3, window, null, CancellationToken.None);
        var seeks = await MomentSeeksAsync() - before;
        var partitions = (await JournalAccessAsync()).Months;

        Assert.Equal(["0->3", "0->3", "0->3"], cells.Cells.Select(c => $"{c.OldValue}->{c.NewValue}"));
        Assert.InRange(seeks, 1, months * partitions);

        async Task<long> MomentSeeksAsync()
            => await db.Database.SqlQueryRaw<long>(
                """
                SELECT ISNULL(SUM(s.range_scan_count), 0) AS [Value]
                  FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID(N'aud.CellChange'), NULL, NULL) AS s
                  JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
                 WHERE i.name = N'IX_CellChange_DocPeriodChanged'
                """).SingleAsync();
    }

    private async Task<(TestDocument Doc, EcrDbContext Db)> ArrangeAsync(int rows = 3, int period = 202601)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: period, columnCount: 2, rowCount: rows, ct: CancellationToken.None);
        return (doc, builder.CreateContext());
    }

    private static SubmittedSheetScope Scope(TestDocument doc)
        => new(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, null, Submitted, doc.ColumnDefIds, null);

    private static Task WriteAsync(EcrDbContext db, TestDocument doc, params CellChangeRecord[] records)
        => new AuditWriter(db).WriteCellChangesAsync(records, CancellationToken.None);

    private static CellChangeRecord Cell(
        TestDocument doc, int row, int column, int minutes, string? old, string? now, string origin = CellChangeOrigins.Integration,
        string? reason = "SRC-A", string? correlation = null)
        => new(
            Submitted.AddMinutes(minutes), new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[column]), doc.DocumentId,
            $"R{row}", OldValue: old, NewValue: now, ChangedByUserId: 1, Origin: origin, IsLateEdit: false, CorrelationId: correlation,
            Reason: reason);

    /// <summary>Records of rows of the document's table, one second apart.</summary>
    private Task WriteRowRecordsAsync(
        TestDocument doc, int count, int minutes = 1, int? table = null, int? period = null, long? instance = null)
        => ExecuteAsync($"""
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            SELECT DATEADD(second, n.N, '{Submitted.AddMinutes(minutes):yyyy-MM-ddTHH:mm:ss}'), {doc.DocumentId}, {period ?? doc.PeriodKey.Value},
                   {instance ?? doc.TableInstanceId}, {table ?? doc.TableDefId}, n.N, CONCAT(N'R', n.N), 1, 1, N'Integration'
              FROM (SELECT TOP ({count}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            """);

    /// <summary>
    /// Pages read by the statements of the mark (or of the count of the row records) since the plans were cleared, how many plans it has and
    /// how often it ran.
    /// </summary>
    private async Task<(long Pages, int Plans, long Runs)> PagesOfTheMarkAsync(bool ofTheCount = false)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SET NOCOUNT ON;
            DECLARE @own TABLE (plan_handle varbinary(64) PRIMARY KEY);
            INSERT @own
            SELECT cp.plan_handle
              FROM sys.dm_exec_cached_plans AS cp
             CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS a
             WHERE a.attribute = N'dbid' AND CONVERT(int, a.value) = DB_ID();

            DECLARE @stats TABLE (sql_handle varbinary(64), plan_handle varbinary(64), Pages bigint, Runs bigint);
            INSERT @stats
            SELECT qs.sql_handle, qs.plan_handle, SUM(qs.total_logical_reads), MAX(qs.execution_count)
              FROM sys.dm_exec_query_stats AS qs JOIN @own AS o ON o.plan_handle = qs.plan_handle
             GROUP BY qs.sql_handle, qs.plan_handle;

            SELECT ISNULL(SUM(s.Pages), 0), COUNT(DISTINCT s.plan_handle), ISNULL(SUM(s.Runs), 0)
              FROM @stats AS s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS st
             WHERE CHARINDEX(N'aud.RowChange', st.text) > 0 AND SIGN(CHARINDEX(N'@known', st.text)) = @mark
               AND CHARINDEX(N'dm_exec_query_stats', st.text) = 0;
            """,
            connection);
        command.Parameters.AddWithValue("@mark", ofTheCount ? 0 : 1);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2));
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Seeks into the index of a cell, records looked up by the key, and scans of the journal itself, since the server started.</summary>
    private async Task<JournalAccess> JournalAccessAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT SUM(CASE WHEN i.name = N'IX_CellChange_Cell' THEN s.range_scan_count ELSE 0 END),
                   SUM(CASE WHEN i.index_id = 1 THEN s.singleton_lookup_count ELSE 0 END),
                   SUM(CASE WHEN i.index_id = 1 THEN s.range_scan_count ELSE 0 END),
                   (SELECT COUNT(*) FROM sys.partitions WHERE object_id = OBJECT_ID(N'aud.CellChange') AND index_id = 1)
              FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID(N'aud.CellChange'), NULL, NULL) AS s
              JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id;
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new JournalAccess(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3));
    }

    private readonly record struct JournalAccess(long Seeks, long Lookups, long Scans, int Months)
    {
        public static JournalAccess operator -(JournalAccess a, JournalAccess b)
            => new(a.Seeks - b.Seeks, a.Lookups - b.Lookups, a.Scans - b.Scans, a.Months);
    }
}

// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.Marks.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The marks of the opened months: one entry of the journal per document, table and month, and the rows of a table are not read one by one.
/// </summary>
public sealed partial class UnlockedMonthQueryTests
{
    private const int AddedRows = 2;

    /// <summary>
    /// The statement does not read the rows of a table: with 80 rows in each table it reads the same pages as with 20, and it looks up at
    /// most one row per table and month. Per row it was three pages and a seek in the journal, and one journal entry for each added row.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Marks_of_large_tables_do_not_read_each_row()
    {
        const int Documents = 5;
        var small = await CostOfRowsAsync(20);
        var large = await CostOfRowsAsync(80);
        Console.WriteLine($"MARKS 20 rows: {small}; 80 rows: {large}");

        var tables = 2 * Documents * Months.Length;
        Assert.All([small, large], c => Assert.Equal(tables, c.Entries));
        Assert.All([small, large], c => Assert.True(c.RowLookups <= tables, c.ToString()));
        // The order of the journal (JournalOrder.Enter, Moment) costs about 70 pages for each document once, whatever its rows: its months are
        // looked up for the last start of a run (1115 pages before, 1465 with it, for 5 documents).
        Assert.True(large.Pages <= (30 * tables) + (80 * Documents), large.ToString());
        Assert.True(large.Pages <= small.Pages * 5 / 4, $"{small} -> {large}");

        async Task<MarkCost> CostOfRowsAsync(int rows)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var (chain, tableIds) = await BuildTablesAsync(db, rows);
            var ids = await AddDocumentsAsync(db, chain, Documents);
            await AddInstancesAsync(db, from d in ids from t in tableIds select (d, t, true));
            await AddRowsAsync(db, ids, rows, addedTo: ids.ToDictionary(d => d, _ => tableIds));
            foreach (var (id, month) in from d in ids from m in Months select (d, m))
            {
                AddRun(db, chain.ProjectId, month, id, Older, "doc", current: true);
            }

            await db.SaveChangesAsync();
            await RefreshStatisticsAsync();
            var (entries, statement) = await MarkAsync(chain.ProjectId, opened: true, commit: false);
            var steps = (await StepsAsync([statement], hint: null)).Where(s => !IsInsert(s)).ToList();
            return new MarkCost(
                entries, Sum(steps, "ActualLogicalReads"),
                Sum(steps.Where(s => ObjectOf(s, "Index") == "[PK_TableRow]"), "ActualRowsRead", "ActualRows"));
        }
    }

    /// <summary>
    /// The same months and tables are marked as with one entry per added row, on a mixed arrangement; the second opening writes nothing,
    /// also where an earlier version has left entries per row. A closed and an approved month get no entry.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task The_same_months_and_tables_are_marked_as_with_an_entry_per_row()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (chain, tableIds) = await BuildTablesAsync(db, rows: 10);
        int[] both = tableIds, second = [tableIds[1]], none = [];

        (string Name, bool Migrated, int[] Added, (DateTime At, string Scope)? Run)[] kinds =
        [
            ("not migrated", false, none, (Older, "doc")),
            ("no added row", true, none, (Older, "doc")),
            ("added rows", true, both, (Older, "doc")),
            ("added rows in the second table", true, second, (Older, "doc")),
            ("added rows, filled in", true, both, (Older, "doc")),
            ("entries per row of an earlier opening", true, both, (Older, "doc")),
            ("entries of the migration itself", true, both, (Older, "doc")),
            ("added rows, never calculated", true, second, null),
            ("no added row, never calculated", true, none, null),
            ("calculated after the migration", true, both, (Newer, "doc")),
            ("one sheet calculated after the migration", true, both, (Newer, "sheet:1")),
            ("approved", true, both, (Older, "doc")),
            ("restored row", true, none, (Older, "doc")),
            ("restored row, one sheet calculated after the migration", true, none, (Newer, "sheet:1")),
            ("restored row, never calculated", true, none, null),
            ("old rows with calculated cells", true, none, (Older, "doc")),
        ];
        var ids = await AddDocumentsAsync(db, chain, kinds.Length);
        await AddInstancesAsync(db, kinds.SelectMany((k, i) => tableIds.Select(t => (ids[i], t, k.Migrated))));
        await AddRowsAsync(db, ids, 10, kinds.Select((k, i) => (Id: ids[i], k.Added)).ToDictionary(k => k.Id, k => k.Added));
        foreach (var (kind, id) in kinds.Zip(ids))
        {
            foreach (var month in Months)
            {
                if (kind.Run is { } run)
                {
                    AddRun(db, chain.ProjectId, month, id, run.At, run.Scope, current: true);
                }
            }
        }

        await db.SaveChangesAsync();
        long Id(string name) => ids[Array.FindIndex(kinds, k => k.Name == name)];
        await FillAddedRowsAsync(db, Id("added rows, filled in"));
        await JournalAddedRowsAsync(db, Id("entries per row of an earlier opening"), Migrated.AddHours(3), sheetMark: tableIds[0]);
        await JournalAddedRowsAsync(db, Id("entries of the migration itself"), Migrated, sheetMark: null);
        foreach (var kind in kinds.Where(k => k.Name.StartsWith("restored row", StringComparison.Ordinal)))
        {
            await RestoreFirstRowAsync(db, Id(kind.Name), second[0]);
        }

        await CalculateNewestRowsAsync(db, Id("old rows with calculated cells"), Older.AddSeconds(10));

        var approved = Id("approved");
        bool Open(CalculationTarget t) => t.PeriodKey.Value != Months[3] && !(t.DocumentId == approved && t.PeriodKey.Value == Months[1]);
        var months = (await UnlockedMonthRecalculation.FindMigratedAsync(db, new UnlockedMonths(chain.ProjectId), CancellationToken.None))
            .Where(m => Open(new CalculationTarget(m.DocumentId, new PeriodKey(m.PeriodKey)))).ToList();
        var before = await LastEntryAsync(db);

        List<string> plain;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            _ = await PlainMarksAsync(db, months);
            plain = await MarkedTablesAsync(db, before);
            await transaction.RollbackAsync();
        }

        var (entries, _) = await MarkAsync(chain.ProjectId, opened: true, open: Open);
        var marked = await MarkedTablesAsync(db, before);

        Assert.Equal(plain, marked);
        Assert.Equal(marked.Count, entries);
        foreach (var (name, tables) in new[]
        {
            ("not migrated", 0), ("no added row", 1), ("added rows", 2), ("added rows in the second table", 2), ("added rows, filled in", 1),
            ("entries per row of an earlier opening", 0), ("entries of the migration itself", 1), ("added rows, never calculated", 1),
            ("no added row, never calculated", 0), ("calculated after the migration", 0), ("one sheet calculated after the migration", 2),
            ("restored row", 1), ("restored row, one sheet calculated after the migration", 2), ("restored row, never calculated", 0),
            ("old rows with calculated cells", 1),
        })
        {
            var id = Id(name).ToString(CultureInfo.InvariantCulture);
            Assert.True(tables * 3 == marked.Count(m => m.StartsWith(id + "/", StringComparison.Ordinal)), $"{name}: {string.Join(", ", marked)}");
        }

        Assert.DoesNotContain(marked, m => m.Contains($"/{Months[3]}/", StringComparison.Ordinal));
        Assert.DoesNotContain(marked, m => m.StartsWith($"{approved}/{Months[1]}/", StringComparison.Ordinal));
        Assert.Equal(0, (await MarkAsync(chain.ProjectId, opened: true, open: Open)).Marks);
    }

    /// <summary>
    /// The rules of an approved year ask whether a row was added after an approval: they find it by its id, in the first month of the year
    /// (a sheet copy - in its own month). There each added row keeps its entry; other months and documents get the entry of the table only.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Added_rows_keep_their_entries_where_a_month_of_the_year_is_approved()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (chain, tableIds) = await BuildTablesAsync(db, rows: 10);
        var ids = await AddDocumentsAsync(db, chain, 2);
        await AddInstancesAsync(db, from d in ids from t in tableIds select (d, t, true));
        var original = new DocumentSheet(ids[0], chain.SheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOfId, CopyOrdinal)
            VALUES ({ids[0]}, {chain.SheetDefId}, 1, {original.Id}, 2);
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT {Months[2]}, NEXT VALUE FOR doc.TableInstanceSeq, {ids[0]}, {tableIds[0]}, {Created}, {Migrated}, SCOPE_IDENTITY();
            INSERT wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({ids[0]}, {chain.SheetDefId}, {Months[1]}, 2, {Created.AddHours(2)});
            """);
        await AddRowsAsync(db, ids, 10, ids.ToDictionary(d => d, _ => tableIds));
        var before = await LastEntryAsync(db);

        _ = await MarkAsync(chain.ProjectId, opened: true, open: t => t.DocumentId != ids[0] || t.PeriodKey.Value != Months[1]);

        // Two tables of January and one copy of a table in March.
        Assert.Equal(
            await db.Database.SqlQuery<long>($"""
                SELECT r.Id AS Value FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.DocumentId = {ids[0]} AND r.ModifiedAt = {Migrated} AND (i.PeriodKey = {Months[0]} OR i.SheetCopyId IS NOT NULL)
                """).OrderBy(r => r).ToListAsync(),
            await db.Database.SqlQuery<long>($"SELECT TableRowId AS Value FROM aud.RowChange WHERE Id > {before} AND TableRowId <> 0 AND Action = 1")
                .OrderBy(r => r).ToListAsync());
        Assert.Equal(3 * AddedRows, await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE Id > {before} AND TableRowId <> 0").SingleAsync());
        Assert.Equal(0, (await MarkAsync(
            chain.ProjectId, opened: true, open: t => t.DocumentId != ids[0] || t.PeriodKey.Value != Months[1])).Marks);
    }

    /// <summary>
    /// A person has filled in the newest added row, the one before it is still empty: in an approved year the empty row keeps its entry,
    /// else it would count as a row that existed at the approval and could not be filled in. Its table is marked as well.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Added_row_keeps_its_entry_when_a_newer_row_is_filled_in()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (chain, tableIds) = await BuildTablesAsync(db, rows: 10);
        (DateTime At, string Scope)?[] runs = [null, (Older, "doc"), (Newer, "sheet:1")];
        var ids = await AddDocumentsAsync(db, chain, runs.Length);
        await AddInstancesAsync(db, from d in ids from t in tableIds select (d, t, true));
        foreach (var (run, id) in runs.Zip(ids))
        {
            if (run is { } r)
            {
                AddRun(db, chain.ProjectId, Months[0], id, r.At, r.Scope, current: true);
            }
        }

        await db.SaveChangesAsync();
        await AddRowsAsync(db, ids, 10, ids.ToDictionary(d => d, _ => tableIds));
        foreach (var id in ids)
        {
            await ApproveAsync(db, chain, id, Months[1], Older);
            await FillAddedRowsAsync(db, id, newestOnly: true);
        }

        var before = await LastEntryAsync(db);
        bool January(CalculationTarget t) => t.PeriodKey.Value == Months[0];

        _ = await MarkAsync(chain.ProjectId, opened: true, open: January);

        Assert.Equal(
            await db.Database.SqlQuery<long>($"""
                SELECT r.Id AS Value FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.PeriodKey = {Months[0]} AND i.DocumentId BETWEEN {ids.Min()} AND {ids.Max()} AND r.ModifiedAt = {Migrated}
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WHERE cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id)
                """).OrderBy(r => r).ToListAsync(),
            await RowEntriesAsync(db, before));
        Assert.Equal(runs.Length * tableIds.Length, await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE Id > {before} AND TableRowId = 0").SingleAsync());
        Assert.Equal(0, (await MarkAsync(chain.ProjectId, opened: true, open: January)).Marks);
    }

    /// <summary>
    /// The entry of a row has the time the row was added, not the time of the opening: the row is newer than the approval of February,
    /// made before the migration, and older than the approval of March, made after it. A row that has an entry gets no second one, also
    /// when a run came after the entry, and then the row was typed in and emptied and the document migrated again: a later entry would make
    /// the row look newer. Nor does a value typed in and removed again after the migration, without an entry (the document "touched").
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Entry_of_an_added_row_has_the_time_of_the_row()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (chain, tableIds) = await BuildTablesAsync(db, rows: 10);
        var ids = await AddDocumentsAsync(db, chain, 6);
        var (plain, ranSince, journalled, opened, emptied, touched) = (ids[0], ids[1], ids[2], ids[3], ids[4], ids[5]);
        await AddInstancesAsync(db, from d in ids from t in tableIds select (d, t, true));
        AddRun(db, chain.ProjectId, Months[0], plain, Older, "doc", current: true);
        AddRun(db, chain.ProjectId, Months[0], touched, Older, "doc", current: true);
        AddRun(db, chain.ProjectId, Months[0], ranSince, Newer, "sheet:1", current: true);
        AddRun(db, chain.ProjectId, Months[0], journalled, Newer, "sheet:1", current: true);
        AddRun(db, chain.ProjectId, Months[0], opened, Newer, "sheet:1", current: true);
        AddRun(db, chain.ProjectId, Months[0], emptied, Migrated.AddHours(4), "doc", current: true);
        await db.SaveChangesAsync();
        await AddRowsAsync(db, ids, 10, ids.ToDictionary(d => d, _ => tableIds));
        foreach (var id in ids)
        {
            await ApproveAsync(db, chain, id, Months[1], Older);
            await ApproveAsync(db, chain, id, Months[2], Migrated.AddHours(1));
        }

        await JournalAddedRowsAsync(db, journalled, Migrated, sheetMark: null);
        await JournalAddedRowsAsync(db, opened, Migrated.AddHours(3), sheetMark: tableIds[0]);
        await JournalAddedRowsAsync(db, emptied, Migrated, sheetMark: null);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE r SET ModifiedAt = {Newer}
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {emptied} AND r.ModifiedAt = {Migrated};
            UPDATE doc.TableInstance SET ModifiedAt = {Newer} WHERE DocumentId = {emptied};
            UPDATE r SET ModifiedAt = {Newer}
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {touched} AND r.ModifiedAt = {Migrated};
            """);
        var before = await LastEntryAsync(db);
        bool January(CalculationTarget t) => t.PeriodKey.Value == Months[0];

        _ = await MarkAsync(chain.ProjectId, opened: true, open: January);

        Assert.Equal(
            await db.Database.SqlQuery<long>($"""
                SELECT r.Id AS Value FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.PeriodKey = {Months[0]} AND i.DocumentId IN ({plain}, {ranSince}, {touched}) AND r.ModifiedAt IN ({Migrated}, {Newer})
                """).OrderBy(r => r).ToListAsync(),
            await RowEntriesAsync(db, before));
        Assert.Equal(new[] { Migrated }, await db.Database.SqlQuery<DateTime>(
            $"SELECT DISTINCT ChangedAt AS Value FROM aud.RowChange WHERE Id > {before} AND TableRowId <> 0").ToListAsync());

        // The results are out of date from the opening on: that is what the entry of the table says.
        Assert.Equal(ids.Count * tableIds.Length, await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM aud.RowChange WHERE Id > {before} AND TableRowId = 0 AND ChangedAt > {Newer}
            """).SingleAsync());
        Assert.Equal(0, (await MarkAsync(chain.ProjectId, opened: true, open: January)).Marks);
    }

    /// <summary>
    /// The newest added row has only a calculated cell, written by a run of one sheet. Such a cell has no entry of an input in the cell
    /// journal, so the row is not filled in and its table is marked. (With one entry per row it was not: a deliberate difference.)
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Table_whose_added_rows_have_only_calculated_cells_is_marked()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (chain, tableIds) = await BuildTablesAsync(db, rows: 10);
        var ids = await AddDocumentsAsync(db, chain, 1);
        await AddInstancesAsync(db, tableIds.Select(t => (ids[0], t, true)));
        AddRun(db, chain.ProjectId, Months[0], ids[0], Newer, "sheet:1", current: true);
        await db.SaveChangesAsync();
        await AddRowsAsync(db, ids, 10, ids.ToDictionary(d => d, _ => tableIds));
        await FillAddedRowsAsync(db, ids[0], calculated: true);
        var before = await LastEntryAsync(db);

        var (marks, _) = await MarkAsync(chain.ProjectId, opened: true);

        Assert.Equal(
            (from m in Months from t in tableIds select $"{ids[0]}/{m}/{t}").Order(StringComparer.Ordinal),
            (await MarkedTablesAsync(db, before)).Order(StringComparer.Ordinal));
        Assert.Equal(Months.Length * tableIds.Length, marks);
        Assert.Equal(0, (await MarkAsync(chain.ProjectId, opened: true)).Marks);
    }

    /// <summary>Rows typed in by people are not looked up one by one either: they only make the range that is read longer.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Marks_of_a_table_with_many_typed_rows_do_not_probe_each_row()
    {
        const int Typed = 1000;
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (chain, tableIds) = await BuildTablesAsync(db, rows: 10);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Mixed} WHERE Id = {tableIds[1]}");
        var ids = await AddDocumentsAsync(db, chain, 1);
        await AddInstancesAsync(db, tableIds.Select(t => (ids[0], t, true)));
        await AddRowsAsync(db, ids, 10, ids.ToDictionary(d => d, _ => tableIds));
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, CONCAT(N'TYPED', n.N), NULL, 1000 + n.N, 0, 0, {Migrated.AddHours(1)}
              FROM doc.TableInstance AS i
             CROSS JOIN (SELECT TOP ({Typed}) ROW_NUMBER() OVER (ORDER BY o.object_id) AS N FROM sys.all_objects AS o) AS n
             WHERE i.DocumentId = {ids[0]} AND i.TableDefId = {tableIds[1]}
            """);
        await RefreshStatisticsAsync();

        var (entries, statement) = await MarkAsync(chain.ProjectId, opened: true, commit: false);
        var steps = (await StepsAsync([statement], hint: null)).Where(s => !IsInsert(s)).ToList();
        var pages = Sum(steps, "ActualLogicalReads");
        Console.WriteLine($"MARKS {Typed} typed rows: {pages} pages");

        Assert.Equal(2 * Months.Length, entries);
        Assert.True(pages <= Months.Length * Typed / 5, $"{pages} pages for {Months.Length * Typed} typed rows");
    }

    /// <summary>What the statement wrote and read.</summary>
    private sealed record MarkCost(int Entries, long Pages, long RowLookups);

    /// <summary>Two tables on one sheet, each with this many template rows.</summary>
    private async Task<(TestDocument Chain, int[] Tables)> BuildTablesAsync(EcrDbContext db, int rows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(periodKey: Months[0], rowCount: 1, ct: CancellationToken.None);
        var other = await builder.AddTableAsync(chain, TableLayoutKind.PerPeriodInstance, monthColumns: 0, rowCount: 1);
        await AddMonthsAsync(db, chain);
        int[] tables = [chain.TableDefId, other.TableDefId];
        var ids = JsonSerializer.Serialize(tables);
        await db.Database.ExecuteSqlAsync($$"""
            INSERT cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind)
            SELECT CAST(t.[value] AS int), CONCAT(N'K', n.N), {{FirstOrdinal}} + n.N, N'{"en":"Row"}', 1
              FROM OPENJSON({{ids}}) AS t
             CROSS JOIN (SELECT TOP ({{rows + AddedRows}}) ROW_NUMBER() OVER (ORDER BY o.object_id) AS N FROM sys.all_objects AS o) AS n
            """);
        return (chain, tables);
    }

    private const int FirstOrdinal = 100;

    /// <summary>The rows every table had from the start, and those a template version added to some tables of a document.</summary>
    private static async Task AddRowsAsync(
        EcrDbContext db, IReadOnlyList<long> documents, int rows, IReadOnlyDictionary<long, int[]> addedTo)
    {
        var all = JsonSerializer.Serialize(documents.Select(d => new { d, t = (int?)null }));
        var added = JsonSerializer.Serialize(addedTo.SelectMany(a => a.Value.Select(t => new { d = a.Key, t = (int?)t })));
        foreach (var (targets, from, to, at) in new[]
        {
            (all, FirstOrdinal + 1, FirstOrdinal + rows, Created),
            (added, FirstOrdinal + rows + 1, FirstOrdinal + rows + AddedRows, Migrated),
        })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                SELECT i.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, i.Id, rd.RowKey, rd.Id, rd.Ordinal, 0, 0, {at}
                  FROM OPENJSON({targets}) WITH (d bigint, t int) AS x
                  JOIN doc.TableInstance AS i ON i.DocumentId = x.d AND (x.t IS NULL OR i.TableDefId = x.t)
                  JOIN cfg.RowDef AS rd ON rd.TableDefId = i.TableDefId AND rd.Ordinal BETWEEN {from} AND {to}
                """);
        }
    }

    /// <summary>A value in each added row of the document, or only in the newest one of each table.</summary>
    private static Task<int> FillAddedRowsAsync(EcrDbContext db, long document, bool newestOnly = false, bool calculated = false)
        => db.Database.ExecuteSqlAsync($"""
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, IsCalculated)
            SELECT r.PeriodKey, r.Id, (SELECT MIN(c.Id) FROM cfg.ColumnDef AS c WHERE c.TableDefId = i.TableDefId), i.TableDefId, N'x', {calculated}
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             WHERE i.DocumentId = {document} AND r.ModifiedAt = {Migrated}
               AND ({newestOnly} = CAST(0 AS bit)
                    OR r.Id = (SELECT MAX(n.Id) FROM doc.TableRow AS n WHERE n.PeriodKey = i.PeriodKey AND n.TableInstanceId = i.Id))
            """);

    /// <summary>A run wrote a calculated cell to the newest row of each table; that moves the time of the row.</summary>
    private static async Task CalculateNewestRowsAsync(EcrDbContext db, long document, DateTime at)
    {
        await db.Database.ExecuteSqlAsync($"""
            UPDATE r SET ModifiedAt = {at}
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {document}
               AND r.Id = (SELECT MAX(n.Id) FROM doc.TableRow AS n WHERE n.PeriodKey = i.PeriodKey AND n.TableInstanceId = i.Id);
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, IsCalculated)
            SELECT r.PeriodKey, r.Id, (SELECT MIN(c.Id) FROM cfg.ColumnDef AS c WHERE c.TableDefId = i.TableDefId), i.TableDefId, N'x', 1
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             WHERE i.DocumentId = {document} AND r.ModifiedAt = {at};
            """);
    }

    private static Task<int> ApproveAsync(EcrDbContext db, TestDocument chain, long document, int month, DateTime at)
        => db.Database.ExecuteSqlAsync($"""
            INSERT wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt) VALUES ({document}, {chain.SheetDefId}, {month}, 2, {at})
            """);

    /// <summary>The rows that got an entry of their own since, one item per entry.</summary>
    private static Task<List<long>> RowEntriesAsync(EcrDbContext db, long after)
        => db.Database.SqlQuery<long>($"SELECT TableRowId AS Value FROM aud.RowChange WHERE Id > {after} AND TableRowId <> 0 AND Action = 1")
            .OrderBy(r => r).ToListAsync();

    /// <summary>One entry per added row of the document; with a table, also the entry of its sheet in each month.</summary>
    private static Task<int> JournalAddedRowsAsync(EcrDbContext db, long document, DateTime at, int? sheetMark)
        => db.Database.ExecuteSqlAsync($"""
            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            SELECT {at}, i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, r.Id, r.RowKey, 1, 0, {CellChangeOrigins.VersionMigration}
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
             WHERE i.DocumentId = {document} AND r.ModifiedAt = {Migrated}
            UNION ALL
            SELECT {at}, i.DocumentId, i.PeriodKey, i.Id, i.TableDefId, 0, N'', 3, 0, {CellChangeOrigins.VersionMigration}
              FROM doc.TableInstance AS i
             WHERE i.DocumentId = {document} AND i.TableDefId = {sheetMark}
            """);

    /// <summary>
    /// The migration brought a removed row back: with its old id, so that later rows of the table have greater ones, and with an entry of
    /// its own (Action 3) at the time of the row, whatever the state of the month is.
    /// </summary>
    private static Task<int> RestoreFirstRowAsync(EcrDbContext db, long document, int table)
        => db.Database.ExecuteSqlAsync($"""
            DECLARE @restored TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, TableInstanceId bigint NOT NULL, RowKey nvarchar(100) NOT NULL);
            UPDATE r SET ModifiedAt = {Migrated}
            OUTPUT inserted.PeriodKey, inserted.Id, inserted.TableInstanceId, inserted.RowKey INTO @restored
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.DocumentId = {document} AND i.TableDefId = {table}
               AND r.Id = (SELECT MIN(f.Id) FROM doc.TableRow AS f WHERE f.PeriodKey = i.PeriodKey AND f.TableInstanceId = i.Id);
            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            SELECT {Migrated}, {document}, x.PeriodKey, x.TableInstanceId, {table}, x.Id, x.RowKey, 3, 0, {CellChangeOrigins.VersionMigration}
              FROM @restored AS x;
            """);

    private static Task<long> LastEntryAsync(EcrDbContext db)
        => db.Database.SqlQuery<long>($"SELECT ISNULL(MAX(Id), 0) AS Value FROM aud.RowChange").SingleAsync();

    /// <summary>Document, month and table of the entries written since.</summary>
    private static Task<List<string>> MarkedTablesAsync(EcrDbContext db, long after)
        => db.Database.SqlQuery<string>($"""
            SELECT DISTINCT CONCAT(DocumentId, N'/', PeriodKey, N'/', TableDefId) AS Value FROM aud.RowChange WHERE Id > {after}
            """).OrderBy(v => v).ToListAsync();

    /// <summary>
    /// The form the statement had before, one entry for each added row and one for each sheet: kept only here, as the plain statement of
    /// which months and tables are marked.
    /// </summary>
    private static Task<int> PlainMarksAsync(EcrDbContext db, IReadOnlyList<UnlockedMonthRecalculation.MonthRow> opened)
    {
        var months = JsonSerializer.Serialize(
            opened.Select(m => new { d = m.DocumentId, p = m.PeriodKey, c = m.CalculatedAt, l = m.LastRunAt }));
        var now = DateTime.UtcNow;
        return db.Database.ExecuteSqlAsync($"""
            INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                  Action, ChangedByUserId, Origin, CorrelationId)
            SELECT {now}, m.d, m.p, ti.Id, ti.TableDefId, r.Id, r.RowKey,
                   1, 0, {CellChangeOrigins.VersionMigration}, NULL
              FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
             CROSS APPLY (SELECT TOP (2147483647) i.Id, i.TableDefId, i.CreatedAt
                            FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                           WHERE i.PeriodKey = m.p AND i.DocumentId = m.d AND i.ModifiedAt > i.CreatedAt) AS ti
             CROSS APPLY (SELECT TOP (2147483647) w.Id, w.RowKey, w.ModifiedAt
                            FROM doc.TableRow AS w WITH (FORCESEEK)
                           WHERE w.PeriodKey = m.p AND w.TableInstanceId = ti.Id
                             AND w.RowDefId IS NOT NULL AND w.IsDeleted = 0 AND w.ModifiedAt > ti.CreatedAt) AS r
             WHERE (m.c IS NULL OR r.ModifiedAt > m.c)
               AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WITH (FORCESEEK) WHERE cv.PeriodKey = m.p AND cv.TableRowId = r.Id)
               AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS rc WITH (FORCESEEK(IX_RowChange_Document (DocumentId, PeriodKey)))
                                WHERE rc.DocumentId = m.d AND rc.PeriodKey = m.p AND rc.TableRowId = r.Id
                                  AND (m.l IS NULL OR rc.ChangedAt > m.l))
            UNION ALL
            SELECT {now}, sheet.d, sheet.p, sheet.InstanceId, sheet.TableDefId, 0, N'',
                   3, 0, {CellChangeOrigins.VersionMigration}, NULL
              FROM (SELECT e.d, e.p, e.InstanceId, e.TableDefId, e.Marked,
                           ROW_NUMBER() OVER (PARTITION BY e.d, e.p, t.SheetDefId ORDER BY e.Marked DESC, e.TableDefId, e.InstanceId) AS Rn
                      FROM (SELECT m.d, m.p, ti.Id AS InstanceId, ti.TableDefId, 0 AS Marked, m.c, ti.ModifiedAt
                              FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
                             CROSS APPLY (SELECT TOP (2147483647) i.Id, i.TableDefId, i.ModifiedAt
                                            FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                                           WHERE i.PeriodKey = m.p AND i.DocumentId = m.d AND i.ModifiedAt > i.CreatedAt) AS ti
                             WHERE m.l IS NOT NULL
                            UNION ALL
                            SELECT m.d, m.p, rc.TableInstanceId, rc.TableDefId, 1, NULL, NULL
                              FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS m
                             CROSS APPLY (SELECT TOP (2147483647) j.TableInstanceId, j.TableDefId
                                            FROM aud.RowChange AS j WITH (FORCESEEK(IX_RowChange_Document (DocumentId, PeriodKey)))
                                           WHERE j.DocumentId = m.d AND j.PeriodKey = m.p AND j.ChangedAt > m.l
                                             AND j.TableRowId = 0) AS rc) AS e
                      JOIN cfg.TableDef AS t ON t.Id = e.TableDefId
                     WHERE e.Marked = 1 OR e.c IS NULL OR e.ModifiedAt > e.c) AS sheet
             WHERE sheet.Rn = 1 AND sheet.Marked = 0
            """);
    }
}

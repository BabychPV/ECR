// tests/Ecr.Infrastructure.Tests/Persistence/MonthOwnerPrefetchReadsTests.cs
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-owner-prefetch-plan: the owner-year prefetch of one document (<see cref="MonthRoutedCellStore"/>) reads from the
/// document tables only the rows of THAT document, whichever plan the server compiled. Before, one of the possible plans read the
/// rows of every document of the period (<c>PK_TableRow</c> in key order, because of <c>TOP</c> + <c>ORDER BY</c>): 2 451 ms CPU per
/// call instead of 69 ms.
/// </summary>
/// <remarks>
/// Measured are the rows each access READ (<c>ActualRowsRead</c> of the actual plan), not the time and not the pages: pages also
/// grow with the depth of an index. The command is the store's own one, recorded by an interceptor and replayed without a hint, so
/// the plan is the one compiled for the document that ran first.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-owner-prefetch-plan")]
public sealed class MonthOwnerPrefetchReadsTests(SqlServerFixture sql)
{
    private const int Year = 2026;
    private const int Large = 60;
    private const int Small = 1;
    private const int OtherDocuments = 50;

    private static int _tag;

    /// <summary>AC-1: 50 other documents of the same tables do not change what is read, with a plan compiled for either document.</summary>
    [Fact]
    public async Task Prefetch_reads_only_rows_of_its_own_document_whatever_plan_was_compiled()
    {
        var large = await ArrangeAsync(Large);
        var small = await ArrangeAsync(Small);
        await AddOthersAsync(large, 1);
        var largeRead = await PrefetchCommandAsync(large);
        var smallRead = await PrefetchCommandAsync(small);
        var one = await RowsReadAsync(first: largeRead, measured: largeRead);

        await AddOthersAsync(large, OtherDocuments - 1);
        var compiledForLarge = await RowsReadAsync(first: largeRead, measured: largeRead);
        var compiledForSmall = await RowsReadAsync(first: smallRead, measured: largeRead);

        var detail = $"1 other: {one}\n50 others, compiled for the large document: {compiledForLarge}\n"
                     + $"50 others, compiled for the small document: {compiledForSmall}";
        // The document has 12 instances and 60 rows in each.
        Assert.True(one.Rows >= 12 * Large && one.Instances >= 12, detail);
        Assert.True(compiledForLarge.WithinTenPercentOf(one), detail);
        Assert.True(compiledForSmall.WithinTenPercentOf(one), detail);
    }

    /// <summary>
    /// AC-D and the ceiling: every month shows the values of the owner months, both from the prefetched year and from a year that
    /// is over the ceiling. Such a year is read by pairs, completely; nothing is cut.
    /// </summary>
    /// <param name="ceiling">Most owner cells one prefetch may hold.</param>
    [Theory]
    [InlineData(MonthRoutedCellStore.DefaultOwnerPrefetchMaxCells)]
    [InlineData(10)]
    public async Task Every_month_shows_the_values_of_the_owner_months(int ceiling)
    {
        const int Rows = 3;
        var s = await ArrangeAsync(Rows);
        await AddOthersAsync(s, 2);

        await using var db = sql.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var store = Store(db, memory, ceiling);
        using (store.BeginOwnerReadSession(prefetchYear: true))
        {
            for (var view = 1; view <= 12; view++)
            {
                var cells = (await store.ReadSliceAsync(s.Instances[view], new PeriodKey(Period(view)), CancellationToken.None))
                    .Where(c => !c.Value.IsCalculated)
                    .ToDictionary(c => (c.Address.TableRowId, c.Address.ColumnDefId), c => c.Value.ValueNumeric);
                var rows = await RowIdsAsync(s, view);

                // The month's own calculated value hides the owner of one column.
                var hidden = ((view + 1) % 12) + 1;
                Assert.Equal(Rows * 12, cells.Count);
                for (var r = 0; r < Rows; r++)
                {
                    // The plain column belongs to January, the anchor of the year.
                    Assert.Equal(Value(r + 1, 1, 0), cells[(rows[r], s.Document.ColumnDefIds[1])]);
                    foreach (var m in Enumerable.Range(1, 12).Where(m => m != hidden))
                    {
                        Assert.Equal(Value(r + 1, m, m), cells[(rows[r], s.Document.MonthColumnDefIds[m - 1])]);
                    }
                }
            }
        }

        Assert.Equal(ceiling > 10 ? 1 : 0, store.OwnerYearPrefetches);
    }

    /// <summary>AC-D: the same cells in the same order as the query it replaces, for a pair of months and for the year.</summary>
    /// <param name="periods">Owner months.</param>
    /// <param name="anchor">Whether January is read as the anchor of the year.</param>
    [Theory]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, true)]
    [InlineData(new[] { 11, 4 }, true)]
    [InlineData(new[] { 1, 12 }, false)]
    public async Task Read_returns_the_same_cells_in_the_same_order_as_the_query_it_replaces(int[] periods, bool anchor)
    {
        var s = await ArrangeAsync(3);
        await AddOthersAsync(s, 2);
        await using var db = sql.CreateContext();
        await db.TableRows.Where(r => r.PeriodKeyValue == Period(4) && r.Id == db.TableRows
                .Where(x => x.PeriodKeyValue == Period(4) && x.TableInstanceId == s.Instances[4]).Min(x => x.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.IsDeleted, true));
        int[] keys = [.. periods.Select(Period)];
        int[] tables = [s.Document.TableDefId];
        int[] anchors = anchor ? [Period(1)] : [];

        var expected = await MonthRoutedCellStore.OwnerCellsQuery(db, s.Document.DocumentId, keys, tables, anchors)
            .OrderBy(c => c.OwnerPeriodKey).ThenBy(c => c.RowId).ThenBy(c => c.ColumnDefId)
            .ToListAsync();
        var actual = await MonthRoutedCellStore.OwnerCellsOfDocumentAsync(
            db, s.Document.DocumentId, keys, tables, anchors, CancellationToken.None);

        Assert.NotEmpty(expected);
        Assert.Equal(expected.Select(Text), actual.Select(Text));

        static string Text(MonthOwnerCellRow c) => System.Text.Json.JsonSerializer.Serialize(c);
    }

    /// <summary>
    /// perf-doc-open-slow-panel-reads F2: the calculated owner cells are the ones of the query it replaces, a deleted row excluded.
    /// </summary>
    /// <param name="periods">Owner months.</param>
    /// <param name="anchor">Whether January is read as the anchor of the year.</param>
    [Theory]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, true)]
    [InlineData(new[] { 11, 4 }, true)]
    [InlineData(new[] { 1, 12 }, false)]
    public async Task Calculated_owner_cells_are_the_ones_of_the_query_it_replaces(int[] periods, bool anchor)
    {
        var s = await ArrangeAsync(3);
        await MakeCalculatedAsync(s);
        await AddOthersAsync(s, 2);
        await using var db = sql.CreateContext();
        await db.TableRows.Where(r => r.PeriodKeyValue == Period(4) && r.Id == db.TableRows
                .Where(x => x.PeriodKeyValue == Period(4) && x.TableInstanceId == s.Instances[4]).Min(x => x.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.IsDeleted, true));
        int[] keys = [.. periods.Select(Period)];
        int[] tables = [s.Document.TableDefId];
        int[] anchors = anchor ? [Period(1)] : [];

        var expected = await MonthRoutedCellStore.OwnerComputedCellsQuery(db, s.Document.DocumentId, keys, tables, anchors).ToListAsync();
        var actual = await MonthRoutedCellStore.OwnedCellsOfDocumentAsync(
            db, s.Document.DocumentId, await OwnedAsync(db, s, keys, anchors), CancellationToken.None);

        Assert.NotEmpty(expected);
        Assert.Equal(Texts(expected), Texts(actual));

        static IEnumerable<string> Texts(IEnumerable<MonthOwnerCellRow> cells)
            => cells.Select(c => System.Text.Json.JsonSerializer.Serialize(c)).Order(StringComparer.Ordinal);
    }

    /// <summary>F2, the ceiling: 50 other documents of the same tables do not change what is read.</summary>
    [Fact]
    public async Task Calculated_owner_cells_are_read_only_from_rows_of_their_own_document()
    {
        var large = await ArrangeAsync(Large);
        await MakeCalculatedAsync(large);
        var small = await ArrangeAsync(Small);
        await MakeCalculatedAsync(small);
        await AddOthersAsync(large, 1);
        var largeRead = await CalculatedCommandAsync(large);
        var smallRead = await CalculatedCommandAsync(small);
        var one = await RowsReadAsync(first: largeRead, measured: largeRead);

        await AddOthersAsync(large, OtherDocuments - 1);
        var many = await RowsReadAsync(first: smallRead, measured: largeRead);

        var detail = $"1 other: {one}\n50 others, compiled for the small document: {many}";
        Assert.True(one.Rows >= 12 * Large && one.Instances >= 12, detail);
        Assert.True(many.WithinTenPercentOf(one), detail);
    }

    /// <summary>
    /// Paging: the owner cells of a page of rows, or of the columns of a filter, are the ones of the query this read replaced.
    /// </summary>
    /// <param name="calculated">Calculated columns (with their hand-typed cells) or entered ones.</param>
    /// <param name="page">Two rows of the table, or all of them.</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Owner_cells_of_a_page_or_of_few_columns_are_the_ones_of_the_query_it_replaces(bool calculated, bool page)
    {
        var s = await ArrangeAsync(4);
        if (calculated)
        {
            await MakeCalculatedAsync(s);
        }

        await AddOthersAsync(s, 2);
        await using var db = sql.CreateContext();
        var rowKeys = await db.TableRows.Where(r => r.PeriodKeyValue == Period(6) && r.TableInstanceId == s.Instances[6])
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync();
        await db.TableRows.Where(r => r.PeriodKeyValue == Period(4) && r.TableInstanceId == s.Instances[4] && r.RowKeyValue == rowKeys[1])
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.IsDeleted, true));
        string[]? keys = page ? [rowKeys[1], rowKeys[2], "no such row"] : null;
        int[] months = [Period(1), Period(4), Period(6)];
        int[] tables = [s.Document.TableDefId];
        var wanted = (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == s.Document.TableDefId).ToListAsync())
            .Where(c => c.MonthNumber is 4 or 6 || c.Id == s.Document.ColumnDefIds[1])
            .Select(c => new ForeignColumn(c, new PeriodKey(Period(c.MonthNumber ?? 1))))
            .ToList();
        var ids = wanted.Select(w => w.Column.Id).ToHashSet();

        var source = calculated
            ? MonthRoutedCellStore.OwnerComputedCellsQuery(db, s.Document.DocumentId, months, tables, [Period(1)], keys)
            : MonthRoutedCellStore.OwnerCellsQuery(db, s.Document.DocumentId, months, tables, [Period(1)], keys);
        var expected = (await source.ToListAsync()).Where(c => ids.Contains(c.ColumnDefId)).ToList();
        var actual = await MonthRoutedCellStore.OwnedCellsOfDocumentAsync(
            db, s.Document.DocumentId, wanted, CancellationToken.None, keys, enteredOnly: !calculated);

        // The owners hold a value in every wanted column of every row but the deleted one of April.
        Assert.Equal(page ? 5 : 11, expected.Count);
        Assert.Equal(expected.Select(Text).Order(StringComparer.Ordinal), actual.Select(Text).Order(StringComparer.Ordinal));

        static string Text(MonthOwnerCellRow c) => FormattableString.Invariant(
            $"{c.OwnerPeriodKey} {c.TableDefId} {c.RowKey} {c.ColumnDefId} {c.ValueNumeric} {c.IsEmpty} {c.IsCalculated}");
    }

    /// <summary>
    /// Paging, the ceiling: a page of two rows reads those two rows of the owner months, a filter by a column the rows of its own document;
    /// 50 other documents change neither, with a plan compiled for a document of one row.
    /// </summary>
    [Fact]
    public async Task A_page_and_a_column_filter_read_the_owner_months_of_their_own_document_only()
    {
        var large = await ArrangeAsync(Large);
        var small = await ArrangeAsync(Small);
        await AddOthersAsync(large, 1);
        var (largePage, largeFilter) = (await ViewCommandAsync(large, page: true), await ViewCommandAsync(large, page: false));
        var (smallPage, smallFilter) = (await ViewCommandAsync(small, page: true), await ViewCommandAsync(small, page: false));
        var onePage = await RowsReadAsync(first: largePage, measured: largePage);
        var oneFilter = await RowsReadAsync(first: largeFilter, measured: largeFilter);

        await AddOthersAsync(large, OtherDocuments - 1);
        var manyPage = await RowsReadAsync(first: smallPage, measured: largePage);
        var manyFilter = await RowsReadAsync(first: smallFilter, measured: largeFilter);

        var detail = $"page: {onePage}, 50 others: {manyPage}\nfilter: {oneFilter}, 50 others: {manyFilter}";
        // 11 owner months, two rows in each; a row is met in its index and once more for the deleted mark.
        Assert.True(onePage.Rows is >= 22 and <= 44, detail);
        Assert.True(manyPage.WithinTenPercentOf(onePage), detail);
        // The filter asks for July alone.
        Assert.True(oneFilter.Rows is >= Large and <= Large * 2, detail);
        Assert.True(manyFilter.WithinTenPercentOf(oneFilter), detail);
    }

    /// <summary>
    /// F2, the ceiling of a recalculation: it reads the slices of a yearly document again and again, and the calculated columns come
    /// from the metadata the store already has. 50 slices look for columns in <c>cfg.ColumnDef</c> no more often than one does.
    /// </summary>
    [Fact]
    public async Task Fifty_slices_read_the_column_definitions_no_more_often_than_one()
    {
        var s = await ArrangeAsync(2);
        await using (var arrange = s.Builder.CreateContext())
        {
            await arrange.ColumnDefs.Where(c => c.TableDefId == s.Document.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.DataType, CellDataType.Calculated));
        }

        var recorder = new ColumnDefReads();
        await using var db = sql.CreateContext(recorder);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var store = new MonthRoutedCellStore(
            new NormalizedCellStore(db),
            new MonthColumnRouter(db, new ConfigurationBuilder().Build(), new YearVersion(s.Document.TemplateVersionId)),
            new MetadataCache(memory, db),
            db);

        await ReadAsync(6);
        var one = recorder.Count;
        for (var i = 0; i < 49; i++)
        {
            await ReadAsync((i % 12) + 1);
        }

        Assert.True(one > 0, "The metadata of the version was not read: the recorder sees nothing.");
        Assert.Equal(50, store.OwnerComputedQueryCount);
        Assert.Equal(one, recorder.Count);

        async Task ReadAsync(int month)
        {
            var cells = await store.ReadSliceAsync(s.Instances[month], new PeriodKey(Period(month)), CancellationToken.None);
            // Every month column shows its own month, so the read under test did return the owners.
            Assert.Equal(12, cells.Where(c => c.Value.ValueNumeric is { } v && v % 100 > 0 && v % 100 == Math.Floor(v / 100) % 100)
                .Select(c => c.Address.ColumnDefId).Distinct().Count());
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>The calculated columns with their owners: a month column in its month, any other in the anchor.</summary>
    private static async Task<List<ForeignColumn>> OwnedAsync(EcrDbContext db, Scene s, int[] periods, int[] anchors)
        => [.. (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == s.Document.TableDefId).ToListAsync())
            .Where(c => c.IsComputed)
            .SelectMany(c => periods
                .Where(p => c.IsMonthColumn ? c.MonthNumber == p % 100 : anchors.Contains(p))
                .Select(p => new ForeignColumn(c, new PeriodKey(p))))];

    /// <summary>All columns with a number become calculated ones; what the periods hold does not change.</summary>
    private static async Task MakeCalculatedAsync(Scene s)
    {
        await using var db = s.Builder.CreateContext();
        await db.ColumnDefs.Where(c => c.TableDefId == s.Document.TableDefId && c.DataType == CellDataType.Decimal)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DataType, CellDataType.Calculated));
    }

    private async Task<Recorded> CalculatedCommandAsync(Scene s)
    {
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var owned = await OwnedAsync(db, s, [.. Enumerable.Range(1, 12).Select(Period)], [Period(1)]);
        _ = await MonthRoutedCellStore.OwnedCellsOfDocumentAsync(db, s.Document.DocumentId, owned, CancellationToken.None);
        return Assert.Single(recorder.Commands);
    }

    /// <summary>The command by which June's table reads the owner cells: for a page of two rows, or for a filter by the column of July.</summary>
    private async Task<Recorded> ViewCommandAsync(Scene s, bool page)
    {
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var store = Store(db, memory, MonthRoutedCellStore.DefaultOwnerPrefetchMaxCells);
        var rows = (await RowIdsAsync(s, 6)).Take(2).ToHashSet();
        var period = new PeriodKey(Period(6));
        var cells = page
            ? await store.ReadSliceOfRowsAsync(s.Instances[6], period, rows, CancellationToken.None)
            : await store.RouteColumnsAsync(s.Instances[6], period, [], new HashSet<int> { s.Document.MonthColumnDefIds[6] }, CancellationToken.None);
        Assert.Contains(cells, c => c.Address.ColumnDefId == s.Document.MonthColumnDefIds[6] && c.Value.ValueNumeric == Value(1, 7, 7));
        return Assert.Single(recorder.Commands);
    }

    private sealed record Scene(TestDocumentBuilder Builder, TestDocument Document, IReadOnlyDictionary<int, long> Instances);

    private sealed record Recorded(string Text, IReadOnlyList<(string Name, object? Value, SqlDbType Type, int Size)> Parameters);

    private sealed record RowsRead(long Instances, long Rows, long Cells)
    {
        public bool WithinTenPercentOf(RowsRead other)
            => Instances <= other.Instances * 1.1 && Rows <= other.Rows * 1.1 && Cells <= other.Cells * 1.1;
    }

    private static int Period(int month) => (Year * 100) + month;

    /// <summary>Stored number: row ordinal, period month, month of the column (0 - the plain column).</summary>
    private static decimal Value(int ordinal, int period, int column) => (ordinal * 10_000m) + (period * 100) + column;

    /// <summary>
    /// A "months in columns" document of 12 instances. Every period holds the input cell of its own month (the owner), a stale copy
    /// of the next month and a value of the plain column; the month after next is a calculated cell.
    /// </summary>
    private async Task<Scene> ArrangeAsync(int rows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(
            Period(1), columnCount: 2, rowCount: rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        var instances = new Dictionary<int, long> { [1] = document.TableInstanceId };
        for (var m = 2; m <= 12; m++)
        {
            instances[m] = (await builder.AddPeriodInstanceAsync(document, new PeriodKey(Period(m)))).TableInstanceId;
        }

        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId,
                   r.Ordinal * 10000 + (r.PeriodKey % 100) * 100 + ISNULL(c.MonthNumber, 0),
                   CASE WHEN c.MonthNumber = (r.PeriodKey % 100 + 1) % 12 + 1 THEN 1 ELSE 0 END, 0
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId
             WHERE i.DocumentId = {document.DocumentId} AND i.PeriodKey BETWEEN {Period(1)} AND {Period(12)}
               AND (c.Id = {document.ColumnDefIds[1]}
                    OR (c.IsMonthColumn = 1
                        AND c.MonthNumber IN (r.PeriodKey % 100, r.PeriodKey % 100 % 12 + 1, (r.PeriodKey % 100 + 1) % 12 + 1)))
            """);
        return new Scene(builder, document, instances);
    }

    /// <summary>Copies of the document (same template version, tables, rows and cells) in projects of their own.</summary>
    private static async Task AddOthersAsync(Scene s, int count)
    {
        var now = DateTime.UtcNow;
        await using var db = s.Builder.CreateContext();
        db.Database.SetCommandTimeout(180);
        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        for (var i = 0; i < count; i++)
        {
            var tag = Interlocked.Increment(ref _tag).ToString(CultureInfo.InvariantCulture);
            var project = new Project(
                EcrCode.Create($"OWNPF{tag}_{Guid.NewGuid():N}"[..30]), Name($"Other {tag}"),
                new DateOnly(Year, 1, 1), new DateOnly(Year, 12, 31),
                s.Document.TemplateVersionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            var document = new Document(project.Id, $"OWNPF{tag}", 1, now);
            db.Documents.Add(document);
            await db.SaveChangesAsync();

            await db.Database.ExecuteSqlAsync($"""
                INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                SELECT PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, {document.Id}, TableDefId, CreatedAt, ModifiedAt
                  FROM doc.TableInstance
                 WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey BETWEEN {Period(1)} AND {Period(12)};

                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                SELECT r.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, n.Id, r.RowKey, r.RowDefId, r.Ordinal, 0, 0, r.ModifiedAt
                  FROM doc.TableInstance AS o
                  JOIN doc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id
                  JOIN doc.TableInstance AS n
                    ON n.PeriodKey = o.PeriodKey AND n.TableDefId = o.TableDefId AND n.DocumentId = {document.Id}
                 WHERE o.DocumentId = {s.Document.DocumentId} AND o.PeriodKey BETWEEN {Period(1)} AND {Period(12)};

                INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                SELECT c.PeriodKey, x.Id, c.ColumnDefId, c.TableDefId, c.ValueNumeric + 1, c.IsCalculated, c.IsEmpty
                  FROM doc.TableInstance AS o
                  JOIN doc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id
                  JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                  JOIN doc.TableInstance AS n
                    ON n.PeriodKey = o.PeriodKey AND n.TableDefId = o.TableDefId AND n.DocumentId = {document.Id}
                  JOIN doc.TableRow AS x ON x.PeriodKey = n.PeriodKey AND x.TableInstanceId = n.Id AND x.RowKey = r.RowKey
                 WHERE o.DocumentId = {s.Document.DocumentId} AND o.PeriodKey BETWEEN {Period(1)} AND {Period(12)};
                """);
        }

        await db.Database.ExecuteSqlRawAsync(
            "UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;");
    }

    /// <summary>The command by which a year session reads the owner cells of the document.</summary>
    private async Task<Recorded> PrefetchCommandAsync(Scene s)
    {
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var store = Store(db, memory, MonthRoutedCellStore.DefaultOwnerPrefetchMaxCells);
        using (store.BeginOwnerReadSession(prefetchYear: true))
        {
            await store.ReadSliceAsync(s.Instances[6], new PeriodKey(Period(6)), CancellationToken.None);
        }

        Assert.Equal(1, store.OwnerYearPrefetches);
        return Assert.Single(recorder.Commands);
    }

    /// <summary>
    /// Rows the replayed command read from each document table, after the plan cache of the test database was cleared and
    /// <paramref name="first"/> compiled the plan.
    /// </summary>
    private async Task<RowsRead> RowsReadAsync(Recorded first, Recorded measured)
    {
        // One plan for both: only then is the second one measured with the plan of the first.
        Assert.Equal(first.Text, measured.Text);

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var clear = connection.CreateCommand())
        {
            clear.CommandText = "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; SET STATISTICS XML ON;";
            await clear.ExecuteNonQueryAsync();
        }

        await PlansAsync(connection, first);
        long instances = 0, rows = 0, cells = 0;
        foreach (var plan in await PlansAsync(connection, measured))
        {
            var ns = plan.Root!.Name.Namespace;
            foreach (var relOp in plan.Descendants(ns + "RelOp"))
            {
                var read = relOp.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                    .Sum(t => (long?)t.Attribute("ActualRowsRead") ?? 0);
                if (read == 0)
                {
                    continue;
                }

                // The table of this access itself, not of the operators below it.
                var table = (string?)relOp.Elements().Elements(ns + "Object").FirstOrDefault()?.Attribute("Table");
                instances += table == "[TableInstance]" ? read : 0;
                rows += table == "[TableRow]" ? read : 0;
                cells += table == "[CellValue]" ? read : 0;
            }
        }

        return new RowsRead(instances, rows, cells);
    }

    private static async Task<List<XDocument>> PlansAsync(SqlConnection connection, Recorded recorded)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = recorded.Text;
        command.CommandTimeout = 120;
        foreach (var (name, value, type, size) in recorded.Parameters)
        {
            command.Parameters.Add(name, type, size).Value = value ?? DBNull.Value;
        }

        var plans = new List<XDocument>();
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
            while (await reader.ReadAsync())
            {
                if (isPlan)
                {
                    plans.Add(XDocument.Parse(reader.GetString(0)));
                }
            }
        }
        while (await reader.NextResultAsync());

        Assert.NotEmpty(plans);
        return plans;
    }

    private async Task<List<long>> RowIdsAsync(Scene s, int month)
    {
        await using var db = sql.CreateContext();
        return await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == Period(month) && r.TableInstanceId == s.Instances[month])
            .OrderBy(r => r.Ordinal)
            .Select(r => r.Id)
            .ToListAsync();
    }

    private static MonthRoutedCellStore Store(EcrDbContext db, IMemoryCache memory, int ceiling)
    {
        var routing = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build();
        return new MonthRoutedCellStore(
            new NormalizedCellStore(db), new MonthColumnRouter(db, routing), new MetadataCache(memory, db), db)
        {
            OwnerPrefetchMaxCells = ceiling,
        };
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class YearVersion(int templateVersionId) : ITemplateLayoutRegistry
    {
        public bool HasAny => true;

        public bool IsYearVersion(int id) => id == templateVersionId;

        public bool IsYearSheet(int sheetDefId) => true;

        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Counts the commands that read <c>cfg.ColumnDef</c>, whoever sends them.</summary>
    private sealed class ColumnDefReads : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            Count += command.CommandText.Replace("[", "", StringComparison.Ordinal).Replace("]", "", StringComparison.Ordinal)
                .Contains("cfg.ColumnDef", StringComparison.Ordinal) ? 1 : 0;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Records the owner reads: only they return a column <c>OwnerPeriodKey</c>.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<Recorded> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("[OwnerPeriodKey]", StringComparison.Ordinal))
            {
                Commands.Add(new Recorded(
                    command.CommandText,
                    [.. command.Parameters.OfType<SqlParameter>().Select(p => (p.ParameterName, p.Value, p.SqlDbType, p.Size))]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedSliceCostTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// What it costs to read archived tables, alone and beside many other documents of the month, and that the cells are the same as those of
/// the plain statement without named joins.
/// </summary>
/// <remarks>The rows are put straight into <c>arc.*</c>, into months no other test uses: a real transfer empties a shared partition.</remarks>
[Collection(SqlServerLargeCollection.Name)]
public sealed class ArchivedSliceCostTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int Month = 209905;
    private const int LaterMonth = 209906;
    private const int TableDefId = 941;
    private const int Rows = 100;
    private const int Columns = 20;
    private const int Others = 40;

    /// <summary>Rows whose cells one command adds: a transaction cannot give its log back before it ends.</summary>
    private const int RowsPerPortion = 500;

    /// <summary>One more document in the month is a part of the compressed columns, not a look-up per cell (2,000 of them).</summary>
    private const int PagesPerDocument = 20;

    /// <summary>
    /// Two tables of 2,000 cells in an otherwise empty month: about 500 pages with the setup of the session. Left to the server the same read
    /// took 393,778, a scan of the rows for every cell; no other document is needed for that.
    /// </summary>
    private const int PagesAlone = 5_000;

    /// <summary>The statement as it was, with the kind of the joins left to the server's best case: the same cells in the same order.</summary>
    private const string Plain = """
        SELECT CONCAT(x.Id, ':', c.PeriodKey, ':', c.TableRowId, ':', c.ColumnDefId, ':', c.TableDefId, ':', c.ValueNumeric, ':', c.IsCalculated)
          FROM (SELECT t.Id, MIN(t.PeriodKey) AS PeriodKey FROM arc.TableInstance t
                 WHERE t.Id IN (SELECT CAST(j.value AS bigint) FROM OPENJSON(@ids) AS j) GROUP BY t.Id) AS x
          JOIN arc.TableRow r ON r.TableInstanceId = x.Id AND r.PeriodKey = x.PeriodKey AND r.IsDeleted = 0
          JOIN arc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
         ORDER BY x.Id, c.TableRowId, c.ColumnDefId
        OPTION (HASH JOIN)
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Reading_an_archived_document_costs_little_more_beside_others()
    {
        var (instances, rows) = await ReserveAsync();
        try
        {
            await AddAsync(Month, instances, rows, first: 0, count: 2);
            var aloneOne = await OneAsync(instances);
            var aloneTwo = await SeveralAsync(instances, instances + 1);
            await AddAsync(Month, instances, rows, first: 2, count: Others);
            var besideOne = await OneAsync(instances);
            var besideTwo = await SeveralAsync(instances, instances + 1);

            output.WriteLine($"one table: {aloneOne} pages alone, {besideOne} beside {Others}; two at once: {aloneTwo} and {besideTwo}");
            Assert.True(aloneOne > 0 && aloneTwo > 0, "the pages were not counted");
            Assert.True(aloneOne <= PagesAlone && aloneTwo <= PagesAlone, $"one table: {aloneOne} pages, two at once: {aloneTwo}");
            Assert.True(besideOne <= aloneOne + (Others * PagesPerDocument), $"one table: {aloneOne} pages alone, {besideOne} beside {Others}");
            Assert.True(besideTwo <= aloneTwo + (Others * PagesPerDocument), $"two at once: {aloneTwo} pages alone, {besideTwo} beside {Others}");
        }
        finally
        {
            await CleanUpAsync(instances, rows);
        }
    }

    /// <summary>
    /// Deleted rows, an instance the archive does not hold, one that lies in two months (archived again, the older part still there) and one
    /// table alone.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_cells_are_those_of_the_plain_statement()
    {
        var (instances, rows) = await ReserveAsync();
        try
        {
            await AddAsync(Month, instances, rows, first: 0, count: 3);
            await AddAsync(LaterMonth, instances, rows, first: 2, count: 2);
            await ExecuteAsync($"UPDATE arc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {Month} AND Id IN ({rows}, {rows + 5})");
            long[] ids = [instances + 3, instances, instances + 2, instances + 1, instances + Others + 1];

            await using var db = sql.CreateContext();
            var reader = new ArchiveAwareCellReader(db);
            var read = await reader.ReadArchivedSlicesAsync(ids, CancellationToken.None);

            var expected = await PlainAsync(ids);
            Assert.Equal(((4 * Rows) - 2) * Columns, expected.Count);
            Assert.Equal(expected, read.OrderBy(t => t.Key).SelectMany(t => t.Value.Select(c => Text(t.Key, c))));

            // Each table alone; the one in two months has no month of its own to ask for alone.
            foreach (var id in ids.Where(i => i != instances + 2))
            {
                Assert.Equal(await PlainAsync(id), (await reader.ReadArchivedSliceAsync(id, CancellationToken.None)).Select(c => Text(id, c)));
            }
        }
        finally
        {
            await CleanUpAsync(instances, rows);
        }

        static string Text(long instance, CellRecord c) => string.Create(
            CultureInfo.InvariantCulture,
            $"{instance}:{c.Address.PeriodKey.Value}:{c.Address.TableRowId}:{c.Address.ColumnDefId}:{c.TableDefId}:{c.Value.ValueNumeric}:{(c.Value.IsCalculated ? 1 : 0)}");
    }

    private Task<long> OneAsync(long instance)
        => PagesAsync(async reader => Assert.Equal(Rows * Columns, (await reader.ReadArchivedSliceAsync(instance, CancellationToken.None)).Count));

    private Task<long> SeveralAsync(params long[] ids)
        => PagesAsync(async reader =>
        {
            var read = await reader.ReadArchivedSlicesAsync(ids, CancellationToken.None);
            Assert.Equal(ids.Length, read.Count);
            Assert.All(read.Values, cells => Assert.Equal(Rows * Columns, cells.Count));
        });

    /// <summary>Pages the session has read meanwhile; the connection is held open, so it is one session.</summary>
    private async Task<long> PagesAsync(Func<ArchiveAwareCellReader, Task> read)
    {
        await using var db = sql.CreateContext();
        await db.Database.OpenConnectionAsync();
        var session = await db.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS [Value]").SingleAsync();
        var before = await ReadsAsync(session);
        await read(new ArchiveAwareCellReader(db));
        return await ReadsAsync(session) - before;
    }

    private async Task<long> ReadsAsync(int session)
        => long.Parse((await TextsAsync($"SELECT CAST(logical_reads AS varchar(20)) FROM sys.dm_exec_sessions WHERE session_id = {session}")).Single(), CultureInfo.InvariantCulture);

    private Task<List<string>> PlainAsync(params long[] ids) => TextsAsync(Plain, JsonSerializer.Serialize(ids));

    private async Task<List<string>> TextsAsync(string text, string? ids = null)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        command.Parameters.AddWithValue("@ids", (object?)ids ?? DBNull.Value);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private async Task<(long Instances, long Rows)> ReserveAsync()
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        return (
            await loader.ReserveIdsAsync("doc.TableInstanceSeq", Others + 2, CancellationToken.None),
            await loader.ReserveIdsAsync("doc.TableRowSeq", (Others + 2) * Rows, CancellationToken.None));
    }

    /// <summary>Tables of 100 rows with 20 cells each, one per document; the row groups are compressed, as after a transfer of a full month.</summary>
    private Task AddAsync(int month, long instances, long rows, int first, int count)
        => ExecuteAsync($"""
            SELECT TOP ({count * Rows}) {first * Rows} - 1 + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS bigint) AS N
              INTO #r FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {month}, {instances} + N / {Rows}, {instances} + N / {Rows}, {TableDefId}, '2020-01-01', '2020-01-01' FROM #r WHERE N % {Rows} = 0;
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            SELECT {month}, {rows} + N, {instances} + N / {Rows}, CONCAT(N'R', N % {Rows}), NULL, N % {Rows} + 1, 0, '2020-01-01' FROM #r;
            CHECKPOINT;
            DECLARE @from int = {first * Rows};
            WHILE @from < {(first + count) * Rows}
            BEGIN
                INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                SELECT {month}, {rows} + r.N, c.N, {TableDefId}, r.N * 100 + c.N + {month % 100}, c.N % 2, 0
                  FROM #r AS r CROSS JOIN (SELECT TOP ({Columns}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns) AS c
                 WHERE r.N >= @from AND r.N < @from + {RowsPerPortion};
                SET @from += {RowsPerPortion};
                CHECKPOINT;
            END;

            ALTER INDEX CCI_arc_TableRow ON arc.TableRow REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);
            ALTER INDEX CCI_arc_CellValue ON arc.CellValue REORGANIZE WITH (COMPRESS_ALL_ROW_GROUPS = ON);
            """);

    private Task CleanUpAsync(long instances, long rows)
        => ExecuteAsync($"""
            DECLARE @deleted int = 1;
            WHILE @deleted > 0
            BEGIN
                DELETE TOP ({RowsPerPortion * Columns}) arc.CellValue WHERE PeriodKey IN ({Month}, {LaterMonth}) AND TableDefId = {TableDefId};
                SET @deleted = @@ROWCOUNT;
                CHECKPOINT;
            END;
            DELETE arc.TableRow WHERE PeriodKey IN ({Month}, {LaterMonth}) AND Id >= {rows} AND Id < {rows + ((Others + 2) * Rows)};
            DELETE arc.TableInstance WHERE PeriodKey IN ({Month}, {LaterMonth}) AND Id >= {instances} AND Id < {instances + Others + 2};
            """);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }
}

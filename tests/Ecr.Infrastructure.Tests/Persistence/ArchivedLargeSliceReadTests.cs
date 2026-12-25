using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// An archived table is read whole, however many cells it has: a year table with months in columns has more than
/// 200,000 of them, and the reader used to stop there without a word.
/// </summary>
/// <remarks>
/// The cells go straight to <c>arc.*</c> under identifiers of their own, as in <see cref="ArchivedSlicesQueryCountTests"/>:
/// archiving for real would free the partition of the shared test database.
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
public sealed class ArchivedLargeSliceReadTests(SqlServerFixture sql)
    : IClassFixture<SqlServerFixture>
{
    private const int PeriodKey = 209907;
    private const int TableDefId = 802;
    private const int Rows = 3;
    private const int Columns = 66_667;

    /// <summary>One cell more than the reader used to give.</summary>
    private const int Cells = Rows * Columns;

    /// <summary>
    /// Cells per transaction. All at once took the log of the shared test database from 40 to 168 MB; with a CHECKPOINT between
    /// the portions its space is used again (see <see cref="TestDatabaseSizeTests"/>).
    /// </summary>
    private const int Portion = 10_000;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F-13")]
    public async Task An_archived_table_above_200000_cells_is_read_whole_alone_and_in_a_batch()
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instances = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 2, CancellationToken.None);
        var rows = await loader.ReserveIdsAsync("doc.TableRowSeq", Rows + 1, CancellationToken.None);
        var (large, small) = (instances, instances + 1);

        try
        {
            await ArrangeAsync(large, small, rows);

            await using var db = sql.CreateContext();
            var reader = new ArchiveAwareCellReader(db);

            var single = await reader.ReadArchivedSliceAsync(large, CancellationToken.None);
            AssertWhole(single, rows);

            var batch = await reader.ReadArchivedSlicesAsync([large, small], CancellationToken.None);
            Assert.Equal(new[] { large, small }.Order(), batch.Keys.Order());
            AssertWhole(batch[large], rows);
            Assert.Equal(7m, Assert.Single(batch[small]).Value.ValueNumeric);

            // The small table alone reads by the plan kept from the large one.
            Assert.Equal(7m, Assert.Single(await reader.ReadArchivedSliceAsync(small, CancellationToken.None)).Value.ValueNumeric);
            await AssertPlansAsync("WHERE r.TableInstanceId = @instance");
            await AssertPlansAsync("ORDER BY ti.Id, c.TableRowId, c.ColumnDefId");
        }
        finally
        {
            await ExecuteAsync($"""
                DECLARE @deleted int = 1;
                WHILE @deleted > 0
                BEGIN
                    DELETE TOP ({Portion}) FROM arc.CellValue WHERE PeriodKey = {PeriodKey} AND TableRowId BETWEEN {rows} AND {rows + Rows};
                    SET @deleted = @@ROWCOUNT;
                    CHECKPOINT;
                END;
                DELETE FROM arc.TableRow WHERE PeriodKey = {PeriodKey} AND TableInstanceId IN ({large}, {small});
                DELETE FROM arc.TableInstance WHERE PeriodKey = {PeriodKey} AND Id IN ({large}, {small});
                """);
        }
    }

    /// <summary>
    /// The month is read once, from the compressed table, and the rows are known before its cells. Left to the server, the read of several
    /// tables took every cell of the month, looked each one up in the compressed table and scanned <c>arc.TableRow</c> once per cell.
    /// </summary>
    private async Task AssertPlansAsync(string marker)
    {
        XNamespace sp = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var plans = await PlanCache.PlansAsync(sql.ConnectionString, marker);
        Assert.NotEmpty(plans);
        foreach (var plan in plans.Select(XDocument.Parse))
        {
            Assert.All(
                plan.Descendants(sp + "Object").Where(o => (string?)o.Attribute("Table") == "[CellValue]"),
                o => Assert.Equal("[CCI_arc_CellValue]", (string?)o.Attribute("Index")));
            Assert.DoesNotContain(
                plan.Descendants(sp + "NestedLoops").Select(l => l.Elements(sp + "RelOp").Last()),
                inner => inner.Descendants(sp + "Object").Any(o => (string?)o.Attribute("Table") is "[TableRow]" or "[CellValue]"));
        }
    }

    private static void AssertWhole(IReadOnlyList<CellRecord> cells, long firstRow)
    {
        Assert.Equal(Cells, cells.Count);
        Assert.Equal(Cells, cells.Select(c => c.Address).Distinct().Count());

        // The order is by row and column, so the last cell is the one that used to be lost.
        var last = cells[^1];
        Assert.Equal((firstRow + Rows - 1, Columns), (last.Address.TableRowId, last.Address.ColumnDefId));
        Assert.DoesNotContain(cells, c => c.Value.ValueNumeric != c.Address.ColumnDefId);
    }

    /// <summary>The large table with the number of the column in every cell, and a small one with a single cell.</summary>
    private Task ArrangeAsync(long large, long small, long firstRow)
        => ExecuteAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            VALUES ({PeriodKey}, {large}, 1, {TableDefId}, '2020-01-01', '2020-01-01'),
                   ({PeriodKey}, {small}, 1, {TableDefId + 1}, '2020-01-01', '2020-01-01');

            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
            VALUES ({PeriodKey}, {firstRow}, {large}, N'R0', NULL, 1, 0, '2020-01-01'),
                   ({PeriodKey}, {firstRow + 1}, {large}, N'R1', NULL, 2, 0, '2020-01-01'),
                   ({PeriodKey}, {firstRow + 2}, {large}, N'R2', NULL, 3, 0, '2020-01-01'),
                   ({PeriodKey}, {firstRow + Rows}, {small}, N'R0', NULL, 1, 0, '2020-01-01');

            -- RECOMPILE and TOP (@n) inside the derived table: a plan made for unknown variables sorts the whole cross join.
            DECLARE @from int = 0, @n int;
            WHILE @from < {Cells}
            BEGIN
                SET @n = IIF({Cells} - @from < {Portion}, {Cells} - @from, {Portion});
                INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric,
                                           ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
                SELECT {PeriodKey}, {firstRow} + n.N / {Columns}, n.N % {Columns} + 1, {TableDefId}, NULL,
                       n.N % {Columns} + 1, NULL, NULL, NULL, NULL, 0, 0
                FROM (SELECT TOP (@n) @from + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) - 1 AS N
                      FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
                OPTION (RECOMPILE);
                SET @from += {Portion};
                CHECKPOINT;
            END;

            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric,
                                       ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
            VALUES ({PeriodKey}, {firstRow + Rows}, 1, {TableDefId + 1}, NULL, 7, NULL, NULL, NULL, NULL, 0, 0);
            """);

    private async Task ExecuteAsync(FormattableString text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text.ToString(CultureInfo.InvariantCulture);
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }
}

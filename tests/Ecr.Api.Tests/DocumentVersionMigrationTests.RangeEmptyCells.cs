using System.Data;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The product's own write (<see cref="NormalizedCellStore.UpsertSql"/>) next to a range. For an empty cell it also locks the gap up to the next
/// key, and row ids alternate: that key or that gap can belong to the project that moves. So the two can lose a deadlock to each other.
/// Both are repeated, and no value is lost.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>A person fills empty cells of another project, row after row, while the project moves: both end and all values are there.</summary>
    /// <remarks>
    /// Deadlocks are allowed here and not counted: how often they happen is a matter of time. The test below makes one for certain.
    /// </remarks>
    [Theory]
    [InlineData(SmallRange)]
    [InlineData(DocumentVersionMigrationStore.DefaultRangeCells)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task Empty_cells_filled_next_to_moved_rows_are_all_there(int rangeCells)
    {
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var rows = await RowsWithEmptyCellsAsync(a, b, 10_000).ConfigureAwait(true);
        var before = await AggregatesAsync(a).ConfigureAwait(true);
        await using var person = await OpenAsync().ConfigureAwait(true);

        var move = Task.Run(() => MoveInStepsAsync(a, rowsA, rangeCells));
        var saved = 0;
        while (!move.IsCompleted && saved < rows.Count)
        {
            await SaveAsync(person, b, [(rows[saved], 0), (rows[saved], 2)], together: true).ConfigureAwait(true);
            saved++;
        }

        await move.ConfigureAwait(true);
        Assert.True(saved >= 20, $"Only {saved} rows were filled during the move.");
        await AssertBothRightAsync(a, b, before, rows.Count, saved * 2).ConfigureAwait(true);
        await FreeRowsAsync(a, b).ConfigureAwait(true);
    }

    /// <summary>
    /// The deadlock itself. The last cell of a row is empty, so its save also locks the next key: the first cell of a row that moves. The range waits
    /// there, and the person asks for such a key that the range has already moved. One of the two loses and is repeated; all values of both are right.
    /// </summary>
    /// <remarks>MUTATION: no repeat of a range - red when the range is the victim (second case).</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_deadlock_with_a_person_who_fills_empty_cells_loses_no_value(bool rangeLoses)
    {
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var rows = await RowsWithEmptyCellsAsync(a, b, 500).ConfigureAwait(true); // one range
        var before = await AggregatesAsync(a).ConfigureAwait(true);
        await using var person = await OpenAsync().ConfigureAwait(true);
        await RunAsync(person, rangeLoses ? "SET DEADLOCK_PRIORITY HIGH;" : "SET DEADLOCK_PRIORITY LOW;").ConfigureAwait(true);

        using var watch = new SqlDeadlockWatch("DECLARE @removedRows");
        Task<long>? move = null;
        await SaveAsync(person, b, [(rows[300], 2), (rows[100], 2)], together: false, async () =>
        {
            move ??= Task.Run(() => MoveInStepsAsync(a, rowsA, DocumentVersionMigrationStore.DefaultRangeCells));
            if (watch.Victims.Count == 0)
            {
                await StandsBehindAsync(person, move).ConfigureAwait(true);
            }
        }).WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);
        await move!.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);

        var victim = Assert.Single(watch.Victims);
        Assert.Equal(rangeLoses, victim.Contains("DECLARE @removedRows", StringComparison.Ordinal));
        await AssertBothRightAsync(a, b, before, rows.Count, 2).ConfigureAwait(true);
        await FreeRowsAsync(a, b).ConfigureAwait(true);
    }

    /// <summary>Alternating rows of both; those of <paramref name="b"/> have a value only in the middle one of their three columns.</summary>
    private async Task<List<long>> RowsWithEmptyCellsAsync(Scenario a, Scenario b, int rowsOfEach)
    {
        await using var connection = await OpenAsync().ConfigureAwait(false);
        await RunAsync(connection, AlternatingRowsSql(a, b, rowsOfEach)).ConfigureAwait(false);
        await RunAsync(connection, string.Create(CultureInfo.InvariantCulture, $"""
            DELETE c FROM doc.TableRow r JOIN doc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
            WHERE  r.PeriodKey = {b.Doc.PeriodKey.Value} AND r.TableInstanceId = {b.Doc.TableInstanceId} AND r.RowKey LIKE N'W%' AND c.ColumnDefId = {b.Doc.ColumnDefIds[2]};
            UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;
            """)).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(CultureInfo.InvariantCulture, $"SELECT Id FROM doc.TableRow WHERE PeriodKey = {b.Doc.PeriodKey.Value} AND TableInstanceId = {b.Doc.TableInstanceId} AND RowKey LIKE N'W%' ORDER BY Id;");
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            rows.Add(reader.GetInt64(0));
        }

        Assert.Equal(rowsOfEach, rows.Count);
        return rows;
    }

    /// <summary>One save with the statement of the product, in one command or in one for each cell; a lost deadlock repeats it, as the application does.</summary>
    private static async Task SaveAsync(
        SqlConnection connection, Scenario s, (long Row, int Column)[] cells, bool together, Func<Task>? afterFirst = null)
    {
        var records = cells.Select(c => new CellRecord(
            new CellAddress(s.Doc.PeriodKey, c.Row, s.Doc.ColumnDefIds[c.Column]), s.Doc.TableDefId, new CellValueData { ValueNumeric = 7 })).ToArray();
        for (var attempt = 0; ; attempt++)
        {
            await RunAsync(connection, "BEGIN TRANSACTION").ConfigureAwait(false);
            try
            {
                foreach (var part in together ? [records] : records.Chunk(1))
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = NormalizedCellStore.UpsertSql;
                    command.CommandTimeout = 60;
                    command.Parameters.Add(new SqlParameter("@cells", SqlDbType.Structured) { TypeName = "doc.CellValueTvp", Value = NormalizedCellStore.ToCellRecords(part) });
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                    if (part[0] == records[0] && afterFirst is not null)
                    {
                        await afterFirst().ConfigureAwait(false);
                    }
                }

                await RunAsync(connection, "COMMIT").ConfigureAwait(false);
                return;
            }
            catch (SqlException e) when (e.Number == 1205 && attempt < 6)
            {
                // The server has rolled the transaction back.
            }
        }
    }

    private async Task AssertBothRightAsync(Scenario moved, Scenario edited, string movedBefore, int editedRows, int filled)
    {
        Assert.Equal(moved.TargetVersionId, await ProjectVersionAsync(moved).ConfigureAwait(false));
        Assert.Equal(movedBefore, await AggregatesAsync(moved).ConfigureAwait(false));
        const string Cells = "SELECT COUNT(*) FROM doc.CellValue c JOIN doc.TableRow r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId "
            + "WHERE r.PeriodKey = @pk AND r.TableInstanceId = @ti AND r.RowKey LIKE N'W%' AND c.TableDefId = @oldTd AND c.ValueNumeric = ";
        Assert.Equal(filled, await ScalarAsync(Cells + "7", edited).ConfigureAwait(false));
        Assert.Equal(editedRows, await ScalarAsync(Cells + "1.5", edited).ConfigureAwait(false));
    }
}

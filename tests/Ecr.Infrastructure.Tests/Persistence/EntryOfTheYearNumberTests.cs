// tests/Ecr.Infrastructure.Tests/Persistence/EntryOfTheYearNumberTests.cs
using System.Data;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// A column all months share, in a table kept once a year: one number, in the first month. Before the table was kept so, each month had its copy, and the
/// journal has entries of all of them. The number is that of the first month when it had one, otherwise of the latest month with one
/// (<c>AnchorFillSql</c>); the entry of that month says whose it is. The load and both rules of the mark have to answer the same.
/// </summary>
/// <remarks>Mutation: take the last entry of all months, in any of the three statements.</remarks>
[Collection("SqlServer")]
public sealed class EntryOfTheYearNumberTests(SqlServerFixture sql)
{
    /// <param name="entries">Month, who (P - a person, S - the source), number (- emptied); in the order they were written.</param>
    /// <param name="holds">The first month holds a number now.</param>
    /// <param name="typed">It is that of a person.</param>
    [Theory]
    [InlineData("1P9 5S7", true, true)]
    [InlineData("1S9 5P7", true, false)]
    [InlineData("5P7 3S8", true, true)]
    [InlineData("5S7 3P8", true, false)]

    // The first month was emptied before the move, which then put the number of May there; or a person emptied it after the move.
    [InlineData("5P7 1P-", true, true)]
    [InlineData("5P7 1P-", false, false)]
    [InlineData("5P7 1S8", true, false)]
    [InlineData("1P9 1S8 5P7", true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task The_entry_of_the_month_the_number_came_from_decides(string entries, bool holds, bool typed)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 1);
        var rows = new Dictionary<int, long> { [1] = doc.RowIds[0] };
        foreach (var month in new[] { 3, 5 })
        {
            rows[month] = (await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202600 + month))).RowIds[0];
        }

        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var column = doc.ColumnDefIds[1];
        var binding = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
        db.CellValues.Add(new CellValue(
            new CellAddress(doc.PeriodKey, doc.RowIds[0], column), doc.TableDefId,
            holds ? new CellValueData { ValueNumeric = 9m } : CellValueData.Empty));
        await db.SaveChangesAsync();
        await WriteAsync(db, doc, rows, rowKey, column, user, entries);
        ConvertedCellTarget[] cells = [new(binding.Id, doc.TableDefId, column, rowKey)];
        var at = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
        var load = await HeldByTheLoadAsync(doc, 202601);
        var connection = await MarkedAsync(builder, doc.RowIds[0], column, s => s.KeepHumanCellsAsManualAsync(cells, "test", user, at, CancellationToken.None));
        var move = await MarkedAsync(
            builder, doc.RowIds[0], column, s => s.KeepHumanCellsOfProjectAsync(doc.ProjectId, cells, null, "test", user, at, CancellationToken.None));

        Assert.Equal((Load: typed, Connection: typed, Move: typed), (Load: load, Connection: connection, Move: move));
    }

    /// <summary>
    /// The column belongs to February, which the calendar of the project does not have: no month keeps it for the others, and each has a number of its own
    /// (<see cref="MonthColumnRouter"/>). The entry of another month says nothing about it.
    /// </summary>
    /// <remarks>Mutation: let the first month of the year keep such a column, or the entries of the other months count for it.</remarks>
    [Theory]
    [InlineData("1P9 3S7", 1, true)]
    [InlineData("1P9 3S7", 3, false)]
    [InlineData("1S9 3P7", 1, false)]
    [InlineData("1S9 3P7", 3, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task Each_month_has_its_own_number_of_a_month_the_calendar_has_not(string entries, int asked, bool typed)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 3, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 2);
        var march = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        var rows = new Dictionary<int, long> { [1] = doc.RowIds[0], [3] = march.RowIds[0] };
        await using var db = builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == doc.TableDefId && c.IsMonthColumn && c.MonthNumber == 2).Select(c => c.Id).SingleAsync();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var binding = await CellSourceBindingTestKit.BindAsync(db, doc, column, rowKey);
        foreach (var (month, row) in rows)
        {
            db.CellValues.Add(new CellValue(new CellAddress(new PeriodKey(202600 + month), row, column), doc.TableDefId, new CellValueData { ValueNumeric = 9m }));
        }

        await db.SaveChangesAsync();
        await WriteAsync(db, doc, rows, rowKey, column, user, entries);
        ConvertedCellTarget[] cells = [new(binding.Id, doc.TableDefId, column, rowKey)];
        var at = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
        var load = await HeldByTheLoadAsync(doc, 202600 + asked);
        var connection = await MarkedAsync(builder, rows[asked], column, s => s.KeepHumanCellsAsManualAsync(cells, "test", user, at, CancellationToken.None));
        var move = await MarkedAsync(
            builder, rows[asked], column, s => s.KeepHumanCellsOfProjectAsync(doc.ProjectId, cells, null, "test", user, at, CancellationToken.None));

        Assert.Equal((Load: typed, Connection: typed, Move: typed), (Load: load, Connection: connection, Move: move));
    }

    private static async Task WriteAsync(
        EcrDbContext db, TestDocument doc, Dictionary<int, long> rows, string rowKey, int column, int user, string entries)
    {
        var hour = 0;
        foreach (var entry in entries.Split(' '))
        {
            var month = entry[0] - '0';
            var value = entry[2] == '-' ? null : entry[2..];
            var origin = entry[1] == 'P' ? "UserEdit" : "Integration";
            hour++;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({new DateTime(2026, 11, 2, hour, 0, 0, DateTimeKind.Utc)}, {202600 + month}, {doc.DocumentId}, {rows[month]}, {rowKey}, {column},
                        N'1', {value}, {user}, {origin}, 0, 0)
                """);
        }
    }

    private static async Task<bool> MarkedAsync(TestDocumentBuilder builder, long row, int column, Func<FieldMapConversionStore, Task> rule)
    {
        await using var own = builder.CreateContext();
        await using var transaction = await own.Database.BeginTransactionAsync();
        var router = Substitute.For<IMonthColumnRouter>();
        router.AllVersions.Returns(true);
        await rule(new FieldMapConversionStore(own, router));
        var marked = await own.CellFormulaOverrides.AnyAsync(o => o.TableRowId == row && o.ColumnDefId == column);
        await transaction.RollbackAsync();
        return marked;
    }

    private async Task<bool> HeldByTheLoadAsync(TestDocument doc, int period)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = IntegrationCellPatcher.ManualCellsRoutedSql;
        command.Parameters.Add("@document", SqlDbType.BigInt).Value = doc.DocumentId;
        command.Parameters.Add("@table", SqlDbType.Int).Value = doc.TableDefId;
        command.Parameters.Add("@period", SqlDbType.Int).Value = period;
        command.Parameters.Add("@yearFrom", SqlDbType.Int).Value = 202601;
        command.Parameters.Add("@yearTo", SqlDbType.Int).Value = 202699;
        command.Parameters.Add("@renamed", SqlDbType.NVarChar, -1).Value = "[]";
        await using var reader = await command.ExecuteReaderAsync();
        var held = false;
        while (await reader.ReadAsync())
        {
            held |= reader.GetBoolean(2);
        }

        return held;
    }
}

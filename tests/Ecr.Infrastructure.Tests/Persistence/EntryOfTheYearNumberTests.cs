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

        ConvertedCellTarget[] cells = [new(binding.Id, doc.TableDefId, column, rowKey)];
        var at = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
        var load = await HeldByTheLoadAsync(doc);
        var connection = await MarkedAsync(s => s.KeepHumanCellsAsManualAsync(cells, "test", user, at, CancellationToken.None));
        var move = await MarkedAsync(s => s.KeepHumanCellsOfProjectAsync(doc.ProjectId, cells, null, "test", user, at, CancellationToken.None));

        Assert.Equal((Load: typed, Connection: typed, Move: typed), (Load: load, Connection: connection, Move: move));

        async Task<bool> MarkedAsync(Func<FieldMapConversionStore, Task> rule)
        {
            await using var own = builder.CreateContext();
            await using var transaction = await own.Database.BeginTransactionAsync();
            var router = Substitute.For<IMonthColumnRouter>();
            router.AllVersions.Returns(true);
            await rule(new FieldMapConversionStore(own, router));
            var marked = await own.CellFormulaOverrides.AnyAsync(o => o.TableRowId == doc.RowIds[0] && o.ColumnDefId == column);
            await transaction.RollbackAsync();
            return marked;
        }
    }

    private async Task<bool> HeldByTheLoadAsync(TestDocument doc)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = IntegrationCellPatcher.ManualCellsRoutedSql;
        command.Parameters.Add("@document", SqlDbType.BigInt).Value = doc.DocumentId;
        command.Parameters.Add("@table", SqlDbType.Int).Value = doc.TableDefId;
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

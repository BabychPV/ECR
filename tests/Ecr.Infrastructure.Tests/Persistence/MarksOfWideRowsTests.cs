// tests/Ecr.Infrastructure.Tests/Persistence/MarksOfWideRowsTests.cs
using System.Data;
using System.Text.Json;
using System.Xml.Linq;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The typed numbers of a binding are found in the journal of their rows. A row has entries of all its columns, and the search used to sort and number
/// every one of them: with 20 entries of other columns in each row the marks of 60,000 cells took 21 to 30 seconds of processor time instead of 11.
/// </summary>
/// <remarks>The rows that are numbered are counted in the actual plan: pages say nothing here, the server takes another plan for a small table.</remarks>
[Collection("SqlServer")]
public sealed class MarksOfWideRowsTests(SqlServerFixture sql)
{
    /// <remarks>Mutation: take the join with <c>wanted</c> out of <c>FieldMapConversionStore.HumanCellsSql</c> - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task Entries_of_other_columns_are_not_numbered()
    {
        const int rows = 1_000, others = 20;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 3, rowCount: rows);
        await using var db = builder.CreateContext();
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var month = doc.PeriodKey.Value;
        var (column, other) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);
        var bound = await CellSourceBindingTestKit.BindAsync(db, doc, column, await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0));
        db.Database.SetCommandTimeout(300);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext.CellSourceBinding
                (EntityFieldMapId, TableDefId, ColumnDefId, RowKey, Aggregation, IsStep, WindowKind, StartMonthOffset, StartDay, StartHour,
                 EndMonthOffset, EndDay, EndHour, AllowManualOverride, IsActive, CreatedByUserId, CreatedAt, ModifiedAt)
            SELECT b.EntityFieldMapId, b.TableDefId, b.ColumnDefId, r.RowKey, b.Aggregation, b.IsStep, b.WindowKind, b.StartMonthOffset, b.StartDay, b.StartHour,
                   b.EndMonthOffset, b.EndDay, b.EndHour, b.AllowManualOverride, b.IsActive, b.CreatedByUserId, b.CreatedAt, b.ModifiedAt
              FROM ext.CellSourceBinding AS b
              JOIN doc.TableRow AS r ON r.PeriodKey = {month} AND r.TableInstanceId = {doc.TableInstanceId}
             WHERE b.Id = {bound.Id} AND r.RowKey <> b.RowKey;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, {column}, {doc.TableDefId}, 5, 0, 0
              FROM doc.TableRow AS r
             WHERE r.PeriodKey = {month} AND r.TableInstanceId = {doc.TableInstanceId};
            """);
        await TypedAsync(column, 1);
        await TypedAsync(other, others);
        var cells = JsonSerializer.Serialize(await db.CellSourceBindings.AsNoTracking().Where(b => b.TableDefId == doc.TableDefId)
            .Select(b => new { b = b.Id, t = b.TableDefId, c = b.ColumnDefId, r = b.RowKey }).ToListAsync());

        var (marks, numbered) = await MarkAsync(cells);

        Assert.Equal(rows, marks);
        Assert.InRange(numbered, rows, rows * 2);

        Task<int> TypedAsync(int columnId, int times)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                SELECT DATEADD(minute, n.Number, '2026-06-02'), r.PeriodKey, {doc.DocumentId}, r.Id, r.RowKey, {columnId}, NULL, N'5', {user}, N'UserEdit', 0, 0
                  FROM doc.TableRow AS r
                 CROSS JOIN (SELECT TOP ({times}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS Number FROM sys.all_columns) AS n
                 WHERE r.PeriodKey = {month} AND r.TableInstanceId = {doc.TableInstanceId};
                """);
    }

    /// <summary>Marks the cells in a transaction that is rolled back.</summary>
    /// <returns>The marks, and the most rows of the journal that one step of the search numbered.</returns>
    private async Task<(int Marks, long Numbered)> MarkAsync(string cells)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 300;
        command.CommandText = "SET STATISTICS XML ON;";
        await command.ExecuteNonQueryAsync();
        command.CommandText = FieldMapConversionStore.KeepHumanCellsSql;
        command.Parameters.AddWithValue("@cells", cells);
        command.Parameters.AddWithValue("@renamed", "[]");
        command.Parameters.AddWithValue("@allVersions", false);
        foreach (var name in new[] { "@fromPeriod", "@toPeriod", "@ofProject", "@user" })
        {
            command.Parameters.Add(name, SqlDbType.Int).Value = DBNull.Value;
        }

        command.Parameters.AddWithValue("@reason", "test");
        command.Parameters.AddWithValue("@at", new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc));
        command.Parameters.AddWithValue("@portion", 4_000);

        var (marks, numbered) = (0, 0L);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1)
                    {
                        numbered = Math.Max(numbered, NumberedIn(XDocument.Parse(reader.GetValue(0).ToString()!)));
                    }
                    else
                    {
                        marks += reader.GetInt32(1);
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        await transaction.RollbackAsync();
        return (marks, numbered);
    }

    /// <summary>The rows of the steps that number the entries, in the plan of the statement that looks for typed numbers; other statements - 0.</summary>
    private static long NumberedIn(XDocument plan)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        return plan.Descendants(ns + "StmtSimple")
            .Where(s => ((string?)s.Attribute("StatementText"))?.TrimStart().StartsWith("INSERT @typed", StringComparison.Ordinal) == true)
            .SelectMany(s => s.Descendants(ns + "RelOp"))
            .Where(o => (string?)o.Attribute("PhysicalOp") is "Sequence Project" or "Window Aggregate")
            .Select(o => o.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").Sum(t => (long)t.Attribute("ActualRows")!))
            .DefaultIfEmpty(0)
            .Max();
    }
}

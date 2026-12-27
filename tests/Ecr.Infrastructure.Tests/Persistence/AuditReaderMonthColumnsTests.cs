using System.Data;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Changes read without a month: each is found by its own month and column (<see cref="CellChangeFilter.MonthColumns"/>).</summary>
[Collection("SqlServer")]
public sealed class AuditReaderMonthColumnsTests(SqlServerFixture sql)
{
    private const int May = 201905;
    private const int June = 201906;
    private static readonly DateTime Start = new(2019, 8, 5, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The first column is seen in both months, the second one only in June. The union of the columns opens nothing by itself, and the page,
    /// its cursor, the count and the list of columns say the same; also when the list of columns is long enough to be narrowed first.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5_000)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task A_change_is_found_by_its_month_and_column(int others)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 3, rowCount: 1, ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var (first, second) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);
        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync(CancellationToken.None);
            await InsertAsync(connection, doc, May, first, 1);
            await InsertAsync(connection, doc, May, second, 2);
            await InsertAsync(connection, doc, June, first, 3);
            await InsertAsync(connection, doc, June, second, 4);
            await InsertAsync(connection, doc, June + 1, second, 5);
        }

        int[] more = [.. Enumerable.Range(60_000_000, others)];
        var filter = new CellChangeFilter(Start, Start.AddDays(1), DocumentId: doc.DocumentId)
        {
            VisibleColumnIds = [first, second, .. more],
            MonthColumns =
            [
                new CellChangeMonthColumns([(0, May), (June + 1, June + 1)], [first, .. more]),
                new CellChangeMonthColumns([(June, June)], [first, second, .. more]),
            ],
        };
        var reader = new AuditReader(db);

        var page = await reader.ReadCellChangesAsync(filter, new CursorRequest(2), CancellationToken.None);
        var next = await reader.ReadCellChangesAsync(filter, new CursorRequest(2, page.NextCursor), CancellationToken.None);
        var counts = await reader.CountCellChangesByColumnAsync(filter, Start, CancellationToken.None);
        var onlyMay = filter with { MonthColumns = [new CellChangeMonthColumns([(May, May)], [first, .. more])] };

        Assert.Equal(
            [(June, second), (June, first), (May, first)],
            page.Items.Concat(next.Items).Select(c => (c.PeriodKey, c.ColumnDefId)));
        Assert.Null(next.NextCursor);
        Assert.Equal([(first, 2L), (second, 1L)], counts.OrderBy(c => c.ColumnDefId).Select(c => (c.ColumnDefId, c.Total)));
        Assert.Equal([first], (await reader.ReadChangedColumnsAsync(onlyMay, CancellationToken.None)).Select(c => c.ColumnDefId));
    }

    private static async Task InsertAsync(SqlConnection connection, TestDocument doc, int period, int column, int hour)
    {
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId,
                 OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES (@at, @period, @doc, @row, N'R1', @col, N'1', N'2', 1, N'UserEdit', 0);
            """;
        var moment = insert.Parameters.Add("@at", SqlDbType.DateTime2);
        moment.Scale = 3;
        moment.Value = Start.AddHours(hour);
        insert.Parameters.Add("@period", SqlDbType.Int).Value = period;
        insert.Parameters.Add("@doc", SqlDbType.BigInt).Value = doc.DocumentId;
        insert.Parameters.Add("@row", SqlDbType.BigInt).Value = doc.RowIds[0];
        insert.Parameters.Add("@col", SqlDbType.Int).Value = column;
        await insert.ExecuteNonQueryAsync(CancellationToken.None);
    }
}

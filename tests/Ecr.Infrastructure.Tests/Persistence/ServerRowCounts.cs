using System.Globalization;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Sdk;

#pragma warning disable CA2100 // The names come from the test and from the catalogue of the server, not from a user.

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The row counts the server keeps for each index and plans with. A test may set them with <c>UPDATE STATISTICS ... WITH ROWCOUNT</c>, but
/// neither new statistics nor <c>DBCC UPDATEUSAGE</c> without <c>COUNT_ROWS</c> puts them back: every later test of the same database
/// then gets plans for a table that doesn't exist.
/// </summary>
internal static class ServerRowCounts
{
    /// <summary>Counts the rows anew, refreshes the statistics and fails if a count is still not the real one.</summary>
    /// <param name="connectionString">Test database.</param>
    /// <param name="table">Table with its schema; a constant of the test.</param>
    internal static async Task RestoreAsync(string connectionString, string table)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var restore = new SqlCommand(
            $"DBCC UPDATEUSAGE (0, '{table}') WITH COUNT_ROWS, NO_INFOMSGS; UPDATE STATISTICS {table};", connection) { CommandTimeout = 120 };
        await restore.ExecuteNonQueryAsync();
        await AssertRealAsync(connectionString, table);
    }

    /// <summary>Fails if the server's row count of an index of the table is not the number of its rows.</summary>
    /// <param name="connectionString">Test database.</param>
    /// <param name="table">Table with its schema; a constant of the test.</param>
    internal static async Task AssertRealAsync(string connectionString, string table)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var indexes = new List<(string Name, string Filter, long Said)>();
        await using (var ask = new SqlCommand(
            """
            SELECT COALESCE(i.name, 'heap'), COALESCE(i.filter_definition, '1 = 1'), SUM(s.row_count)
              FROM sys.dm_db_partition_stats AS s
              JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
             WHERE s.object_id = OBJECT_ID(@table)
             GROUP BY i.name, i.filter_definition;
            """, connection))
        {
            ask.Parameters.AddWithValue("@table", table);
            await using var reader = await ask.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                indexes.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            }
        }

        Assert.NotEmpty(indexes);
        foreach (var (name, filter, said) in indexes)
        {
            await using var count = new SqlCommand($"SELECT COUNT_BIG(*) FROM {table} WHERE {filter};", connection) { CommandTimeout = 120 };
            var real = Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.True(said == real, $"The server believes that {name} of {table} has {said} rows, it has {real}: a test left its own row count.");
        }
    }
}

/// <summary>The check above finds a row count that a test left behind.</summary>
[Collection("SqlServer")]
public sealed class ServerRowCountsTests(Ecr.TestKit.SqlServerFixture sql)
{
    [Fact]
    [Trait(Ecr.TestKit.TestCategories.Stage, Ecr.TestKit.TestCategories.Stage6)]
    [Trait(Ecr.TestKit.TestCategories.Category, Ecr.TestKit.TestCategories.Integration)]
    public async Task A_row_count_left_by_a_test_is_found_and_counting_the_rows_puts_it_back()
    {
        const string table = "aud.RowChange";
        try
        {
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            await using var mislead = new SqlCommand(
                $"UPDATE STATISTICS {table} WITH ROWCOUNT = 100000000, PAGECOUNT = 10000000; DBCC UPDATEUSAGE (0, '{table}') WITH NO_INFOMSGS; UPDATE STATISTICS {table};",
                connection);
            await mislead.ExecuteNonQueryAsync();
            await Assert.ThrowsAnyAsync<XunitException>(() => ServerRowCounts.AssertRealAsync(sql.ConnectionString, table));
        }
        finally
        {
            await ServerRowCounts.RestoreAsync(sql.ConnectionString, table);
        }
    }
}

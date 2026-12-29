using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The shared test database has its far partition borders before the first test: a later split finds no rows to move.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class FarPartitionBordersTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Rows = 60_000;

    [Fact]
    public async Task The_shared_database_has_the_far_borders_before_any_test_asks_for_them()
    {
        var present = await BordersAsync(sql.ConnectionString);

        Assert.Empty(PartitionBounds.FarBorders.Except(present));
    }

    [Fact]
    public async Task A_split_for_an_earlier_far_year_moves_no_rows_of_the_later_years()
    {
        var database = SqlServerFixture.WithOwnDatabase("_farborders");
        await database.InitializeAsync();
        try
        {
            var cs = database.ConnectionString;
            await ExecuteAsync(cs, "CREATE TABLE dbo.FarRows (PeriodKey int NOT NULL, Id int NOT NULL, Filler char(200) NOT NULL) ON ps_ByPeriodKey (PeriodKey);");

            // The control: rows of 2095 and 2099 in the last partition, a split for 2089 moves them all.
            await FillAsync(cs);
            var before = await LogBytesOfAsync(cs, () => PartitionBounds.EnsureAsync(cs, 208901, 208901));

            // The same rows and new splits below them and just above a far border, now with the far borders added while the table was empty.
            await ExecuteAsync(cs, "TRUNCATE TABLE dbo.FarRows;");
            await PartitionBounds.AddFarBordersAsync(cs);
            await FillAsync(cs);
            var after = await LogBytesOfAsync(cs, async () =>
            {
                await PartitionBounds.EnsureAsync(cs, 208801, 208801);
                await PartitionBounds.EnsureAsync(cs, 209006, 209006);
            });

            output.WriteLine($"log of the split: {before / 1024} KB without the far borders, {after / 1024} KB with them");
            Assert.True(before > 10_000_000, $"the control wrote only {before} bytes: the rows were not moved, the test proves nothing");
            Assert.True(after < 2_000_000, $"the split wrote {after} bytes: it moved rows of a later year");
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    private static Task FillAsync(string cs) => ExecuteAsync(cs, $"""
        INSERT INTO dbo.FarRows (PeriodKey, Id, Filler)
        SELECT TOP ({Rows}) IIF(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 2 = 0, 209501, 209901) + (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 11), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'x'
          FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
        """);

    private static async Task<long> LogBytesOfAsync(string cs, Func<Task> action)
    {
        const string Written = "CHECKPOINT; SELECT num_of_bytes_written FROM sys.dm_io_virtual_file_stats(DB_ID(), 2);";
        var start = Convert.ToInt64(await ScalarAsync(cs, Written), System.Globalization.CultureInfo.InvariantCulture);
        await action();
        return Convert.ToInt64(await ScalarAsync(cs, Written), System.Globalization.CultureInfo.InvariantCulture) - start;
    }

    private static async Task<List<int>> BordersAsync(string cs)
    {
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CAST(rv.value AS int) FROM sys.partition_range_values AS rv
              JOIN sys.partition_functions AS pf ON pf.function_id = rv.function_id
             WHERE pf.name = N'pf_ByPeriodKey'
            """;
        var borders = new List<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            borders.Add(reader.GetInt32(0));
        }

        return borders;
    }

    private static async Task ExecuteAsync(string cs, string text) => _ = await ScalarAsync(cs, text);

    private static async Task<object?> ScalarAsync(string cs, string text)
    {
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        return await command.ExecuteScalarAsync();
    }
}

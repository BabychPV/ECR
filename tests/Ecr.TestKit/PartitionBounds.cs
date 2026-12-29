using Microsoft.Data.SqlClient;

namespace Ecr.TestKit;

/// <summary>
/// Межі <c>pf_ByPeriodKey</c> для тестів, що архівують «свій» далекий період.
/// </summary>
/// <remarks>
/// ⚠ Тестова база створюється з межами на поточний і наступний рік. Період за останньою межею ділить крайню праву
/// партицію з усім майбутнім, і <c>arc.usp_ArchiveYear</c> з project-window §10.6 п. 2 такий діапазон відхиляє
/// (<c>THROW 50017</c>): <c>TRUNCATE</c> звільнив би всі періоди після межі. Тест, якому потрібен далекий період, додає межі
/// так, як їх додає <c>arc.usp_EnsurePartitions</c> на майданчику: <c>NEXT USED [DATA_HOT]</c> і <c>SPLIT</c>, від вищої до
/// нижчої (рядки за межею переїжджають один раз).
/// </remarks>
public static class PartitionBounds
{
    /// <summary>
    /// The far borders of the shared test database: the tests write their rows in the years from 2091 on, most of them in 2097, 2098 and 2099. Each
    /// year gets a partition of its own, 209912 too (the largest load of the tests), and nothing stands after 210001.
    /// </summary>
    /// <remarks>
    /// Without them all these rows lie in the last partition, and the first test that archives an earlier far year (2089, 2092) splits it:
    /// the server moves every row with all indexes in one transaction, and the log grows past the limit of the collection
    /// (measured 27.12: 56 to 168 MB in one split). The same with a gap between two borders: with nothing from 2090 to 2097 a split for 2090
    /// moved the rows of the six years above it (28.12: 88 to 216 MB). A split is one statement, so portions with a checkpoint are no way out.
    /// </remarks>
    public static readonly IReadOnlyList<int> FarBorders = [209001, 209101, 209201, 209301, 209401, 209501, 209601, 209701, 209801, 209901, 209912, 210001];

    /// <summary>Adds <see cref="FarBorders"/>; costs nothing while the database is empty.</summary>
    /// <param name="connectionString">The test database.</param>
    /// <returns>The task.</returns>
    public static Task AddFarBordersAsync(string connectionString) => AddAsync(connectionString, FarBorders);

    /// <summary>Межі на початку кожного місяця від <paramref name="fromPeriodKey"/> до місяця після <paramref name="toPeriodKey"/>.</summary>
    /// <param name="connectionString">Тестова база.</param>
    /// <param name="fromPeriodKey">Перший місяць діапазону архівації.</param>
    /// <param name="toPeriodKey">Останній місяць діапазону архівації.</param>
    /// <returns>Завдання.</returns>
    public static async Task EnsureAsync(string connectionString, int fromPeriodKey, int toPeriodKey)
    {
        var keys = new List<int>();
        for (var key = fromPeriodKey; key <= Next(toPeriodKey); key = Next(key))
        {
            keys.Add(key);
        }

        await AddAsync(connectionString, keys).ConfigureAwait(false);
    }

    private static async Task AddAsync(string connectionString, IEnumerable<int> keys)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        foreach (var key in keys.OrderDescending())
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = $"""
                IF NOT EXISTS (SELECT 1 FROM sys.partition_range_values rv
                                 JOIN sys.partition_functions pf ON pf.function_id = rv.function_id
                                WHERE pf.name = N'pf_ByPeriodKey' AND CAST(rv.value AS int) = {key})
                BEGIN
                    ALTER PARTITION SCHEME ps_ByPeriodKey NEXT USED [DATA_HOT];
                    ALTER PARTITION FUNCTION pf_ByPeriodKey() SPLIT RANGE ({key});
                END
                """;
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    private static int Next(int periodKey)
        => periodKey % 100 >= 12 ? ((periodKey / 100) + 1) * 100 + 1 : periodKey + 1;
}

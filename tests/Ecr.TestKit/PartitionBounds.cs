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

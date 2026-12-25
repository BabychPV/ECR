using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.TestKit;

/// <summary>What a piece of work costs the database on the connection of its context: no time, so a busy computer does not change it.</summary>
/// <param name="Commands">Round trips to the server.</param>
/// <param name="Pages">Logical reads of the session.</param>
public readonly record struct ConnectionCost(long Commands, long Pages)
{
    /// <summary>The cost of <paramref name="work"/>; what it does on connections of its own is not counted.</summary>
    /// <param name="db">Context the work goes through.</param>
    /// <param name="work">The work.</param>
    public static async Task<ConnectionCost> OfAsync(DbContext db, Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(work);
        await db.Database.OpenConnectionAsync().ConfigureAwait(false);
        try
        {
            var connection = (SqlConnection)db.Database.GetDbConnection();
            var before = await PagesAsync(connection).ConfigureAwait(false);
            connection.StatisticsEnabled = true;
            connection.ResetStatistics();
            await work().ConfigureAwait(false);
            var commands = (long)connection.RetrieveStatistics()["ServerRoundtrips"]!;
            connection.StatisticsEnabled = false;
            return new ConnectionCost(commands, await PagesAsync(connection).ConfigureAwait(false) - before);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static async Task<long> PagesAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            "SELECT s.logical_reads FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID", connection);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }
}

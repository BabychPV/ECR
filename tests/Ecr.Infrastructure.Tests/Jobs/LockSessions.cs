// tests/Ecr.Infrastructure.Tests/Jobs/LockSessions.cs
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Breaks the connection of a <see cref="SqlDistributedLock"/> that a test has taken.</summary>
internal static class LockSessions
{
    /// <summary>Ends the session that holds the lock, and returns when the server has given the lock away.</summary>
    /// <param name="connectionString">Database of the test.</param>
    /// <param name="resource">Name of a lock only this test takes.</param>
    public static async Task EndAsync(string connectionString, string resource)
    {
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @session int = (
                    SELECT request_session_id FROM sys.dm_tran_locks
                    WHERE resource_type = 'APPLICATION' AND request_status = 'GRANT' AND resource_database_id = DB_ID()
                      AND CHARINDEX('[' + @resource + ']', resource_description) > 0);
                IF @session IS NULL THROW 50000, 'Nobody holds the lock.', 1;
                DECLARE @kill nvarchar(30) = CONCAT(N'KILL ', @session);
                EXEC (@kill);
                """;
            command.Parameters.AddWithValue("@resource", resource.Length > 32 ? resource[..32] : resource);
            await command.ExecuteNonQueryAsync();
        }

        // Taking the lock waits for exactly that: the server gives it away when the session is gone.
        await using var free = await SqlDistributedLock.AcquireAsync(
            connectionString, resource, TimeSpan.FromSeconds(60), CancellationToken.None);
        Assert.NotNull(free);
    }
}

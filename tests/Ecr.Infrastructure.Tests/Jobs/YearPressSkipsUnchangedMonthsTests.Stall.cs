// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.Stall.cs
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A command of the job that runs into its timeout comes back as "Database stalled" without its text. The tests of this class then name the
/// command and what it waited for, so a red run tells a lock, a wait for memory and a bad plan apart.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private const string LongCommandsSql =
        """
        -- Only the commands of this database: the text of another one opens it (PlanCacheForeignDatabaseTests).
        DECLARE @own TABLE (session_id smallint NOT NULL, request_id int NOT NULL, sql_handle varbinary(64) NOT NULL);
        INSERT @own (session_id, request_id, sql_handle)
        SELECT session_id, request_id, sql_handle
          FROM sys.dm_exec_requests
         WHERE database_id = DB_ID() AND session_id <> @@SPID AND total_elapsed_time > 8000 AND sql_handle IS NOT NULL;
        SELECT CONCAT(N'session ', r.session_id, N', ', r.total_elapsed_time, N' ms, cpu ', r.cpu_time, N' ms, pages ', r.logical_reads,
                      N', waits for ', ISNULL(r.wait_type, N'nothing'), N' ', r.wait_resource, N', blocked by ', r.blocking_session_id,
                      N', memory asked ', g.requested_memory_kb, N' KB, granted ', g.granted_memory_kb, N' KB: ',
                      SUBSTRING(q.text, r.statement_start_offset / 2 + 1, 1500))
          FROM @own AS o
          JOIN sys.dm_exec_requests AS r ON r.session_id = o.session_id AND r.request_id = o.request_id AND r.sql_handle = o.sql_handle
         CROSS APPLY sys.dm_exec_sql_text(o.sql_handle) AS q
          LEFT JOIN sys.dm_exec_query_memory_grants AS g ON g.session_id = r.session_id AND g.request_id = r.request_id
        """;

    /// <summary>Runs a step of the job; when the database stalls, the error names the commands that were running for more than eight seconds.</summary>
    private async Task NamingTheStallAsync(Func<Task> step)
    {
        using var done = new CancellationTokenSource();
        var watch = LongCommandsAsync(done.Token);
        JobDeferredException? stall = null;
        try
        {
            await step();
        }
        catch (JobDeferredException deferred) when (deferred.Message.StartsWith("Database stalled", StringComparison.Ordinal))
        {
            stall = deferred;
        }
        finally
        {
            await done.CancelAsync();
            await watch;
        }

        if (stall is not null)
        {
            throw new InvalidOperationException($"{stall.Message} Long commands, last seen:\n{await watch}", stall);
        }
    }

    /// <summary>The commands that ran long, as they were when last looked at; looks every five seconds until cancelled.</summary>
    private async Task<string> LongCommandsAsync(CancellationToken done)
    {
        var seen = "none";
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), done);
                await using var connection = new SqlConnection(Sql.ConnectionString);
                await connection.OpenAsync(done);
                await using var command = new SqlCommand(LongCommandsSql, connection);
                await using var reader = await command.ExecuteReaderAsync(done);
                var now = new List<string>();
                while (await reader.ReadAsync(done))
                {
                    now.Add(reader.GetString(0));
                }

                seen = now.Count > 0 ? string.Join('\n', now) : seen;
            }
            catch (OperationCanceledException)
            {
                return seen;
            }
            catch (SqlException)
            {
                // Cancelled in the middle of a command, or the server does not answer: what was seen before is still the answer.
                if (done.IsCancellationRequested)
                {
                    return seen;
                }
            }
        }
    }
}

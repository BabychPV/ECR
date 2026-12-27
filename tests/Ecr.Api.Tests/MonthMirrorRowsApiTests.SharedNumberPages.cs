// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberPages.cs
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// Pages of each command of one session, so that a price over its limit names what it is made of. The count of a session is read from another
    /// connection before each command: by then the one before it has ended.
    /// </summary>
    private sealed class CommandPages : IDisposable
    {
        private readonly List<(string Text, long Before)> _commands = [];
        private readonly SqlConnection _asking;
        private readonly SqlClientCommandCounter _listener;
        private readonly int _session;

        public CommandPages(string connectionString, int session)
        {
            _session = session;
            _asking = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
            _asking.Open();
            _listener = new SqlClientCommandCounter(new CommandTally(), command =>
            {
                if (Measuring.Value is { Value: true } measuring && command.Connection is SqlConnection { } used && used.ServerProcessId == _session)
                {
                    measuring.Value = false;   // The question of the test itself is no command of the calculation.
                    try
                    {
                        _commands.Add((command.CommandText, Ask<long>("SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @id")));
                    }
                    finally
                    {
                        measuring.Value = true;
                    }
                }

                return false;
            });
        }

        /// <summary>The commands with their pages, and the statements of the question of the approved months; the last command ends at <paramref name="after"/>.</summary>
        public string Format(long after)
        {
            var text = new StringBuilder();
            for (var i = 0; i < _commands.Count; i++)
            {
                var pages = (i + 1 < _commands.Count ? _commands[i + 1].Before : after) - _commands[i].Before;
                text.Append(CultureInfo.InvariantCulture, $"{pages,7}  {Short(_commands[i].Text)}\n");
            }

            if (_commands.Exists(c => c.Text.Contains("DECLARE @byCalculation", StringComparison.Ordinal)))
            {
                // What the statements do not explain is the declaration of the table variables, and the plan when it was made anew.
                text.Append("the statements of the question of the approved months (pages, plans made for it, plan made at):\n")
                    .Append(Ask<string>(
                        """
                        SELECT ISNULL(STRING_AGG(CONVERT(nvarchar(max), CONCAT(RIGHT(CONCAT(SPACE(7), q.last_logical_reads), 7), N'  ', q.plan_generation_num, N'  ',
                                          CONVERT(nchar(12), q.creation_time, 114), N'  ',
                                          LEFT(SUBSTRING(t.text, q.statement_start_offset / 2 + 1, 400), 400))), NCHAR(30))
                                   WITHIN GROUP (ORDER BY q.statement_start_offset), N'none kept by the server')
                          FROM sys.dm_exec_query_stats AS q
                         CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) AS t
                         CROSS APPLY sys.dm_exec_plan_attributes(q.plan_handle) AS a
                         WHERE a.attribute = N'dbid' AND CONVERT(int, a.value) = DB_ID() AND q.last_logical_reads > 0
                           AND t.text LIKE N'%DECLARE @byCalculation bit%' AND t.text NOT LIKE N'%dm_exec_query_stats%'
                        """).Split('\u001e').Select(Short).Aggregate((a, b) => $"{a}\n{b}")).Append('\n');
            }

            return text.ToString();
        }

        public void Dispose()
        {
            _listener.Dispose();
            _asking.Dispose();
        }

        private static string Short(string text)
        {
            var line = Regex.Replace(text.Trim(), @"\s+", " ");
            return line.Length > 170 ? line[..170] : line;
        }

        private T Ask<T>(string sql)
        {
            using var command = _asking.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@id", _session);
            return (T)command.ExecuteScalar()!;
        }
    }
}

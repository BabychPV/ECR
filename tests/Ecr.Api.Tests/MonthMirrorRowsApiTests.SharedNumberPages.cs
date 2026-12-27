// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberPages.cs
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorSharedNumberWaysTests
{
    /// <summary>
    /// Pages of each command of one session, so that a price over its limit names what it is made of. The count of a session is read from another
    /// connection before each command: by then the one before it has ended.
    /// <para>
    /// A command that declares table variables counts with the pages of its statements. Its session also reads the catalogue of tempdb for the
    /// variables, and more than twice as much whenever the server makes the plan anew. Both depend on the server at that moment, neither on the
    /// document: they are printed, not judged.
    /// </para>
    /// <para>
    /// Judged are the commands that name the approvals, and those the calculation does not send without an approved month. Any other command is the
    /// same with and without them; what it reads follows the plan the server has kept, for example that of the cells of a table.
    /// </para>
    /// </summary>
    private sealed partial class CommandPages : IDisposable
    {
        private readonly List<(string Text, long Before)> _commands = [];
        private readonly SqlConnection _asking;
        private readonly SqlClientCommandCounter _listener;
        private readonly int _session;
        private readonly DateTime _since;

        public CommandPages(string connectionString, int session)
        {
            _session = session;
            _asking = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
            _asking.Open();
            _since = Ask<DateTime>("SELECT SYSDATETIME()");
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

        /// <summary>The kinds of commands of this session: their texts without the numbers in them.</summary>
        public HashSet<string> Kinds => [.. _commands.Select(c => Kind(c.Text))];

        /// <summary>
        /// The pages that are judged, those of the other commands, and all commands with theirs; the last command ends at <paramref name="after"/>. No pages when the server did not
        /// keep the plan of a judged command, so that nobody knows them.
        /// </summary>
        /// <param name="after">Pages of the session after the last command.</param>
        /// <param name="withoutApprovals">The kinds of commands sent without an approved month.</param>
        public (long? Pages, long Others, string Table) Read(long after, HashSet<string> withoutApprovals)
        {
            var (sum, others, text) = ((long?)0, 0L, new StringBuilder());
            for (var i = 0; i < _commands.Count; i++)
            {
                var session = (i + 1 < _commands.Count ? _commands[i + 1].Before : after) - _commands[i].Before;
                var pages = TableVariable().IsMatch(_commands[i].Text) ? StatementPages(_commands[i].Text) : session;
                var judged = _commands[i].Text.Contains("Approval", StringComparison.Ordinal) || !withoutApprovals.Contains(Kind(_commands[i].Text));
                sum = judged ? sum + pages : sum;
                others += judged ? 0 : pages ?? session;
                text.Append(CultureInfo.InvariantCulture, $"{pages,7} {(judged ? '*' : ' ')} {(pages == session ? string.Empty : $"(session {session})  ")}{Short(_commands[i].Text)}\n");
            }

            if (_commands.Exists(c => c.Text.Contains("DECLARE @byCalculation", StringComparison.Ordinal)))
            {
                // What the statements do not explain is the declaration of the table variables, and the plan when it was made anew.
                text.Append("the statements of the question of the approved months (pages, plans made for it, plan made at):\n")
                    .Append(Ask<string>(
                        OwnPlans + """
                        SELECT ISNULL(STRING_AGG(CONVERT(nvarchar(max), CONCAT(RIGHT(CONCAT(SPACE(7), q.last_logical_reads), 7), N'  ', q.plan_generation_num, N'  ',
                                          CONVERT(nchar(12), q.creation_time, 114), N'  ',
                                          LEFT(SUBSTRING(t.text, q.statement_start_offset / 2 + 1, 400), 400))), NCHAR(30))
                                   WITHIN GROUP (ORDER BY q.statement_start_offset), N'none kept by the server')
                          FROM @own AS q
                         CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) AS t
                         WHERE q.last_logical_reads > 0
                           AND t.text LIKE N'%DECLARE @byCalculation bit%' AND t.text NOT LIKE N'%dm_exec_query_stats%'
                        """).Split('\u001e').Select(Short).Aggregate((a, b) => $"{a}\n{b}")).Append('\n');
            }

            return (sum, others, text.ToString());
        }

        /// <summary>The statements of this database first: the text of a plan opens the database it belongs to, and another test run may be closing its own (<see cref="PlanCache"/>).</summary>
        private const string OwnPlans = """
            SET NOCOUNT ON;
            DECLARE @own TABLE (sql_handle varbinary(64), statement_start_offset int, last_logical_reads bigint, plan_generation_num bigint,
                                creation_time datetime, last_execution_time datetime);
            INSERT @own
            SELECT s.sql_handle, s.statement_start_offset, s.last_logical_reads, s.plan_generation_num, s.creation_time, s.last_execution_time
              FROM sys.dm_exec_query_stats AS s
             CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) AS a
             WHERE a.attribute = N'dbid' AND TRY_CONVERT(int, a.value) = DB_ID() AND s.last_execution_time >= @since;

            """;

        /// <summary>Pages of the statements of a command that has just run, each at its last run; none when the server did not keep the plan.</summary>
        /// <remarks>The text is compared, not searched for: CHARINDEX looks for 4,000 characters at the most and refuses a longer command.</remarks>
        private long? StatementPages(string command)
            => Ask<long>(
                OwnPlans + """
                SELECT ISNULL(SUM(x.Pages), -1)
                  FROM (SELECT q.last_logical_reads AS Pages,
                               ROW_NUMBER() OVER (PARTITION BY q.statement_start_offset ORDER BY q.last_execution_time DESC) AS N
                          FROM @own AS q
                         CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) AS t
                         WHERE RIGHT(t.text, LEN(@command + N'.') - 1) = @command) AS x
                 WHERE x.N = 1
                """, command) is var pages and >= 0 ? pages : null;

        private static string Kind(string text) => Regex.Replace(text, "[0-9]+", "0");

        [GeneratedRegex(@"\bDECLARE\s+@\w+\s+TABLE\b", RegexOptions.IgnoreCase)]
        private static partial Regex TableVariable();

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

        private T Ask<T>(string sql, string text = "")
        {
            using var command = _asking.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@id", _session);
            command.Parameters.Add(new SqlParameter("@since", SqlDbType.DateTime2) { Value = _since == default ? DateTime.UnixEpoch : _since });
            command.Parameters.Add(new SqlParameter("@command", SqlDbType.NVarChar, -1) { Value = text });
            return (T)command.ExecuteScalar()!;
        }
    }
}

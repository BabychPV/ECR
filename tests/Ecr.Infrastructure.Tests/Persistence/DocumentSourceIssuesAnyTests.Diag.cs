// TEMP, never merged
#pragma warning disable
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class DocumentSourceIssuesAnyTests
{
    private readonly StringBuilder diag = new();

    private static async Task<long> DiagPagesAsync(DbConnection c)
    {
        await using var q = c.CreateCommand();
        q.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id=@@SPID";
        return Convert.ToInt64(await q.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private sealed class Marks(List<(string Text, long At)> log) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            log.Add((command.CommandText, await DiagPagesAsync(command.Connection!)));
            return result;
        }
    }

    private async Task DiagAsync(string label, Func<EcrDbContext, Task> ask)
    {
        var log = new List<(string Text, long At)>();
        await using var db = sql.CreateContext(new Marks(log));
        db.Database.SetCommandTimeout(300);
        await db.Database.OpenConnectionAsync();
        var c = db.Database.GetDbConnection();
        var o = new StringBuilder("== " + label + ": session pages");
        for (var i = 0; i < 6; i++) { log.Clear(); var b = await DiagPagesAsync(c); await ask(db); o.Append(' ').Append(await DiagPagesAsync(c) - b); }
        var end = await DiagPagesAsync(c);
        for (var i = 0; i < log.Count; i++)
        {
            var text = Regex.Replace(log[i].Text, @"\s+", " ");
            o.Append('\n').Append((i + 1 < log.Count ? log[i + 1].At : end) - log[i].At).Append(" | ").Append(text[..Math.Min(170, text.Length)]);
        }

        o.Append('\n');
        diag.Append(o);
    }
}

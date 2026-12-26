using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.TestKit;

/// <summary>
/// The logical reads of one session, for each statement of Entity Framework between <see cref="Start"/> and <see cref="Stop"/>: a price test that turns red
/// says which statement reads more.
/// </summary>
/// <remarks>
/// The counter of the session is read before each statement, when no reader is open, and what was added belongs to the statement before. The messages of
/// <c>STATISTICS IO</c> are lost when a reader is closed. The question itself reads no page.
/// </remarks>
public sealed class SessionPages : DbCommandInterceptor
{
    private readonly List<(string Statement, long Pages)> _statements = [];
    private DbConnection? _connection;
    private string? _running;
    private long _soFar;

    /// <summary>Begins to count on an open connection.</summary>
    /// <param name="connection">The connection of the context.</param>
    public void Start(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _statements.Clear();
        _running = null;
        _connection = connection;
        _soFar = SoFar(connection);
    }

    /// <summary>Ends to count.</summary>
    /// <returns>The pages of all statements together.</returns>
    public long Stop()
    {
        Close();
        _connection = null;
        return _statements.Sum(s => s.Pages);
    }

    /// <summary>The statements whose pages are not the same in the two counts, the largest difference first.</summary>
    /// <param name="before">The first count.</param>
    /// <param name="after">The second one, of the same call.</param>
    /// <returns>One line for each statement; the pages are those of all its executions.</returns>
    public static string Compare(SessionPages before, SessionPages after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var first = before.ByStatement();
        var second = after.ByStatement();
        return string.Join('\n', first.Keys.Union(second.Keys)
            .Select(k => (Statement: k, Before: first.GetValueOrDefault(k), After: second.GetValueOrDefault(k)))
            .Where(s => s.Before != s.After)
            .OrderByDescending(s => Math.Abs(s.After - s.Before))
            .Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Before} -> {s.After}: {s.Statement}")));
    }

    /// <inheritdoc/>
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_connection is not null && ReferenceEquals(command.Connection, _connection))
        {
            Close();
            _running = Short(command.CommandText);
        }

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    private Dictionary<string, long> ByStatement()
        => _statements.GroupBy(s => s.Statement).ToDictionary(g => g.Key, g => g.Sum(s => s.Pages));

    private void Close()
    {
        var now = SoFar(_connection!);
        if (_running is not null || now > _soFar)
        {
            _statements.Add((_running ?? "(not a query)", now - _soFar));
        }

        _soFar = now;
        _running = null;
    }

    private static long SoFar(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string Short(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 400 ? line : string.Concat(line.AsSpan(0, 250), " ... ", line.AsSpan(line.Length - 145));
    }
}

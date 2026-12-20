// src/Ecr.Infrastructure/Persistence/RecalcQueryHintInterceptor.cs
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// PR4 (SQL profile W1): the reads of a recalculation execution are small OLTP queries, and with the server default
/// (cost threshold 5, MAXDOP 0) SQL Server ran them as parallel plans, doubling SQL CPU. Inside
/// <see cref="RecalcQueryScope"/> every single-statement <c>SELECT</c>/<c>WITH</c> reader gets
/// <c>OPTION (MAXDOP n)</c>, with n from <see cref="MaxDopKey"/>, capped by the server/database MAXDOP (never raised above
/// it; 0 — no hint). Batches, writes and commands that already carry <c>OPTION (</c> are left as they are.
/// </summary>
public sealed partial class RecalcQueryHintInterceptor(int maxDop) : DbCommandInterceptor
{
    /// <summary>Configuration key of the hint.</summary>
    public const string MaxDopKey = "Jobs:Recalculation:QueryMaxDop";

    /// <summary>Fallback, equal to appsettings.json (pinned by a test): serial plans for the OLTP path.</summary>
    public const int DefaultMaxDop = 1;

    /// <summary>True when <paramref name="commandText"/> is a single query statement the hint can be appended to.</summary>
    /// <param name="commandText">Command text.</param>
    /// <returns>Whether the hint applies.</returns>
    internal static bool IsCandidate(string commandText)
    {
        if (commandText.Contains(';', StringComparison.Ordinal)
            || commandText.Contains("OPTION (", StringComparison.OrdinalIgnoreCase)
            || commandText.Contains("OPTION(", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // EF tags come first as "-- ..." lines; the statement starts after them.
        var span = commandText.AsSpan().TrimStart();
        while (span.StartsWith("--", StringComparison.Ordinal))
        {
            var end = span.IndexOf('\n');
            span = end < 0 ? [] : span[(end + 1)..].TrimStart();
        }

        if (!span.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && !span.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // #1358 review: a statement-level IF/BEGIN/WHILE/GOTO/EXEC (at the start of a line) makes it a batch even without ';'
        // — no hint. CASE ... END is an expression and keeps the hint (END is not a keyword here). Bracketed identifiers
        // ([If], [Exec]) are column names, not keywords.
        var bare = BracketedIdentifier().Replace(commandText, string.Empty);
        return !ControlFlowKeyword().IsMatch(bare);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\[[^\]]*\]")]
    private static partial System.Text.RegularExpressions.Regex BracketedIdentifier();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^\s*(BEGIN|IF|EXEC|EXECUTE|GOTO|WHILE)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex ControlFlowKeyword();

    /// <summary>Appends the hint when the command is a candidate and the effective DOP is positive.</summary>
    /// <param name="commandText">Command text.</param>
    /// <param name="effective">Effective MAXDOP, or <c>null</c> for no hint.</param>
    /// <returns>The command text to run.</returns>
    internal static string Apply(string commandText, int? effective)
        => effective is > 0 && IsCandidate(commandText)
            ? commandText.TrimEnd()
              + string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\nOPTION (MAXDOP {effective.Value})")
            : commandText;

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (maxDop > 0 && RecalcQueryScope.Active && IsCandidate(command.CommandText) && command.Connection is { } connection)
        {
            var dop = StaleMapQueryHintInterceptor.ServerDopOf(connection, command.Transaction);
            command.CommandText = Apply(command.CommandText, StaleMapQueryHintInterceptor.EffectiveMaxDop(maxDop, dop));
        }

        return base.ReaderExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (maxDop > 0 && RecalcQueryScope.Active && IsCandidate(command.CommandText) && command.Connection is { } connection)
        {
            var dop = await StaleMapQueryHintInterceptor
                .ServerDopOfAsync(connection, command.Transaction, cancellationToken)
                .ConfigureAwait(false);
            command.CommandText = Apply(command.CommandText, StaleMapQueryHintInterceptor.EffectiveMaxDop(maxDop, dop));
        }

        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Marks the queries of one recalculation execution (async flow): <see cref="RecalcQueryHintInterceptor"/> hints only
/// inside it, so interactive reads and reports keep the server defaults.
/// </summary>
public static class RecalcQueryScope
{
    private static readonly AsyncLocal<int> Depth = new();

    /// <summary>Whether the current async flow is inside a recalculation execution.</summary>
    public static bool Active => Depth.Value > 0;

    /// <summary>Enters the scope until the returned token is disposed.</summary>
    /// <returns>Scope token.</returns>
    public static IDisposable Enter()
    {
        Depth.Value++;
        return new Exit();
    }

    private sealed class Exit : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                Depth.Value--;
            }
        }
    }
}

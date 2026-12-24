using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// What failed and where, for the log: the kinds of the exceptions, the number of the server's error (-2 is a command timeout, 1205 a
/// deadlock) and the methods of the application it came through. ⛔ Never the text of the failure: the server puts names and values into it.
/// </summary>
internal static class FailureWithoutItsText
{
    /// <summary>The innermost methods are enough to say what was waited for.</summary>
    private const int MaxMethods = 4;

    /// <summary>The description of a failure.</summary>
    /// <param name="exception">Failure.</param>
    public static string Of(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var kinds = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            kinds.Add(current is SqlException sql ? $"{nameof(SqlException)} {sql.Number}" : current.GetType().Name);
        }

        // Without the files and lines the trace appends after " in ".
        var methods = (exception.StackTrace ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains(" Ecr.", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf("Ecr.", StringComparison.Ordinal))..].Split('(')[0])
            .Take(MaxMethods);

        return $"{string.Join(" <- ", kinds)} at {string.Join(" <- ", methods)}";
    }
}

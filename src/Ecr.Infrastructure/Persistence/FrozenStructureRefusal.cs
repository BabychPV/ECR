using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Persistence;

/// <summary>The refusal of the triggers of <c>10-triggers.sql</c>: the structure of a published or withdrawn version is not changed.</summary>
public static class FrozenStructureRefusal
{
    /// <summary>What every text of these triggers carries. The number alone does not tell: other statements throw 50001 too.</summary>
    private const string Mark = "[ECR-TMPL-0409";

    /// <summary>Whether the error, or one it wraps, is such a refusal.</summary>
    /// <param name="exception">The error.</param>
    public static bool Is(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql && sql.Message.Contains(Mark, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

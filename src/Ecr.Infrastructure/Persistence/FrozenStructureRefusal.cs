using System.Collections.Frozen;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Persistence;

/// <summary>The refusal of the triggers of <c>10-triggers.sql</c>: the structure of a published or withdrawn version is not changed.</summary>
public static class FrozenStructureRefusal
{
    /// <summary>The numbers these triggers throw; the list with their meaning is at the top of <c>10-triggers.sql</c>.</summary>
    private static readonly FrozenSet<int> Numbers = new[] { 50001, 50002, 50003, 50004, 50005, 50006, 50007, 50008 }.ToFrozenSet();

    /// <summary>Whether the error, or one it wraps, is such a refusal.</summary>
    /// <param name="exception">The error.</param>
    public static bool Is(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql && Numbers.Contains(sql.Number))
            {
                return true;
            }
        }

        return false;
    }
}

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Asks the database whether a foreign key already rules out a child row without its parent.</summary>
public static class TrustedForeignKey
{
    /// <summary>
    /// Whether an enabled and TRUSTED foreign key ties every given child column to its parent column, so that a child row without a
    /// parent cannot exist.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="childTable">Child table, <c>schema.Table</c>.</param>
    /// <param name="parentTable">Parent table, <c>schema.Table</c>.</param>
    /// <param name="columns">Pairs of a child column and the parent column it is compared with.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// The key is found by its tables and columns, not by name. A key over more columns guarantees more, so it counts too; a key with a
    /// nullable child column does not, because SQL Server does not check a row with <c>NULL</c> in it. A key this login cannot see
    /// counts as absent: the caller then reads the data.
    /// </remarks>
    public static async Task<bool> GuaranteesAsync(
        EcrDbContext db,
        string childTable,
        string parentTable,
        IReadOnlyList<(string Child, string Parent)> columns,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentOutOfRangeException.ThrowIfZero(columns.Count);

        var parameters = new List<SqlParameter> { new("@child", childTable), new("@parent", parentTable) };
        var pairs = new List<string>(columns.Count);
        for (var i = 0; i < columns.Count; i++)
        {
            parameters.Add(new SqlParameter($"@c{i}", columns[i].Child));
            parameters.Add(new SqlParameter($"@p{i}", columns[i].Parent));
            pairs.Add($"""
                AND EXISTS (SELECT 1 FROM sys.foreign_key_columns AS k
                             WHERE k.constraint_object_id = fk.object_id
                               AND COL_NAME(k.parent_object_id, k.parent_column_id) = @c{i}
                               AND COL_NAME(k.referenced_object_id, k.referenced_column_id) = @p{i})
                """);
        }

        var sql = $"""
            SELECT COUNT(*) AS [Value]
              FROM sys.foreign_keys AS fk
             WHERE fk.parent_object_id = OBJECT_ID(@child)
               AND fk.referenced_object_id = OBJECT_ID(@parent)
               AND fk.is_disabled = 0
               AND fk.is_not_trusted = 0
               AND NOT EXISTS (SELECT 1 FROM sys.foreign_key_columns AS k
                                 JOIN sys.columns AS c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id
                                WHERE k.constraint_object_id = fk.object_id AND c.is_nullable = 1)
               {string.Join('\n', pairs)}
            """;

        return await db.Database.SqlQueryRaw<int>(sql, [.. parameters]).SingleAsync(ct).ConfigureAwait(false) > 0;
    }
}

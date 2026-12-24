using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>What a foreign key guarantees now.</summary>
public enum ForeignKeyGuarantee
{
    /// <summary>There is no such key, or this login cannot see it.</summary>
    Missing,

    /// <summary>The key is switched off: new rows are not checked either.</summary>
    Disabled,

    /// <summary>New rows are checked, the rows from before were not.</summary>
    Untrusted,

    /// <summary>Every row is checked.</summary>
    Trusted,
}

/// <summary>Asks the database whether a foreign key already rules out a child row without its parent.</summary>
public static class TrustedForeignKey
{
    /// <summary>
    /// The strongest key that ties every given child column to its parent column. Only an enabled and TRUSTED one
    /// (<see cref="ForeignKeyGuarantee.Trusted"/>) means that a child row without a parent cannot exist.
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
    public static async Task<(ForeignKeyGuarantee Guarantee, string? Name)> StateAsync(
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
            SELECT TOP (1) fk.name AS [Name], fk.is_disabled AS IsDisabled, fk.is_not_trusted AS IsNotTrusted
              FROM sys.foreign_keys AS fk
             WHERE fk.parent_object_id = OBJECT_ID(@child)
               AND fk.referenced_object_id = OBJECT_ID(@parent)
               AND NOT EXISTS (SELECT 1 FROM sys.foreign_key_columns AS k
                                 JOIN sys.columns AS c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id
                                WHERE k.constraint_object_id = fk.object_id AND c.is_nullable = 1)
               {string.Join('\n', pairs)}
             ORDER BY fk.is_disabled, fk.is_not_trusted
            """;

        var found = await db.Database.SqlQueryRaw<KeyRow>(sql, [.. parameters]).ToListAsync(ct).ConfigureAwait(false);
        return found switch
        {
            [] => (ForeignKeyGuarantee.Missing, null),
            [{ IsDisabled: true } key] => (ForeignKeyGuarantee.Disabled, key.Name),
            [{ IsNotTrusted: true } key] => (ForeignKeyGuarantee.Untrusted, key.Name),
            _ => (ForeignKeyGuarantee.Trusted, found[0].Name),
        };
    }

    private sealed record KeyRow(string Name, bool IsDisabled, bool IsNotTrusted);
}

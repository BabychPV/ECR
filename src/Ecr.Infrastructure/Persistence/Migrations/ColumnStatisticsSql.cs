using System.Security.Cryptography;
using System.Text;

namespace Ecr.Infrastructure.Persistence.Migrations;

/// <summary>Statistics made by hand on columns that a migration removes.</summary>
/// <remarks>
/// <c>sp_createstats</c> gives every column of the database one, and a column does not go while it is there: Msg 5074 stops the way back halfway. The statistics
/// the server makes by itself go with the column. A migration that removes a column runs this first.
/// </remarks>
internal static class ColumnStatisticsSql
{
    /// <summary>T-SQL that removes them; run again, or where there are none, it changes nothing.</summary>
    /// <param name="table">The table with its schema.</param>
    /// <param name="columns">The columns that go.</param>
    public static string Drop(string table, params string[] columns)
    {
        var drop = Variable(table, columns);
        return $"""
            DECLARE {drop} nvarchar(max) = N'';
            SELECT {drop} += N'DROP STATISTICS {table}.' + QUOTENAME(s.name) + N';'
              FROM sys.stats AS s
             WHERE s.object_id = OBJECT_ID(N'{table}') AND s.user_created = 1
               AND EXISTS (SELECT 1 FROM sys.stats_columns AS k
                            WHERE k.object_id = s.object_id AND k.stats_id = s.stats_id
                              AND COL_NAME(k.object_id, k.column_id) IN ({string.Join(", ", columns.Select(c => $"N'{c}'"))}));
            IF {drop} <> N'' EXEC sys.sp_executesql {drop};
            """;
    }

    /// <summary>
    /// A name of its own for each table and its columns: in the script of the way back the statements of one migration share a batch, and the same name declared
    /// twice stops it (Msg 134). At most 128 characters; a longer name keeps its beginning and ends with a hash of the whole.
    /// </summary>
    internal static string Variable(string table, params string[] columns)
    {
        var whole = string.Join('_', [table, .. columns]);
        var name = "@dropStatistics_" + string.Concat(whole.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
        return name.Length <= 128 ? name : $"{name[..111]}_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(whole)))[..16]}";
    }
}

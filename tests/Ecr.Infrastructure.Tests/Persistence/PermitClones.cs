// tests/Ecr.Infrastructure.Tests/Persistence/PermitClones.cs
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>Many permits for the counts: copies of one permit with the rows of its tables, each with a number of its own.</summary>
internal static class PermitClones
{
    private const string Text = """
        SET NOCOUNT ON;
        SELECT DISTINCT x.Id INTO #src
          FROM (SELECT @permit AS Id
                UNION ALL
                SELECT v.RegistryEntryId
                  FROM dic.RegistryValue AS v JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId AND f.RelationKind = 1
                 WHERE v.ValueRefEntryId = @permit) AS x;
        CREATE TABLE #map (N int NOT NULL, OldId bigint NOT NULL, NewId bigint NOT NULL, PRIMARY KEY (N, OldId));
        MERGE dic.RegistryEntry AS t
        USING (SELECT n.N, e.*
                 FROM (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                CROSS JOIN #src AS s
                 JOIN dic.RegistryEntry AS e ON e.Id = s.Id) AS s ON 1 = 0
        WHEN NOT MATCHED THEN
          INSERT (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, Ordinal, IsActive, IsDeleted, ParentEntryId, CreatedAt, CreatedByUserId, LevelId)
          VALUES (s.RegistryDefId, CONCAT(@tag, s.N, N'_', s.Id), s.DisplayL10n, s.ValidFrom, s.ValidTo, s.Ordinal, s.IsActive, 0, s.ParentEntryId,
                  s.CreatedAt, s.CreatedByUserId, s.LevelId)
        OUTPUT s.N, s.Id, inserted.Id INTO #map (N, OldId, NewId);
        INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueNumeric, ValueString, ValueDate, ValueBool, ValueRefEntryId, ValueUnitId)
        SELECT m.NewId, v.RegistryFieldDefId, v.ValueNumeric,
               CASE WHEN f.SystemRole = N'permit.number' THEN CONCAT(v.ValueString, N'-', @tag, m.N) ELSE v.ValueString END,
               v.ValueDate, v.ValueBool, COALESCE(r.NewId, v.ValueRefEntryId), v.ValueUnitId
          FROM #map AS m
          JOIN dic.RegistryValue AS v ON v.RegistryEntryId = m.OldId
          JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
          LEFT JOIN #map AS r ON r.N = m.N AND r.OldId = v.ValueRefEntryId;
        DROP TABLE #src; DROP TABLE #map;
        UPDATE STATISTICS dic.RegistryEntry; UPDATE STATISTICS dic.RegistryValue;
        """;

    /// <summary>The code of a copy starts with the tag of its test and ends with the id of what was copied.</summary>
    private const string RemoveText = """
        SET NOCOUNT ON; SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        SELECT e.Id, e.RegistryDefId INTO #copies FROM dic.RegistryEntry AS e WHERE LEFT(e.Code, LEN(@tag)) = @tag;
        DELETE FROM dic.RegistryEntryKey WHERE RegistryEntryId IN (SELECT Id FROM #copies);
        DELETE FROM dic.RegistryValue WHERE RegistryEntryId IN (SELECT Id FROM #copies);
        DELETE FROM dic.RegistryEntry WHERE Id IN (SELECT Id FROM #copies);
        COMMIT;
        SELECT COUNT(*) FROM #copies WHERE RegistryDefId = (SELECT RegistryDefId FROM dic.RegistryEntry WHERE Id = @permit);
        DROP TABLE #copies;
        """;

    public static async Task AddAsync(SqlConnection connection, SqlTransaction? transaction, long permitId, int count, string tag)
    {
        await using var command = new SqlCommand(Text, connection, transaction) { CommandTimeout = 120 };
        command.Parameters.AddWithValue("@permit", permitId);
        command.Parameters.AddWithValue("@count", count);
        command.Parameters.AddWithValue("@tag", tag);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>Removes the copies again, with their rows and values.</summary>
    /// <returns>How many permits there were: the copies of <paramref name="permitId"/> itself, without the rows of the tables.</returns>
    public static async Task<int> RemoveAsync(SqlConnection connection, long permitId, string tag)
    {
        await using var command = new SqlCommand(RemoveText, connection) { CommandTimeout = 120 };
        command.Parameters.AddWithValue("@permit", permitId);
        command.Parameters.AddWithValue("@tag", tag);
        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    /// <summary>Pages read by the session so far: the messages of <c>STATISTICS IO</c> don't reach an asynchronous reader.</summary>
    public static async Task<long> PagesAsync(SqlConnection connection, SqlTransaction? transaction = null)
    {
        await using var command = new SqlCommand("SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID", connection, transaction);
        return (long)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    /// <summary>
    /// 1, 250 and 1,000 permits: four times as many may cost about four times as many pages (6 with a margin), not sixteen times.
    /// </summary>
    public static bool InProportion(long one, long quarter, long thousand) => thousand - one <= (6 * Math.Max(quarter - one, 0)) + 2000;
}

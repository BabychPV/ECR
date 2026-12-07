using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Власна база тесту, піднята з копії першої бази процесу (<c>SqlServerFixture.Template.cs</c>), — та сама база, яку
/// дає повне розгортання: ті самі обʼєкти, колонки, тексти модулів, файлові групи, параметри бази й кількість рядків.
/// </summary>
/// <remarks>
/// ⚠ Порівнюється з ПОВНІСТЮ розгорнутою власною базою (шаблон вимкнено змінною на час її створення), а не зі
/// спільною базою колекції: ту вже змінили інші тести.
/// Мутація: у <c>TryRestoreFromTemplateAsync</c> відновлювати не ту копію або знімати копію після першого тесту —
/// відбитки розходяться; завжди повертати <c>null</c> — червоний асерт лічильника.
/// </remarks>
[Collection("SqlServer")]
public sealed class SqlServerFixtureTemplateTests(SqlServerFixture sql)
{
    private const string TemplateVariable = "ECR_TEST_DB_TEMPLATE";

    /// <summary>Відбиток бази: по рядку на обʼєкт, колонку, модуль, файлову групу, таблицю з рядками, параметр.</summary>
    private const string Fingerprint = """
        SELECT N'obj|' + s.name + N'.' + o.name + N'|' + o.type COLLATE DATABASE_DEFAULT AS Line
          FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id
         WHERE o.is_ms_shipped = 0
           AND o.name NOT LIKE N'%[_][_]%[0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F]'
        UNION ALL
        SELECT N'col|' + s.name + N'.' + o.name + N'.' + c.name + N'|' + t.name + N'|'
               + CAST(c.max_length AS nvarchar(10)) + N'|' + CAST(c.precision AS nvarchar(10)) + N'|'
               + CAST(c.scale AS nvarchar(10)) + N'|' + CAST(c.is_nullable AS nvarchar(1))
          FROM sys.columns AS c
          JOIN sys.objects AS o ON o.object_id = c.object_id
          JOIN sys.schemas AS s ON s.schema_id = o.schema_id
          JOIN sys.types AS t ON t.user_type_id = c.user_type_id
         WHERE o.is_ms_shipped = 0
        UNION ALL
        SELECT N'mod|' + s.name + N'.' + o.name + N'|' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', m.definition), 2)
          FROM sys.sql_modules AS m
          JOIN sys.objects AS o ON o.object_id = m.object_id
          JOIN sys.schemas AS s ON s.schema_id = o.schema_id
         WHERE o.is_ms_shipped = 0
        UNION ALL
        SELECT N'fg|' + name FROM sys.filegroups
        UNION ALL
        SELECT N'pf|' + f.name + N'|' + CAST(f.fanout AS nvarchar(10)) FROM sys.partition_functions AS f
        UNION ALL
        SELECT N'rows|' + s.name + N'.' + o.name + N'|' + CAST(SUM(p.rows) AS nvarchar(20))
          FROM sys.partitions AS p
          JOIN sys.objects AS o ON o.object_id = p.object_id
          JOIN sys.schemas AS s ON s.schema_id = o.schema_id
         WHERE o.is_ms_shipped = 0 AND o.type = 'U' AND p.index_id IN (0, 1)
         GROUP BY s.name, o.name
        UNION ALL
        SELECT N'db|' + CAST(d.is_read_committed_snapshot_on AS nvarchar(1)) + N'|' + d.collation_name + N'|'
               + d.recovery_model_desc + N'|' + CAST(d.compatibility_level AS nvarchar(5))
          FROM sys.databases AS d WHERE d.database_id = DB_ID()
        UNION ALL
        SELECT N'log|' + CASE WHEN r.last_log_backup_lsn IS NULL THEN N'журнал звільняється на CHECKPOINT'
                              ELSE N'журнал чекає копії (ланцюжок)' END
          FROM sys.database_recovery_status AS r WHERE r.database_id = DB_ID()
        UNION ALL
        SELECT N'mig|' + MigrationId FROM dbo.__EFMigrationsHistory;
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task База_з_копії_має_той_самий_відбиток_що_й_повністю_розгорнута()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(TemplateVariable), "0", StringComparison.Ordinal))
        {
            return;   // шаблон вимкнено оточенням — порівнювати нічого
        }

        // ⚠ Колекція SqlServer послідовна: поки змінна стоїть у «0», власних баз ніхто інший не створює.
        var full = SqlServerFixture.WithOwnDatabase("_tplfull");
        Environment.SetEnvironmentVariable(TemplateVariable, "0");
        try
        {
            await full.InitializeAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(TemplateVariable, null);
        }

        var cloned = SqlServerFixture.WithOwnDatabase("_tplclone");
        try
        {
            var before = SqlServerFixture.RestoredFromTemplate;
            await cloned.InitializeAsync();

            Assert.True(
                SqlServerFixture.RestoredFromTemplate == before + 1,
                "власна база мала піднятися з копії першої бази процесу (BACKUP/RESTORE не спрацював?)");

            var expected = await ReadAsync(full.ConnectionString, Fingerprint);
            var actual = await ReadAsync(cloned.ConnectionString, Fingerprint);

            Assert.True(expected.Count > 500, $"відбиток підозріло малий: {expected.Count} рядків");
            var missing = expected.Except(actual, StringComparer.Ordinal).Take(15).ToList();
            var extra = actual.Except(expected, StringComparer.Ordinal).Take(15).ToList();
            Assert.True(
                missing.Count == 0 && extra.Count == 0,
                $"немає в копії: {string.Join("; ", missing)}\nзайве в копії: {string.Join("; ", extra)}");

            // ⛔ Знята копія не має змінити базу-джерело: спільна база колекції й далі звільняє журнал сама (прогін
            // 47904582268: звичайна копія почала ланцюжок, журнал виріс до 280 МБ, колекція впала цілком).
            var sharedLog = await ReadAsync(sql.ConnectionString, """
                SELECT CASE WHEN r.last_log_backup_lsn IS NULL THEN N'ok' ELSE N'ланцюжок' END AS Line
                  FROM sys.database_recovery_status AS r WHERE r.database_id = DB_ID();
                """);
            Assert.Equal(["ok"], sharedLog);
            Assert.Contains(actual, l => l == "log|журнал звільняється на CHECKPOINT");

            // Файли нової бази — власні: логічні імена й шляхи несуть ЇЇ імʼя, а не імʼя бази-джерела.
            var files = await ReadAsync(
                cloned.ConnectionString, "SELECT name + N'|' + physical_name AS Line FROM sys.database_files;");
            Assert.Contains(files, f => f.Contains(cloned.DatabaseName, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(
                files,
                f => f.Replace(cloned.DatabaseName, string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Contains(BaseName(cloned.DatabaseName), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await cloned.DisposeAsync();
            await full.DisposeAsync();
        }
    }

    /// <summary>Імʼя спільної бази процесу: імʼя власної без суфікса.</summary>
    private static string BaseName(string ownDatabase) =>
        ownDatabase[..^"_tplclone".Length];

    private static async Task<List<string>> ReadAsync(string connectionString, string sql)
    {
        var lines = new List<string>();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        lines.Sort(StringComparer.Ordinal);
        return lines;
    }
}

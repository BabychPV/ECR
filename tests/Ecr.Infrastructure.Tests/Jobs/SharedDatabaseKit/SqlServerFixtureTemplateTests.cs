using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs.SharedDatabaseKit;

/// <summary>
/// Власна база тесту, піднята з копії першої бази процесу (<c>SqlServerFixture.Template.cs</c>), — та сама база, яку
/// дає повне розгортання: ті самі обʼєкти, колонки, тексти модулів, файлові групи, параметри бази й кількість рядків.
/// </summary>
/// <remarks>
/// ⚠ Порівнюється з ПОВНІСТЮ розгорнутою власною базою (шаблон вимкнено змінною на час її створення), а не зі
/// спільною базою колекції: ту вже змінили інші тести.
/// Мутація: у <c>TryRestoreFromTemplateAsync</c> відновлювати не ту копію або знімати копію після першого тесту —
/// відбитки розходяться; завжди повертати <c>null</c> — червоний асерт лічильника.
/// ⚠ Here and not under Persistence only because of the time: the tests of the kit build whole databases (3.6 minutes of CI), and the parts
/// of CI are cut by namespace. core-persistence-2 took over 20 minutes, core-jobs-2, which takes <c>Jobs.S*</c>, ten.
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

    /// <summary>
    /// A class with a database for every test, run alone: the first database gives the backup, the next ones of the same name are restored
    /// from it - whole, without anything the former test left, and although that test still holds a connection.
    /// </summary>
    /// <remarks>Mutation: leave the same name out of the restore again - the counter stays 0, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-test-template-same-name")]
    public async Task The_next_database_of_the_same_name_is_restored_and_clean()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(TemplateVariable), "0", StringComparison.Ordinal))
        {
            return;
        }

        var store = new SqlServerFixture.TemplateStore("_same");
        var first = SqlServerFixture.WithOwnBackup("_tplsame", store);
        var second = SqlServerFixture.WithOwnBackup("_tplsame", store);
        var third = SqlServerFixture.WithOwnBackup("_tplsame", store);
        try
        {
            await first.InitializeAsync();
            var expected = await ReadAsync(first.ConnectionString, Fingerprint);
            var files = await ReadAsync(first.ConnectionString, Files);
            Assert.Equal(0, store.Restored);
            await using var held = await SpoilAsync(first.ConnectionString);

            await second.InitializeAsync();
            Assert.Equal(1, store.Restored);
            Assert.Equal(first.DatabaseName, second.DatabaseName);
            Assert.Equal(expected, await ReadAsync(second.ConnectionString, Fingerprint));
            Assert.Equal(files, await ReadAsync(second.ConnectionString, Files));

            await using var heldToo = await SpoilAsync(second.ConnectionString);
            await third.InitializeAsync();
            Assert.Equal(2, store.Restored);
            Assert.Equal(expected, await ReadAsync(third.ConnectionString, Fingerprint));
            Assert.Empty(store.Notes);
        }
        finally
        {
            await third.DisposeAsync();
            await second.DisposeAsync();
            await first.DisposeAsync();
        }
    }

    /// <summary>
    /// The backup is not ours any more (another process of the same build folder wrote its own over it) or is gone: the database is built in
    /// full, the reason is said, and the next one is restored again.
    /// </summary>
    /// <remarks>Mutation: do not compare the mark - the foreign database is taken, red.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-test-template-same-name")]
    [InlineData(true, "overwritten by another process")]
    [InlineData(false, ".missing")]
    public async Task A_backup_that_cannot_be_used_gives_a_full_build_and_says_so(bool foreign, string reason)
    {
        if (string.Equals(Environment.GetEnvironmentVariable(TemplateVariable), "0", StringComparison.Ordinal))
        {
            return;
        }

        var store = new SqlServerFixture.TemplateStore("_fail");
        var database = SqlServerFixture.WithOwnBackup("_tplfail", store);
        try
        {
            await database.InitializeAsync();
            var expected = await ReadAsync(database.ConnectionString, Fingerprint);
            if (foreign)
            {
                // "The other process": a store of its own, the same file.
                await SqlServerFixture.WithOwnBackup("_tplfail", new SqlServerFixture.TemplateStore("_fail")).InitializeAsync();
            }
            else
            {
                store.LoseFile();
            }

            await using var held = await SpoilAsync(database.ConnectionString);
            await database.InitializeAsync();
            Assert.Equal(0, store.Restored);
            Assert.Contains(reason, Assert.Single(store.Notes), StringComparison.Ordinal);
            Assert.Equal(expected, await ReadAsync(database.ConnectionString, Fingerprint));

            await database.InitializeAsync();
            Assert.Equal(1, store.Restored);
            Assert.Single(store.Notes);
            Assert.Equal(expected, await ReadAsync(database.ConnectionString, Fingerprint));
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    private const string Files = "SELECT name + N'|' + physical_name + N'|' + CAST(growth AS nvarchar(20)) AS Line FROM sys.database_files;";

    /// <summary>What a test leaves: a table, a deleted seed row and an open transaction.</summary>
    private static async Task<SqlConnection> SpoilAsync(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE dbo.LeftByTheFormerTest (Id int NOT NULL);
            DELETE TOP (1) FROM sys_ecr.UiString;
            BEGIN TRANSACTION;
            INSERT dbo.LeftByTheFormerTest VALUES (1);
            """;
        await command.ExecuteNonQueryAsync();
        return connection;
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

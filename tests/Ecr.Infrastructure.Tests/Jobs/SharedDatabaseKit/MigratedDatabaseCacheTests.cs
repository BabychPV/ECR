using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs.SharedDatabaseKit;

/// <summary>
/// Порожня база, доведена до міграції через <see cref="MigratedDatabaseCache"/> (копія + догін), — та сама база, яку
/// дає прогін усіх міграцій з нуля; скрипт із кешу — той самий, що генерує мігратор.
/// </summary>
/// <remarks>
/// Мутація: у <c>MigratedDatabaseCache.MigrateAsync</c> після відновлення не доганяти решту міграцій (<c>at = goal</c>)
/// або брати копію ПІЗНІШЕ цілі — відбитки розходяться; ніколи не відновлювати — червоний асерт лічильника.
/// </remarks>
[Collection("SqlServer")]
public sealed class MigratedDatabaseCacheTests(SqlServerFixture sql)
{
    private const string TemplateVariable = "ECR_TEST_DB_TEMPLATE";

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
        SELECT N'idx|' + s.name + N'.' + o.name + N'.' + i.name + N'|' + CAST(i.is_unique AS nvarchar(1)) + N'|'
               + ISNULL(i.filter_definition, N'')
          FROM sys.indexes AS i
          JOIN sys.objects AS o ON o.object_id = i.object_id
          JOIN sys.schemas AS s ON s.schema_id = o.schema_id
         WHERE o.is_ms_shipped = 0 AND i.name IS NOT NULL
        UNION ALL
        SELECT N'mod|' + s.name + N'.' + o.name + N'|' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', m.definition), 2)
          FROM sys.sql_modules AS m
          JOIN sys.objects AS o ON o.object_id = m.object_id
          JOIN sys.schemas AS s ON s.schema_id = o.schema_id
         WHERE o.is_ms_shipped = 0
        UNION ALL
        SELECT N'rows|' + s.name + N'.' + o.name + N'|' + CAST(SUM(p.rows) AS nvarchar(20))
          FROM sys.partitions AS p
          JOIN sys.objects AS o ON o.object_id = p.object_id
          JOIN sys.schemas AS s ON s.schema_id = o.schema_id
         WHERE o.is_ms_shipped = 0 AND o.type = 'U' AND p.index_id IN (0, 1)
         GROUP BY s.name, o.name
        UNION ALL
        SELECT CONCAT(N'db|', d.is_read_committed_snapshot_on, N'|', d.collation_name COLLATE DATABASE_DEFAULT, N'|',
                      d.recovery_model_desc COLLATE DATABASE_DEFAULT, N'|', d.compatibility_level, N'|', d.user_access_desc COLLATE DATABASE_DEFAULT)
          FROM sys.databases AS d WHERE d.database_id = DB_ID()
        UNION ALL
        SELECT N'log|' + CASE WHEN r.last_log_backup_lsn IS NULL THEN N'без ланцюжка' ELSE N'ланцюжок' END
          FROM sys.database_recovery_status AS r WHERE r.database_id = DB_ID()
        UNION ALL
        SELECT N'mig|' + MigrationId + N'|' + ProductVersion FROM dbo.__EFMigrationsHistory;
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task База_з_копії_з_догоном_має_той_самий_відбиток_що_й_прогін_з_нуля()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(TemplateVariable), "0", StringComparison.Ordinal))
        {
            return;   // кеш вимкнено оточенням — порівнювати нічого
        }

        List<string> all;
        await using (var db = CreateContext(sql.ConnectionString))
        {
            all = db.Database.GetMigrations().ToList();
        }

        // Ціль не на межі контрольної копії: після відновлення лишається догін звичайним мігратором.
        var goal = all.Count - 3;
        var target = all[(goal + 1) % MigratedDatabaseCache.CheckpointEvery == 0 ? goal - 1 : goal];

        var full = await CreateEmptyAsync("_migfull");
        var warm = await CreateEmptyAsync("_migwarm");
        var cached = await CreateEmptyAsync("_migcached");
        try
        {
            // ⚠ Колекція SqlServer послідовна: поки змінна стоїть у «0», кешем ніхто інший не користується.
            Environment.SetEnvironmentVariable(TemplateVariable, "0");
            try
            {
                await using var db = CreateContext(full);
                await MigratedDatabaseCache.MigrateAsync(db, target);
            }
            finally
            {
                Environment.SetEnvironmentVariable(TemplateVariable, null);
            }

            // Перша база наповнює кеш (або бере вже наявні копії), друга ОБОВʼЯЗКОВО піднімається з копії.
            await using (var db = CreateContext(warm))
            {
                await MigratedDatabaseCache.MigrateAsync(db, all[goal - 5]);
            }

            var before = MigratedDatabaseCache.Restored;
            await using (var db = CreateContext(cached))
            {
                await MigratedDatabaseCache.MigrateAsync(db, target);
            }

            Assert.True(
                MigratedDatabaseCache.Restored == before + 1,
                $"порожня база мала піднятися з копії; причина відмови кешу: {MigratedDatabaseCache.Failure ?? "не записана"}");

            var expected = await ReadAsync(full, Fingerprint);
            var actual = await ReadAsync(cached, Fingerprint);
            Assert.True(expected.Count > 500, $"відбиток підозріло малий: {expected.Count} рядків");
            var missing = expected.Except(actual, StringComparer.Ordinal).Take(15).ToList();
            var extra = actual.Except(expected, StringComparer.Ordinal).Take(15).ToList();
            Assert.True(
                missing.Count == 0 && extra.Count == 0,
                $"немає в базі з копії: {string.Join("; ", missing)}\nзайве в базі з копії: {string.Join("; ", extra)}");

            // Файли бази — власні: логічні імена й шляхи несуть ЇЇ імʼя.
            var name = new SqlConnectionStringBuilder(cached).InitialCatalog;
            var files = await ReadAsync(cached, "SELECT name + N'|' + physical_name AS Line FROM sys.database_files;");
            Assert.All(files, f => Assert.Contains(name, f, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, f => f.Contains("_migwarm", StringComparison.OrdinalIgnoreCase));

            // Мігратор на базі з копії працює далі, як на звичайній: до останньої міграції й назад.
            await using (var db = CreateContext(cached))
            {
                await MigratedDatabaseCache.MigrateAsync(db);
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            }
        }
        finally
        {
            foreach (var connectionString in new[] { full, warm, cached })
            {
                await DropAsync(connectionString);
            }
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Скрипт_із_кешу_дорівнює_щойно_згенерованому()
    {
        await using var db = CreateContext(sql.ConnectionString);

        var fresh = db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);

        // Генератор нумерує службові змінні (@var, @var1, …) наскрізно за свій вік: тексти різняться лише номерами.
        static string Normalize(string script) => System.Text.RegularExpressions.Regex.Replace(script, "@var[0-9]*", "@var");
        Assert.Equal(Normalize(fresh), Normalize(MigratedDatabaseCache.IdempotentScript(db)));
        Assert.Same(MigratedDatabaseCache.IdempotentScript(db), MigratedDatabaseCache.IdempotentScript(db));
    }

    private async Task<string> CreateEmptyAsync(string suffix)
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + suffix;
        await ExecuteMasterAsync($"""
            IF DB_ID(N'{name}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{name}];
            END
            CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;
            """);
        builder.InitialCatalog = name;
        return builder.ConnectionString;
    }

    private async Task DropAsync(string connectionString)
    {
        var name = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        await ExecuteMasterAsync($"""
            IF DB_ID(N'{name}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{name}];
            END
            """);
    }

    private async Task ExecuteMasterAsync(string text)
    {
        await using var connection = new SqlConnection(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static EcrDbContext CreateContext(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    private static async Task<List<string>> ReadAsync(string connectionString, string text)
    {
        var lines = new List<string>();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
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

using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ project-window (план 12.12, етап 7, M4): міграція <c>PW04SheetPeriodWaiver</c> на базі З ДАНИМИ — Up нічого не змінює в
/// наявних документах і в <c>arc.*</c>, обмеження нової таблиці діють, Down працює на заповненій таблиці, повторний Up і
/// ідемпотентний скрипт (двічі) — чисті.
/// </summary>
[Collection("SqlServer")]
public sealed class PW04SheetPeriodWaiverMigrationTests(SqlServerFixture sql)
{
    private const string BeforeMigration = "20261214122957_NH01NoHardcodeFoundation";

    private static readonly string UnderTest = MigratedDatabaseCache.After<EcrDbContext>(BeforeMigration);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Up_нічого_не_змінює_обмеження_діють_Down_повторний_Up_і_ідемпотентний_скрипт_працюють()
    {
        Assert.EndsWith("_PW04SheetPeriodWaiver", UnderTest, StringComparison.Ordinal);

        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        // Дані майданчика до оновлення: проєкт і два документи.
        await ExecuteAsync(cs, $$"""
            ALTER TABLE doc.Project NOCHECK CONSTRAINT ALL;
            ALTER TABLE doc.Document NOCHECK CONSTRAINT ALL;
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId)
            VALUES (N'A{{tag}}', N'{"en":"A"}', '2026-01-01', '2026-12-31', 0, 1, 1, 1, N'Asia/Atyrau');
            DECLARE @p int = SCOPE_IDENTITY();
            INSERT doc.Document (ProjectId, BusinessKey, CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt)
            VALUES (@p, N'D1{{tag}}', 1, SYSUTCDATETIME(), 1, SYSUTCDATETIME()),
                   (@p, N'D2{{tag}}', 1, SYSUTCDATETIME(), 1, SYSUTCDATETIME());
            """);
        var documents = await ScalarAsync<int>(cs, "SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM doc.Document");
        var arc = await ArcFingerprintAsync(cs);

        await MigrateAsync(cs, UnderTest);

        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.SheetPeriodWaiver"));
        Assert.Equal(documents, await ScalarAsync<int>(cs, "SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM doc.Document"));
        Assert.Equal(arc, await ArcFingerprintAsync(cs));

        var d1 = await ScalarAsync<long>(cs, $"SELECT Id FROM doc.Document WHERE BusinessKey = N'D1{tag}'");
        var user = await ScalarAsync<int>(cs, "SELECT TOP (1) Id FROM sec.[User] ORDER BY Id");
        if (user == 0)
        {
            await ExecuteAsync(cs, """
                ALTER TABLE sec.[User] NOCHECK CONSTRAINT ALL;
                SET IDENTITY_INSERT sec.[User] ON;
                INSERT sec.[User] (Id, UserName, DisplayName, Provider, SecurityStamp, CreatedAt)
                VALUES (1, N'pw04', N'pw04', 0, N'pw04', SYSUTCDATETIME());
                SET IDENTITY_INSERT sec.[User] OFF;
                """);
            user = 1;
        }

        string Insert(string sheet, string period, string reason = "N'Idle'", string revoked = "NULL, NULL")
            => $"""
                INSERT doc.SheetPeriodWaiver (DocumentId, DocumentSheetId, PeriodKey, Reason, CreatedByUserId, CreatedAt, RevokedAt, RevokedByUserId)
                VALUES ({d1}, {sheet}, {period}, {reason}, {user}, SYSUTCDATETIME(), {revoked});
                """;

        // Діюче зняття на документ і рік; друге діюче на ту саму ціль — ні; скасоване поруч — так.
        await ExecuteAsync(cs, Insert("NULL", "NULL"));
        Assert.Equal(2601, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs, Insert("NULL", "NULL")))).Number);
        await ExecuteAsync(cs, Insert("NULL", "NULL", revoked: $"SYSUTCDATETIME(), {user}"));
        // Порожня причина, неузгоджене скасування, неможливий період, чужий документ — відмова бази.
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs, Insert("5", "202601", reason: "N''")))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() =>
            ExecuteAsync(cs, Insert("5", "202601", revoked: "SYSUTCDATETIME(), NULL")))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs, Insert("5", "2026")))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            Insert("5", "202601").Replace($"VALUES ({d1},", "VALUES (9000000000000,", StringComparison.Ordinal)))).Number);
        await ExecuteAsync(cs, Insert("5", "202601"));

        // Down на заповненій таблиці; наявні документи й arc.* не змінились.
        await MigrateAsync(cs, BeforeMigration);
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE object_id = OBJECT_ID(N'doc.SheetPeriodWaiver')"));
        Assert.Equal(documents, await ScalarAsync<int>(cs, "SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM doc.Document"));
        Assert.Equal(arc, await ArcFingerprintAsync(cs));

        // Повторний Up — чистий.
        await MigrateAsync(cs, UnderTest);
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.SheetPeriodWaiver"));

        // Ідемпотентний скрипт розгортання (двічі) з бази перед міграцією: таблиця одна, запис в історії один.
        await MigrateAsync(cs, BeforeMigration);
        await RunIdempotentScriptAsync(cs);
        await RunIdempotentScriptAsync(cs);
        Assert.Equal(1, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE object_id = OBJECT_ID(N'doc.SheetPeriodWaiver')"));
        Assert.Equal(1, await ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId LIKE N'%[_]PW04SheetPeriodWaiver'"));
        Assert.Equal(documents, await ScalarAsync<int>(cs, "SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM doc.Document"));
    }

    /// <summary>Кількість рядків і контрольна сума кожної таблиці <c>arc.*</c> (порожньо, якщо схеми ще немає).</summary>
    private static async Task<string> ArcFingerprintAsync(string cs)
        => await ScalarAsync<string>(cs, """
            DECLARE @sql nvarchar(max) = N'SELECT CAST(N''arc'' AS nvarchar(max))';
            SELECT @sql += N' + N''|' + t.name + N':'' + CAST((SELECT COUNT_BIG(*) FROM arc.' + QUOTENAME(t.name)
                         + N') AS nvarchar(20)) + N'':'' + CAST((SELECT ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM(*)), 0) FROM arc.'
                         + QUOTENAME(t.name) + N') AS nvarchar(20))'
              FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
             WHERE s.name = N'arc'
             ORDER BY t.name;
            DECLARE @out TABLE (v nvarchar(max));
            INSERT @out EXEC (@sql);
            SELECT v FROM @out;
            """) ?? string.Empty;

    /// <summary>Той самий <c>migration.sql</c>, що генерує розгортання (<c>--idempotent</c>), пакетами по <c>GO</c>.</summary>
    private static async Task RunIdempotentScriptAsync(string connectionString)
    {
        string script;
        await using (var db = CreateContext(connectionString))
        {
            script = MigratedDatabaseCache.IdempotentScript(db);
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var batch in SqlBatches.Split(script))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 300;
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>Своя база (з видаленням у кінці), зупинена на міграції перед PW04.</summary>
    private async Task<OwnDatabase> OwnDatabaseBeforeMigrationAsync()
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + "_PW04" + Guid.NewGuid().ToString("N")[..6];

        await ExecuteAsync(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString,
            $"""
            IF DB_ID(N'{name}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{name}];
            END
            CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;
            """);

        builder.InitialCatalog = name;
        var database = new OwnDatabase(builder.ConnectionString, name, sql.ConnectionString);
        await MigrateAsync(database.ConnectionString, BeforeMigration);
        return database;
    }

    /// <summary>Своя база тесту; <c>DisposeAsync</c> її знищує.</summary>
    private sealed class OwnDatabase(string connectionString, string name, string serverConnectionString) : IAsyncDisposable
    {
        public string ConnectionString { get; } = connectionString;

        public async ValueTask DisposeAsync()
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync(
                new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = "master" }.ConnectionString,
                $"""
                IF DB_ID(N'{name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{name}];
                END
                """);
        }
    }

    private static async Task MigrateAsync(string connectionString, string? target = null)
    {
        await using var db = CreateContext(connectionString);
        await MigratedDatabaseCache.MigrateAsync(db, target);
    }

    private static EcrDbContext CreateContext(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    private static async Task ExecuteAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        var result = await command.ExecuteScalarAsync();

        if (result is null or DBNull)
        {
            return default!;
        }

        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(result, target, CultureInfo.InvariantCulture);
    }
}

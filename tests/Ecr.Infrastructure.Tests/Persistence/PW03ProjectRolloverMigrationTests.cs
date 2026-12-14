// tests/Ecr.Infrastructure.Tests/Persistence/PW03ProjectRolloverMigrationTests.cs
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, M3): міграція <c>PW03ProjectRollover</c> на базі З ДАНИМИ — Up нічого не вмикає й
/// не змінює наявних проєктів, нові обмеження діють, Down працює на заповнених нових об'єктах, повторний Up — чистий.
/// </summary>
[Collection("SqlServer")]
public sealed class PW03ProjectRolloverMigrationTests(SqlServerFixture sql)
{
    private const string BeforeMigration = "20261213111825_PW02StreamWindow";

    private static readonly string UnderTest = MigratedDatabaseCache.After<EcrDbContext>(BeforeMigration);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Up_нічого_не_вмикає_обмеження_діють_а_Down_і_повторний_Up_працюють_на_даних()
    {
        Assert.EndsWith("_PW03ProjectRollover", UnderTest, StringComparison.Ordinal);

        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        // Дані майданчика до оновлення: три проєкти.
        await ExecuteAsync(cs, $$"""
            ALTER TABLE doc.Project NOCHECK CONSTRAINT ALL;
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId)
            VALUES (N'A{{tag}}', N'{"en":"A"}', '2026-01-01', '2026-12-31', 0, 1, 1, 1, N'Asia/Atyrau'),
                   (N'B{{tag}}', N'{"en":"B"}', '2027-01-01', '2027-12-31', 0, 1, 0, 1, N'Asia/Atyrau'),
                   (N'C{{tag}}', N'{"en":"C"}', '2027-01-01', '2027-12-31', 0, 1, 0, 1, N'Asia/Atyrau');
            """);
        var before = await ScalarAsync<int>(cs, "SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM doc.Project");

        await MigrateAsync(cs, UnderTest);

        // Жодної зміни поведінки: нові колонки порожні («як у системі», попередника немає), рядків переходу немає.
        Assert.Equal(3, await ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId IS NULL AND RolloverEnabled IS NULL AND RolloverLeadDays IS NULL"));
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.ProjectRollover"));
        Assert.Equal(before, await ScalarAsync<int>(cs, $"""
            SELECT CHECKSUM_AGG(BINARY_CHECKSUM({await ColumnsAsync(cs, "PredecessorProjectId", "RolloverEnabled", "RolloverLeadDays")}))
              FROM doc.Project
            """));

        var a = await ScalarAsync<int>(cs, $"SELECT Id FROM doc.Project WHERE Code = N'A{tag}'");
        var b = await ScalarAsync<int>(cs, $"SELECT Id FROM doc.Project WHERE Code = N'B{tag}'");
        var c = await ScalarAsync<int>(cs, $"SELECT Id FROM doc.Project WHERE Code = N'C{tag}'");

        // Нові обмеження: один наступник у попередника; випередження 1…366; стан і наступник узгоджені; один рядок на
        // попередника; наступник — в одному рядку.
        await ExecuteAsync(cs, $"UPDATE doc.Project SET PredecessorProjectId = {a}, RolloverEnabled = 0, RolloverLeadDays = 30 WHERE Id = {b}");
        Assert.Equal(2601, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"UPDATE doc.Project SET PredecessorProjectId = {a} WHERE Id = {c}"))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"UPDATE doc.Project SET RolloverLeadDays = 0 WHERE Id = {c}"))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"UPDATE doc.Project SET PredecessorProjectId = 2147483000 WHERE Id = {c}"))).Number);

        await ExecuteAsync(cs, $"""
            INSERT doc.ProjectRollover (PredecessorProjectId, TargetYear, SuccessorProjectId, Status, CreatedAt)
            VALUES ({a}, 2027, {b}, 1, SYSUTCDATETIME());
            """);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"INSERT doc.ProjectRollover (PredecessorProjectId, TargetYear, SuccessorProjectId, Status, CreatedAt) VALUES ({b}, 2028, NULL, 1, SYSUTCDATETIME())"))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"INSERT doc.ProjectRollover (PredecessorProjectId, TargetYear, SuccessorProjectId, Status, CreatedAt) VALUES ({b}, 2028, {c}, 2, SYSUTCDATETIME())"))).Number);
        Assert.Equal(2627, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"INSERT doc.ProjectRollover (PredecessorProjectId, TargetYear, SuccessorProjectId, Status, CreatedAt) VALUES ({a}, 2027, NULL, 4, SYSUTCDATETIME())"))).Number);
        Assert.Equal(2601, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"INSERT doc.ProjectRollover (PredecessorProjectId, TargetYear, SuccessorProjectId, Status, CreatedAt) VALUES ({c}, 2028, {b}, 1, SYSUTCDATETIME())"))).Number);

        // Down на базі з даними в НОВИХ об'єктах; наявні дані проєктів не змінюються.
        await MigrateAsync(cs, BeforeMigration);
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE object_id = OBJECT_ID(N'doc.ProjectRollover')"));
        Assert.Equal(0, await ScalarAsync<int>(cs, """
            SELECT COUNT(*) FROM sys.columns
             WHERE object_id = OBJECT_ID(N'doc.Project') AND name IN (N'PredecessorProjectId', N'RolloverEnabled', N'RolloverLeadDays')
            """));
        Assert.Equal(before, await ScalarAsync<int>(cs, "SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM doc.Project"));

        // Повторний Up — чистий.
        await MigrateAsync(cs, UnderTest);
        Assert.Equal(3, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId IS NULL"));
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.ProjectRollover"));
    }

    /// <summary>Колонки <c>doc.Project</c> без названих — для контрольної суми «старі колонки не змінились».</summary>
    private static Task<string> ColumnsAsync(string cs, params string[] except)
        => ScalarAsync<string>(cs, $"""
            SELECT STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY column_id)
              FROM sys.columns
             WHERE object_id = OBJECT_ID(N'doc.Project') AND name NOT IN ({string.Join(", ", except.Select(e => $"N'{e}'"))})
            """);

    /// <summary>Своя база (з видаленням у кінці), зупинена на міграції перед PW03.</summary>
    private async Task<OwnDatabase> OwnDatabaseBeforeMigrationAsync()
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + "_PW03" + Guid.NewGuid().ToString("N")[..6];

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
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);
        await MigratedDatabaseCache.MigrateAsync(db, target);
    }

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

// tests/Ecr.Infrastructure.Tests/Persistence/PW01ProjectWindowMigrationTests.cs
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ project-window (план 12.12, етап 2, M1 <c>PW01ProjectWindow</c>): <c>doc.Project.YearGraceOffsetDays</c> →
/// <c>WindowOffsetDays</c> (NULL — «як у системі»). Перенесення: КОЖЕН наявний проєкт зберігає своє число як власне —
/// зміна системного типового його не зрушить; <c>RuleKind = 2</c> — шаблон з <c>YearEditWindow = 1</c> у помісячному
/// проєкті.
/// </summary>
/// <remarks>
/// Своя база, зупинена на міграції перед PW01 (форма майданчика до оновлення). Від'ємне число (доти діяло як 0 через
/// <c>Math.Max</c>) переноситься нулем. Мутації (локально): прибрати <c>UPDATE … SET WindowOffsetDays</c> у Up — червоне
/// «кожен проєкт зберігає число» (усі NULL); прибрати умову <c>p.PeriodKind = 0</c> — червоне правило для річного проєкту.
/// </remarks>
[Collection("SqlServer")]
public sealed class PW01ProjectWindowMigrationTests(SqlServerFixture sql)
{
    /// <summary>Остання міграція перед PW01.</summary>
    private const string BeforeMigration = "20261212075123_CSP01CalcSubjectPerf";

    /// <summary>Міграція під тестом (наступна за <see cref="BeforeMigration"/>).</summary>
    private static readonly string UnderTest = MigratedDatabaseCache.After<EcrDbContext>(BeforeMigration);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Кожен_проєкт_зберігає_своє_число_як_власне_а_правило_шаблону_переноситься()
    {
        Assert.EndsWith("_PW01ProjectWindow", UnderTest, StringComparison.Ordinal);

        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        // Чотири проєкти з різними числами (45 — типове; 0; 180; −5 — колись збережене від'ємне) і по шаблону в кожному.
        await ExecuteAsync(cs, $$"""
            ALTER TABLE doc.Project NOCHECK CONSTRAINT ALL;
            ALTER TABLE doc.ProjectTemplate NOCHECK CONSTRAINT ALL;
            DECLARE @tw int, @tn int, @v1 int, @v2 int;
            INSERT cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId, YearEditWindow)
            VALUES (N'PWW{{tag}}', N'{"en":"W"}', '2026-01-01', 1, 1); SET @tw = SCOPE_IDENTITY();
            INSERT cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId, YearEditWindow)
            VALUES (N'PWN{{tag}}', N'{"en":"N"}', '2026-01-01', 1, 0); SET @tn = SCOPE_IDENTITY();
            INSERT cfg.TemplateVersion (TemplateId, Version, Status, PublishedAt, PublishedByUserId, CreatedAt, CreatedByUserId)
            VALUES (@tw, N'1.0.0', 1, '2026-01-01', 1, '2026-01-01', 1); SET @v1 = SCOPE_IDENTITY();
            INSERT cfg.TemplateVersion (TemplateId, Version, Status, PublishedAt, PublishedByUserId, CreatedAt, CreatedByUserId)
            VALUES (@tn, N'1.0.0', 1, '2026-01-01', 1, '2026-01-01', 1); SET @v2 = SCOPE_IDENTITY();

            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, YearGraceOffsetDays)
            VALUES (N'A{{tag}}', N'{"en":"A"}', '2026-01-01', '2026-12-31', 0, 1, 1, @v1, N'Asia/Atyrau', 45),
                   (N'B{{tag}}', N'{"en":"B"}', '2026-01-01', '2026-12-31', 0, 1, 1, @v2, N'Asia/Atyrau', 0),
                   (N'C{{tag}}', N'{"en":"C"}', '2026-01-01', '2026-12-31', 2, 1, 1, @v1, N'Asia/Atyrau', 180),
                   (N'D{{tag}}', N'{"en":"D"}', '2026-01-01', '2026-12-31', 0, 1, 1, @v1, N'Asia/Atyrau', -5);

            INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId)
            SELECT p.Id, tv.TemplateId, p.TemplateVersionId
              FROM doc.Project AS p JOIN cfg.TemplateVersion AS tv ON tv.Id = p.TemplateVersionId
             WHERE p.Code LIKE N'_{{tag}}';
            INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId)
            SELECT p.Id, @tn, @v2 FROM doc.Project AS p WHERE p.Code = N'A{{tag}}';
            """);

        await MigrateAsync(cs, UnderTest);

        Assert.Equal(45, await ScalarAsync<int?>(cs, $"SELECT WindowOffsetDays FROM doc.Project WHERE Code = N'A{tag}'"));
        Assert.Equal(0, await ScalarAsync<int?>(cs, $"SELECT WindowOffsetDays FROM doc.Project WHERE Code = N'B{tag}'"));
        Assert.Equal(180, await ScalarAsync<int?>(cs, $"SELECT WindowOffsetDays FROM doc.Project WHERE Code = N'C{tag}'"));
        Assert.Equal(0, await ScalarAsync<int?>(cs, $"SELECT WindowOffsetDays FROM doc.Project WHERE Code = N'D{tag}'"));
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.Project WHERE WindowOffsetDays IS NULL"));
        Assert.Equal(0, await ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'doc.Project') AND name = N'YearGraceOffsetDays'"));

        // Правило: шаблон з YearEditWindow у помісячному проєкті — 2; той самий шаблон у річному проєкті й шаблон без
        // прапорця — 0 (успадкувати).
        Assert.Equal(
            $"A{tag}:N0;A{tag}:W2;B{tag}:N0;C{tag}:W0;D{tag}:W2",
            await ScalarAsync<string>(cs, $"""
                SELECT STUFF((SELECT N';' + CONCAT(p.Code, N':', RIGHT(LEFT(t.Code, 3), 1), pt.RuleKind)
                                FROM doc.ProjectTemplate AS pt
                                JOIN doc.Project AS p ON p.Id = pt.ProjectId
                                JOIN cfg.Template AS t ON t.Id = pt.TemplateId
                               WHERE p.Code LIKE N'_{tag}'
                               ORDER BY p.Code, t.Code FOR XML PATH(N'')), 1, 1, N'')
                """));
        Assert.Equal(0, await ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM doc.ProjectTemplate WHERE PeriodPolicyId IS NOT NULL OR WindowOffsetDays IS NOT NULL OR YearEndAutoReopen IS NOT NULL"));

        // Нові обмеження: зміщення поза 0…3660 і «помісячне правило без політики» — відмова (547).
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"UPDATE doc.Project SET WindowOffsetDays = 3661 WHERE Code = N'A{tag}'"))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            "UPDATE TOP (1) doc.ProjectTemplate SET RuleKind = 1"))).Number);
        await ExecuteAsync(cs, $"UPDATE doc.Project SET WindowOffsetDays = NULL WHERE Code = N'A{tag}'");
    }

    /// <summary>
    /// ✎ Етап 2 (§14, рішення 24-A): Up заповнює власника з найранішої події <c>ResourceGrantsReplaced</c> з причиною
    /// <c>CreateProjectOwnership</c>/<c>CloneProjectOwnership</c> для проєкту — лише живий користувач, зіпсований JSON
    /// пропускається. Без <c>aud.SecurityEvent</c> (база лише з міграцій) міграція проходить, власник лишається NULL — це
    /// перевіряє тест вище.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): прибрати <c>ORDER BY e.ChangedAt</c> — власник з пізнішої події (червоне A); прибрати
    /// <c>EXISTS … sec.[User]</c> — FK на видаленого (червоне падіння міграції); прибрати <c>ISJSON</c> — JSON_VALUE падає на
    /// зіпсованому рядку.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Власник_заповнюється_з_найранішої_події_власності_лише_живим_користувачем()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        // Таблиця аудиту — форма з 11-audit-tables.sql (без секціонування: тут важливі лише колонки).
        await ExecuteAsync(cs, $$"""
            IF SCHEMA_ID(N'aud') IS NULL EXEC(N'CREATE SCHEMA aud');
            CREATE TABLE aud.SecurityEvent
            (
                Id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                ChangedAt datetime2(3) NOT NULL, EventType nvarchar(64) NOT NULL, TargetUserId int NULL,
                TargetRoleId int NULL, DetailsJson nvarchar(max) NULL, ChangedByUserId int NOT NULL,
                CorrelationId nvarchar(64) NULL
            );
            ALTER TABLE doc.Project NOCHECK CONSTRAINT ALL;
            DECLARE @first int, @second int, @v int, @a int, @b int, @c int, @d int;
            INSERT sec.[User] (UserName, DisplayName, Provider, WindowsSid, SecurityStamp, CreatedAt)
            VALUES (N'pw1-{{tag}}', N'First', 0, N'S-1-5-21-pw1{{tag}}', N'pw1{{tag}}', SYSUTCDATETIME()); SET @first = SCOPE_IDENTITY();
            INSERT sec.[User] (UserName, DisplayName, Provider, WindowsSid, SecurityStamp, CreatedAt)
            VALUES (N'pw2-{{tag}}', N'Second', 0, N'S-1-5-21-pw2{{tag}}', N'pw2{{tag}}', SYSUTCDATETIME()); SET @second = SCOPE_IDENTITY();
            INSERT cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId, YearEditWindow)
            VALUES (N'PWO{{tag}}', N'{"en":"O"}', '2026-01-01', 1, 0);
            INSERT cfg.TemplateVersion (TemplateId, Version, Status, PublishedAt, PublishedByUserId, CreatedAt, CreatedByUserId)
            VALUES (SCOPE_IDENTITY(), N'1.0.0', 1, '2026-01-01', 1, '2026-01-01', 1); SET @v = SCOPE_IDENTITY();
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, YearGraceOffsetDays)
            VALUES (N'OA{{tag}}', N'{"en":"A"}', '2026-01-01', '2026-12-31', 0, 1, 1, @v, N'Asia/Atyrau', 45); SET @a = SCOPE_IDENTITY();
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, YearGraceOffsetDays)
            VALUES (N'OB{{tag}}', N'{"en":"B"}', '2026-01-01', '2026-12-31', 0, 1, 1, @v, N'Asia/Atyrau', 45); SET @b = SCOPE_IDENTITY();
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, YearGraceOffsetDays)
            VALUES (N'OC{{tag}}', N'{"en":"C"}', '2026-01-01', '2026-12-31', 0, 1, 1, @v, N'Asia/Atyrau', 45); SET @c = SCOPE_IDENTITY();
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, YearGraceOffsetDays)
            VALUES (N'OD{{tag}}', N'{"en":"D"}', '2026-01-01', '2026-12-31', 0, 1, 1, @v, N'Asia/Atyrau', 45); SET @d = SCOPE_IDENTITY();

            -- A: найраніша — створення першим; пізніше клон-подія другого (не бере). Зіпсований JSON — пропускається.
            -- B: лише подія видаленого користувача (Id, якого немає) — NULL. C: інша причина — NULL. D: клон другим.
            INSERT aud.SecurityEvent (ChangedAt, EventType, DetailsJson, ChangedByUserId)
            VALUES ('2026-02-01', N'ResourceGrantsReplaced', N'{not json', @second),
                   ('2026-02-02', N'ResourceGrantsReplaced', CONCAT(N'{"role":"r","reason":"CreateProjectOwnership","projectId":', @a, N'}'), @first),
                   ('2026-03-01', N'ResourceGrantsReplaced', CONCAT(N'{"role":"r","reason":"CloneProjectOwnership","projectId":', @a, N'}'), @second),
                   ('2026-02-01', N'ResourceGrantsReplaced', CONCAT(N'{"role":"r","reason":"CreateProjectOwnership","projectId":', @b, N'}'), 2147483000),
                   ('2026-02-01', N'ResourceGrantsReplaced', CONCAT(N'{"role":"r","reason":"ManualGrant","projectId":', @c, N'}'), @first),
                   ('2026-02-01', N'ResourceGrantsReplaced', CONCAT(N'{"role":"r","reason":"CloneProjectOwnership","projectId":', @d, N'}'), @second);
            """);

        await MigrateAsync(cs, UnderTest);

        Assert.Equal("First", await ScalarAsync<string>(cs,
            $"SELECT u.DisplayName FROM doc.Project p JOIN sec.[User] u ON u.Id = p.OwnerUserId WHERE p.Code = N'OA{tag}'"));
        Assert.Null(await ScalarAsync<int?>(cs, $"SELECT OwnerUserId FROM doc.Project WHERE Code = N'OB{tag}'"));
        Assert.Null(await ScalarAsync<int?>(cs, $"SELECT OwnerUserId FROM doc.Project WHERE Code = N'OC{tag}'"));
        Assert.Equal("Second", await ScalarAsync<string>(cs,
            $"SELECT u.DisplayName FROM doc.Project p JOIN sec.[User] u ON u.Id = p.OwnerUserId WHERE p.Code = N'OD{tag}'"));
    }

    /// <summary>Своя база (з видаленням у кінці), зупинена на міграції перед PW01.</summary>
    private async Task<OwnDatabase> OwnDatabaseBeforeMigrationAsync()
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + "_PW01" + Guid.NewGuid().ToString("N")[..6];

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

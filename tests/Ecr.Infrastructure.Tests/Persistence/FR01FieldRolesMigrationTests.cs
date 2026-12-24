// tests/Ecr.Infrastructure.Tests/Persistence/FR01FieldRolesMigrationTests.cs
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Migration <c>FR01FieldRoles</c> (integ-permit-field-roles): the fields of existing permit types get their roles once, from the
/// codes of today; other registries are left alone; a type without a role is named in the upgrade log and stops nothing.
/// </summary>
/// <remarks>
/// Own database stopped at the migration before this one - an installation before the upgrade. Mutation proof: drop the
/// <c>EXISTS (… cfg.PermitTypeDef …)</c> condition - the ordinary registry gets a role, red.
/// </remarks>
[Collection("SqlServer")]
public sealed class FR01FieldRolesMigrationTests(SqlServerFixture sql)
{
    // By name, not by stamp: the migration is generated again on top of main while the lane waits for its turn.
    private static readonly string[] Order = MigrationOrder();

    private static readonly string UnderTest = Order.Single(m => m.EndsWith("_FR01FieldRoles", StringComparison.Ordinal));

    private static readonly string BeforeMigration = Order[Array.IndexOf(Order, UnderTest) - 1];

    private const string Roles = """
        SELECT ISNULL(STRING_AGG(CONCAT(d.Code, N'.', f.Code, N'=', f.SystemRole), N'; ') WITHIN GROUP (ORDER BY d.Code, f.Code), N'')
          FROM cfg.RegistryFieldDef AS f JOIN cfg.RegistryDef AS d ON d.Id = f.RegistryDefId
         WHERE d.Code IN (N'PRM_ONE', N'PRM_TWO', N'PLAIN') AND f.SystemRole IS NOT NULL
        """;

    private const string Expected = "PRM_ONE.Actual_End_Date=permit.actualEnd; PRM_ONE.Form_300=report.form300; PRM_ONE.Issue_Date=permit.issueDate; "
        + "PRM_ONE.Location=permit.location; PRM_ONE.Permit_Number=permit.number; PRM_TWO.Permit_Number=permit.number";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Roles_of_existing_types_are_filled_once_and_missing_ones_are_logged()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        await ArrangeAsync(cs);

        await MigrateAsync(cs, UnderTest);
        Assert.Equal(Expected, await ScalarAsync<string>(cs, Roles));

        // The role stays with the field a person moved it to: a second fill does not bring it back by the code.
        await ExecuteAsync(cs, """
            UPDATE cfg.RegistryFieldDef SET SystemRole = NULL WHERE Code = N'Permit_Number' AND SystemRole IS NOT NULL
               AND RegistryDefId = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_TWO');
            UPDATE cfg.RegistryFieldDef SET SystemRole = N'permit.number' WHERE Code = N'Other'
               AND RegistryDefId = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_TWO');
            """);
        await ExecuteAsync(cs, FieldRolesMigrationSql.FillPermitRoles);
        Assert.Equal(
            Expected.Replace("PRM_TWO.Permit_Number", "PRM_TWO.Other", StringComparison.Ordinal), await ScalarAsync<string>(cs, Roles));

        var log = await MessagesAsync(cs, FieldRolesMigrationSql.ReportMissingPermitRoles);
        Assert.Contains("TWO: permit.actualEnd; TWO: permit.issueDate; TWO: permit.location", log, StringComparison.Ordinal);
        Assert.DoesNotContain("ONE:", log, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Emission_tables_get_roles_only_in_the_type_the_system_created()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        await ExecuteAsync(cs, """
            INSERT INTO cfg.RegistryDef (Code, NameL10n, IsTemporal, SourceKind, DefinitionVersion, IsActive)
            VALUES (N'H1', N'{"en":"H"}', 1, 0, 1, 1), (N'H2', N'{"en":"H"}', 1, 0, 1, 1),
                   (N'T1', N'{"en":"T"}', 0, 0, 1, 1), (N'T2', N'{"en":"T"}', 0, 0, 1, 1);
            INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Version, Status, PublishedAt)
            SELECT v.Type, N'{"en":"x"}', 0, d.Id, 1, 1, SYSUTCDATETIME()
              FROM (VALUES (N'AIR', N'H1'), (N'AIR_LIMITS', N'H2')) AS v (Type, Registry) JOIN cfg.RegistryDef AS d ON d.Code = v.Registry;
            INSERT INTO cfg.PermitTypeTable (PermitTypeDefId, Code, NameL10n, Ordinal, RegistryDefId)
            SELECT p.Id, N'AIR_SOURCES', N'{"en":"x"}', 1, d.Id
              FROM (VALUES (N'AIR', N'T1'), (N'AIR_LIMITS', N'T2')) AS v (Type, Registry)
              JOIN cfg.PermitTypeDef AS p ON p.Code = v.Type JOIN cfg.RegistryDef AS d ON d.Code = v.Registry;
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal)
            SELECT d.Id, c.Code, N'{"en":"x"}', 0, 1
              FROM cfg.RegistryDef AS d CROSS JOIN (VALUES (N'SITE_LABEL'), (N'Y2'), (N'ADDED_LATER')) AS c (Code) WHERE d.Code IN (N'T1', N'T2');
            """);

        await MigrateAsync(cs, UnderTest);

        Assert.Equal("AIR=air.sources; AIR_LIMITS=", await ScalarAsync<string>(cs, """
            SELECT STRING_AGG(CONCAT(p.Code, N'=', t.SystemRole), N'; ') WITHIN GROUP (ORDER BY p.Code)
              FROM cfg.PermitTypeTable AS t JOIN cfg.PermitTypeDef AS p ON p.Id = t.PermitTypeDefId
            """));
        Assert.Equal("T1.SITE_LABEL=air.siteLabel; T1.Y2=air.y2", await ScalarAsync<string>(cs, """
            SELECT STRING_AGG(CONCAT(d.Code, N'.', f.Code, N'=', f.SystemRole), N'; ') WITHIN GROUP (ORDER BY d.Code, f.Code)
              FROM cfg.RegistryFieldDef AS f JOIN cfg.RegistryDef AS d ON d.Id = f.RegistryDefId
             WHERE d.Code IN (N'T1', N'T2') AND f.SystemRole IS NOT NULL
            """));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-registry-field-roles")]
    public async Task Substance_and_nae_fields_get_their_roles_by_code_and_type()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        await ExecuteAsync(cs, """
            INSERT INTO cfg.RegistryDef (Code, NameL10n, IsTemporal, SourceKind, DefinitionVersion, IsActive)
            VALUES (N'SUBST', N'{"en":"S"}', 0, 0, 1, 1), (N'TREE', N'{"en":"T"}', 0, 0, 1, 1);
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal)
            SELECT d.Id, v.Field, N'{"en":"x"}', v.DataType, v.Ordinal
              FROM (VALUES (N'SUBST', N'SUBSTANCE_CODE', 2, 1), (N'SUBST', N'NaeCode', 2, 2),
                           (N'TREE', N'NaeCode', 0, 1), (N'TREE', N'Other', 0, 2)) AS v (Registry, Field, DataType, Ordinal)
              JOIN cfg.RegistryDef AS d ON d.Code = v.Registry;
            """);

        await MigrateAsync(cs, UnderTest);

        Assert.Equal("SUBST.SUBSTANCE_CODE=substance.code; TREE.NaeCode=nae.code", await ScalarAsync<string>(cs, """
            SELECT STRING_AGG(CONCAT(d.Code, N'.', f.Code, N'=', f.SystemRole), N'; ') WITHIN GROUP (ORDER BY d.Code, f.Code)
              FROM cfg.RegistryFieldDef AS f JOIN cfg.RegistryDef AS d ON d.Id = f.RegistryDefId
             WHERE d.Code IN (N'SUBST', N'TREE') AND f.SystemRole IS NOT NULL
            """));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Idempotent_script_twice_gives_the_same_roles()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        await ArrangeAsync(cs);

        await RunIdempotentScriptAsync(cs);
        Assert.Equal(Expected, await ScalarAsync<string>(cs, Roles));

        await RunIdempotentScriptAsync(cs);
        Assert.Equal(Expected, await ScalarAsync<string>(cs, Roles));
    }

    /// <summary>ONE - a usual type; TWO - a type with one known field; PLAIN - a registry that only has a field of the same name.</summary>
    private static Task ArrangeAsync(string cs)
        => ExecuteAsync(cs, """
            INSERT INTO cfg.RegistryDef (Code, NameL10n, IsTemporal, SourceKind, DefinitionVersion, IsActive)
            VALUES (N'PRM_ONE', N'{"en":"One"}', 1, 0, 1, 1), (N'PRM_TWO', N'{"en":"Two"}', 1, 0, 1, 1), (N'PLAIN', N'{"en":"Plain"}', 0, 0, 1, 1);

            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal)
            SELECT d.Id, v.Field, N'{"en":"x"}', v.DataType, v.Ordinal
              FROM (VALUES (N'PRM_ONE', N'Permit_Number', 0, 1), (N'PRM_ONE', N'Location', 0, 2), (N'PRM_ONE', N'Issue_Date', 4, 3),
                           (N'PRM_ONE', N'Actual_End_Date', 4, 4), (N'PRM_ONE', N'Form_300', 3, 5),
                           (N'PRM_TWO', N'Permit_Number', 0, 1), (N'PRM_TWO', N'Other', 0, 2), (N'PRM_TWO', N'Issue_Date', 0, 3),
                           (N'PLAIN', N'Location', 0, 1)) AS v (Registry, Field, DataType, Ordinal)
              JOIN cfg.RegistryDef AS d ON d.Code = v.Registry;

            INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Version, Status, PublishedAt)
            SELECT SUBSTRING(d.Code, 5, 10), d.NameL10n, 0, d.Id, 1, 1, SYSUTCDATETIME() FROM cfg.RegistryDef AS d WHERE d.Code LIKE N'PRM[_]%';
            """);

    private static string[] MigrationOrder()
    {
        using var db = CreateContext("Server=none;Database=none");
        return [.. db.Database.GetMigrations()];
    }

    /// <summary>Text the batch prints (what the administrator sees in the upgrade log).</summary>
    private static async Task<string> MessagesAsync(string cs, string text)
    {
        await using var connection = new SqlConnection(cs);
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
        return string.Join('\n', messages);
    }
    /// <summary>Own database (dropped at the end), stopped at the migration before this one.</summary>
    private async Task<OwnDatabase> OwnDatabaseBeforeMigrationAsync()
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + "_FR1" + Guid.NewGuid().ToString("N")[..6];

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

    /// <summary>Database of the test; <c>DisposeAsync</c> drops it.</summary>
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

    /// <summary>
    /// Той самий <c>migration.sql</c>, що генерують <c>deploy-ecr.ps1</c> і <c>build-installer.ps1</c>
    /// (<c>--idempotent</c>), пакетами по <c>GO</c>; перша ж помилка зупиняє, як <c>sqlcmd -b</c>.
    /// </summary>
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

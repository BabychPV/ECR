using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F82: an installation that is already in use gets the limits of its units, and only versions that are not published yet refuse a
/// submission because of them. The way back keeps all of it for the next update.
/// </summary>
/// <remarks>
/// Mutations, each red: leave out <c>WHERE Status = 0</c> in <c>Fill</c> (a published version refuses too); leave the keeping step out of
/// <c>Down</c> or the taking back out of <c>Up</c>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F82")]
public sealed class UL01UnitLimitsMigrationTests(SqlServerFixture sql)
{
    private const string Units = """
        SELECT STRING_AGG(CONCAT(Code, ':', ISNULL(CAST(CAST(MinValue AS int) AS varchar(9)), '-'), ':', ISNULL(CAST(CAST(MaxValue AS int) AS varchar(9)), '-')), ',')
               WITHIN GROUP (ORDER BY Code) FROM uom.Unit
        """;

    private const string Versions =
        "SELECT STRING_AGG(CONCAT(Version, ':', EnforcesUnitLimits), ',') WITHIN GROUP (ORDER BY Version) FROM cfg.TemplateVersion";

    [Fact]
    public async Task Units_in_use_get_limits_only_drafts_refuse_and_the_way_back_loses_nothing()
    {
        var cs = await CreateDatabaseAsync("_UL01");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_UL01UnitLimits", StringComparison.Ordinal));
        Assert.True(index > 0, "The migration is missing.");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[index - 1]);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE uom.Unit NOCHECK CONSTRAINT ALL;
            ALTER TABLE cfg.TemplateVersion NOCHECK CONSTRAINT ALL;
            ALTER TABLE cfg.RowDef NOCHECK CONSTRAINT ALL;
            INSERT INTO uom.Unit (Code, SymbolL10n, NameL10n, DimensionId)
            VALUES (N'pct_vol', N'x', N'x', 1), (N'kg_per_m3', N'x', N'x', 1), (N'own_unit', N'x', N'x', 1);
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, PublishedAt, PublishedByUserId)
            VALUES (1, N'1', 1, SYSUTCDATETIME(), 1, SYSUTCDATETIME(), 1), (1, N'2', 2, SYSUTCDATETIME(), 1, SYSUTCDATETIME(), 1),
                   (1, N'3', 0, SYSUTCDATETIME(), 1, NULL, NULL);
            INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind) VALUES (1, N'ONE', 1, N'x', 0);
            """);

        await migrator.MigrateAsync(all[index]);

        Assert.Equal("kg_per_m3:0:-,own_unit:-:-,pct_vol:0:100", await TextAsync(cs, Units));
        Assert.Equal("1:0,2:0,3:1", await TextAsync(cs, Versions));

        // The database itself refuses limits that leave no number, and a unit of a row that does not exist.
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(
            () => db.Database.ExecuteSqlRawAsync("UPDATE uom.Unit SET MaxValue = 0 WHERE Code = N'pct_vol'"))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(
            () => db.Database.ExecuteSqlRawAsync("UPDATE cfg.RowDef SET UnitId = 987654"))).Number);

        // An administrator sets limits of his own, takes others away and gives a row a unit; then the draft that refuses is published.
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE cfg.RowDef SET UnitId = (SELECT Id FROM uom.Unit WHERE Code = N'own_unit');
            UPDATE uom.Unit SET MaxValue = 7 WHERE Code = N'own_unit';
            UPDATE uom.Unit SET MinValue = NULL WHERE Code = N'kg_per_m3';
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Version = N'3';
            """);

        // Stands for the guard of published rows (10-triggers.sql), which is still there when the update comes back.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER cfg.TR_RowDef_Immutable ON cfg.RowDef AFTER UPDATE AS
            IF EXISTS (SELECT 1 FROM inserted AS i JOIN deleted AS d ON d.Id = i.Id WHERE ISNULL(i.UnitId, -1) <> ISNULL(d.UnitId, -1))
                THROW 50002, N'A published row stays as it is.', 1;
            """);
        await migrator.MigrateAsync(all[index - 1]);
        Assert.Equal("none", await TextAsync(cs, "SELECT ISNULL(CAST(COL_LENGTH(N'cfg.RowDef', N'UnitId') AS varchar(9)), 'none')"));

        // The old build goes on: a new draft, published before the update comes back, had nobody to ask for the rule.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, PublishedAt, PublishedByUserId)
            VALUES (1, N'4', 1, SYSUTCDATETIME(), 1, SYSUTCDATETIME(), 1);
            """);
        await migrator.MigrateAsync(all[index]);

        Assert.Equal("kg_per_m3:-:-,own_unit:-:7,pct_vol:0:100", await TextAsync(cs, Units));
        Assert.Equal("1:0,2:0,3:1,4:0", await TextAsync(cs, Versions));
        Assert.Equal("own_unit", await TextAsync(cs, "SELECT ISNULL(MAX(u.Code), N'none') FROM cfg.RowDef AS r JOIN uom.Unit AS u ON u.Id = r.UnitId"));
        Assert.Equal("0", await TextAsync(cs, "SELECT CAST(COUNT(*) AS varchar(9)) FROM sys.tables WHERE name LIKE N'KeptUnit%' OR name = N'KeptRowUnit'"));
        Assert.Equal("on", await TextAsync(cs, "SELECT IIF(is_disabled = 0, 'on', 'off') FROM sys.triggers WHERE name = N'TR_RowDef_Immutable'"));
    }

    /// <summary>
    /// A runner of the script that goes on after an error must not reach the DROPs: what is kept is then the only copy.
    /// Mutation: take <c>SET XACT_ABORT ON</c> out of <see cref="UnitLimitsMigrationSql.TakeBack"/> - "0" copies are left.
    /// </summary>
    [Fact]
    public async Task What_cannot_be_taken_back_stays_kept()
    {
        var cs = await CreateDatabaseAsync("_UL01K");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        await db.GetService<IMigrator>().MigrateAsync(db.Database.GetMigrations().Single(m => m.EndsWith("_UL01UnitLimits", StringComparison.Ordinal)));
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE uom.Unit NOCHECK CONSTRAINT ALL;
            ALTER TABLE uom.Unit CHECK CONSTRAINT CK_Unit_Limits;
            INSERT INTO uom.Unit (Code, SymbolL10n, NameL10n, DimensionId) VALUES (N'own_unit', N'x', N'x', 1);
            """);
        await db.Database.ExecuteSqlRawAsync(UnitLimitsMigrationSql.Keep);
        await db.Database.ExecuteSqlRawAsync("UPDATE cfg.KeptUnitLimit SET MinValue = 5, MaxValue = 1;");

        var refused = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(UnitLimitsMigrationSql.TakeBack));

        Assert.Equal(547, refused.Number);
        Assert.Equal("3", await TextAsync(cs, "SELECT CAST(COUNT(*) AS varchar(9)) FROM sys.tables WHERE name LIKE N'KeptUnit%' OR name = N'KeptRowUnit'"));
    }

    private async Task<string> CreateDatabaseAsync(string suffix)
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + suffix;
        builder.InitialCatalog = "master";
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            IF DB_ID(N'{name}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{name}];
            END
            CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;
            """;
        await command.ExecuteNonQueryAsync();
        builder.InitialCatalog = name;
        return builder.ConnectionString;
    }

    private static async Task<string> TextAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return (string)(await command.ExecuteScalarAsync())!;
    }
}

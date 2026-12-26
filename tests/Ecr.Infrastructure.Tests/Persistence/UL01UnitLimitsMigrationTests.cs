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
/// submission because of them. The way back tells what it loses.
/// </summary>
/// <remarks>Mutation: leave out <c>WHERE Status = 0</c> in <c>Fill</c> - red, a published version refuses too.</remarks>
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
    public async Task Units_in_use_get_limits_and_only_drafts_refuse()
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

        await db.Database.ExecuteSqlRawAsync("""
            UPDATE cfg.RowDef SET UnitId = (SELECT Id FROM uom.Unit WHERE Code = N'own_unit');
            UPDATE uom.Unit SET MaxValue = 7 WHERE Code = N'own_unit';
            """);
        var printed = new List<string>();
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => printed.AddRange(e.Errors.Cast<SqlError>().Select(x => x.Message));
        await migrator.MigrateAsync(all[index - 1]);

        var lines = printed.Where(l => l.StartsWith("UL01", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, lines.Count);
        Assert.EndsWith(": 3", lines[0], StringComparison.Ordinal);
        Assert.EndsWith(": 1", lines[1], StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("unit own_unit", StringComparison.Ordinal) && l.Contains("to 7", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("row ONE", StringComparison.Ordinal) && l.EndsWith("unit own_unit", StringComparison.Ordinal));
        Assert.Equal("none", await TextAsync(cs, "SELECT ISNULL(CAST(COL_LENGTH(N'cfg.RowDef', N'UnitId') AS varchar(9)), 'none')"));

        await migrator.MigrateAsync(all[index]);
        Assert.Equal("kg_per_m3:0:-,own_unit:-:-,pct_vol:0:100", await TextAsync(cs, Units));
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

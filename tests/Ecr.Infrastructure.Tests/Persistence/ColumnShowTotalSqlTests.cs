using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F193: <c>cfg.ColumnDef.ShowTotal</c> against the trigger of frozen versions, by SQL past the application, and in the copy of a version.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F193")]
public sealed class ColumnShowTotalSqlTests(SqlServerFixture sql)
{
    private const int ColumnStructure = 50001;

    /// <summary>The database lets the setting through in a published and in a withdrawn version, back to «not set» too.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_trigger_lets_the_setting_through(int status)
    {
        var column = await FrozenColumnAsync(status);

        foreach (var value in new[] { "0", "1", "NULL" })
        {
            await ExecuteAsync($"UPDATE cfg.ColumnDef SET ShowTotal = {value} WHERE Id = {column}");
            Assert.Equal(value, await TextAsync($"SELECT ISNULL(CAST(ShowTotal AS varchar(4)), 'NULL') FROM cfg.ColumnDef WHERE Id = {column}"));
        }
    }

    /// <summary>The setting does not cover a structural change of the same statement: all of it is refused.</summary>
    [Theory]
    [InlineData(1, "Code = N'OTHER'")]
    [InlineData(1, "DataType = 3")]
    [InlineData(1, "IsRequired = 1 - IsRequired")]
    [InlineData(1, "IsMonthColumn = 1, MonthNumber = 5")]
    [InlineData(1, "IsDeleted = 1")]
    [InlineData(2, "Code = N'OTHER'")]
    [InlineData(2, "DataType = 3")]
    [InlineData(2, "IsRequired = 1 - IsRequired")]
    [InlineData(2, "IsMonthColumn = 1, MonthNumber = 5")]
    [InlineData(2, "IsDeleted = 1")]
    public async Task Nothing_structural_passes_together_with_it(int status, string change)
    {
        var column = await FrozenColumnAsync(status);
        await ExecuteAsync($"UPDATE cfg.ColumnDef SET ShowTotal = 1 WHERE Id = {column}");

        var error = await Assert.ThrowsAsync<SqlException>(
            () => ExecuteAsync($"UPDATE cfg.ColumnDef SET ShowTotal = 0, {change} WHERE Id = {column}"));

        Assert.Equal(ColumnStructure, error.Number);
        Assert.Equal("1", await TextAsync($"SELECT CAST(ShowTotal AS varchar(4)) FROM cfg.ColumnDef WHERE Id = {column}"));
    }

    [Fact]
    public async Task A_copy_of_a_version_takes_the_setting_along()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await ExecuteAsync($"UPDATE cfg.ColumnDef SET ShowTotal = 0 WHERE Id = {doc.ColumnDefIds[0]}");
        await ExecuteAsync($"UPDATE cfg.ColumnDef SET ShowTotal = 1 WHERE Id = {doc.ColumnDefIds[1]}");

        int cloneId;
        await using (var db = builder.CreateContext())
        {
            cloneId = await new TemplateVersionStore(db).CloneAsync(
                doc.TemplateVersionId, "2.0.0.1", 1, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        }

        Assert.Equal("0,1,NULL", await TextAsync($"""
            SELECT STRING_AGG(ISNULL(CAST(c.ShowTotal AS varchar(4)), 'NULL'), ',') WITHIN GROUP (ORDER BY c.Ordinal)
              FROM cfg.ColumnDef c JOIN cfg.TableDef t ON t.Id = c.TableDefId JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
             WHERE s.TemplateVersionId = {cloneId}
            """));
    }

    /// <summary>The way back loses which totals were switched off: the list is printed before the column goes, and only of those.</summary>
    [Fact]
    public async Task The_way_back_prints_the_switched_off_columns_before_it_drops_the_setting()
    {
        var cs = await CreateDatabaseAsync("_CT01");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_CT01ColumnShowTotal", StringComparison.Ordinal));
        Assert.True(index > 0, "The migration is missing.");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[index]);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE cfg.ColumnDef NOCHECK CONSTRAINT ALL;
            SET IDENTITY_INSERT cfg.ColumnDef ON;
            INSERT INTO cfg.ColumnDef (Id, TableDefId, Code, HeaderL10n, Ordinal, DataType, ShowTotal)
            VALUES (901, 6, N'OFF_ONE', N'{{}}', 1, 2, 0), (902, 6, N'ON_ONE', N'{{}}', 2, 2, 1), (903, 6, N'NOT_SET', N'{{}}', 3, 2, NULL),
                   (904, 6, N'OFF_TWO', N'{{}}', 4, 2, 0);
            SET IDENTITY_INSERT cfg.ColumnDef OFF;
            """);

        var printed = new List<string>();
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => printed.AddRange(e.Errors.Cast<SqlError>().Select(x => x.Message));
        await migrator.MigrateAsync(all[index - 1]);

        var lines = printed.Where(l => l.StartsWith("CT01", StringComparison.Ordinal)).ToList();
        Assert.Contains("2", lines[0], StringComparison.Ordinal);
        Assert.Equal(3, lines.Count);
        Assert.Contains("OFF_ONE", lines[1], StringComparison.Ordinal);
        Assert.Contains("OFF_TWO", lines[2], StringComparison.Ordinal);
        await using var check = new SqlConnection(cs);
        await check.OpenAsync();
        await using var command = check.CreateCommand();
        command.CommandText = "SELECT COL_LENGTH(N'cfg.ColumnDef', N'ShowTotal')";
        Assert.Equal(DBNull.Value, await command.ExecuteScalarAsync());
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

    private async Task<int> FrozenColumnAsync(int status)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        await ExecuteAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {doc.TemplateVersionId}");
        if (status == 2)
        {
            await ExecuteAsync(
                $"UPDATE cfg.TemplateVersion SET Status = 2, DeprecatedAt = SYSUTCDATETIME(), DeprecatedByUserId = 1 WHERE Id = {doc.TemplateVersionId}");
        }

        return doc.ColumnDefIds[0];
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> TextAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return (string)(await command.ExecuteScalarAsync())!;
    }
}

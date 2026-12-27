using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F198: the mark of a shadow stream is filled once by the old rule of the codes, and the way back tells what it loses.</summary>
/// <remarks>Mutation: remove the loop of <c>Fill</c> - red, the shadow of a shadow stays.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F198")]
public sealed class CT02CalcSubjectShadowOfMigrationTests(SqlServerFixture sql)
{
    /// <summary>
    /// The marked streams are exactly those the old rule left out of the reports: beside a calculation, a deleted one too. An ending without a
    /// calculation, or in the middle of a code, is no shadow. A chain of endings points to the calculation at its beginning.
    /// </summary>
    [Fact]
    public async Task The_mark_is_filled_by_the_old_rule_and_the_way_back_prints_it()
    {
        var cs = await CreateDatabaseAsync("_CT02");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_CT02CalcSubjectShadowOf", StringComparison.Ordinal));
        Assert.True(index > 0, "The migration is missing.");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[index - 1]);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE calc.CalcSubject NOCHECK CONSTRAINT ALL;
            INSERT INTO calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, DeletedAt)
            VALUES (N'ONE', N'x', 1, N'', N'K', 1, 1, NULL), (N'ONE_PI', N'x', 1, N'', N'K', 1, 1, NULL), (N'ONE_PI_PI', N'x', 1, N'', N'K', 1, 1, NULL),
                   (N'ONE_PI_PI_PI', N'x', 1, N'', N'K', 1, 1, NULL),
                   (N'GONE', N'x', 1, N'', N'K', 1, 1, SYSUTCDATETIME()), (N'GONE_PI', N'x', 1, N'', N'K', 1, 1, NULL),
                   (N'ALONE_PI', N'x', 1, N'', N'K', 1, 1, NULL), (N'ONE_PI_X', N'x', 1, N'', N'K', 1, 1, NULL), (N'TWO', N'x', 1, N'', N'K', 1, 1, NULL);
            """);
        const string OldRule = """
            SELECT STRING_AGG(s.Code, ',') WITHIN GROUP (ORDER BY s.Code) FROM calc.CalcSubject AS s
             WHERE EXISTS (SELECT 1 FROM calc.CalcSubject AS b WHERE s.Code = b.Code + N'_PI')
            """;
        var before = await TextAsync(cs, OldRule);
        Assert.Equal("GONE_PI,ONE_PI,ONE_PI_PI,ONE_PI_PI_PI", before);

        var printed = new List<string>();
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => printed.AddRange(e.Errors.Cast<SqlError>().Select(x => x.Message));
        await migrator.MigrateAsync(all[index]);

        Assert.Equal(before, await TextAsync(cs, "SELECT STRING_AGG(Code, ',') WITHIN GROUP (ORDER BY Code) FROM calc.CalcSubject WHERE ShadowOfId IS NOT NULL"));
        Assert.Equal(
            "GONE_PI>GONE,ONE_PI>ONE,ONE_PI_PI>ONE,ONE_PI_PI_PI>ONE",
            await TextAsync(cs, """
                SELECT STRING_AGG(CONCAT(s.Code, '>', b.Code), ',') WITHIN GROUP (ORDER BY s.Code)
                  FROM calc.CalcSubject AS s JOIN calc.CalcSubject AS b ON b.Id = s.ShadowOfId
                """));
        Assert.EndsWith(": 4", Assert.Single(printed, l => l.StartsWith("CT02", StringComparison.Ordinal)), StringComparison.Ordinal);

        // The database itself refuses a stream that is its own shadow, and a calculation that goes away while it has one. The purge from the
        // trash clears such references itself, so there the refusal is ShadowImpactProvider (SourceDeletionStoreTests).
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(
            () => db.Database.ExecuteSqlRawAsync("UPDATE calc.CalcSubject SET ShadowOfId = Id WHERE Code = N'TWO'"))).Number);
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(
            () => db.Database.ExecuteSqlRawAsync("DELETE FROM calc.CalcSubject WHERE Code = N'GONE'"))).Number);

        await db.Database.ExecuteSqlRawAsync(
            "UPDATE calc.CalcSubject SET ShadowOfId = (SELECT Id FROM calc.CalcSubject WHERE Code = N'TWO') WHERE Code = N'ALONE_PI'");
        printed.Clear();
        await migrator.MigrateAsync(all[index - 1]);
        var lines = printed.Where(l => l.StartsWith("CT02", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, lines.Count);
        Assert.EndsWith(": 5", lines[0], StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("ALONE_PI", StringComparison.Ordinal) && l.Contains("counted in the reports", StringComparison.Ordinal));
        Assert.Equal("none", await TextAsync(cs, "SELECT ISNULL(CAST(COL_LENGTH(N'calc.CalcSubject', N'ShadowOfId') AS varchar(9)), 'none')"));

        await migrator.MigrateAsync(all[index]);
        Assert.Equal(before, await TextAsync(cs, "SELECT STRING_AGG(Code, ',') WITHIN GROUP (ORDER BY Code) FROM calc.CalcSubject WHERE ShadowOfId IS NOT NULL"));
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

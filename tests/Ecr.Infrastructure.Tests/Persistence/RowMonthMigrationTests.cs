using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-month-rows-two-numbers: back to the old build and forward again. The table stays one table of the year, so a value typed under the old
/// build is not hidden, and its rows get their months back, so an approved month locks its own rows only.
/// </summary>
/// <remarks>Mutation: leave <c>KeepMonths</c> out of <c>Down</c> or <c>TakeMonthsBack</c> out of <c>Up</c> - red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-month-rows-two-numbers")]
public sealed class RowMonthMigrationTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Down_and_up_again_keep_the_months_of_the_rows_and_the_layout()
    {
        var cs = await CreateDatabaseAsync("_MR02");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_MR02RowDefMonthNumber", StringComparison.Ordinal));
        Assert.True(index > 0, "The migration is missing.");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[index]);

        // As the fill leaves it: one table of the year (3), a month on the heading rows, none on the row below.
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE cfg.TableDef NOCHECK CONSTRAINT ALL;
            ALTER TABLE cfg.RowDef NOCHECK CONSTRAINT ALL;
            SET IDENTITY_INSERT cfg.TableDef ON;
            INSERT INTO cfg.TableDef (Id, SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode) VALUES (6, 70, N'T', N'{{}}', 1, 3, 0);
            SET IDENTITY_INSERT cfg.TableDef OFF;
            SET IDENTITY_INSERT cfg.RowDef ON;
            INSERT INTO cfg.RowDef (Id, TableDefId, RowKey, Ordinal, LabelL10n, RowKind, MonthNumber)
            VALUES (1, 6, N'R1', 1, N'{{}}', 0, 1), (2, 6, N'R2', 2, N'{{}}', 0, 2), (3, 6, N'R3', 3, N'{{}}', 0, NULL);
            SET IDENTITY_INSERT cfg.RowDef OFF;
            """);

        await migrator.MigrateAsync(all[index - 1]);
        Assert.Equal(0, await CountAsync(cs, "sys.columns WHERE name = N'MonthNumber' AND object_id = OBJECT_ID(N'cfg.RowDef')"));
        Assert.Equal(1, await CountAsync(cs, "cfg.TableDef WHERE Id = 6 AND LayoutKind = 3"));

        await migrator.MigrateAsync(all[index]);
        Assert.Equal(2, await CountAsync(cs, "cfg.RowDef WHERE MonthNumber = Id"));
        Assert.Equal(1, await CountAsync(cs, "cfg.RowDef WHERE Id = 3 AND MonthNumber IS NULL"));
        Assert.Equal(0, await CountAsync(cs, "sys.tables WHERE name = N'KeptRowMonth'"));
    }

    private async Task<string> CreateDatabaseAsync(string suffix)
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + suffix;
        builder.InitialCatalog = "master";
        await using (var connection = new SqlConnection(builder.ConnectionString))
        {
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
        }

        builder.InitialCatalog = name;
        return builder.ConnectionString;
    }

    private static async Task<int> CountAsync(string connectionString, string from)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM " + from;
        return (int)(await command.ExecuteScalarAsync())!;
    }
}

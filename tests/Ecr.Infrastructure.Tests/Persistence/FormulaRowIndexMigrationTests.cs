using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>FD01: the index of the formulas by their row comes and goes alone, and a second run changes nothing.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F161")]
public sealed class FormulaRowIndexMigrationTests(SqlServerFixture sql)
{
    private const string Added = "IX_FormulaDef_Row|RowDefId|0|([RowDefId] IS NOT NULL)\nIX_FormulaDef_Row|TableDefId|1|([RowDefId] IS NOT NULL)\n"
                                 + "IX_FormulaDef_Row|IsDeleted|1|([RowDefId] IS NOT NULL)\n";

    [Fact]
    public async Task The_index_is_added_once_and_taken_away_alone()
    {
        var cs = await CreateDatabaseAsync("_FD01");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_FD01FormulaRowIndex", StringComparison.Ordinal));
        Assert.True(index > 0, "The migration is missing.");
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(all[index - 1]);
        var before = await IndexesAsync(cs);
        Assert.DoesNotContain("IX_FormulaDef_Row|", before, StringComparison.Ordinal);

        await migrator.MigrateAsync(all[index]);
        Assert.Equal(Added + before, await IndexesAsync(cs));
        await migrator.MigrateAsync(all[index]);
        Assert.Equal(Added + before, await IndexesAsync(cs));

        await migrator.MigrateAsync(all[index - 1]);
        Assert.Equal(before, await IndexesAsync(cs));
    }

    /// <summary>The indexes of the table: name, column, included or not, filter. The new one stands first by its name.</summary>
    private static async Task<string> IndexesAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONCAT(i.name, N'|', c.name, N'|', ic.is_included_column, N'|', i.filter_definition)
              FROM sys.indexes AS i
              JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
              JOIN sys.columns AS c ON c.object_id = i.object_id AND c.column_id = ic.column_id
             WHERE i.object_id = OBJECT_ID(N'cfg.FormulaDef') ORDER BY i.name, ic.index_column_id
            """;
        var text = new System.Text.StringBuilder();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            text.Append(reader.GetString(0)).Append('\n');
        }

        return text.ToString();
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
}

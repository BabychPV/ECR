using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>F200: the parts there are stay as they were; the way back takes away only the parts of numbers of methodologies, and says how many.</summary>
/// <remarks>Mutation: remove the DELETE of <c>RemoveDivided</c> - red, parts that belong to nothing stay.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F200")]
public sealed class PP01CellPermitPartResultMigrationTests(SqlServerFixture sql)
{
    private const string Parts = """
        SELECT STRING_AGG(CONCAT(RowKey, '/', PartNo, '=', CONVERT(varchar(60), ValueNumeric)), ', ') WITHIN GROUP (ORDER BY RowKey, PartNo)
          FROM doc.CellPermitPart
        """;

    private const string Columns = """
        SELECT CONCAT(COL_LENGTH(N'doc.CellPermitPart', N'MethodologyId'), '|', COL_LENGTH(N'doc.CellPermitPart', N'OutputCode'), '|',
                      COL_LENGTH(N'doc.CellPermitPart', N'SubstanceEntryId'))
        """;

    /// <summary>What the report by permit searches a result by: only the parts of results stand in it, all it asks for with them.</summary>
    private const string Index = """
        SELECT ISNULL((SELECT CONCAT(i.filter_definition, '|', (SELECT COUNT(*) FROM sys.index_columns AS k WHERE k.object_id = i.object_id AND k.index_id = i.index_id))
                         FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID(N'doc.CellPermitPart') AND i.name = N'IX_CellPermitPart_Result'), '')
        """;

    [Fact]
    public async Task The_way_back_takes_only_the_parts_of_results_and_prints_how_many()
    {
        var cs = await CreateDatabaseAsync("_PP01");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_PP01CellPermitPartResult", StringComparison.Ordinal));
        Assert.True(index > 0, "The migration is missing.");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(all[index - 1]);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE doc.CellPermitPart NOCHECK CONSTRAINT ALL;
            INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
            VALUES (202601, 1, 1, N'TYPED', 1, 1, 1, '2026-01-01', '2026-01-14', 1.5), (202601, 1, 1, N'TYPED', 1, 2, 1, '2026-01-15', '2026-01-31', NULL);
            """);
        var before = await TextAsync(cs, Parts);

        await migrator.MigrateAsync(all[index]);

        Assert.Equal("4|128|4", await TextAsync(cs, Columns));
        Assert.Equal("([MethodologyId] IS NOT NULL)|14", await TextAsync(cs, Index));
        Assert.Equal(before, await TextAsync(cs, Parts));
        Assert.Equal("0", await TextAsync(cs, "SELECT CONVERT(varchar(9), COUNT(*)) FROM doc.CellPermitPart WHERE COALESCE(MethodologyId, SubstanceEntryId, LEN(OutputCode)) IS NOT NULL"));
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric,
                                            MethodologyId, OutputCode, SubstanceEntryId)
            VALUES (202601, 1, 1, N'RESULT', 2, 1, 1, '2026-01-01', '2026-01-14', 5, 7, N'OUT', NULL), (202601, 1, 1, N'RESULT', 2, 2, 1, '2026-01-15', '2026-01-31', 7, 7, N'OUT', NULL),
                   (202601, 2, 1, N'RESULT', 2, 1, 1, '2026-01-01', '2026-01-14', 5, 7, N'OUT', 9);
            """);

        var printed = new List<string>();
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => printed.AddRange(e.Errors.Cast<SqlError>().Select(x => x.Message));
        await migrator.MigrateAsync(all[index - 1]);

        Assert.EndsWith(": 3, documents: 2", Assert.Single(printed, l => l.StartsWith("PP01", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Equal("||", await TextAsync(cs, Columns));
        Assert.Equal("", await TextAsync(cs, Index));
        Assert.Equal(before, await TextAsync(cs, Parts));

        await migrator.MigrateAsync(all[index]);
        Assert.Equal("4|128|4", await TextAsync(cs, Columns));
        Assert.Equal("([MethodologyId] IS NOT NULL)|14", await TextAsync(cs, Index));
        Assert.Equal(before, await TextAsync(cs, Parts));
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

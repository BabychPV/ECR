using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The indexes of <see cref="SP01ReadIndexes"/>: there, taken back, there again; built also by an edition without <c>ONLINE</c>.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "H08")]
public sealed class SP01ReadIndexesMigrationTests
{
    private const string Mine = """
        SELECT CONCAT(OBJECT_SCHEMA_NAME(i.object_id), '.', OBJECT_NAME(i.object_id), ' ', i.name, ' ', i.filter_definition) AS Value
          FROM sys.indexes AS i
         WHERE i.name IN (N'IX_ColumnDef_CascadeFromColumnId', N'IX_ColumnDef_TableLookup', N'IX_RowWindowValue_Map', N'IX_ApprovalState_NotApproved',
                          N'IX_ApprovalState_WithoutBindings', N'IX_CalculationRun_CurrentMonth')
            OR (i.name IN (N'IX_Document_Template', N'IX_CalculationRun_Running')
                AND EXISTS (SELECT 1 FROM sys.index_columns AS k
                             WHERE k.object_id = i.object_id AND k.index_id = i.index_id AND COL_NAME(k.object_id, k.column_id) = N'ProjectId'))
        """;

    /// <summary>An administrator may have removed the two indexes that were there before.</summary>
    private const string RemovedByHand = "DROP INDEX IX_Document_Template ON doc.Document; DROP INDEX IX_CalculationRun_Running ON calc.CalculationRun;";

    private const string Former =
        "SELECT COUNT(*) AS Value FROM sys.indexes WHERE name IN (N'IX_Document_Template', N'IX_CalculationRun_Running')";

    private static readonly string[] All =
    [
        "calc.CalculationRun IX_CalculationRun_CurrentMonth ([Status]='Current')",
        "calc.CalculationRun IX_CalculationRun_Running ([Status]='Running')",
        "cfg.ColumnDef IX_ColumnDef_CascadeFromColumnId ",
        "cfg.ColumnDef IX_ColumnDef_TableLookup ",
        "doc.Document IX_Document_Template ",
        "ext.RowWindowValue IX_RowWindowValue_Map ",
        "wf.ApprovalState IX_ApprovalState_NotApproved ([Status] IN ((0), (1), (3)))",
        "wf.ApprovalState IX_ApprovalState_WithoutBindings ([Status]=(2) AND [ApprovedBindingSetId] IS NULL)",
    ];

    [Fact]
    public async Task The_way_back_takes_the_indexes_and_the_next_update_builds_them_again()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_SP01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(new SqlConnectionStringBuilder(fixture.ConnectionString).ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_SP01ReadIndexes", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Empty(await FoundAsync(db));

            await db.Database.ExecuteSqlRawAsync(RemovedByHand);
            const string standardEdition = "2";
            await db.Database.ExecuteSqlRawAsync(SP01ReadIndexes.CreateSql(standardEdition));
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index]); // What is there stays.
            Assert.Equal(All, await FoundAsync(db));

            await db.Database.ExecuteSqlRawAsync(RemovedByHand);
            await migrator.MigrateAsync(names[index - 1]);
            Assert.Equal(2, await db.Database.SqlQueryRaw<int>(Former).SingleAsync());

            await db.Database.ExecuteSqlRawAsync(RemovedByHand);
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(All, await FoundAsync(db));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<List<string>> FoundAsync(EcrDbContext db)
        => [.. (await db.Database.SqlQueryRaw<string>(Mine).ToListAsync()).Order(StringComparer.Ordinal)];
}

using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The index of <see cref="DS01DocumentSheetIndex"/>: there, taken back, there again; built also by an edition without <c>ONLINE</c>.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DS01DocumentSheetIndexMigrationTests
{
    private const string Columns = """
        SELECT CONCAT(CASE WHEN k.is_included_column = 1 THEN '+' END, COL_NAME(k.object_id, k.column_id)) AS Value
          FROM sys.indexes AS i JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id
         WHERE i.object_id = OBJECT_ID(N'doc.DocumentSheet') AND i.name = N'IX_DocumentSheet_Document'
        """;

    private static readonly string[] All = ["+CopyOfId", "+CopyOrdinal", "+IsIncluded", "+NameOverrideL10n", "+SheetDefId", "DocumentId"];

    [Fact]
    public async Task The_way_back_takes_the_index_and_the_next_update_builds_it_again()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_DS01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_DS01DocumentSheetIndex", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Empty(await FoundAsync(db));

            const string standardEdition = "2";
            await db.Database.ExecuteSqlRawAsync(DS01DocumentSheetIndex.CreateSql(standardEdition));
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index]); // What is there stays.
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(All, await FoundAsync(db));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<List<string>> FoundAsync(EcrDbContext db)
        => [.. (await db.Database.SqlQueryRaw<string>(Columns).ToListAsync()).Order(StringComparer.Ordinal)];
}

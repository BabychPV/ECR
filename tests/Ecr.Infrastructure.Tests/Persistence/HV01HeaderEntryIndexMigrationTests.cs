using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The index of <see cref="HV01HeaderEntryIndex"/>: there, taken back, there again; built also by an edition without <c>ONLINE</c>; and what it costs the
/// one who writes a header value.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class HV01HeaderEntryIndexMigrationTests(ITestOutputHelper output)
{
    private const int Documents = 20_000;

    private const string Columns = """
        SELECT CONCAT(k.key_ordinal, ':', COL_NAME(k.object_id, k.column_id), ' ', i.filter_definition) AS Value
          FROM sys.indexes AS i JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id
         WHERE i.object_id = OBJECT_ID(N'doc.DocumentHeaderValue') AND i.name = N'IX_DocumentHeaderValue_Entry'
        """;

    private static readonly string[] All = ["1:ValueRegistryEntryId ([ValueRegistryEntryId] IS NOT NULL)", "2:DocumentId ([ValueRegistryEntryId] IS NOT NULL)"];

    [Fact]
    public async Task The_index_comes_and_goes_and_a_header_value_is_still_cheap_to_write()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_HV01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_HV01HeaderEntryIndex", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Empty(await FoundAsync(db));

            // Only the values matter here, not what they belong to.
            await db.Database.ExecuteSqlAsync($"""
                ALTER TABLE doc.DocumentHeaderValue NOCHECK CONSTRAINT ALL;
                WITH n AS (SELECT TOP ({Documents}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId, ValueString)
                SELECT n.i * 2, f.i, CASE WHEN f.i = 1 THEN n.i % 500 + 1 END, CASE WHEN f.i > 1 THEN N'Value of a header field' END
                  FROM n CROSS JOIN (VALUES (1), (2), (3)) AS f (i) ORDER BY n.i, f.i;
                """);
            var before = await WriteAsync(db, 10_001);

            const string standardEdition = "2";
            await db.Database.ExecuteSqlRawAsync(HV01HeaderEntryIndex.CreateSql(standardEdition));
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index]); // What is there stays.
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(All, await FoundAsync(db));

            var after = await WriteAsync(db, 10_003);
            output.WriteLine($"insert, change of the permit, delete of one value: {string.Join(" / ", before)} pages without the index, {string.Join(" / ", after)} with it");
            Assert.All(before.Zip(after), x => Assert.True(x.Second - x.First <= 12, $"{x.First} -> {x.Second} pages"));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>Pages of an insert, of a change of the permit and of a delete of one header value; the document is one that has none yet.</summary>
    private static async Task<List<long>> WriteAsync(EcrDbContext db, int document)
    {
        var pages = new List<long>();
        foreach (var statement in new[]
        {
            "INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueRegistryEntryId) VALUES (@d, 1, 7)",
            "UPDATE doc.DocumentHeaderValue SET ValueRegistryEntryId = 8 WHERE DocumentId = @d AND HeaderFieldDefId = 1",
            "DELETE FROM doc.DocumentHeaderValue WHERE DocumentId = @d AND HeaderFieldDefId = 1",
        })
        {
            // Four documents in turn: the smallest number is the one without the compilation.
            var next = document;
            var (smallest, rows) = await PagesOf.SmallestAsync(db, () =>
                db.Database.ExecuteSqlRawAsync(statement, new Microsoft.Data.SqlClient.SqlParameter("@d", (next += 100) * 1L)));
            Assert.Equal(1, rows);
            pages.Add(smallest);
        }

        return pages;
    }

    private static async Task<List<string>> FoundAsync(EcrDbContext db)
        => [.. (await db.Database.SqlQueryRaw<string>(Columns).ToListAsync()).Order(StringComparer.Ordinal)];
}

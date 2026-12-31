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
/// The indexes of <see cref="PS01ReadIndexes"/>: there, taken back, there again; built also by an edition without <c>ONLINE</c>; what a search by the permit
/// reads, and what the indexes cost the one who writes a later permit or a value of a time window.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class PS01ReadIndexesMigrationTests(ITestOutputHelper output)
{
    private const string Mine = """
        SELECT CONCAT(i.name, ' ', CASE WHEN k.is_included_column = 1 THEN 'i' ELSE CAST(k.key_ordinal AS varchar(3)) END, ':',
                      COL_NAME(k.object_id, k.column_id), ' ', i.filter_definition) AS Value
          FROM sys.indexes AS i JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id
         WHERE (i.object_id = OBJECT_ID(N'doc.PermitSegment') AND i.name = N'IX_PermitSegment_Entry')
            OR (i.object_id = OBJECT_ID(N'ext.RowWindowValue') AND i.name = N'IX_RowWindowValue_Instance')
        """;

    private const string Former = "SELECT COUNT(*) AS Value FROM sys.indexes WHERE object_id IN (OBJECT_ID(N'doc.PermitSegment'), OBJECT_ID(N'ext.RowWindowValue'))";

    private const string WindowValue = """
        INSERT INTO ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc,
            Summary, ComputedBy, TargetUnitId, PointCount, [Status], RetrievedAt, IsCurrent)
        """;

    private static readonly string[] All =
    [
        "IX_PermitSegment_Entry 1:RegistryEntryId ", "IX_PermitSegment_Entry i:ColumnDefId ", "IX_PermitSegment_Entry i:DocumentId ",
        "IX_PermitSegment_Entry i:HeaderFieldDefId ", "IX_RowWindowValue_Instance 1:PeriodKey ", "IX_RowWindowValue_Instance 2:TableInstanceId ",
    ];

    [Fact]
    public async Task The_indexes_come_and_go_and_writing_stays_cheap()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_PS01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_PS01ReadIndexes", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            Assert.Equal(All, await FoundAsync(db));
            var others = await CountAsync(db) - 2;

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Empty(await FoundAsync(db));
            Assert.Equal(others, await CountAsync(db));

            // Only the values matter here, not what they belong to.
            await db.Database.ExecuteSqlRawAsync($"""
                ALTER TABLE doc.PermitSegment NOCHECK CONSTRAINT ALL;
                ALTER TABLE ext.RowWindowValue NOCHECK CONSTRAINT ALL;
                WITH n AS (SELECT TOP (60000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                INSERT INTO doc.PermitSegment (DocumentId, HeaderFieldDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
                SELECT n.i, 1, '2026-01-01', n.i % 2000 + 1, 1, SYSUTCDATETIME() FROM n;
                WITH n AS (SELECT TOP (60000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                {WindowValue}
                SELECT 202601, n.i % 1000 + 1, CONCAT(N'R', n.i), 1, 1, 1, N'F', '2026-01-01', '2026-01-02', 0, 0, 1, 1, N'Fetched', '2026-01-02', 0 FROM n;
                """);
            var before = await WriteAsync(db, 1_000_000);
            var readBefore = await ReadAsync(db);

            const string standardEdition = "2";
            await db.Database.ExecuteSqlRawAsync(PS01ReadIndexes.CreateSql(standardEdition));
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index]); // What is there stays.
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Equal(others, await CountAsync(db));
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(All, await FoundAsync(db));

            var after = await WriteAsync(db, 2_000_000);
            var readAfter = await ReadAsync(db);
            output.WriteLine($"later permit: insert, change of the permit, delete; window value: insert, delete: {string.Join(" / ", before)} pages without the indexes, {string.Join(" / ", after)} with them");
            output.WriteLine($"search by one permit: {readBefore} pages without the index, {readAfter} with it");
            Assert.All(before.Zip(after), x => Assert.True(x.Second - x.First <= 12, $"{x.First} -> {x.Second} pages"));
            Assert.True(readAfter <= 5, $"{readAfter} pages");
            Assert.True(readBefore > 50, $"{readBefore} pages");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<long> ReadAsync(EcrDbContext db)
        => (await PagesOf.SmallestAsync(db, async () =>
            (await db.PermitSegments.AsNoTracking()
                .Where(s => s.RegistryEntryId == 7)
                .Select(s => new { s.DocumentId, s.HeaderFieldDefId, s.ColumnDefId })
                .ToListAsync()).Count)).Item1;

    /// <summary>Pages of each statement for one row; the document and the table are ones that have none yet.</summary>
    private static async Task<List<long>> WriteAsync(EcrDbContext db, int first)
    {
        var pages = new List<long>();
        foreach (var statement in new[]
        {
            "INSERT INTO doc.PermitSegment (DocumentId, HeaderFieldDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt) VALUES (@d, 1, '2026-01-01', 7, 1, SYSUTCDATETIME())",
            "UPDATE doc.PermitSegment SET RegistryEntryId = 8 WHERE DocumentId = @d AND HeaderFieldDefId = 1",
            "DELETE FROM doc.PermitSegment WHERE DocumentId = @d AND HeaderFieldDefId = 1",
            $"{WindowValue} VALUES (202601, @d, N'R', 1, 1, 1, N'F', '2026-01-01', '2026-01-02', 0, 0, 1, 1, N'Fetched', '2026-01-02', 1)",
            "DELETE FROM ext.RowWindowValue WHERE PeriodKey = 202601 AND TableInstanceId = @d AND RowKey = N'R' AND ColumnDefId = 1 AND IsCurrent = 1",
        })
        {
            // Several rows in turn: the smallest number is the one without the compilation.
            var next = first;
            var (smallest, rows) = await PagesOf.SmallestAsync(db, () =>
                db.Database.ExecuteSqlRawAsync(statement, new Microsoft.Data.SqlClient.SqlParameter("@d", (next += 100) * 1L)));
            Assert.Equal(1, rows);
            pages.Add(smallest);
        }

        return pages;
    }

    private static async Task<int> CountAsync(EcrDbContext db) => await db.Database.SqlQueryRaw<int>(Former).SingleAsync();

    private static async Task<List<string>> FoundAsync(EcrDbContext db)
        => [.. (await db.Database.SqlQueryRaw<string>(Mine).ToListAsync()).Order(StringComparer.Ordinal)];
}

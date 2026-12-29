using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The indexes of <see cref="CR01ColumnRenameProjectIndex"/>: there, taken back, there again; built also by an edition without <c>ONLINE</c>; the pairs are written
/// with them as before; and what a project has renamed costs the same whatever other projects have.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class CR01ColumnRenameProjectIndexMigrationTests(ITestOutputHelper output)
{
    private const int Project = 7;
    private const int Foreign = 50_000;

    private const string Columns = """
        SELECT CONCAT(i.name, N':', COL_NAME(k.object_id, k.column_id), N':', i.filter_definition) AS Value
          FROM sys.indexes AS i JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id
         WHERE i.name IN (N'IX_ColumnRenameProject_Project', N'IX_ColumnRename_LegacyGlobal')
            OR (i.name = N'IX_TableDiscussionMessage_Chat' AND COL_NAME(k.object_id, k.column_id) = N'EditedAt')
        """;

    private static readonly string[] All =
    [
        "IX_ColumnRenameProject_Project:FromColumnDefId:", "IX_ColumnRenameProject_Project:ProjectId:", "IX_ColumnRenameProject_Project:ToColumnDefId:",
        "IX_ColumnRename_LegacyGlobal:FromColumnDefId:([IsLegacyGlobal]=(1))", "IX_ColumnRename_LegacyGlobal:ToColumnDefId:([IsLegacyGlobal]=(1))",
        "IX_TableDiscussionMessage_Chat:EditedAt:",
    ];

    [Fact]
    public async Task The_indexes_come_and_go_and_the_pairs_of_other_projects_cost_nothing()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_CR01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_CR01ColumnRenameProjectIndex", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Empty(await FoundAsync(db));

            await db.Database.ExecuteSqlAsync($"""
                WITH n AS (SELECT TOP ({Foreign}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId) SELECT 1000000 + i, 2000000 + i FROM n;
                INSERT INTO cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId)
                SELECT FromColumnDefId, ToColumnDefId, 100 + FromColumnDefId % 50 FROM cfg.ColumnRename WHERE FromColumnDefId > 1000000;
                """);
            await RenameAsync(db, fixture.ConnectionString, 11, 12);
            var before = await PagesAsync(fixture.ConnectionString);

            const string standardEdition = "2";
            await db.Database.ExecuteSqlRawAsync(CR01ColumnRenameProjectIndex.CreateSql(standardEdition));
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index]); // What is there stays.
            Assert.Equal(All, await FoundAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(All, await FoundAsync(db));

            // A move of the project writes its pairs, and they are found; so is an obsolete global one.
            await RenameAsync(db, fixture.ConnectionString, 21, 22);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES (31, 32, 1)");
            var after = await PagesAsync(fixture.ConnectionString);

            output.WriteLine($"{Foreign} pairs of other projects: {before.Pages} pages without the indexes, {after.Pages} with them");
            Assert.Equal(("7/1/132/11/0/0/0", "7/2/594/32/1/992/31"), (before.Mark, after.Mark));
            Assert.True(before.Pages > 100 && after.Pages <= 10, $"{before.Pages} -> {after.Pages} pages");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>
    /// A chat of 200 messages in each of 82 tables, asked for half of the year: neither the page nor the summary goes to the rows of the messages. Without the migration
    /// the answers are the same.
    /// </summary>
    [Fact]
    public async Task Some_months_of_a_chat_are_counted_from_the_index_alone()
    {
        const int tables = 82;
        const int messages = 200;
        var fixture = SqlServerFixture.WithOwnDatabase("_CR01C");
        await fixture.InitializeAsync();
        try
        {
            var document = (await new TestDocumentBuilder(fixture.ConnectionString).BuildAsync(columnCount: 1, rowCount: 1)).DocumentId;
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var reader = new User("cr01_reader", "Person", AuthProvider.Local);
            var author = new User("cr01_author", "Person", AuthProvider.Local);
            reader.SetPassword("hash-for-test");
            author.SetPassword("hash-for-test");
            db.Users.AddRange(reader, author);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"""
                WITH n AS (SELECT TOP ({messages}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS i FROM sys.all_columns),
                     t AS (SELECT TOP ({tables}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS i FROM sys.all_columns)
                INSERT INTO doc.TableDiscussionMessage (DocumentId, TableDefCode, SheetCopyKey, PeriodKey, AuthorUserId, Body, CreatedAt, EditedAt)
                SELECT {document}, CONCAT('T', t.i), 0, 202601 + n.i % 12, {author.Id}, REPLICATE(N'text ', 60), DATEADD(minute, n.i, '2026-01-01'),
                       CASE WHEN n.i % 5 = 0 THEN DATEADD(second, 60 * n.i + 30, '2026-01-01') END
                  FROM n CROSS JOIN t;
                """);
            int[] months = [.. Enumerable.Range(202601, 6)];
            var restricted = Enumerable.Range(1, tables).ToDictionary(i => $"T{i}", _ => (IReadOnlyCollection<int>)months);
            var store = new TableDiscussionStore(db);

            async Task<(long Page, long Summary, string Answers)> AskAsync()
            {
                var (page, state) = await PagesOf.SmallestAsync(
                    db, () => store.StateOfPeriodsAsync(document, new TableChatKey("T7"), 0, months, CancellationToken.None));
                var (summary, rows) = await PagesOf.SmallestAsync(
                    db, () => store.SummaryAsync(document, [], restricted, reader.Id, CancellationToken.None));
                Assert.Equal(tables, rows.Count);
                return (page, summary, $"{state}\n{string.Join('\n', rows.OrderBy(r => r.TableCode, StringComparer.Ordinal))}");
            }

            var after = await AskAsync();
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_CR01ColumnRenameProjectIndex", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(names[index - 1]);
            var former = await db.Database.SqlQueryRaw<string>("""
                SELECT COL_NAME(k.object_id, k.column_id) AS Value FROM sys.indexes AS i JOIN sys.index_columns AS k ON k.object_id = i.object_id AND k.index_id = i.index_id
                 WHERE i.name = N'IX_TableDiscussionMessage_Chat'
                """).ToListAsync();
            Assert.Equal(
                ["AuthorUserId", "CreatedAt", "DeletedAt", "DocumentId", "Id", "PeriodKey", "SheetCopyKey", "TableDefCode"], former.Order(StringComparer.Ordinal));
            var before = await AskAsync();

            output.WriteLine($"{tables} tables of {messages} messages, the state of a page: {before.Page} pages before, {after.Page} after");
            output.WriteLine($"{tables} tables of {messages} messages, the summary: {before.Summary} pages before, {after.Summary} after");
            Assert.Equal(before.Answers, after.Answers);
            Assert.True(after.Page * 5 < before.Page, $"{before.Page} -> {after.Page} pages of the state");
            Assert.True(after.Summary * 2 < before.Summary, $"{before.Summary} -> {after.Summary} pages of the summary");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>A pair as a move writes it, and its project.</summary>
    private static async Task RenameAsync(EcrDbContext db, string connectionString, int from, int to)
    {
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = DocumentVersionMigrationStore.ColumnRenameInsertSql;
            command.Parameters.AddWithValue("@renames", $$"""[{"f":{{from}},"t":{{to}}}]""");
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        db.ColumnRenameProjects.Add(new ColumnRenameProject(from, to, Project));
        await db.SaveChangesAsync();
    }

    private static async Task<(string? Mark, long Pages)> PagesAsync(string connectionString)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).Options);
        var mapper = new ColumnPathMapper(db);
        var (pages, mark) = await PagesOf.SmallestAsync(db, () => mapper.MarkOfRenamesAsync(Project, CancellationToken.None));
        return (mark, pages);
    }

    private static async Task<List<string>> FoundAsync(EcrDbContext db)
        => [.. (await db.Database.SqlQueryRaw<string>(Columns).ToListAsync()).Order(StringComparer.Ordinal)];
}

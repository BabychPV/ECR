using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The tables of people who work in place of an owner, and the column of the approval log: there, taken back, there again; the script of the update run a
/// second time changes nothing, and the approval log keeps its rows both ways. The way back works with entries in the tables, too.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F384")]
public sealed class OS01OwnerStandInMigrationTests
{
    /// <summary>Columns, indexes and constraints that come with the migration.</summary>
    private const string Parts = """
        SELECT CONCAT(OBJECT_NAME(c.object_id), '.', c.name) AS Value FROM sys.columns AS c
         WHERE c.object_id IN (OBJECT_ID(N'doc.OwnerStandIn'), OBJECT_ID(N'doc.OwnerStandInDocument'))
            OR (c.object_id = OBJECT_ID(N'wf.ApprovalEvent') AND c.name = N'StoodInForUserId')
        UNION ALL
        SELECT i.name FROM sys.indexes AS i WHERE i.object_id IN (OBJECT_ID(N'doc.OwnerStandIn'), OBJECT_ID(N'doc.OwnerStandInDocument'))
        UNION ALL
        SELECT o.name FROM sys.objects AS o
         WHERE o.parent_object_id IN (OBJECT_ID(N'doc.OwnerStandIn'), OBJECT_ID(N'doc.OwnerStandInDocument')) AND o.type IN ('F', 'C')
        """;

    [Fact]
    public async Task The_tables_come_and_go_and_the_approval_log_keeps_its_rows()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_OS01");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_OS01OwnerStandIn", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            var all = await PartsAsync(db);
            Assert.Contains("ApprovalEvent.StoodInForUserId", all);
            Assert.Contains("IX_OwnerStandIn_Person", all);
            Assert.Contains("IX_OwnerStandIn_Owner", all);
            Assert.Contains("CK_OwnerStandIn_People", all);
            Assert.Contains("FK_OwnerStandInDocument_Document", all);

            // Only that the row stays matters here, not what it belongs to.
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE wf.ApprovalEvent NOCHECK CONSTRAINT ALL;
                INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, [Action], ByUserId, At)
                VALUES (1, 1, 202601, 0, 1, 1, 1, SYSUTCDATETIME());
                UPDATE wf.ApprovalEvent SET StoodInForUserId = 2;
                ALTER TABLE doc.OwnerStandIn NOCHECK CONSTRAINT ALL;
                ALTER TABLE doc.OwnerStandInDocument NOCHECK CONSTRAINT ALL;
                INSERT INTO doc.OwnerStandIn (ProjectId, OwnerUserId, StandInUserId, FirstDay, LastDay, AllDocuments, MayApprove, CreatedByUserId, CreatedAt)
                VALUES (1, 2, 3, '20270111', '20270115', 0, 1, 2, SYSUTCDATETIME());
                INSERT INTO doc.OwnerStandInDocument (StandInId, DocumentId) VALUES (SCOPE_IDENTITY(), 1);
                """);

            await migrator.MigrateAsync(names[index - 1]);
            Assert.Empty(await PartsAsync(db));
            Assert.Equal(1, await LogAsync(db));

            var script = migrator.GenerateScript(names[index - 1], names[index], MigrationsSqlGenerationOptions.Idempotent);
            await RunAsync(db, script);
            Assert.Equal(all, await PartsAsync(db));
            await RunAsync(db, script);
            Assert.Equal(all, await PartsAsync(db));
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>(
                "SELECT (SELECT COUNT(*) FROM doc.OwnerStandIn) + (SELECT COUNT(StoodInForUserId) FROM wf.ApprovalEvent) AS Value").SingleAsync());
            Assert.Equal(1, await LogAsync(db));

            await migrator.MigrateAsync(names[index - 1]);
            await migrator.MigrateAsync(names[index]);
            Assert.Equal(all, await PartsAsync(db));
            Assert.Equal(1, await LogAsync(db));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task RunAsync(EcrDbContext db, string script)
    {
        // One connection for all the parts: the script opens a transaction in one of them and commits it in another.
        await db.Database.OpenConnectionAsync();
        try
        {
            foreach (var part in script.ReplaceLineEndings("\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = part;
                await command.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<List<string>> PartsAsync(EcrDbContext db)
        => [.. (await db.Database.SqlQueryRaw<string>(Parts).ToListAsync()).Order(StringComparer.Ordinal)];

    private static async Task<int> LogAsync(EcrDbContext db)
        => await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM wf.ApprovalEvent").SingleAsync();
}

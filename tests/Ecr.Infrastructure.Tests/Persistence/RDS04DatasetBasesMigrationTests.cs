using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F399: the column and the checks of the sources that start from a permit, a registry or the gas composition. The way back names the datasets that use
/// them and changes nothing; without them it goes, and the sources of a template table stay as they were. The script run a second time changes nothing.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F399")]
public sealed class RDS04DatasetBasesMigrationTests
{
    private const string Parts = """
        SELECT c.name AS Value FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'cfg.ReportDatasetSource') AND c.name = N'BaseJson'
        UNION ALL
        SELECT CONCAT(k.name, ' ', k.definition) FROM sys.check_constraints AS k
         WHERE k.parent_object_id = OBJECT_ID(N'cfg.ReportDatasetSource') AND k.name IN (N'CK_ReportDatasetSource_Base', N'CK_ReportDatasetSource_Shape')
        """;

    [Fact]
    public async Task The_way_back_names_the_datasets_that_need_the_new_sources()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_RDS04");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_RDS04DatasetBases", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();
            var all = await PartsAsync(db);
            Assert.Equal(3, all.Count);

            await RunAsync(db, """
                INSERT INTO cfg.ReportDataset (Code, NameL10n) VALUES (N'BaseOne', N'{"en":"One"}');
                INSERT INTO cfg.ReportDatasetRevision (DatasetId, Revision, Status) SELECT Id, 1, 0 FROM cfg.ReportDataset WHERE Code = N'BaseOne';
                """);
            await SourceAsync(db, 1, 0, "N'T', N'S', N'A'", "NULL");
            await SourceAsync(db, 2, 4, "N'', N'', N''", "N'{\"permitType\":\"TYPE_A\"}'");

            // Each kind of source has its own place for the codes.
            await RefusedAsync(db, 3, 4, "N'', N'', N''", "NULL");
            await RefusedAsync(db, 3, 6, "N'', N'', N''", "N'not json'");
            await RefusedAsync(db, 3, 5, "N'T', N'S', N'A'", "N'{}'");
            await RefusedAsync(db, 3, 0, "N'T', N'S', N'A'", "N'{}'");
            await RefusedAsync(db, 3, 8, "N'', N'', N''", "N'{}'");

            var refused = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(names[index - 1]));
            Assert.Contains("BaseOne", refused.Message, StringComparison.Ordinal);
            Assert.Equal(all, await PartsAsync(db));

            await db.Database.ExecuteSqlRawAsync("DELETE FROM cfg.ReportDatasetSource WHERE Shape = 4");
            await migrator.MigrateAsync(names[index - 1]);
            Assert.Equal("([Shape]=(3) OR [Shape]=(2) OR [Shape]=(1) OR [Shape]=(0))", Assert.Single(await PartsAsync(db)).Split(' ', 2)[1]);
            Assert.Equal(1, await SourcesAsync(db));

            var script = migrator.GenerateScript(names[index - 1], names[index], MigrationsSqlGenerationOptions.Idempotent);
            await RunAsync(db, script);
            Assert.Equal(all, await PartsAsync(db));
            await RunAsync(db, script);
            Assert.Equal(all, await PartsAsync(db));
            Assert.Equal(1, await SourcesAsync(db));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>
    /// An archived dataset keeps its draft, and the program neither saves nor deletes it any more. The script of the runbook takes the new sources out of
    /// such drafts, and only out of them; it is read from the runbook, so that what is tested is what a person runs.
    /// </summary>
    [Fact]
    public async Task The_script_of_the_runbook_frees_the_way_back_from_an_archived_draft()
    {
        var fixture = SqlServerFixture.WithOwnDatabase("_RDS04A");
        await fixture.InitializeAsync();
        try
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(fixture.ConnectionString).Options);
            var names = db.Database.GetMigrations().ToList();
            var index = names.FindIndex(m => m.EndsWith("_RDS04DatasetBases", StringComparison.Ordinal));
            Assert.True(index > 0, "The migration is missing.");
            var migrator = db.GetService<IMigrator>();

            // PermitListOld: published with a table, then a draft with a permit, then archived. PermitListLive: the same draft, but not archived.
            await RunAsync(db, """
                INSERT INTO cfg.ReportDataset (Code, NameL10n) VALUES (N'PermitListOld', N'{"en":"Old"}'), (N'PermitListLive', N'{"en":"Live"}');
                INSERT INTO cfg.ReportDatasetRevision (DatasetId, Revision, Status) SELECT Id, 1, 0 FROM cfg.ReportDataset WHERE Code LIKE N'PermitList%';
                INSERT INTO cfg.ReportDatasetSource (RevisionId, Ordinal, TemplateCode, SheetCode, TableCode, Shape)
                SELECT Id, 1, N'T', N'S', N'A', 0 FROM cfg.ReportDatasetRevision;
                UPDATE cfg.ReportDatasetRevision SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1, PublishReason = N'first';
                INSERT INTO cfg.ReportDatasetRevision (DatasetId, Revision, Status) SELECT Id, 2, 0 FROM cfg.ReportDataset WHERE Code LIKE N'PermitList%';
                INSERT INTO cfg.ReportDatasetColumn (RevisionId, Ordinal, Code, Kind) SELECT Id, 1, N'Note', 0 FROM cfg.ReportDatasetRevision WHERE Status = 0;
                INSERT INTO cfg.ReportDatasetSource (RevisionId, Ordinal, TemplateCode, SheetCode, TableCode, Shape, BaseJson)
                SELECT Id, 1, N'', N'', N'', 4, N'{"permitType":"TYPE_A"}' FROM cfg.ReportDatasetRevision WHERE Status = 0;
                INSERT INTO cfg.ReportDatasetMap (SourceId, ColumnId, RevisionId, Kind, ArgsJson)
                SELECT s.Id, c.Id, c.RevisionId, 0, N'{"column":"Number"}'
                  FROM cfg.ReportDatasetColumn AS c JOIN cfg.ReportDatasetSource AS s ON s.RevisionId = c.RevisionId;
                UPDATE cfg.ReportDataset SET IsActive = 0 WHERE Code = N'PermitListOld';
                """);

            var refused = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(names[index - 1]));
            Assert.Contains("PermitListLive, PermitListOld", refused.Message, StringComparison.Ordinal);

            var scripts = RunbookScripts();
            Assert.Equal(2, scripts.Count);
            foreach (var script in scripts)
            {
                await RunAsync(db, script);
            }

            // The draft of the dataset in use is its author's: only that name is left in the refusal.
            refused = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(names[index - 1]));
            Assert.Contains("PermitListLive", refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PermitListOld", refused.Message, StringComparison.Ordinal);

            // Run again it finds nothing, says so and changes nothing.
            Assert.Contains("PermitListOld", scripts[1], StringComparison.Ordinal);
            await Assert.ThrowsAsync<SqlException>(() => RunAsync(db, scripts[1]));

            await RunAsync(db, """
                DELETE m FROM cfg.ReportDatasetMap AS m JOIN cfg.ReportDatasetSource AS s ON s.Id = m.SourceId WHERE s.Shape = 4;
                DELETE FROM cfg.ReportDatasetSource WHERE Shape = 4;
                """);
            await migrator.MigrateAsync(names[index - 1]);
            Assert.Equal(2, await SourcesAsync(db));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    /// <summary>The scripts of the runbook marked <c>RDS04</c>, in their order.</summary>
    private static List<string> RunbookScripts()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Ecr.sln")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        return [.. File.ReadAllText(Path.Combine(folder.FullName, "docs", "admin", "operations-runbook.md")).ReplaceLineEndings("\n")
            .Split("```sql\n").Skip(1).Select(part => part.Split("\n```")[0]).Where(part => part.StartsWith("-- RDS04", StringComparison.Ordinal))];
    }

    private static Task SourceAsync(EcrDbContext db, int ordinal, int shape, string codes, string baseJson)
        => RunAsync(
            db,
            "INSERT INTO cfg.ReportDatasetSource (RevisionId, Ordinal, TemplateCode, SheetCode, TableCode, Shape, BaseJson) "
            + $"SELECT r.Id, {ordinal}, {codes}, {shape}, {baseJson} FROM cfg.ReportDatasetRevision AS r JOIN cfg.ReportDataset AS d ON d.Id = r.DatasetId "
            + "WHERE d.Code = N'BaseOne'");

    private static async Task RefusedAsync(EcrDbContext db, int ordinal, int shape, string codes, string baseJson)
        => Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => SourceAsync(db, ordinal, shape, codes, baseJson))).Number);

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

    private static async Task<int> SourcesAsync(EcrDbContext db)
        => await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM cfg.ReportDatasetSource").SingleAsync();
}

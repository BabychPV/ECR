using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F200: the parts there are stay as they were; the way back takes only the parts of numbers of methodologies out of the way, says how many, and keeps them
/// for the next update.
/// </summary>
/// <remarks>Mutation: remove the DELETE of <see cref="CellPermitPartResultMigrationSql.Keep"/> - red, parts that belong to nothing stay.</remarks>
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

        Assert.EndsWith(": 3, documents: 2, parts in the archive: 0", Assert.Single(printed, l => l.StartsWith("PP01", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Equal("||", await TextAsync(cs, Columns));
        Assert.Equal("", await TextAsync(cs, Index));
        Assert.Equal(before, await TextAsync(cs, Parts));

        await migrator.MigrateAsync(all[index]);
        Assert.Equal("4|128|4", await TextAsync(cs, Columns));
        Assert.Equal("([MethodologyId] IS NOT NULL)|14", await TextAsync(cs, Index));
        Assert.Equal(before, await TextAsync(cs, Parts));  // The documents of the kept parts do not exist (any more).
        Assert.Equal("", await TextAsync(cs, "SELECT ISNULL(OBJECT_NAME(OBJECT_ID(N'doc.KeptResultPart')), '')"));
    }

    /// <summary>
    /// The division of an approved month can be made by nobody a second time, so it survives a way back and the next update. That of a month in the archive as
    /// well, also when the older version, which knows no names, gave the year back meanwhile.
    /// </summary>
    /// <remarks>Mutation: take the INSERT, or one of the UPDATEs, out of <see cref="CellPermitPartResultMigrationSql.TakeBack"/> - red.</remarks>
    [Fact]
    public async Task The_way_back_and_the_next_update_keep_the_division_of_approved_and_of_archived_months()
    {
        const string named = """
            SELECT ISNULL(STRING_AGG(CONCAT(DocumentId, '/', PartNo, '=', CONVERT(varchar(60), ValueNumeric), '/', RegistryEntryId, '/', DayFrom, '/', MethodologyId, '/',
                                            OutputCode, '/', SubstanceEntryId), ', ') WITHIN GROUP (ORDER BY DocumentId, PartNo), '')
              FROM {0}.CellPermitPart WHERE MethodologyId IS NOT NULL
            """;
        const int archived = 202706;
        const string noName = "{}";
        var own = SqlServerFixture.WithOwnDatabase("_PP01back");
        await own.InitializeAsync();
        var cs = own.ConnectionString;
        await using var db = own.CreateContext();
        var builder = new TestDocumentBuilder(cs);
        var approvedDoc = await builder.BuildAsync(ct: CancellationToken.None);
        var archivedDoc = await builder.BuildAsync(periodKey: archived, ct: CancellationToken.None);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'PP01', {noName});
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'A', {noName}, '2026-01-10', 1);
            """);
        foreach (var doc in new[] { approvedDoc, archivedDoc })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric,
                                                MethodologyId, OutputCode, SubstanceEntryId)
                SELECT {doc.PeriodKey.Value}, {doc.DocumentId}, {doc.TableDefId}, N'R1', {doc.ColumnDefIds[1]}, x.No, (SELECT MAX(Id) FROM dic.RegistryEntry),
                       x.DayFrom, x.DayTo, x.No * 5.5, 7, N'OUT', CASE x.No WHEN 2 THEN 9 END
                  FROM (VALUES (1, '2026-01-01', '2026-01-14'), (2, '2026-01-15', '2026-01-31')) AS x (No, DayFrom, DayTo);
                """);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({approvedDoc.DocumentId}, {approvedDoc.SheetDefId}, {approvedDoc.PeriodKey.Value}, 2, '2026-02-01');
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {archivedDoc.ProjectId};
            EXEC arc.usp_ArchiveYear @ProjectId = {archivedDoc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {archived}, @ToPeriodKey = {archived};
            """);
        var live = await TextAsync(cs, named.Replace("{0}", "doc", StringComparison.Ordinal));
        var old = await TextAsync(cs, named.Replace("{0}", "arc", StringComparison.Ordinal));
        Assert.StartsWith($"{approvedDoc.DocumentId}/1=5.5", live, StringComparison.Ordinal);
        Assert.StartsWith($"{archivedDoc.DocumentId}/1=5.5", old, StringComparison.Ordinal);

        var before = db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_PP01CellPermitPartResult", StringComparison.Ordinal)).Last();
        var migrator = db.GetService<IMigrator>();
        var printed = new List<string>();
        ((SqlConnection)db.Database.GetDbConnection()).InfoMessage += (_, e) => printed.AddRange(e.Errors.Cast<SqlError>().Select(x => x.Message));
        await migrator.MigrateAsync(before);
        Assert.EndsWith(": 4, documents: 2, parts in the archive: 2", Assert.Single(printed, l => l.StartsWith("PP01", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Equal("0", await TextAsync(cs, "SELECT CONVERT(varchar(9), COUNT(*)) FROM doc.CellPermitPart"));

        await migrator.MigrateAsync();
        Assert.Equal(live, await TextAsync(cs, named.Replace("{0}", "doc", StringComparison.Ordinal)));
        Assert.Equal(old, await TextAsync(cs, named.Replace("{0}", "arc", StringComparison.Ordinal)));

        // The older version gives the year back as it knows it: without the names.
        await migrator.MigrateAsync(before);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric)
            SELECT PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric FROM arc.CellPermitPart;
            DELETE FROM arc.CellPermitPart;
            """);
        await migrator.MigrateAsync();
        Assert.Equal($"{live}, {old}", await TextAsync(cs, named.Replace("{0}", "doc", StringComparison.Ordinal)));
        Assert.Equal("", await TextAsync(cs, named.Replace("{0}", "arc", StringComparison.Ordinal)));
        Assert.Equal("4", await TextAsync(cs, "SELECT CONVERT(varchar(9), COUNT(*)) FROM doc.CellPermitPart"));
        await own.DisposeAsync();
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

// tests/Ecr.Infrastructure.Tests/Persistence/ApprovedContentMigrationTests.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>R4: going back one version and forward again must not lose what an approved month was approved with.</summary>
/// <remarks>Mutation: leave <c>KeepCopies</c> out of <c>Down</c>, or the comparison of <c>ApprovedAt</c> out of <c>Up</c> - red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ApprovedContentMigrationTests(SqlServerFixture sql)
{
    private const string Name = "_ApprovedMonthContent";

    [Fact]
    public async Task Down_and_up_again_give_the_same_approval_its_content_back()
    {
        var cs = await CreateDatabaseAsync("_R4");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options);
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith(Name, StringComparison.Ordinal));
        Assert.True(index > 0, $"There is no migration *{Name}.");
        var migrator = db.GetService<IMigrator>();

        // States of every kind from before the update: the new constraint accepts them as they are.
        await migrator.MigrateAsync(all[index - 1]);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE wf.ApprovalState NOCHECK CONSTRAINT ALL;
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES (11, 70, 202601, 0, NULL), (12, 70, 202601, 1, NULL), (13, 70, 202601, 2, '2026-02-01'), (14, 70, 202601, 3, '2026-02-01');
            """);
        await migrator.MigrateAsync(all[index]);
        Assert.Equal(4, await CountAsync(cs, "wf.ApprovalState WHERE ApprovedBindingSetId IS NULL AND ApprovedRowMark IS NULL"));
        Assert.Equal(1, await CountAsync(cs, "sys.check_constraints WHERE name = N'CK_ApprState_Content' AND is_not_trusted = 0"));

        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO cfg.ApprovedBindingSet (SheetDefId, ContentHash) VALUES (70, 0x01), (70, 0x02);
            INSERT INTO cfg.ApprovedBindingSetItem (SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
            SELECT Id, 5, 6, 7, 8, N'OUT', N'{{}}' FROM cfg.ApprovedBindingSet WHERE ContentHash = 0x02;
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ApprovedBindingSetId, ApprovedRowMark)
            SELECT v.D, 70, 202601, 2, v.At, s.Id, 900 FROM (VALUES (1, '2026-02-01'), (2, '2026-02-01'), (3, NULL)) v(D, At)
            JOIN cfg.ApprovedBindingSet s ON s.ContentHash = 0x02;
            """);

        // What an old build does on reopening: it does not know the columns, so the content would stay. The database refuses.
        var old = await Assert.ThrowsAsync<SqlException>(
            () => db.Database.ExecuteSqlRawAsync("UPDATE wf.ApprovalState SET Status = 0 WHERE DocumentId = 1;"));
        Assert.Contains("CK_ApprState_Content", old.Message, StringComparison.Ordinal);

        // Rows added after the approval and hidden in its month: 501 and 502 for the first approval, 503 for the second.
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE doc.TableRow NOCHECK CONSTRAINT ALL;
            ALTER TABLE doc.CellValue NOCHECK CONSTRAINT ALL;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            VALUES (202601, 501, 90, N'R1', 1, 1, 0, '2026-02-01'), (202601, 502, 90, N'R2', 2, 1, 0, '2026-02-01'),
                   (202601, 503, 91, N'R1', 1, 1, 0, '2026-02-01'), (202601, 504, 90, N'R4', 4, 1, 0, '2026-02-01');
            INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId)
            SELECT a.Id, v.R FROM (VALUES (1, 501), (1, 502), (2, 503)) v(D, R) JOIN wf.ApprovalState a ON a.DocumentId = v.D;
            """);

        await migrator.MigrateAsync(all[index - 1]);

        // The old build sees the hidden rows again; a row a person deleted stays deleted.
        Assert.Equal(3, await CountAsync(cs, "doc.TableRow WHERE Id IN (501, 502, 503) AND IsDeleted = 0"));
        Assert.Equal(1, await CountAsync(cs, "doc.TableRow WHERE Id = 504 AND IsDeleted = 1"));
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES (202601, 502, 7, 6, 5, 0, 0), (202601, 501, 7, 6, 5, 1, 0);
            """);
        Assert.Equal(0, await CountAsync(cs, "sys.columns WHERE name = N'ApprovedBindingSetId' AND object_id = OBJECT_ID(N'wf.ApprovalState')"));

        // The second sheet was reopened and approved again meanwhile: what it holds is not known.
        await db.Database.ExecuteSqlRawAsync("UPDATE wf.ApprovalState SET ApprovedAt = '2026-03-01' WHERE DocumentId = 2;");
        await migrator.MigrateAsync(all[index]);

        Assert.Equal(2, await CountAsync(cs, """
            wf.ApprovalState a JOIN cfg.ApprovedBindingSetItem i ON i.SetId = a.ApprovedBindingSetId
            WHERE a.DocumentId IN (1, 3) AND a.ApprovedRowMark = 900 AND i.BindingId = 5 AND i.OutputCode = N'OUT'
            """));
        Assert.Equal(1, await CountAsync(cs, "wf.ApprovalState WHERE DocumentId = 2 AND ApprovedBindingSetId IS NULL AND ApprovedRowMark IS NULL"));
        Assert.Equal(2, await CountAsync(cs, "cfg.ApprovedBindingSet"));

        // Hidden again: only for the approval that is still the same, and never a row somebody has entered a value in.
        Assert.Equal(1, await CountAsync(cs, "wf.ApprovedHiddenRow"));
        Assert.Equal(1, await CountAsync(cs, "wf.ApprovedHiddenRow h JOIN wf.ApprovalState a ON a.Id = h.ApprovalStateId WHERE a.DocumentId = 1 AND h.TableRowId = 501"));
        Assert.Equal(2, await CountAsync(cs, "doc.TableRow WHERE Id IN (501, 504) AND IsDeleted = 1"));
        Assert.Equal(2, await CountAsync(cs, "doc.TableRow WHERE Id IN (502, 503) AND IsDeleted = 0"));
        Assert.Equal(0, await CountAsync(cs, "sys.tables WHERE name LIKE N'KeptApproved%'"));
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

    private static async Task<int> CountAsync(string connectionString, string from)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM " + from;
        return (int)(await command.ExecuteScalarAsync())!;
    }
}

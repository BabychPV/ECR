// tests/Ecr.Api.Tests/RunSwitchesDbTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F400, portion 1: what a run asks before it calculates - in the one command that asked for the recorded steps before.</summary>
/// <remarks>All of it is written in a transaction that is rolled back: the setting belongs to the whole database of the tests.</remarks>
[Collection("SqlServer")]
public sealed class RunSwitchesDbTests(SqlServerFixture sql)
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F400-1")]
    [InlineData(null, 1, false)]
    [InlineData("false", 1, false)]
    [InlineData("true", 1, true)]
    // However many rows have a permit with a history, it is one command and one entry for the table.
    [InlineData("true", 1000, true)]
    public async Task One_command_reads_the_switch_and_the_tables_with_a_history(string? value, int rows, bool on)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var counter = new DbCommandCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .AddInterceptors(counter)
            .Options);
        await using var transaction = await db.Database.BeginTransactionAsync();

        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {HiddenOwnerRules.SettingKey}");
        if (value is not null)
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({HiddenOwnerRules.SettingKey}, {value}, SYSUTCDATETIME())");
        }

        var registry = new RegistryDef(EcrCode.Create($"F400_{Guid.NewGuid():N}"[..20]), Name("Owners"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("N_1"), Name("N_1"));
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        var user = new User($"f400-{Guid.NewGuid():N}", "Writer", AuthProvider.Local);
        user.SetPassword("not a hash: nobody signs in");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        db.PermitSegments.AddRange(Enumerable.Range(1, rows).Select(i => PermitSegment.ForRow(
            document.DocumentId, document.TableDefId, null, $"R{i}", document.ColumnDefIds[0], new DateOnly(2099, 6, 16), entry.Id, user.Id, DateTime.UtcNow)));
        await db.SaveChangesAsync();

        // The history of other documents: 2,000 of them, a row and a header each.
        var foreign = $"F400{Guid.NewGuid():N}"[..14];
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT({foreign}, n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns) AS n
             WHERE d.Id = {document.DocumentId};
            INSERT INTO doc.PermitSegment (DocumentId, TableDefId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
            SELECT d.Id, {document.TableDefId}, N'R1', {document.ColumnDefIds[0]}, '2099-06-16', {entry.Id}, {user.Id}, SYSUTCDATETIME()
              FROM doc.Document AS d WHERE d.ProjectId = {document.ProjectId} AND d.BusinessKey LIKE {foreign + "%"};
            """);
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.PermitSegment WITH FULLSCAN");

        var store = new MethodologyStore(db, 1000);
        _ = await store.ReadRunSwitchesAsync(document.DocumentId, [1, 2], CancellationToken.None);
        var before = await PagesOfSessionAsync(db);
        counter.Tally.Reset();
        var read = await store.ReadRunSwitchesAsync(document.DocumentId, [1, 2], CancellationToken.None);
        var commands = counter.Tally.Snapshot().Total;
        var spent = await PagesOfSessionAsync(db) - before;

        Assert.Equal(1, commands);

        // 2,000 foreign documents alone fill more pages than this; the document of 1,000 rows pays for its own.
        Assert.InRange(spent, 1, rows == 1 ? 20 : 60);
        Assert.Equal(on, read.HiddenOwners.GivesReason);
        Assert.True(read.HiddenOwners.HasHistory(document.DocumentId, document.TableDefId));
        Assert.False(read.HiddenOwners.HasHistory(document.DocumentId, document.TableDefId + 1));
        Assert.Single(read.HiddenOwners.WithHistory, h => h.DocumentId == document.DocumentId);

        // The switch is turned while the job runs: its later months, with other methodologies, keep the position of the first.
        using (CalculationJobCache.Begin())
        {
            Assert.Equal(on, (await store.ReadRunSwitchesAsync(document.DocumentId, [1], CancellationToken.None)).HiddenOwners.GivesReason);
            await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {HiddenOwnerRules.SettingKey}");
            Assert.Equal(on, (await store.ReadRunSwitchesAsync(document.DocumentId, [2], CancellationToken.None)).HiddenOwners.GivesReason);
        }

        Assert.False((await store.ReadRunSwitchesAsync(document.DocumentId, [2], CancellationToken.None)).HiddenOwners.GivesReason);
        await transaction.RollbackAsync();
    }

    private static async Task<long> PagesOfSessionAsync(EcrDbContext db)
        => (await db.Database.SqlQuery<long>($"SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").ToListAsync())[0];

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}

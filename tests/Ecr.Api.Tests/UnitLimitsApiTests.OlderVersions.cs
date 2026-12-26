// tests/Ecr.Api.Tests/UnitLimitsApiTests.OlderVersions.cs
using System.Net;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F82: a template that was in use before the update, and its next version beside it.</summary>
public sealed partial class UnitLimitsApiTests
{
    /// <summary>
    /// One template, the same impossible number in three documents. Version 1 was published before the update, so the migration itself found it
    /// there; version 2 is a copy published after it. The document of version 1 is submitted, and nothing differs from a document of that version
    /// whose numbers are possible. The document of version 2 is refused with the text. A document moved from 1 to 2 is judged by 2.
    /// </summary>
    /// <remarks>
    /// Mutations: in <c>SubmitSheetHandler</c> hand over <c>units</c> without asking <c>EnforcesUnitLimits</c>, or in the migration
    /// <c>UL01UnitLimits</c> leave out <c>WHERE Status = 0</c> - each is red.
    /// </remarks>
    [Fact]
    public async Task A_version_published_before_the_update_submits_as_ever_and_the_next_one_refuses()
    {
        // A database of its own: the update runs again over it, and other tests must not lose the columns meanwhile.
        var database = SqlServerFixture.WithOwnDatabase("_ulold");
        await database.InitializeAsync().ConfigureAwait(true);
        try
        {
            await new UnitLimitsApiTests(database, output).OldAndNewVersionAsync(database).ConfigureAwait(true);
        }
        finally
        {
            await database.DisposeAsync().ConfigureAwait(true);
        }
    }

    private async Task OldAndNewVersionAsync(SqlServerFixture database)
    {
        const string Refusal = "allowed is 0 – 100. Correct the value, or the unit in the template if it is wrong.";
        var old = await ArrangeAsync(share: 1000m, density: 870m).ConfigureAwait(false);
        var first = old.Doc.TemplateVersionId;
        await PublishAsync(database, first).ConfigureAwait(false);
        await UpdateFromBeforeTheLimitsAsync(database).ConfigureAwait(false);

        int second;
        await using (var db = database.CreateContext())
        {
            second = await new TemplateVersionStore(db).CloneAsync(first, "2.0.0", 1, Now, CancellationToken.None).ConfigureAwait(false);
        }

        await PublishAsync(database, second).ConfigureAwait(false);
        await using (var db = database.CreateContext())
        {
            var enforces = await db.TemplateVersions.AsNoTracking().Where(v => v.Id == first || v.Id == second)
                .ToDictionaryAsync(v => v.Id, v => v.EnforcesUnitLimits).ConfigureAwait(false);
            Assert.False(enforces[first], "The update made a version refuse that was published before it.");
            Assert.True(enforces[second], "A version made after the update does not refuse.");
        }

        var control = await DocumentOfAsync(database, first, share: 42m).ConfigureAwait(false);
        var next = await DocumentOfAsync(database, second, share: 1000m).ConfigureAwait(false);
        var moving = await DocumentOfAsync(database, first, share: 1000m).ConfigureAwait(false);

        // The number is outside the limits in the old version too, so it is the version that lets it go.
        Assert.Equal(await SubmittedAsync(database, control).ConfigureAwait(false), await SubmittedAsync(database, (old.Doc, old.User)).ConfigureAwait(false));

        Assert.EndsWith(Refusal, await RefusedAsync(next).ConfigureAwait(false), StringComparison.Ordinal);

        await MayMoveAsync(database, moving.User).ConfigureAwait(false);
        await using (var session = await OpenAsync(moving.Doc.DocumentId, moving.User).ConfigureAwait(false))
        {
            using var moved = await session.PostAsync(
                HttpStatusCode.OK, "migrate-version", new { targetVersionId = second, mode = "Safe", dryRun = false }).ConfigureAwait(false);
            Assert.True(moved.RootElement.GetProperty("applied").GetBoolean(), moved.RootElement.GetRawText());
        }

        var afterMove = moving with { Doc = moving.Doc with { SheetDefId = next.Doc.SheetDefId } };
        Assert.EndsWith(Refusal, await RefusedAsync(afterMove).ConfigureAwait(false), StringComparison.Ordinal);

        await using var after = database.CreateContext();
        var refused = new List<long> { next.Doc.DocumentId, moving.Doc.DocumentId };
        Assert.False(await after.ApprovalEvents.AnyAsync(e => refused.Contains(e.DocumentId)).ConfigureAwait(false));
    }

    /// <summary>
    /// The state of an installation on the day of the update: its data are there already when the migration runs. The way back is the real one,
    /// but what it keeps for the next update goes: that installation has never seen the limits.
    /// </summary>
    private static async Task UpdateFromBeforeTheLimitsAsync(SqlServerFixture database)
    {
        await using var db = database.CreateContext();
        db.Database.SetCommandTimeout(300);
        var all = db.Database.GetMigrations().ToList();
        var limits = all.FindIndex(m => m.EndsWith("_UL01UnitLimits", StringComparison.Ordinal));
        Assert.True(limits > 0, "The migration is missing.");
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(all[limits - 1]).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE cfg.KeptUnitLimit;
            DROP TABLE cfg.KeptRowUnit;
            DROP TABLE cfg.KeptUnitLimitVersion;
            """).ConfigureAwait(false);
        var gone = await db.Database
            .SqlQuery<bool>($"SELECT CAST(IIF(COL_LENGTH(N'cfg.TemplateVersion', N'EnforcesUnitLimits') IS NULL, 1, 0) AS bit) AS Value")
            .SingleAsync().ConfigureAwait(false);
        Assert.True(gone, "The database still knows the limits before the update.");

        await migrator.MigrateAsync(all[^1]).ConfigureAwait(false);
    }

    private static async Task PublishAsync(SqlServerFixture database, int versionId)
    {
        await using var db = database.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == versionId).ConfigureAwait(false);
        version.Publish(1, Now);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A project of its own on the version, with one document: the share and a possible density in the first row.</summary>
    private static async Task<(TestDocument Doc, string User)> DocumentOfAsync(SqlServerFixture database, int versionId, decimal share)
    {
        var builder = new TestDocumentBuilder(database.ConnectionString);
        await using var db = builder.CreateContext();
        var version = await db.TemplateVersions.AsNoTracking().SingleAsync(v => v.Id == versionId).ConfigureAwait(false);
        var sheet = await db.SheetDefs.AsNoTracking().SingleAsync(x => x.TemplateVersionId == versionId).ConfigureAwait(false);
        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.SheetDefId == sheet.Id).ConfigureAwait(false);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == table.Id).OrderBy(c => c.Ordinal).Select(c => c.Id)
            .ToListAsync().ConfigureAwait(false);
        var rowDefs = await db.RowDefs.AsNoTracking().Where(r => r.TableDefId == table.Id).OrderBy(r => r.Ordinal).ToListAsync().ConfigureAwait(false);

        var tag = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var policyId = await db.PeriodPolicies.OrderBy(p => p.Id).Select(p => p.Id).FirstAsync().ConfigureAwait(false);
        var project = new Project(
            EcrCode.Create($"ULP{tag}"), Name("Unit limits"), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            versionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var key = new PeriodKey(January);
        var period = new Period(project.Id, key, (byte)key.Sequence, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        period.AdvanceTo(PeriodState.Open, Now);
        db.Periods.Add(period);
        var document = new Document(project.Id, $"ULD{tag}", 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.DocumentSheets.Add(new DocumentSheet(document.Id, sheet.Id));
        var loader = new BulkCellLoader(database.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var firstRowId = await loader.ReserveIdsAsync("doc.TableRowSeq", rowDefs.Count, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(key, instanceId, document.Id, table.Id, Now));
        for (var i = 0; i < rowDefs.Count; i++)
        {
            db.TableRows.Add(new TableRow(key, firstRowId + i, instanceId, RowKey.Create(rowDefs[i].RowKeyValue), i + 1, Now));
        }

        db.CellValues.Add(new CellValue(
            new CellAddress(key, firstRowId, columns[1]), table.Id, new CellValueData { ValueNumeric = share }));
        db.CellValues.Add(new CellValue(
            new CellAddress(key, firstRowId, columns[2]), table.Id, new CellValueData { ValueNumeric = 870m }));
        await db.SaveChangesAsync().ConfigureAwait(false);

        var doc = new TestDocument(
            version.TemplateId, versionId, sheet.Id, sheet.Code, table.Id, columns, [.. rowDefs.Select(r => r.Id)], project.Id, key,
            document.Id, instanceId, [.. Enumerable.Range(0, rowDefs.Count).Select(i => firstRowId + i)]);
        return (doc, await UserAsync(builder, project.Id).ConfigureAwait(false));
    }

    /// <summary>Submits, and tells everything a person or the journal sees of it, without the ids and the time.</summary>
    private async Task<string> SubmittedAsync(SqlServerFixture database, (TestDocument Doc, string User) of)
    {
        await using var session = await OpenAsync(of.Doc.DocumentId, of.User).ConfigureAwait(false);
        using var answer = await session.PostAsync(HttpStatusCode.NoContent, "submit", Sheet(of.Doc)).ConfigureAwait(false);
        using var issues = await session.GetAsync($"validation?periodKey={January}", "en").ConfigureAwait(false);

        await using var db = database.CreateContext();
        var userId = await db.Users.Where(u => u.UserName == of.User).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var state = await db.ApprovalStates.AsNoTracking().SingleAsync(a => a.DocumentId == of.Doc.DocumentId).ConfigureAwait(false);
        var history = await db.ApprovalEvents.AsNoTracking().Where(e => e.DocumentId == of.Doc.DocumentId).OrderBy(e => e.Id)
            .ToListAsync().ConfigureAwait(false);
        var journal = await db.Database
            .SqlQuery<string>($"SELECT EventType AS Value FROM aud.SecurityEvent WHERE ChangedByUserId = {userId}")
            .ToListAsync().ConfigureAwait(false);
        var stored = await db.ValidationResults.CountAsync(v => v.DocumentId == of.Doc.DocumentId).ConfigureAwait(false);

        Assert.Equal(DocumentStatus.Submitted, state.Status);
        string[] seen =
        [
            answer.RootElement.GetRawText(),
            issues.RootElement.GetProperty("messages").GetRawText(),
            $"stored checks {stored}",
            .. history.Select(e => $"{e.FromStatus} {e.ToStatus} {e.Action} {e.Reason} {e.StepOrdinal} {e.ByUserId == userId}"),
            .. journal.Order(StringComparer.Ordinal),
        ];
        return string.Join('\n', seen);
    }

    private async Task<string?> RefusedAsync((TestDocument Doc, string User) of)
    {
        await using var session = await OpenAsync(of.Doc.DocumentId, of.User).ConfigureAwait(false);
        using var answer = await session.PostAsync(HttpStatusCode.UnprocessableEntity, "submit", Sheet(of.Doc)).ConfigureAwait(false);
        Assert.Contains("1000", OnlyTextOf(answer), StringComparison.Ordinal);
        return OnlyTextOf(answer);
    }

    /// <summary>
    /// The person may also move the documents of the project to another version. A role held in one project only never gives a right that
    /// belongs to no project, and <c>Template.Edit</c> is one (<c>PermissionScopes.Global</c>): the role is held everywhere from now on. The
    /// grant stays that of the one project. Every session starts its own server, so nothing remembers the rights from before.
    /// </summary>
    private static async Task MayMoveAsync(SqlServerFixture database, string userName)
    {
        await using var db = database.CreateContext();
        var userId = await db.Users.Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var assignment = await db.RoleAssignments.SingleAsync(a => a.UserId == userId).ConfigureAwait(false);
        var roleId = assignment.RoleId;
        assignment.SetScope(null);
        db.RolePermissions.Add(new RolePermission(roleId, "Template.Edit"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.ResourceGrants.Where(g => g.RoleId == roleId)
            .ExecuteUpdateAsync(u => u.SetProperty(g => g.Level, GrantLevel.Manage)).ConfigureAwait(false);
    }
}

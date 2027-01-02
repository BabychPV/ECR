// tests/Ecr.Infrastructure.Tests/Security/OwnerStandInDecisionTests.cs
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// F384: decisions about documents where a person works in place of the owner. The role of the owner is for one sheet, so the code of the
/// sheet has to reach the decision.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F384")]
public sealed partial class OwnerStandInDecisionTests(SqlServerFixture sql) : IDisposable
{
    private readonly MemoryCache memory = new(new MemoryCacheOptions());

    public void Dispose() => memory.Dispose();

    [Fact]
    public async Task Only_the_documents_of_the_entry_are_open_and_those_share_their_limits()
    {
        var world = await ArrangeAsync();
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);
            var person = await PersonAsync(service, world, mayApprove: false, world.First, world.Second);

            var read = await service.CanReadDocumentsAsync(person, [world.First, world.Second, world.Third], CancellationToken.None);
            Assert.Equal([true, true, false], new[] { world.First, world.Second, world.Third }.Select(d => read[d].IsAllowed));
            Assert.True(await service.StandsInAsync(person, world.First, CancellationToken.None));
            Assert.False(await service.StandsInAsync(person, world.Third, CancellationToken.None));

            var limits = await service.ReadScopesAsync(person, [world.Third, world.First, world.Second], CancellationToken.None);
            Assert.True(limits[world.First].InPeriod(world.Document.PeriodKey).CanReadSheet(world.Document.SheetDefId));
            Assert.False(limits[world.Third].InPeriod(world.Document.PeriodKey).CanReadSheet(world.Document.SheetDefId));
            Assert.Same(limits[world.First], limits[world.Second]);
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    [Fact]
    public async Task An_approved_sheet_is_returned_with_the_right_to_approve_unless_it_is_the_persons_own_work()
    {
        var world = await ArrangeAsync();
        try
        {
            await using var db = sql.CreateContext();
            var service = Service(db);

            var without = await ReopenAsync(service, await PersonAsync(service, world, mayApprove: false));
            Assert.False(without.IsAllowed);
            Assert.Equal(EditDenyReason.StandInMayNotReopenApproved, without.Reason);

            var approver = await PersonAsync(service, world, mayApprove: true);
            Assert.True((await ReopenAsync(service, approver)).IsAllowed);

            await GiveWorkAsync(world);
            await using var later = sql.CreateContext();
            Assert.False((await ReopenAsync(Service(later), approver)).IsAllowed);
        }
        finally
        {
            await CleanAsync(world);
        }

        Task<EditDecision> ReopenAsync(AccessDecisionService service, AccessProfile profile)
            => service.CanReopenAsync(profile, world.First, world.Document.SheetDefId, world.Document.PeriodKey, CancellationToken.None);
    }

    /// <summary>The owner may only fill in; the person has the permission to submit by a role for documents of their own.</summary>
    [Theory]
    [InlineData(GrantLevel.Write, false)]
    [InlineData(GrantLevel.Submit, true)]
    public async Task A_permission_of_ones_own_does_not_complete_the_level_of_the_owner(GrantLevel ofOwner, bool allowed)
    {
        var world = await ArrangeAsync();
        try
        {
            await using var db = sql.CreateContext();
            // Submitting asks for an open month; in a closed one nobody could, and the rows would tell nothing apart.
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.Period SET State = {(byte)PeriodState.Open} WHERE ProjectId = {world.Document.ProjectId} AND PeriodKey = {world.Document.PeriodKey.Value}");
            await db.ResourceGrants.Where(g => g.RoleId == world.Role).ExecuteUpdateAsync(g => g.SetProperty(x => x.Level, ofOwner));
            var role = new Role(
                EcrCode.Create($"OSP_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Submits" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            db.RolePermissions.Add(new RolePermission(role.Id, EditRules.SubmitRightPermission));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, world.Person, null));
            await db.SaveChangesAsync();
            var service = Service(db);
            var person = await PersonAsync(service, world, mayApprove: false);
            Assert.True(PermissionCheck.IsGrantedIn(person, EditRules.SubmitRightPermission, world.Document.ProjectId));

            Assert.Equal(allowed, (await service.CanSubmitAsync(
                person, world.Second, world.Document.SheetDefId, world.Document.PeriodKey, CancellationToken.None)).IsAllowed);
            Assert.Equal(allowed, await service.HasSubmitGrantAsync(
                person, world.Second, world.Document.SheetDefId, world.Document.PeriodKey, sheetCopyId: null, CancellationToken.None));
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    private sealed record World(TestDocument Document, int Owner, int Person, long First, long Second, long Third, int Role);

    private AccessDecisionService Service(EcrDbContext db) => new(
        db, new MetadataCache(memory, db), new AccessProfileCache(memory), new TestClock(DateTime.UtcNow), Substitute.For<ICurrentUser>(),
        new WorkflowStore(db));

    private static async Task<AccessProfile> PersonAsync(AccessDecisionService service, World world, bool mayApprove, params long[] documents)
    {
        var owner = await service.BuildProfileAsync(world.Owner, CancellationToken.None);
        var person = await service.BuildProfileAsync(world.Person, CancellationToken.None);
        return person.WithStandIns(
        [
            new StandInRight(
                1, "v1", world.Document.ProjectId, world.Owner, documents.Length == 0 ? null : documents.ToHashSet(), mayApprove,
                new DateOnly(2027, 1, 15), owner),
        ]);
    }

    /// <summary>Three documents of one owner in one project; the sheet of the first one is approved.</summary>
    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        var now = DateTime.UtcNow;
        await using var db = builder.CreateContext();
        var owner = await UserAsync(db);
        var person = await UserAsync(db);

        var role = new Role(EcrCode.Create($"OSD_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "One sheet" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Submit));
        await db.SaveChangesAsync();
        var second = new Document(document.ProjectId, $"OSD{Guid.NewGuid():N}"[..20], owner, now, document.TemplateId);
        var third = new Document(document.ProjectId, $"OSD{Guid.NewGuid():N}"[..20], owner, now, document.TemplateId);
        db.Documents.AddRange(second, third);
        await db.SaveChangesAsync();
        db.DocumentSheets.AddRange(
            new DocumentSheet(document.DocumentId, document.SheetDefId), new DocumentSheet(second.Id, document.SheetDefId),
            new DocumentSheet(third.Id, document.SheetDefId));

        var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
        state.Submit(owner, now);
        state.Approve(owner, now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        await db.Documents.Where(d => d.Id == document.DocumentId)
            .ExecuteUpdateAsync(d => d.SetProperty(x => x.CreatedByUserId, owner));
        await SetModeAsync(db, document, DocumentAccessMode.OwnerScoped);
        var world = new World(document, owner, person, document.DocumentId, second.Id, third.Id, role.Id);
        await GiveRoleAsync(db, world);
        return world;
    }

    private static async Task GiveRoleAsync(EcrDbContext db, World world)
    {
        var assignment = new RoleAssignment(world.Role, world.Owner, null);
        assignment.SetScope(RoleAssignmentScope.Create([world.Document.ProjectId], [world.Document.SheetCode]));
        db.RoleAssignments.Add(assignment);
        await db.SaveChangesAsync();
    }

    /// <summary>The owner gives the sheet to the person to fill in.</summary>
    private async Task GiveWorkAsync(World world)
    {
        var now = DateTime.UtcNow;
        await using var db = sql.CreateContext();
        var work = new EditAssignment(
            world.First, EditAssignmentSlice.Create(world.Document.SheetCode, tableCode: null, monthNumber: null, periodKey: null),
            isExclusive: false, delegatedByUserId: world.Owner, handoffId: Guid.NewGuid(), createdByUserId: world.Owner, utcNow: now,
            expiresAt: null, level: GrantLevel.Write);
        work.AddRecipient(world.Person, world.Owner, now);
        new EditAssignmentStore(db).Add(work);
        await db.SaveChangesAsync();
    }

    private static async Task<int> UserAsync(EcrDbContext db)
    {
        var name = $"osd_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword("not-a-real-hash");   // CK_User_Provider
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static Task<int> SetModeAsync(EcrDbContext db, TestDocument document, DocumentAccessMode mode)
        => db.Projects.Where(p => p.Id == document.ProjectId).ExecuteUpdateAsync(p => p.SetProperty(x => x.DocumentAccessMode, mode));

    /// <summary>Other tests of the shared database expect the usual mode.</summary>
    private async Task CleanAsync(World world)
    {
        await using var db = sql.CreateContext();
        await SetModeAsync(db, world.Document, default);
    }
}

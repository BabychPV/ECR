// tests/Ecr.Application.Tests/Security/OwnerDeputyRulesTests.cs
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>P-1201-DEPUTY: заступник власника документа в чистих правилах (AC-1..AC-3, AC-8).</summary>
/// <remarks>
/// ⛔ МУТАЦІЇ (кожна — окремий прогін, «build OK»): у <see cref="AccessProfile.ActsAsDeputyIn"/> прибрати
/// <c>IsOwnerScoped</c> / <c>ViewAll</c> / <c>DeniesProject</c>; у <see cref="EditRules.Effective"/> прибрати обидві гілки
/// <c>deputy</c> чи <c>OwnRightsOnly</c>; підняти <see cref="AccessProfile.ProjectLevelForDocument"/>; у
/// <see cref="EditRules.IsOwnerModeApprover"/> прибрати виняток заступника; додати право в <c>Narrowable</c>.
/// </remarks>
public sealed class OwnerDeputyRulesTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Owner = 99;

    private static AccessBuilder Deputy(bool ownerScoped = true, bool viewAll = true)
    {
        var builder = new AccessBuilder
            {
                UserId = Me, OwnerScopedProjects = ownerScoped ? new HashSet<int> { Project } : new HashSet<int>(),
            }
            .Permission("Document.View")
            .Permission(AccessProfile.ActAsDeputyPermission)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Permission("Document.Reopen");
        return viewAll ? builder.Permission(AccessProfile.ViewAllPermission) : builder;
    }

    private static CellAccessContext Cell(
        DocumentStatus sheet = DocumentStatus.Draft, PeriodState period = PeriodState.Open,
        ProjectStatus project = ProjectStatus.Active)
        => AccessBuilder.Cell(period: period, sheet: sheet, project: project) with { DocumentOwnerUserId = Owner };

    private static CellAccessContext Sheet(DocumentStatus status) => Cell(status) with { TableDefId = 0, ColumnDefId = 0 };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public void Заповнює_подає_погоджує_повертає_чужий_документ_без_гранта()
    {
        var deputy = Deputy().Build();

        Assert.Equal(GrantLevel.Submit, EditRules.Effective(deputy, Cell()));
        Assert.True(EditRules.CanEdit(deputy, Cell()).IsAllowed);
        Assert.True(EditRules.CanSubmit(deputy, Sheet(DocumentStatus.Draft), hasBlockingErrors: false).IsAllowed);
        Assert.True(EditRules.CanApprove(deputy, Sheet(DocumentStatus.Submitted)).IsAllowed);
        Assert.True(EditRules.CanReopen(deputy, Sheet(DocumentStatus.Approved)).IsAllowed);
        Assert.Equal(GrantLevel.Submit, deputy.FillLevelForDocument(Project, Owner, documentId: 1));

        // Read-роль на проєкт заступника не знижує, ширша — не знижується; дрібніший грант звужує точково.
        Assert.Equal(
            GrantLevel.Submit,
            EditRules.Effective(Deputy().Grant(ResourceKind.Project, Project, GrantLevel.Read).Build(), Cell()));
        Assert.Equal(
            GrantLevel.Manage,
            EditRules.Effective(Deputy().Grant(ResourceKind.Project, Project, GrantLevel.Manage).Build(), Cell()));
        Assert.Equal(
            GrantLevel.Read,
            EditRules.Effective(
                Deputy().Grant(ResourceKind.Project, Project, GrantLevel.Read)
                    .Grant(ResourceKind.Sheet, AccessBuilder.SheetId, GrantLevel.Read).Build(),
                Cell()));

        // S2: грант на аркуш без гранта на проєкт (виданий для іншого проєкту шаблону) рівня тут не піднімає.
        Assert.Equal(
            GrantLevel.Submit,
            EditRules.Effective(Deputy().Grant(ResourceKind.Sheet, AccessBuilder.SheetId, GrantLevel.Manage).Build(), Cell()));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public void Legacy_без_ViewAll_й_інший_проєкт_без_змін()
    {
        Assert.Equal(GrantLevel.None, EditRules.Effective(Deputy(ownerScoped: false).Build(), Cell()));
        Assert.Equal(
            GrantLevel.Read,
            EditRules.Effective(
                Deputy(ownerScoped: false).Grant(ResourceKind.Project, Project, GrantLevel.Read).Build(), Cell()));
        Assert.Equal(GrantLevel.None, Deputy(ownerScoped: false).Build().FillLevelForDocument(Project, Owner, documentId: 1));

        // Без ViewAll право саме по собі не діє.
        var withoutViewAll = Deputy(viewAll: false).Build();
        Assert.Equal(GrantLevel.None, EditRules.Effective(withoutViewAll, Cell()));
        Assert.False(withoutViewAll.ActsAsDeputyIn(Project));

        // Роль з областю проєкту: в іншому проєкті режиму власника — стороння людина.
        var scoped = Scoped(new ScopedProjectAccess(
            new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int> { 3 }, Permissions()));
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(scoped, Cell()));
        Assert.Equal(GrantLevel.None, EditRules.Effective(scoped, Cell() with { ProjectId = Project + 1 }));
        Assert.False(scoped.ActsAsDeputyIn(Project + 1));

        // Заступник у цьому проєкті й супервізор (без заступництва) в усіх: в іншому проєкті лише читає.
        var supervisorElsewhere = Scoped(
            new ScopedProjectAccess(
                new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int> { 3 }, Permissions()),
            unscoped: [AccessProfile.ViewAllPermission, AccessProfile.ApproveAnyPermission]);
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(supervisorElsewhere, Cell()));
        Assert.Equal(GrantLevel.Read, EditRules.Effective(supervisorElsewhere, Cell() with { ProjectId = Project + 1 }));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public void Заборона_закритий_період_архів_погоджене_симуляція_діють()
    {
        foreach (var denied in new[]
                 {
                     Deputy().Deny(ResourceKind.Project, Project).Build(),
                     Deputy().Deny(ResourceKind.Sheet, AccessBuilder.SheetId).Build(),
                     Deputy().Deny(ResourceKind.Column, AccessBuilder.ColumnId).Build(),
                 })
        {
            Assert.Equal(GrantLevel.None, EditRules.Effective(denied, Cell()));
            Assert.Equal(EditDenyReason.NoGrant, EditRules.CanEdit(denied, Cell()).Reason);
        }

        Assert.False(Deputy().Deny(ResourceKind.Project, Project).Build().ActsAsDeputyIn(Project));
        Assert.Equal(GrantLevel.None, Deputy().Deny(ResourceKind.Project, Project).Build().FillLevelForDocument(Project, Owner, documentId: 1));

        var deputy = Deputy().Build();
        Assert.Equal(EditDenyReason.PeriodClosed, EditRules.CanEdit(deputy, Cell(period: PeriodState.Closed)).Reason);
        Assert.Equal(EditDenyReason.ProjectArchived, EditRules.CanEdit(deputy, Cell(project: ProjectStatus.Archived)).Reason);
        Assert.Equal(EditDenyReason.DocumentApproved, EditRules.CanEdit(deputy, Cell(DocumentStatus.Approved)).Reason);
        Assert.Equal(
            EditDenyReason.SimulationReadOnly, EditRules.CanEdit(Deputy().Build(simulation: true, simulatedFor: Me), Cell()).Reason);

    }

    /// <summary>AC-3: чужа ексклюзивна передача замикає людину з роллю, але не власника й не його заступника.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public void Ексклюзивна_передача_не_замикає_заступника_як_і_власника()
    {
        var now = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var fact = new EditAssignmentFact(
            "F1", null, null, null, IsExclusive: true, IsValidated: false, DelegatorActive: true, DelegatedByUserId: Owner,
            ExpiresAt: null, MyProgress: null, GrantLevel.Write);
        var slice = new EditSliceFacts(
            "F1", "T1", new Ecr.Domain.ValueObjects.PeriodKey(202603), ColumnIsMonth: false, ColumnMonthNumber: null);

        Assert.Equal(EditDenyReason.LockedByOwner, EditAssignmentGuard.Evaluate(Me, Owner, false, [fact], slice, now).Lock);
        Assert.Equal(EditDenyReason.None, EditAssignmentGuard.Evaluate(Owner, Owner, false, [fact], slice, now).Lock);
        Assert.Equal(
            EditDenyReason.None, EditAssignmentGuard.Evaluate(Me, Owner, false, [fact], slice, now, actsAsDeputy: true).Lock);

        // Власний стан заступника-виконавця («Заповнено») діє.
        Assert.Equal(
            EditDenyReason.AssignmentFilled,
            EditAssignmentGuard.Evaluate(
                Me, Owner, false, [fact with { MyProgress = AssigneeProgress.Filled }], slice, now, actsAsDeputy: true).Lock);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public void Рівня_проєкту_і_передач_не_отримує()
    {
        var deputy = Deputy().Permission("Document.Create").Permission("Document.Delete").Build();

        Assert.Equal(GrantLevel.None, deputy.LevelFor(ResourceKind.Project, Project));
        Assert.Equal(GrantLevel.None, deputy.ProjectLevelForDocument(Project, Owner));
        Assert.False(deputy.MayOwnDocumentsIn(Project));
        Assert.False(EditAssignmentAccess.CanIssue(deputy, Project, Owner, projectReadOnly: false));
        Assert.True(EditAssignmentAccess.CanReview(deputy, Project, Owner, projectReadOnly: false));

        // Власний документ із роллю Write: видати рівень вище за ВЛАСНИЙ заступництво не дає.
        var ownRights = Cell() with { DocumentOwnerUserId = Me, OwnRightsOnly = true };
        Assert.Equal(
            GrantLevel.Write,
            EditRules.Effective(Deputy().Grant(ResourceKind.Project, Project, GrantLevel.Write).Build(), ownRights));
        Assert.Equal(GrantLevel.Read, EditRules.Effective(deputy, ownRights));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public void Погоджує_власні_дані_як_власник_суперкористувач_без_заступництва_ні()
    {
        var own = Sheet(DocumentStatus.Submitted) with { WorksOnSheetAsParticipant = true };

        Assert.True(EditRules.CanApprove(Deputy().Build(), own).IsAllowed);
        var supervisor = new AccessBuilder { UserId = Me, OwnerScopedProjects = new HashSet<int> { Project } }
            .Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        Assert.False(EditRules.CanApprove(supervisor, own).IsAllowed);
    }

    /// <summary>AC-8: призначення на аркуші чи періоди — закрито, і чужих аркушів решті ролей людини не відкриває.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public void Звужене_призначення_нічого_не_відкриває_і_не_розширює_інші_ролі()
    {
        Assert.False(PermissionScopes.IsNarrowable(AccessProfile.ActAsDeputyPermission));
        Assert.False(PermissionScopes.IsNarrowable(AccessProfile.ViewAllPermission));
        Assert.False(PermissionScopes.IsNarrowable(AccessProfile.ApproveAnyPermission));
        Assert.False(PermissionScopes.IsGlobal(AccessProfile.ActAsDeputyPermission));

        // Шар, як його будує служба: лише звужувані права. Інша роль людини — Submit на проєкт.
        var layer = new NarrowedAccess(
            new HashSet<string> { "S1" }, null, null, new Dictionary<string, GrantLevel>(), new HashSet<string>(),
            new HashSet<int> { 3 },
            Permissions().Where(PermissionScopes.IsNarrowable).ToHashSet());
        var profile = Scoped(
            new ScopedProjectAccess(
                new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
            {
                Narrowed = [layer],
            },
            GrantLevel.Submit);

        foreach (var code in new[] { "S1", "S2" })
        {
            Assert.Equal(GrantLevel.None, EditRules.Effective(profile, Cell() with { SheetCode = code }));
        }

        Assert.False(profile.SeesDocument(Project, Owner, documentId: 1));
        Assert.False(profile.ApprovesAnyIn(Project));
        Assert.False(profile.ActsAsDeputyIn(Project));
    }

    private static HashSet<string> Permissions()
        => [
            "Document.View", "Document.Reopen", AccessProfile.ViewAllPermission, AccessProfile.ApproveAnyPermission,
            AccessProfile.ActAsDeputyPermission,
        ];

    private static AccessProfile Scoped(
        ScopedProjectAccess access, GrantLevel? projectGrant = null, HashSet<string>? unscoped = null) => new()
    {
        CacheKey = "k",
        UserId = Me,
        SecurityStamp = "s",
        Permissions = unscoped ?? [],
        Grants = projectGrant is { } level
            ? new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{Project}"] = level }
            : new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(),
        RoleIds = new HashSet<int>(),
        OwnerScopedProjectIds = new HashSet<int> { Project, Project + 1 },
        Scoped = new Dictionary<int, ScopedProjectAccess> { [Project] = access },
    };
}
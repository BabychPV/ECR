// tests/Ecr.Application.Tests/Security/OwnerModeAdministratorTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// P-1130-ADMIN-ALL (AC-44): у режимі власника носій <c>Document.AdministerAll</c> робить усе з будь-яким документом без гранта;
/// супервізор передач не видає; заборона, архів, закритий період і Legacy — без змін.
/// </summary>
/// <remarks>⛔ МУТАЦІЇ M50–M59: кожна похідна гілка правила <see cref="AccessProfile.AdministersAll"/> окремо — усі червоні.</remarks>
public sealed class OwnerModeAdministratorTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Other = 99;

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project };

    private static AccessBuilder Admin(bool ownerScoped = true)
        => new AccessBuilder { UserId = Me, OwnerScopedProjects = ownerScoped ? OwnerScoped : new HashSet<int>() }
            .Permission(AccessProfile.AdministerAllPermission);

    private static CellAccessContext Cell(
        int? owner, DocumentStatus sheet = DocumentStatus.Draft, ProjectStatus project = ProjectStatus.Active,
        PeriodState period = PeriodState.Open)
        => AccessBuilder.Cell(sheet: sheet, project: project, period: period) with { DocumentOwnerUserId = owner };

    private static CellAccessContext Sheet(int owner, DocumentStatus sheet)
        => Cell(owner, sheet) with { TableDefId = 0, ColumnDefId = 0 };

    [Theory]
    [InlineData(Other)]
    [InlineData(Me)]
    [InlineData(null)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Адміністратор_без_гранта_бачить_править_і_керує_будь_яким_документом(int? owner)
    {
        var admin = Admin().Build();

        Assert.True(admin.SeesDocumentsOf(Project));
        Assert.True(admin.SeesDocument(Project, owner));
        Assert.True(admin.MayOwnDocumentsIn(Project));
        Assert.True(admin.RoleGrantsApplyIn(Project, owner));
        Assert.Equal(GrantLevel.Manage, admin.LevelFor(ResourceKind.Project, Project));
        Assert.Equal(GrantLevel.Manage, admin.ProjectLevelForDocument(Project, owner));
        Assert.Equal(GrantLevel.Manage, EditRules.Effective(admin, Cell(owner)));
        Assert.True(EditRules.CanEdit(admin, Cell(owner)).IsAllowed);
        Assert.True(ProjectVisibility.IsVisible(admin, Project));
        RecalculationGrantPolicy.RequireProjectGrant(admin, Project, GrantLevel.Read);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Дрібніший_грант_адміністратора_не_знижує()
    {
        var admin = Admin().Grant(ResourceKind.Project, Project, GrantLevel.Read)
            .Grant(ResourceKind.Column, AccessBuilder.ColumnId, GrantLevel.Read).Build();

        Assert.Equal(GrantLevel.Manage, EditRules.Effective(admin, Cell(Other)));
        Assert.Equal(GrantLevel.Manage, admin.LevelFor(ResourceKind.Project, Project));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Адміністратор_погоджує_і_повертає_чуже_й_власну_роботу_супервізор_власну_ні()
    {
        var admin = Admin().Build();
        var work = Sheet(Other, DocumentStatus.Submitted) with { WorksOnSheetAsParticipant = true };

        Assert.True(admin.ApprovesAnyIn(Project));
        Assert.True(EditRules.CanApprove(admin, Sheet(Other, DocumentStatus.Submitted)).IsAllowed);
        Assert.True(EditRules.CanApprove(admin, work).IsAllowed);
        Assert.True(EditRules.CanReopen(admin, Sheet(Other, DocumentStatus.Approved)).IsAllowed);

        var supervisor = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        Assert.False(EditRules.CanApprove(supervisor, work).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Адміністратор_видає_знімає_й_погоджує_передачі_супервізор_не_видає()
    {
        var admin = Admin().Build();
        Assert.True(EditAssignmentAccess.CanIssue(admin, Project, Other, projectReadOnly: false));
        Assert.True(EditAssignmentAccess.CanReview(admin, Project, Other, projectReadOnly: false));

        // Видана адміністратором передача ЧИННА (B3 приймає його).
        Assert.True(DelegatorAuthority.MayManage(admin, Project, Other));
        var template = new TemplateBuilder();
        template.Column(template.Table(template.Sheet("S1"), "T1"), "C1");
        Assert.True(DelegatorAuthority.WriteWithinOwnRights(
            admin, Project, template.Build(), EditAssignmentSlice.Create("S1", null, null, null), Other));

        var supervisor = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        Assert.False(EditAssignmentAccess.CanIssue(supervisor, Project, Other, projectReadOnly: false));
        Assert.False(DelegatorAuthority.MayManage(supervisor, Project, Other));

        // Архів — заборона для всіх.
        Assert.False(EditAssignmentAccess.CanIssue(admin, Project, Other, projectReadOnly: true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Адміністратор_отримувач_передачі_погоджує_її_супервізор_отримувач_ні()
    {
        var document = new EditAssignmentDocumentRef(1, Project, "DOC-1", Other, ProjectStatus.Active, false);
        var assignment = new EditAssignment(
            1, EditAssignmentSlice.Create("S1", null, null, null), false, Other, Guid.NewGuid(), Other, DateTime.UnixEpoch);
        assignment.AddRecipient(Me, Other, DateTime.UnixEpoch);

        EditAssignmentAccess.RequireReviewer(Admin().Build(), document, assignment);

        var supervisor = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        Assert.Throws<AccessDeniedException>(() => EditAssignmentAccess.RequireReviewer(supervisor, document, assignment));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Заборона_архів_закритий_період_і_симуляція_діють_на_адміністратора()
    {
        var denied = Admin().Deny(ResourceKind.Project, Project).Build();
        Assert.False(denied.AdministersAll(Project));
        Assert.False(denied.SeesDocumentsOf(Project));
        Assert.Equal(GrantLevel.None, denied.LevelFor(ResourceKind.Project, Project));
        Assert.Equal(GrantLevel.None, EditRules.Effective(denied, Cell(Other)));
        Assert.False(EditAssignmentAccess.CanIssue(denied, Project, Other, projectReadOnly: false));

        Assert.Equal(GrantLevel.None, EditRules.Effective(Admin().Deny(ResourceKind.Sheet, AccessBuilder.SheetId).Build(), Cell(Other)));

        var admin = Admin().Build();
        Assert.False(EditRules.CanEdit(admin, Cell(Other, project: ProjectStatus.Archived)).IsAllowed);
        Assert.False(EditRules.CanEdit(admin, Cell(Other, period: PeriodState.Closed)).IsAllowed);
        Assert.False(EditRules.CanApprove(Admin().Build(simulation: true), Sheet(Other, DocumentStatus.Submitted)).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Legacy_право_адміністратора_нічого_не_змінює()
    {
        var legacy = Admin(ownerScoped: false).Build();

        Assert.False(legacy.AdministersAll(Project));
        Assert.False(legacy.SeesDocumentsOf(Project));
        Assert.Equal(GrantLevel.None, legacy.LevelFor(ResourceKind.Project, Project));
        Assert.Equal(GrantLevel.None, EditRules.Effective(legacy, Cell(Other)));
        Assert.False(EditAssignmentAccess.CanIssue(legacy, Project, Other, projectReadOnly: false));

        var approver = Admin(ownerScoped: false).Grant(ResourceKind.Project, Project, GrantLevel.Read).Build();
        Assert.Equal(GrantLevel.Read, EditRules.Effective(approver, Cell(Other)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-ALL")]
    public void Право_глобальне_роль_з_областю_його_не_дає()
        => Assert.True(PermissionScopes.IsGlobal(AccessProfile.AdministerAllPermission));
}

// tests/Ecr.Application.Tests/Security/OwnerScopedEditAssignmentAccessTests.cs
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// P-1129-ACCESS (дизайн §10-v2.4, 10-v2.15 R5, 10-v2.11): передачі в режимі власника — видає лише власник, погоджує
/// власник або суперкористувач, виконавець власну роботу не погоджує; агрегат календаря закритий для не-ViewAll.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНІ ДОКАЗИ: (1) у <see cref="EditAssignmentAccess.CanIssue"/> повернути гілку Legacy для режиму власника —
/// червоніє «адміністратор із Manage не видає»; (2) у <see cref="EditAssignmentAccess.RequireReviewer"/> прибрати
/// перевірку отримувача — червоніє «виконавець не погоджує свою передачу»; (3) у <c>SheetVisibility.SeesAllSheets</c>
/// повернути <c>LevelFor(Project)</c> — червоніє «календар закритий»; (4) у <c>OwnLevelOver</c> не передати власника в
/// межі — червоніє «стеля власника в режимі власника».
/// </remarks>
public sealed class OwnerScopedEditAssignmentAccessTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Owner = 7;
    private const int Admin = 8;
    private const int Executor = 9;

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project };

    private static readonly EditAssignmentDocumentRef Document =
        new(1, Project, "DOC1", Owner, ProjectStatus.Active, IsArchiving: false);

    private static AccessProfile Profile(int userId, GrantLevel level, bool ownerScoped = true, params string[] permissions)
    {
        var builder = new AccessBuilder
            {
                UserId = userId,
                OwnerScopedProjects = ownerScoped ? OwnerScoped : new HashSet<int>(),
            }
            .Grant(ResourceKind.Project, Project, level)
            .Permission("Document.View");
        foreach (var p in permissions)
        {
            builder.Permission(p);
        }

        return builder.Build();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ2")]
    public void Видає_передачі_лише_власник_навіть_не_адміністратор_R5()
    {
        Assert.True(EditAssignmentAccess.CanManage(Profile(Owner, GrantLevel.Submit), Document));
        Assert.False(EditAssignmentAccess.CanManage(
            Profile(Admin, GrantLevel.Manage, true, AccessProfile.ViewAllPermission, AccessProfile.ApproveAnyPermission), Document));

        // Legacy — як доти: менеджер проєкту видає.
        Assert.True(EditAssignmentAccess.CanManage(Profile(Admin, GrantLevel.Manage, ownerScoped: false), Document));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public void Погоджує_власник_і_суперкористувач_але_не_менеджер_без_ApproveAny()
    {
        Assert.True(EditAssignmentAccess.CanReview(Profile(Owner, GrantLevel.Submit), Project, Owner, false));
        Assert.True(EditAssignmentAccess.CanReview(
            Profile(Admin, GrantLevel.None, true, AccessProfile.ViewAllPermission, AccessProfile.ApproveAnyPermission),
            Project, Owner, false));
        Assert.False(EditAssignmentAccess.CanReview(Profile(Admin, GrantLevel.Manage), Project, Owner, false));
        Assert.False(EditAssignmentAccess.CanReview(Profile(Owner, GrantLevel.Submit), Project, Owner, projectReadOnly: true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Виконавець_не_погоджує_свою_передачу_навіть_як_суперкористувач()
    {
        var now = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var assignment = new EditAssignment(
            1, EditAssignmentSlice.Create("SA", null, 3, null), isExclusive: true, Owner, Guid.NewGuid(), Owner, now);
        assignment.AddRecipient(Executor, Owner, now);

        var executorSupervisor = Profile(
            Executor, GrantLevel.None, true, AccessProfile.ViewAllPermission, AccessProfile.ApproveAnyPermission);

        // Без передачі (швидка перевірка) — право є; з передачею, де він отримувач, — 403.
        EditAssignmentAccess.RequireReviewer(executorSupervisor, Document, assignment: null);
        Assert.Throws<AccessDeniedException>(() => EditAssignmentAccess.RequireReviewer(executorSupervisor, Document, assignment));

        // Власник погоджує.
        EditAssignmentAccess.RequireReviewer(Profile(Owner, GrantLevel.Submit), Document, assignment);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public void Перелік_передач_відкривається_і_погоджувачу()
    {
        EditAssignmentAccess.RequireIssuerOrReviewer(
            Profile(Admin, GrantLevel.None, true, AccessProfile.ViewAllPermission, AccessProfile.ApproveAnyPermission), Document);
        Assert.Throws<AccessDeniedException>(
            () => EditAssignmentAccess.RequireIssuerOrReviewer(Profile(Admin, GrantLevel.Manage), Document));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Передачі_власника_діють_а_видані_не_власником_ні_B3()
    {
        Assert.True(DelegatorAuthority.MayManage(Profile(Owner, GrantLevel.Submit), Project, Owner));
        Assert.False(DelegatorAuthority.MayManage(Profile(Admin, GrantLevel.Manage), Project, Owner));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public void Календар_закритий_для_не_ViewAll_у_режимі_власника()
    {
        Assert.False(SheetVisibility.SeesAllSheets(Profile(Owner, GrantLevel.Manage), Project));
        Assert.False(SheetVisibility.SeesAllSheets(Profile(Owner, GrantLevel.Manage), projectId: null));
        Assert.True(SheetVisibility.SeesAllSheets(Profile(Owner, GrantLevel.Read, true, AccessProfile.ViewAllPermission), Project));
        Assert.True(SheetVisibility.SeesAllSheets(Profile(Owner, GrantLevel.Read, ownerScoped: false), Project));
    }
}

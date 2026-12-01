using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// P-1201-SUBMIT-LOCK (рішення людини 01.12; скасовує правку погоджувача D-442): поданий аркуш не править ніхто —
/// ні погоджувач, ні власник, ні супервізор, ні адміністратор всього. Правка — лише після Reject/Recall/Reopen.
/// </summary>
/// <remarks>
/// ⛔ Мутація (локально, не комітиться): у <c>EditRules.CanEdit</c> прибрати <c>case DocumentStatus.Submitted</c> —
/// червоніє матриця; поставити його перед станом періоду — червоніє «закритий період має власну причину».
/// </remarks>
public sealed class EditRulesApproverEditTests
{
    public static TheoryData<string> Personas => new() { "approver", "manager", "owner", "supervisor", "adminBypass" };

    private static AccessBuilder OwnerScoped()
        => new() { OwnerScopedProjects = new HashSet<int> { AccessBuilder.ProjectId } };

    private static AccessProfile Persona(string who)
    {
        var builder = new AccessBuilder();
        return who switch
        {
            "approver" => builder.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Approve).Build(),
            "manager" => builder.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build(),
            "owner" => OwnerScoped().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Approve).Build(),
            // Суперкористувач погодження режиму власника: лише перегляд усього (Read) — доти саме він піднімався до Write.
            "supervisor" => OwnerScoped().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
            _ => builder.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage)
                .Permission("Document.ViewAll").Permission(AccessProfile.AdministerAllPermission).Build(),
        };
    }

    [Theory]
    [MemberData(nameof(Personas))]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-SUBMIT-LOCK")]
    public void Поданий_аркуш_не_править_ніхто(string who)
    {
        var decision = EditRules.CanEdit(Persona(who), AccessBuilder.Cell(sheet: DocumentStatus.Submitted));

        Assert.False(decision.IsAllowed);
        Assert.Equal(EditDenyReason.DocumentSubmitted, decision.Reason);
    }

    [Theory]
    [InlineData(DocumentStatus.Draft)]
    [InlineData(DocumentStatus.Rejected)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-SUBMIT-LOCK")]
    public void Після_повернення_аркуш_знову_редаговний(DocumentStatus status)
        => Assert.True(EditRules.CanEdit(Persona("approver"), AccessBuilder.Cell(sheet: status)).IsAllowed);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-SUBMIT-LOCK")]
    public void Закритий_період_і_затверджений_мають_власну_причину()
    {
        var closed = AccessBuilder.Cell(period: PeriodState.Closed, sheet: DocumentStatus.Submitted);
        var approved = AccessBuilder.Cell(sheet: DocumentStatus.Approved);

        Assert.Equal(EditDenyReason.PeriodClosed, EditRules.CanEdit(Persona("approver"), closed).Reason);
        Assert.Equal(EditDenyReason.DocumentApproved, EditRules.CanEdit(Persona("approver"), approved).Reason);
    }

    /// <summary>
    /// Зріз при затвердженні знімається лише коли змінилися комірки САМЕ цього аркуша
    /// (<see cref="ApprovalSnapshotRefresh.SheetChanged"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: <c>SheetChanged</c> завжди <c>true</c> — червоніє «зміна сусіднього аркуша не привід»;
    /// завжди <c>false</c> — червоніє «правка погоджувача — привід» (і HTTP-тест зрізу затвердження).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-442")]
    public void Зріз_затвердження_лише_коли_змінилися_комірки_аркуша()
    {
        const string submitted = """[{"row":1,"column":5,"value":"10"},{"row":1,"column":9,"value":"1"}]""";
        const string approverEdit = """[{"row":1,"column":5,"value":"11"},{"row":1,"column":9,"value":"1"}]""";
        const string neighbourEdit = """[{"row":1,"column":5,"value":"10"},{"row":1,"column":9,"value":"2"}]""";
        var sheetColumns = new HashSet<int> { 5 };

        Assert.True(ApprovalSnapshotRefresh.SheetChanged(submitted, approverEdit, sheetColumns));
        Assert.False(ApprovalSnapshotRefresh.SheetChanged(submitted, neighbourEdit, sheetColumns));
        Assert.False(ApprovalSnapshotRefresh.SheetChanged(submitted, submitted, sheetColumns));
        Assert.True(ApprovalSnapshotRefresh.SheetChanged(null, submitted, sheetColumns));
    }
}

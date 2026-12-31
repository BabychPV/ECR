using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.StandIns;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// ✎ b25a (після R3): три fail-closed правки режиму власника й адміністратора.
/// M1 — назад у Legacy лише той, хто бачить усі документи проєкту; M2 — зміна маршруту не повертає на перший крок чужі
/// подані аркуші того, хто їх не бачить; L5 — адміністратора всього додаткові гранти нижче проєкту не «обмежують».
/// </summary>
/// <remarks>
/// Мутації (локально): M1 — прибрати <c>RequireVisible</c> у <c>ChangeDocumentAccessModeHandler</c>; M2 — прибрати блок
/// <c>hidden</c> у <c>ReplaceScopedApprovalRouteHandler</c>; L5 — прибрати <c>!profile.AdministersAll</c> у
/// <c>DocumentSheetVisibility.HasRoleRestrictions</c>. Кожна червонить свій тест.
/// </remarks>
public sealed class B25aFailClosedTests
{
    private const int ProjectId = 41;
    private const int TemplateId = 3;

    private static AccessBuilder Manager(IReadOnlySet<int>? owner = null) => new AccessBuilder
        {
            UserId = 9,
            OwnerScopedProjects = owner ?? new HashSet<int> { ProjectId },
        }
        .Permission("Project.Manage").Permission("Security.ManageRoles").Permission("Template.Edit")
        .Permission("Document.View")
        .Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage);

    private static IAccessDecisionService AccessFor(AccessProfile profile)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        return access;
    }

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        return user;
    }

    private static IUnitOfWork Uow()
    {
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));
        return uow;
    }

    private static async Task<(ChangeDocumentAccessModeHandler Handler, Project Project)> ModeHandlerAsync(AccessProfile profile)
    {
        var project = new Project(
            EcrCode.Create("B25A_2026"), new LocalizedText(new Dictionary<string, string> { ["en"] = "B" }),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 1, PeriodKind.Monthly, 1, "Asia/Atyrau");
        project.ChangeDocumentAccessMode(DocumentAccessMode.OwnerScoped);
        var store = Substitute.For<IDocumentAccessModeStore>();
        store.FindForUpdateAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(project);
        var standIns = Substitute.For<IOwnerStandInStore>();
        var handler = new ChangeDocumentAccessModeHandler(
            store, AccessFor(profile), Uow(), Substitute.For<IAuditWriter>(), User(), Substitute.For<IClock>(), standIns,
            new OwnerStandInEnding(standIns, Substitute.For<IAuditWriter>(), User(), Substitute.For<IClock>()));
        await Task.CompletedTask;
        return (handler, project);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "access-med")]
    public async Task M1_назад_у_Legacy_без_ViewAll_закрито_а_проєкт_лишається_у_режимі_власника()
    {
        var (handler, project) = await ModeHandlerAsync(Manager().Build());

        await Assert.ThrowsAsync<NotFoundException>(
            () => handler.HandleAsync(ProjectId, DocumentAccessMode.Legacy, CancellationToken.None));

        Assert.Equal(DocumentAccessMode.OwnerScoped, project.DocumentAccessMode);
    }

    [Theory]
    [InlineData("Document.ViewAll")]
    [InlineData("Document.AdministerAll")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "access-med")]
    public async Task M1_назад_у_Legacy_з_ViewAll_чи_адміністратор_проходить(string permission)
    {
        var (handler, project) = await ModeHandlerAsync(Manager().Permission(permission).Build());

        var result = await handler.HandleAsync(ProjectId, DocumentAccessMode.Legacy, CancellationToken.None);

        Assert.Equal(DocumentAccessMode.Legacy, result.Mode);
        Assert.Equal(DocumentAccessMode.Legacy, project.DocumentAccessMode);
    }

    private static (ReplaceScopedApprovalRouteHandler Handler, IWorkflowStore Workflow) RouteHandler(AccessProfile profile)
    {
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.FindTemplateAsync(TemplateId, Arg.Any<CancellationToken>())
            .Returns(new ApprovalTemplateRef(TemplateId, "T", new LocalizedText(new Dictionary<string, string> { ["en"] = "T" }), false));
        workflow.FindScopedRouteAsync(ProjectId, TemplateId, Arg.Any<CancellationToken>()).Returns((ApprovalRoute?)null);
        workflow.FirstMissingRoleAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns((int?)null);
        workflow.ListActiveRoutesAsync(Arg.Any<CancellationToken>()).Returns([]);
        workflow.ListInFlightSheetsAsync(ProjectId, TemplateId, Arg.Any<CancellationToken>()).Returns(
            [new InFlightSheet(1, 100, 5, 202601, null, ProjectId, TemplateId, 7, 11)]);
        workflow.GetStatesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);

        return (new ReplaceScopedApprovalRouteHandler(
            workflow, AccessFor(profile), Uow(), Substitute.For<IAuditWriter>(), Substitute.For<IClock>(), User()), workflow);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "access-med")]
    public async Task M2_менеджер_без_ViewAll_не_змінює_маршрут_що_перезапускає_чужі_подані_аркуші()
    {
        var (handler, workflow) = RouteHandler(Manager().Build());

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => handler.HandleAsync(new ApprovalRouteScope(ProjectId, TemplateId), [5], CancellationToken.None));

        await workflow.DidNotReceive().AddRouteAsync(Arg.Any<ApprovalRoute>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "access-med")]
    public async Task M2_з_ViewAll_маршрут_змінюється()
    {
        var (handler, workflow) = RouteHandler(Manager().Permission("Document.ViewAll").Build());

        var result = await handler.HandleAsync(new ApprovalRouteScope(ProjectId, TemplateId), [5], CancellationToken.None);

        Assert.Equal(1, result.Steps);
        await workflow.Received(1).AddRouteAsync(Arg.Any<ApprovalRoute>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "access-med")]
    public void L5_адміністратор_із_додатковим_грантом_нижче_проєкту_не_обмежений_роллю()
    {
        var withGrant = new AccessBuilder { UserId = 9 }
            .Permission("Document.AdministerAll")
            .Grant(ResourceKind.Sheet, AccessBuilder.SheetId, GrantLevel.Read)
            .Deny(ResourceKind.Column, AccessBuilder.ColumnId)
            .Build();
        var ordinary = new AccessBuilder { UserId = 9 }
            .Grant(ResourceKind.Sheet, AccessBuilder.SheetId, GrantLevel.Read)
            .Build();

        Assert.False(DocumentSheetVisibility.HasRestrictions(withGrant));
        Assert.True(DocumentSheetVisibility.HasRestrictions(ordinary));
    }
}

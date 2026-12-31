// tests/Ecr.Application.Tests/Security/OwnerModeProjectManageTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Application.Workflow.ApprovalQueue;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// b25: режим власника не забирає в керівника проєкту сам ПРОЄКТ (AC-35: новий проєкт — одразу в режимі власника) і не
/// робить «звуженим» того, хто документ бачить цілком.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ: M1 <c>IsKnownByRole</c> без гілки режиму власника; M2 без умови заборони проєкту; M3
/// <c>RequireKnownByRole</c> нічого не вимагає; M4 <c>HasRestrictionsIn</c> без <c>RoleGrantsApplyIn</c>; M5
/// <c>Restricts</c> = <c>HasRestrictions</c>; M6 <c>Restricts</c> без <c>IsProjectNarrowed</c>; M7 <c>values</c> не питає
/// <c>SeesDocumentsOf</c>; M8 черга знову з <c>HasRestrictions</c>; M9 <c>RequireSheetVisibleAsync</c> без винятку документа, видимого цілком.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "P-1129-ACCESS-A")]
public sealed class OwnerModeProjectManageTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int OtherProject = Project + 1000;
    private const int Me = 7;
    private const int Other = 99;
    private const long DocumentId = 4242;
    private const int Period = 202601;

    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    private static AccessBuilder Builder(params int[] ownerScoped)
        => new() { UserId = Me, OwnerScopedProjects = ownerScoped.ToHashSet() };

    private static AccessBuilder Manager(params int[] ownerScoped)
        => Builder(ownerScoped).Permission("Project.Manage").Grant(ResourceKind.Project, Project, GrantLevel.Manage);

    [Fact]
    public void Керівник_без_ViewAll_знає_свій_проєкт_стороння_роль_і_заборона_404()
    {
        var manager = Manager(Project).Build();
        Assert.False(ProjectVisibility.IsVisible(manager, Project));
        ProjectVisibility.RequireKnownByRole(manager, Project);

        // Роль нижча за Manage проєкт теж знає: рівень відмовляє 403 в обробнику, а не «проєкту немає».
        ProjectVisibility.RequireKnownByRole(Builder(Project).Grant(ResourceKind.Project, Project, GrantLevel.Read).Build(), Project);

        Assert.Throws<NotFoundException>(() => ProjectVisibility.RequireKnownByRole(Builder(Project).Permission("Project.Manage").Build(), Project));
        Assert.Throws<NotFoundException>(() => ProjectVisibility.RequireKnownByRole(
            Manager(Project).Deny(ResourceKind.Project, Project).Build(), Project));

        // Legacy — рівно RequireVisible.
        ProjectVisibility.RequireKnownByRole(Manager().Build(), Project);
        Assert.Throws<NotFoundException>(() => ProjectVisibility.RequireKnownByRole(Builder().Permission("Project.Manage").Build(), Project));
    }

    [Fact]
    public async Task Керування_проєктом_керівник_проходить_читач_403_сторонній_404()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Me);

        async Task Require(AccessProfile profile)
        {
            _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(profile);
            await ApprovalRouteScopeAccess.RequireProjectManageAsync(_access, user, "Project.Manage", Project, default);
        }

        await Require(Manager(Project).Build());
        await Require(Builder(Project).Permission("Project.Manage").Permission(AccessProfile.AdministerAllPermission).Build());
        await Assert.ThrowsAsync<AccessDeniedException>(() => Require(
            Builder(Project).Permission("Project.Manage").Grant(ResourceKind.Project, Project, GrantLevel.Write).Build()));
        await Assert.ThrowsAsync<NotFoundException>(() => Require(Builder(Project).Permission("Project.Manage").Build()));
    }

    /// <summary>PATCH: власник, читач Legacy і ViewAll не платять запитом меж; чужий документ, учасник і заборона нижче проєкту — платять.</summary>
    [Fact]
    public async Task Розвязаний_екземпляр_не_коштує_запиту_меж_там_де_гранти_діють()
    {
        async Task<bool> AsksScope(AccessProfile profile, int? owner, int? projectId = Project)
        {
            _access.ReadScopeAsync(default!, default, default).ReturnsForAnyArgs(Scope(profile, owner));
            _access.ClearReceivedCalls();
            await Record.ExceptionAsync(() => DocumentVisibility.RequireTableVisibleAsync(
                _access, profile,
                new TableInstanceRef(1, DocumentId, AccessBuilder.TableId, 1, Period, ProjectId: projectId, DocumentOwnerUserId: owner), default));
            return _access.ReceivedCalls().Any();
        }

        Assert.False(await AsksScope(Manager(OtherProject).Build(), Other));
        Assert.False(await AsksScope(Manager(Project).Build(), Me));
        Assert.False(await AsksScope(Manager(Project).Permission(AccessProfile.ViewAllPermission).Build(), Other));
        Assert.False(await AsksScope(Builder(Project).Permission(AccessProfile.AdministerAllPermission).Build(), Other));

        Assert.True(await AsksScope(Manager(Project).Build(), Other));
        Assert.True(await AsksScope(Manager(Project).Build(), null));
        Assert.True(await AsksScope(Manager(OtherProject).Build(), Other, projectId: null));
        Assert.True(await AsksScope(Manager(OtherProject).Deny(ResourceKind.Table, AccessBuilder.TableId).Build(), Other));

        var participant = new AccessBuilder { UserId = Me, Participant = true, OwnerScopedProjects = new HashSet<int> { Project } }
            .Grant(ResourceKind.Project, Project, GrantLevel.Write).Build();
        Assert.True(await AsksScope(participant, Me));
    }

    [Fact]
    public async Task Звуженим_документ_робить_сам_документ_а_не_наявність_проєкту_режиму_власника()
    {
        async Task<bool> Restricted(AccessProfile profile, int? owner, bool values = false)
        {
            _access.ReadScopeAsync(default!, default, default).ReturnsForAnyArgs(Scope(profile, owner));
            var scope = await DocumentSheetVisibility.RestrictingScopeAsync(_access, profile, DocumentId, Period, default, values);
            Assert.Equal(
                scope is not null,
                await DocumentSheetVisibility.IsRestrictedInAsync(_access, profile, DocumentId, Period, default, values));
            return scope is not null;
        }

        // Читач Legacy поряд із чужим проєктом режиму власника; власник у своєму документі; адміністратор.
        Assert.False(await Restricted(Manager(OtherProject).Build(), Other));
        Assert.False(await Restricted(Manager(Project).Build(), Me));
        Assert.False(await Restricted(Builder(Project).Permission(AccessProfile.AdministerAllPermission).Build(), Other));

        // Чужий документ і обмеження ролі — звужено, як було.
        Assert.True(await Restricted(Manager(Project).Build(), Other));
        Assert.True(await Restricted(Manager(OtherProject).Deny(ResourceKind.Sheet, AccessBuilder.SheetId).Build(), Other));

        // Значення входів бувають з інших документів: у режимі власника — лише тому, хто бачить усі документи проєкту.
        Assert.True(await Restricted(Manager(Project).Build(), Me, values: true));
        Assert.False(await Restricted(Manager(Project).Permission(AccessProfile.ViewAllPermission).Build(), Other, values: true));
        Assert.False(await Restricted(Manager(OtherProject).Build(), Other, values: true));
        Assert.False(await Restricted(Builder(Project).Permission(AccessProfile.AdministerAllPermission).Build(), Other, values: true));
    }

    /// <summary>S-24c: «результат застарів» бачить власник документа режиму власника й читач Legacy, чужому — не віддається.</summary>
    [Theory]
    [InlineData(Project, Me, true)]
    [InlineData(OtherProject, Other, true)]
    [InlineData(Project, Other, false)]
    public async Task Свіжість_результатів_віддається_тому_хто_бачить_документ_цілком(int ownerScopedProject, int owner, bool fresh)
    {
        var profile = Manager(ownerScopedProject).Permission(GetCalculationResultsHandler.Permission).Build();
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(profile);
        _access.CanReadDocumentAsync(default!, default, default).ReturnsForAnyArgs(EditDecision.Allow());
        _access.ReadScopeAsync(default!, default, default).ReturnsForAnyArgs(Scope(profile, owner));
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns([new CalculationResultRow(10, "R1", "OUT", 1m, 1, null)]);
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        methodologies.GetVersionLabelsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, MethodologyVersionLabel>());
        var calculated = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        methodologies.GetCalculationFreshnessAsync(DocumentId, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(calculated, calculated.AddHours(1)));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Me);

        var rows = await new GetCalculationResultsHandler(results, methodologies, _access, user).HandleAsync(DocumentId, Period, default);

        if (fresh)
        {
            Assert.True(Assert.Single(rows).IsStale);
        }
        else
        {
            Assert.Empty(rows);
        }
    }

    /// <summary>Документ без рядків складу: бачить цілком — як без обмежень (Legacy поряд із проєктом режиму власника); чужий — 404.</summary>
    [Fact]
    public async Task Аркуш_документа_без_складу_видимий_тому_хто_бачить_документ_цілком()
    {
        async Task<bool> Visible(AccessProfile profile, int? owner)
        {
            _access.ReadScopeAsync(default!, default, default).ReturnsForAnyArgs(Scope(profile, owner));
            var documents = Substitute.For<IDocumentStore>();
            documents.HasSheetAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(false);
            var refused = await Record.ExceptionAsync(() => DocumentVisibility.RequireSheetVisibleAsync(
                documents, _access, profile, DocumentId, AccessBuilder.SheetId, new PeriodKey(Period), default));
            Assert.True(refused is null or NotFoundException, refused?.ToString());
            return refused is null;
        }

        Assert.True(await Visible(Manager(OtherProject).Build(), Other));
        Assert.True(await Visible(Manager(Project).Build(), Me));
        Assert.False(await Visible(Manager(Project).Build(), Other));
        Assert.False(await Visible(Manager(OtherProject).Deny(ResourceKind.Sheet, AccessBuilder.SheetId + 1).Build(), Other));
    }

    /// <summary>Черга погодження не вимагає складу документа лише тому, що десь є проєкт режиму власника.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Черга_вимагає_складу_лише_звуженому_ролями(bool denied, bool required)
    {
        var builder = Manager(OtherProject);
        if (denied)
        {
            builder.Deny(ResourceKind.Sheet, AccessBuilder.SheetId);
        }

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(builder.Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Me);
        var queue = Substitute.For<IApprovalQueueStore>();
        queue.ListProjectsAsync(Arg.Any<CancellationToken>())
            .Returns([new ApprovalQueueProject(Project, "P", 1, "T", ProjectStatus.Active, false)]);
        queue.ListActiveRoutesAsync(Arg.Any<CancellationToken>()).Returns(new ApprovalQueueRoutes([], new Dictionary<int, string>()));
        queue.ListSubmittedAsync(default!, default, default, default, default!, default).ReturnsForAnyArgs([]);

        await new ListMyApprovalQueueHandler(queue, _access, Substitute.For<IMetadataCache>(), user).HandleAsync(null, null, default);

        await queue.Received(1).ListSubmittedAsync(
            Arg.Any<IReadOnlyCollection<int>>(), required, Arg.Any<ApprovalQueueCursor?>(), Arg.Any<int>(),
            Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    private static DocumentReadScope Scope(AccessProfile profile, int? owner)
    {
        var template = new TemplateBuilder();
        var sheet = template.Sheet("S1");
        template.Column(template.Table(sheet, "T1"), "C1");
        return DocumentReadScope.For(profile, Project, template.Build(), owner, documentId: 1);
    }
}

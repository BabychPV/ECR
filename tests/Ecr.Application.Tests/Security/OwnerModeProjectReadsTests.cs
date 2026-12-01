// tests/Ecr.Application.Tests/Security/OwnerModeProjectReadsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Application.Workflow.ApprovalQueue;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// P-1129-ACCESS порція 3c: читання проєкту власником і виконавцем (п.1), перелік проєктів супервізора (п.2), підтвердження
/// втрати чужих даних (п.4), власна робота в черзі (п.5). Legacy — рівно як було.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ: M44 RequireKnownAsync без гілки власника; M45 без гілки виконавця; M46 без умови режиму (Legacy питає надання);
/// M47 перелік проєктів без ViewAll; M48 видалення без підтвердження; M49 черга без власної роботи.
/// </remarks>
public sealed class OwnerModeProjectReadsTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Other = 99;
    private const long DocumentId = 4242;

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project };

    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    private static AccessBuilder Builder(bool ownerScoped, bool participant = false)
        => new()
        {
            UserId = Me, Participant = participant, OwnerScopedProjects = ownerScoped ? OwnerScoped : new HashSet<int>(),
        };

    private ICurrentUser User(AccessProfile profile)
    {
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(profile);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Me);
        return user;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Проєкт_відомий_власникові_й_виконавцеві_стороннім_404_IsVisible_не_розширено()
    {
        var owner = Builder(true).Grant(ResourceKind.Project, Project, GrantLevel.Submit).Build();
        Assert.False(await ProjectVisibility.RequireKnownAsync(_access, owner, Project, default));
        Assert.False(ProjectVisibility.IsVisible(owner, Project));

        _access.ParticipatesInProjectAsync(Arg.Any<AccessProfile>(), Project, Arg.Any<CancellationToken>()).Returns(true);
        Assert.True(await ProjectVisibility.RequireKnownAsync(_access, Builder(true, participant: true).Build(), Project, default));

        // Без надання й ролі; заборона проєкту; ViewAll — видимий без надання.
        await Assert.ThrowsAsync<NotFoundException>(
            () => ProjectVisibility.RequireKnownAsync(_access, Builder(true).Build(), Project, default));
        _access.ParticipatesInProjectAsync(Arg.Any<AccessProfile>(), Project, Arg.Any<CancellationToken>()).Returns(false);
        await Assert.ThrowsAsync<NotFoundException>(() => ProjectVisibility.RequireKnownAsync(
            _access, Builder(true).Grant(ResourceKind.Project, Project, GrantLevel.Write).Deny(ResourceKind.Project, Project).Build(),
            Project, default));
        Assert.False(await ProjectVisibility.RequireKnownAsync(
            _access, Builder(true).Permission(AccessProfile.ViewAllPermission).Build(), Project, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Legacy_проєкт_відомий_рівно_коли_видимий_надання_не_питається()
    {
        _access.ParticipatesInProjectAsync(Arg.Any<AccessProfile>(), Project, Arg.Any<CancellationToken>()).Returns(true);

        Assert.False(await ProjectVisibility.RequireKnownAsync(
            _access, Builder(false).Grant(ResourceKind.Project, Project, GrantLevel.Read).Build(), Project, default));
        await Assert.ThrowsAsync<NotFoundException>(
            () => ProjectVisibility.RequireKnownAsync(_access, Builder(false, participant: true).Build(), Project, default));
        await _access.DidNotReceiveWithAnyArgs().ParticipatesInProjectAsync(default!, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Шаблони_проєкту_бачать_власник_і_виконавець_без_ролі()
    {
        var store = Substitute.For<IProjectTemplateStore>();
        store.ListAsync(Project, Arg.Any<CancellationToken>()).Returns([]);
        var owner = Builder(true).Grant(ResourceKind.Project, Project, GrantLevel.Submit).Permission("Document.View").Build();
        Assert.Empty(await new ListProjectTemplatesHandler(store, _access, User(owner)).HandleAsync(Project, default));

        _access.ParticipatesInProjectAsync(Arg.Any<AccessProfile>(), Project, Arg.Any<CancellationToken>()).Returns(true);
        var performer = Builder(true, participant: true).Build();
        Assert.Empty(await new ListProjectTemplatesHandler(store, _access, User(performer)).HandleAsync(Project, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public async Task Перелік_проєктів_супервізора_без_гранта_з_режимом_власника_Legacy_порожній()
    {
        var projects = Substitute.For<IProjectStore>();
        var seen = new List<int>();
        projects.ListAsync(Arg.Any<CursorRequest>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(call =>
            {
                seen = [.. call.Arg<IReadOnlyCollection<int>>()];
                return new PagedResult<ProjectSummary>([], null, null);
            });

        foreach (var ownerScoped in new[] { true, false })
        {
            var supervisor = Builder(ownerScoped).Permission("Document.View").Permission(AccessProfile.ViewAllPermission).Build();
            await new ListProjectsHandler(projects, _access, User(supervisor)).HandleAsync(new CursorRequest(50), default);
            Assert.Equal(ownerScoped ? [Project] : [], seen);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Видалення_з_чужими_даними_409_без_підтвердження_204_з_ним_Legacy_не_питає()
    {
        var lost = new DocumentLostData(
            3, [new DocumentLostDataRow(Other, "Виконавець", "S1", "T1", 202601, 3)], Truncated: false);
        var deletion = Substitute.For<IDocumentDeletionStore>();
        deletion.LockFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new DocumentFreezeFacts(ProjectStatus.Active, false, []));
        deletion.LockHumanFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new DocumentFreezeFacts(ProjectStatus.Active, false, []));
        deletion.LockWorkflowFactsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(new DocumentWorkflowFacts([], false));
        deletion.FindLostDataAsync(DocumentId, Me, Arg.Any<CancellationToken>()).Returns(lost);

        var owner = Builder(true).Grant(ResourceKind.Project, Project, GrantLevel.Write)
            .Permission(DeleteDocumentHandler.CreatePermission).Build();
        var conflict = await Assert.ThrowsAsync<Ecr.Domain.Abstractions.DomainException>(() => Delete(owner, deletion).HandleAsync(DocumentId, default));
        Assert.Equal("ECR-DOC-0409", conflict.ErrorCode);
        Assert.Equal("err.ECR-DOC-0409.deleteHasAssigneeData", conflict.Details!["messageKey"]);
        Assert.Equal("3", conflict.Details["totalEdits"]);
        await deletion.DidNotReceiveWithAnyArgs().DeleteAsync(default, default);
        await deletion.DidNotReceiveWithAnyArgs().LockFreezeFactsAsync(default, default);

        await Delete(owner, deletion).HandleAsync(DocumentId, confirmLostData: true, default);
        await deletion.Received(1).DeleteAsync(DocumentId, Arg.Any<CancellationToken>());

        deletion.ClearReceivedCalls();
        var legacy = Builder(false).Grant(ResourceKind.Project, Project, GrantLevel.Write)
            .Permission(DeleteDocumentHandler.Permission).Build();
        await Delete(legacy, deletion).HandleAsync(DocumentId, default);
        await deletion.Received(1).DeleteAsync(DocumentId, Arg.Any<CancellationToken>());
        await deletion.DidNotReceiveWithAnyArgs().FindLostDataAsync(default, default, default);
        await deletion.DidNotReceiveWithAnyArgs().LockHumanFreezeFactsAsync(default, default);
    }

    /// <summary>✎ AC-45: дані закритого періоду видалення адміністратором не зупиняють (зі слідом); архів і решту — так.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Видалення_з_даними_закритого_періоду_лише_адміністратор(bool ownerScoped)
    {
        var closed = new Domain.Entities.Documents.Period(
            Project, new Domain.ValueObjects.PeriodKey(202601), 1, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        closed.AdvanceTo(PeriodState.Closed, DateTime.UnixEpoch);
        var deletion = Substitute.For<IDocumentDeletionStore>();
        var facts = new DocumentFreezeFacts(ProjectStatus.Active, false, [closed]);
        deletion.LockFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(_ => facts);
        deletion.LockHumanFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(_ => facts);
        deletion.LockWorkflowFactsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(new DocumentWorkflowFacts([], false));
        deletion.FindLostDataAsync(default, default, default).ReturnsForAnyArgs(DocumentLostData.None);

        var owner = Builder(ownerScoped).Grant(ResourceKind.Project, Project, GrantLevel.Manage)
            .Permission(DeleteDocumentHandler.Permission).Build();
        var refused = await Assert.ThrowsAsync<Ecr.Domain.Abstractions.DomainException>(() => Delete(owner, deletion).HandleAsync(DocumentId, default));
        Assert.Equal("err.ECR-DOC-0409.deleteClosedPeriod", refused.Details!["messageKey"]);

        var journal = new AdminBypassJournal();
        var admin = Builder(ownerScoped).Permission(AccessProfile.AdministerAllPermission)
            .Permission(DeleteDocumentHandler.Permission).Build().ForAdministrator(new HashSet<int> { Project }, journal);
        await Delete(admin, deletion).HandleAsync(DocumentId, default);
        await deletion.Received(1).DeleteAsync(DocumentId, Arg.Any<CancellationToken>());
        Assert.Equal(new AdminBypassNote(AdminBypassKind.ClosedPeriod, Project, 0, 202601), Assert.Single(journal.Pending));

        facts = facts with { ProjectStatus = ProjectStatus.Archived };
        refused = await Assert.ThrowsAsync<Ecr.Domain.Abstractions.DomainException>(() => Delete(admin, deletion).HandleAsync(DocumentId, default));
        Assert.Equal("err.ECR-DOC-0409.deleteProjectArchived", refused.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task Черга_не_пропонує_суперкористувачеві_власну_роботу_прострочену_теж()
    {
        var template = new TemplateBuilder();
        var sheet = template.Sheet("S1");
        template.Column(template.Table(sheet, "T1"), "C1");
        var snapshot = template.Build();
        var queue = Substitute.For<IApprovalQueueStore>();
        queue.ListProjectsAsync(Arg.Any<CancellationToken>()).Returns(
            [new ApprovalQueueProject(Project, "P", snapshot.TemplateVersionId, "T", ProjectStatus.Active, false)]);
        queue.ListActiveRoutesAsync(Arg.Any<CancellationToken>()).Returns(new ApprovalQueueRoutes([], new Dictionary<int, string>()));
        queue.ListSubmittedAsync(default!, default, default, default, default!, default).ReturnsForAnyArgs(
            [.. new long[] { 1, 2 }.Select(id => new ApprovalQueueCandidate(
                id, id, Project, $"D{id}", sheet.Id, 202601, DateTime.UnixEpoch, Other, "x", null) { DocumentOwnerUserId = Other })]);
        queue.ListRecalculatedAfterSubmissionAsync(default!, default).ReturnsForAnyArgs(new HashSet<long>());
        queue.ListOwnWorkAsync(Me, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(
            new Dictionary<long, IReadOnlyList<ParticipationGrant>> { [1] = [new ParticipationGrant(GrantLevel.Write, "S1", "T1", null)] });
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(snapshot);

        // Надань ДІЮЧИХ немає (передача прострочена) — рішення затвердження однаково відмовило б.
        var supervisor = Builder(true).Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        var page = await new ListMyApprovalQueueHandler(queue, _access, metadata, User(supervisor)).HandleAsync(null, null, default);

        Assert.Equal([2L], page.Items.Select(i => i.DocumentId));
    }

    private DeleteDocumentHandler Delete(AccessProfile profile, IDocumentDeletionStore deletion)
    {
        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(
            new DocumentSummary(DocumentId, Project, "D", DateTime.UnixEpoch, 1, new Dictionary<string, string>()) { OwnerUserId = Me });
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        var gate = Substitute.For<ISheetEditGate>();
        gate.EnterStructureAsync(DocumentId, true, Arg.Any<CancellationToken>()).Returns(1);

        return new DeleteDocumentHandler(
            documents, deletion, Substitute.For<IWorkflowStore>(), gate, _access, uow, Substitute.For<IAuditWriter>(),
            User(profile), new TestClock(DateTime.UnixEpoch));
    }
}

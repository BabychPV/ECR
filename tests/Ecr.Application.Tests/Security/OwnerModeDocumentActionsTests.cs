// tests/Ecr.Application.Tests/Security/OwnerModeDocumentActionsTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// P-1129-ACCESS порція 3b (AC-14, AC-6, AC-17): дії над конкретним документом — за правилом власника; Legacy рівно як
/// було.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНІ ДОКАЗИ (кожна — окремий прогін, «build OK» у виводі):
/// M12 <c>AccessProfile.ProjectLevelForDocument</c> повертає <c>LevelFor</c> без <c>RoleGrantsApplyIn</c> — червоніють
/// «не-власник 404» (ключ, видалення, копія аркуша) і правило;
/// M13 <c>RecalculationGrantPolicy</c> без гілки режиму власника — червоніє «перерахунок проєкту без ViewAll 403»;
/// M14 <c>DeleteDocumentHandler</c> без винятку власника (лише Document.Delete) — червоніє «власник з Create видаляє»;
/// M15 <c>EditRules.IsOwnerModeApprover</c> без перевірки виконавця — червоніє AC-17.
/// </remarks>
public sealed class OwnerModeDocumentActionsTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Other = 99;
    private const long DocumentId = 4242;

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project };

    private static AccessBuilder Writer(bool ownerScoped)
        => new AccessBuilder { UserId = Me, OwnerScopedProjects = ownerScoped ? OwnerScoped : new HashSet<int>() }
            .Grant(ResourceKind.Project, Project, GrantLevel.Manage)
            .Permission("Document.View");

    // ── правило ────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Legacy_рівень_для_документа_рівно_рівень_проєкту_для_будь_якого_власника()
    {
        var profile = Writer(ownerScoped: false).Build();

        foreach (int? owner in new int?[] { Me, Other, null })
        {
            Assert.Equal(profile.LevelFor(ResourceKind.Project, Project), profile.ProjectLevelForDocument(Project, owner));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Режим_власника_рівень_лише_у_власному_документі_або_з_ViewAll()
    {
        var author = Writer(ownerScoped: true).Build();
        Assert.Equal(GrantLevel.Manage, author.ProjectLevelForDocument(Project, Me));
        Assert.Equal(GrantLevel.None, author.ProjectLevelForDocument(Project, Other));
        Assert.Equal(GrantLevel.None, author.ProjectLevelForDocument(Project, null));

        var admin = Writer(ownerScoped: true).Permission(AccessProfile.ViewAllPermission).Build();
        Assert.Equal(GrantLevel.Manage, admin.ProjectLevelForDocument(Project, Other));
    }

    // ── перерахунок проєкту ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Перерахунок_проєкту_в_режимі_власника_без_ViewAll_403_Legacy_і_ViewAll_проходять()
    {
        Assert.Throws<AccessDeniedException>(
            () => RecalculationGrantPolicy.RequireProjectGrant(Writer(true).Build(), Project, GrantLevel.Read));

        RecalculationGrantPolicy.RequireProjectGrant(Writer(false).Build(), Project, GrantLevel.Read);
        RecalculationGrantPolicy.RequireProjectGrant(
            Writer(true).Permission(AccessProfile.ViewAllPermission).Build(), Project, GrantLevel.Read);
    }

    // ── видалення (AC-14, AC-6) ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Видалення_чужого_документа_в_режимі_власника_404_попри_Delete_і_Manage()
    {
        var world = new DeleteWorld(owner: Other, Writer(true).Permission(DeleteDocumentHandler.Permission).Build());

        await Assert.ThrowsAsync<NotFoundException>(() => world.Handler().HandleAsync(DocumentId, CancellationToken.None));
        await world.Deletion.DidNotReceiveWithAnyArgs().DeleteAsync(default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Власник_з_правом_створення_видаляє_власну_чернетку_без_Document_Delete()
    {
        var world = new DeleteWorld(owner: Me, Writer(true).Permission(DeleteDocumentHandler.CreatePermission).Build());

        await world.Handler().HandleAsync(DocumentId, CancellationToken.None);

        await world.Deletion.Received(1).DeleteAsync(DocumentId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Legacy_видалення_як_було_право_Delete_обов_язкове_і_чужий_документ_видаляється()
    {
        // Лише Document.Create — 403 з кодом права, як доти.
        var createOnly = new DeleteWorld(owner: Me, Writer(false).Permission(DeleteDocumentHandler.CreatePermission).Build());
        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => createOnly.Handler().HandleAsync(DocumentId, CancellationToken.None));
        Assert.Equal(DeleteDocumentHandler.Permission, denied.Details!["permission"]);

        // Document.Delete + Write — чужий документ видаляється, як доти.
        var other = new DeleteWorld(owner: Other, Writer(false).Permission(DeleteDocumentHandler.Permission).Build());
        await other.Handler().HandleAsync(DocumentId, CancellationToken.None);
        await other.Deletion.Received(1).DeleteAsync(DocumentId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Адміністратор_з_ViewAll_і_Delete_видаляє_чужу_чернетку_в_режимі_власника()
    {
        var world = new DeleteWorld(
            owner: Other,
            Writer(true).Permission(DeleteDocumentHandler.Permission).Permission(AccessProfile.ViewAllPermission).Build());

        await world.Handler().HandleAsync(DocumentId, CancellationToken.None);

        await world.Deletion.Received(1).DeleteAsync(DocumentId, Arg.Any<CancellationToken>());
    }

    // ── зміна ключа й копія аркуша (AC-14) ──────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Зміна_ключа_чужого_документа_в_режимі_власника_404_власного_проходить_до_ключа()
    {
        var profile = Writer(true).Permission(ChangeDocumentKeyHandler.Permission).Build();

        await Assert.ThrowsAsync<NotFoundException>(
            () => KeyHandler(profile, owner: Other).HandleAsync(DocumentId, "NEW", "OLD", "чому", CancellationToken.None));

        // Власний — доходить до перевірки ключа (застарілий очікуваний ключ → 409), тобто доступ пропущено.
        await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => KeyHandler(profile, owner: Me).HandleAsync(DocumentId, "NEW", "STALE", "чому", CancellationToken.None));

        // Legacy — чужий документ доходить до тієї самої перевірки ключа, як доти.
        var legacy = Writer(false).Permission(ChangeDocumentKeyHandler.Permission).Build();
        await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => KeyHandler(legacy, owner: Other).HandleAsync(DocumentId, "NEW", "STALE", "чому", CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Копія_аркуша_чужого_документа_в_режимі_власника_404()
    {
        var profile = Writer(true).Permission(DocumentSheetCopyHandler.Permission).Build();

        await Assert.ThrowsAsync<NotFoundException>(
            () => CopyHandler(profile, owner: Other).AddAsync(DocumentId, AccessBuilder.SheetId, CancellationToken.None));
    }

    // ── AC-17 ───────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Наглядач_виконавець_аркуша_не_затверджує_і_не_повертає_цей_аркуш()
    {
        var supervisor = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped, Participant = true }
            .Grant(ResourceKind.Project, Project, GrantLevel.Read)
            .Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Build();
        var submitted = AccessBuilder.Cell(sheet: DocumentStatus.Submitted) with
        {
            TableDefId = 0, ColumnDefId = 0, DocumentOwnerUserId = Other,
        };

        Assert.True(EditRules.CanApprove(supervisor, submitted).IsAllowed);

        var executor = submitted with
        {
            ParticipatesInDocument = true, ParticipationLevel = GrantLevel.Read, WorksOnSheetAsParticipant = true,
        };
        Assert.False(EditRules.CanApprove(supervisor, executor).IsAllowed);
        Assert.False(EditRules.CanReopen(supervisor, executor).IsAllowed);
        Assert.False(EditRules.IsOwnerModeApprover(supervisor, executor));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public void Legacy_ознака_виконавця_нічого_не_змінює_в_затвердженні()
    {
        var approver = new AccessBuilder { UserId = Me }.Grant(ResourceKind.Project, Project, GrantLevel.Approve).Build();
        var submitted = AccessBuilder.Cell(sheet: DocumentStatus.Submitted) with { TableDefId = 0, ColumnDefId = 0 };

        Assert.True(EditRules.CanApprove(approver, submitted).IsAllowed);
        Assert.True(EditRules.CanApprove(approver, submitted with { WorksOnSheetAsParticipant = true }).IsAllowed);
    }

    private static ChangeDocumentKeyHandler KeyHandler(AccessProfile profile, int owner)
    {
        var keys = Substitute.For<IDocumentKeyStore>();
        keys.FindForUpdateAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Document(Project, "OLD", owner, DateTime.UnixEpoch));
        var facts = Substitute.For<IDocumentDeletionStore>();
        facts.LockWorkflowFactsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new DocumentWorkflowFacts([], HasWorkflowHistory: false));
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        return new ChangeDocumentKeyHandler(
            keys, facts, Access(profile), uow, Substitute.For<IAuditWriter>(), User(), new TestClock(DateTime.UnixEpoch));
    }

    private static DocumentSheetCopyHandler CopyHandler(AccessProfile profile, int owner)
    {
        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(Summary(owner));

        return new DocumentSheetCopyHandler(
            documents, Substitute.For<IDocumentSheetCopyStore>(), Substitute.For<IMetadataCache>(),
            Substitute.For<ISheetEditGate>(), Access(profile), Substitute.For<IUnitOfWork>(),
            Substitute.For<IAuditWriter>(), User(), new TestClock(DateTime.UnixEpoch));
    }

    private static DocumentSummary Summary(int owner)
        => new(DocumentId, Project, "DOC", DateTime.UnixEpoch, 1, new Dictionary<string, string>()) { OwnerUserId = owner };

    private static IAccessDecisionService Access(AccessProfile profile)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(profile);
        return access;
    }

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Me);
        return user;
    }

    /// <summary>Видалення з підробленими сховищами: чернетка без даних у закритих періодах.</summary>
    private sealed class DeleteWorld
    {
        private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly AccessProfile _profile;

        public DeleteWorld(int owner, AccessProfile profile)
        {
            _profile = profile;
            _documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(Summary(owner));
            Deletion.LockFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>())
                .Returns(new DocumentFreezeFacts(ProjectStatus.Active, IsArchiving: false, []));
            Deletion.LockHumanFreezeFactsAsync(DocumentId, Arg.Any<CancellationToken>())
                .Returns(new DocumentFreezeFacts(ProjectStatus.Active, IsArchiving: false, []));
            Deletion.FindLostDataAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(DocumentLostData.None);
            Deletion.LockWorkflowFactsAsync(DocumentId, Arg.Any<CancellationToken>())
                .Returns(new DocumentWorkflowFacts([], HasWorkflowHistory: false));
            _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
                .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        }

        public IDocumentDeletionStore Deletion { get; } = Substitute.For<IDocumentDeletionStore>();

        public DeleteDocumentHandler Handler()
        {
            var gate = Substitute.For<ISheetEditGate>();
            gate.EnterStructureAsync(DocumentId, true, Arg.Any<CancellationToken>()).Returns(1);

            return new DeleteDocumentHandler(
                _documents, Deletion, Substitute.For<IWorkflowStore>(), gate, Access(_profile), _uow,
                Substitute.For<IAuditWriter>(), User(), new TestClock(DateTime.UnixEpoch));
        }
    }
}

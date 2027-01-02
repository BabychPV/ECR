// tests/Ecr.Application.Tests/Documents/OwnerModeListsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow.ApprovalQueue;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// P-1129-ACCESS порція 3a (AC-1, AC-12, B2): переліки й «Мої задачі» в режимі власника — власні документи (і надані),
/// чужі — ні; Legacy рівно як було.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНІ ДОКАЗИ (кожна — окремий прогін; «build OK» у виводі):
/// M16 <c>ListDocumentsHandler.ReadableProjects</c> без умови режиму власника — червоніє «повний проєкт лише з ViewAll»;
/// M17 постфільтр переліку <c>SeesDocument</c> → <c>SeesDocumentsOf</c> — червоніє «власний документ у переліку»;
/// M18 <c>DocumentSheetVisibility.ApplyAsync</c> без ключа документа (B2: межі за проєктом) — червоніє «межі чужого
/// документа не беруться з кешу проєкту»;
/// M19 черга без предикату власника (<c>owned</c> порожній) — червоніє «власник бачить подане йому».
/// </remarks>
public sealed class OwnerModeListsTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Other = 99;
    private const long Own = 1;
    private const long Foreign = 2;
    private const int Period = 202601;
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project };

    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly Domain.Abstractions.IClock _clock = Substitute.For<Domain.Abstractions.IClock>();
    private readonly IDocumentListSummaryStore _samples = Substitute.For<IDocumentListSummaryStore>();
    private readonly TemplateVersionSnapshot _snapshot;
    private readonly SheetDef _sheet;

    public OwnerModeListsTests()
    {
        var template = new TemplateBuilder();
        _sheet = template.Sheet("S1");
        template.Column(template.Table(_sheet, "T1"), "C1");
        _snapshot = template.Build();

        _user.UserId.Returns(Me);
        _clock.UtcNow.Returns(Now);
        _samples.SampleDocumentPerSliceAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyDictionary<DocumentSlice, long>)call.Arg<IReadOnlyCollection<int>>()
                .ToDictionary(p => new DocumentSlice(p, null), _ => Foreign));
        _samples.SampleOwnDocumentPerSliceAsync(Arg.Any<IReadOnlyCollection<int>>(), Me, Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyDictionary<DocumentSlice, long>)call.Arg<IReadOnlyCollection<int>>()
                .ToDictionary(p => new DocumentSlice(p, null), _ => Own));
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => Scope(call.Arg<AccessProfile>(), call.Arg<long>()));
        _access.ReadScopesAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyDictionary<long, DocumentReadScope>)call.Arg<IReadOnlyCollection<long>>()
                .Where(id => Visible(call.Arg<AccessProfile>(), id))
                .ToDictionary(id => id, id => Scope(call.Arg<AccessProfile>(), id)));
        _documents.ListAsync(
                Arg.Any<int?>(), Arg.Any<PeriodKeyFilter>(), Arg.Any<DocumentListFilter>(), Arg.Any<CursorRequest>(),
                Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<DocumentSummary>([Doc(Own, Me), Doc(Foreign, Other)], NextCursor: null, TotalCount: null));
    }

    private static AccessBuilder Author(bool ownerScoped)
        => new AccessBuilder { UserId = Me, OwnerScopedProjects = ownerScoped ? OwnerScoped : new HashSet<int>() }
            .Grant(ResourceKind.Project, Project, GrantLevel.Write)
            .Permission(ListDocumentsHandler.Permission);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public void Повний_проєкт_у_режимі_власника_лише_з_ViewAll_власні_окремо_Legacy_як_було()
    {
        var legacy = Author(false).Build();
        Assert.Equal([Project], ListDocumentsHandler.ReadableProjects(legacy, ListDocumentsHandler.Permission));
        Assert.Empty(ListDocumentsHandler.OwnedProjects(legacy, ListDocumentsHandler.Permission));

        var author = Author(true).Build();
        Assert.Empty(ListDocumentsHandler.ReadableProjects(author, ListDocumentsHandler.Permission));
        Assert.Equal([Project], ListDocumentsHandler.OwnedProjects(author, ListDocumentsHandler.Permission));

        var viewAll = Author(true).Permission(AccessProfile.ViewAllPermission).Build();
        Assert.Equal([Project], ListDocumentsHandler.ReadableProjects(viewAll, ListDocumentsHandler.Permission));
        Assert.Empty(ListDocumentsHandler.OwnedProjects(viewAll, ListDocumentsHandler.Permission));

        // B1: супервізор без жодного гранта — повний проєкт режиму власника.
        var supervisor = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Permission(ListDocumentsHandler.Permission).Permission(AccessProfile.ViewAllPermission).Build();
        Assert.Equal([Project], ListDocumentsHandler.ReadableProjects(supervisor, ListDocumentsHandler.Permission));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Перелік_у_режимі_власника_власний_документ_так_чужий_ні_і_власник_іде_в_запит()
    {
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(true).Build());

        var result = await Handler().HandleAsync(null, Period, null, false, null, new CursorRequest(50), default);

        Assert.Equal([Own], result.Items.Select(d => d.Id));
        await _documents.Received(1).ListAsync(
            Arg.Any<int?>(), Arg.Any<PeriodKeyFilter>(),
            Arg.Is<DocumentListFilter>(f => f.ReaderUserId == Me && f.OwnedProjectIds != null
                                            && f.OwnedProjectIds.SequenceEqual(new[] { Project })),
            Arg.Any<CursorRequest>(),
            Arg.Is<IReadOnlyCollection<int>?>(ids => ids != null && ids.Count == 0),
            Arg.Any<CancellationToken>());

        // Межі проєкту — за ВЛАСНИМ документом (B2), а не за першим документом проєкту.
        await _samples.Received(1).SampleOwnDocumentPerSliceAsync(
            Arg.Is<IReadOnlyCollection<int>>(p => p.Contains(Project)), Me, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Legacy_перелік_як_було_обидва_документи_і_фільтр_без_власних_проєктів()
    {
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(false).Build());

        var result = await Handler().HandleAsync(null, Period, null, false, null, new CursorRequest(50), default);

        Assert.Equal([Own, Foreign], result.Items.Select(d => d.Id));
        await _documents.Received(1).ListAsync(
            Arg.Any<int?>(), Arg.Any<PeriodKeyFilter>(),
            Arg.Is<DocumentListFilter>(f => f.OwnedProjectIds == null),
            Arg.Any<CursorRequest>(),
            Arg.Is<IReadOnlyCollection<int>?>(ids => ids != null && ids.Count == 1 && ids.Contains(Project)),
            Arg.Any<CancellationToken>());
        await _samples.DidNotReceiveWithAnyArgs().SampleOwnDocumentPerSliceAsync(default!, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task B2_межі_чужого_документа_не_беруться_з_кешу_проєкту()
    {
        var author = Author(true).Build();
        var known = new Dictionary<DocumentSlice, DocumentReadScope> { [new(Project, null)] = Scope(author, Own) };

        var page = await DocumentSheetVisibility.ApplyAsync(
            _access, author, [Doc(Own, Me), Doc(Foreign, Other)], Period, known, default);

        // Чужий документ (гранти ролі не діють) — власні межі служби (тут закриті → поза сторінкою), а не межі проєкту.
        Assert.Equal([Own], page.Select(d => d.Id));
        await _access.Received(1).ReadScopesAsync(
            author, Arg.Is<IReadOnlyCollection<long>>(ids => ids.SequenceEqual(new[] { Foreign })), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task B2_Legacy_межі_на_проєкт_без_жодного_звернення_по_документу()
    {
        var legacy = Author(false).Build();
        var known = new Dictionary<DocumentSlice, DocumentReadScope> { [new(Project, null)] = Scope(legacy, Own) };

        var page = await DocumentSheetVisibility.ApplyAsync(
            _access, legacy, [Doc(Own, Me), Doc(Foreign, Other)], Period, known, default);

        Assert.Equal([Own, Foreign], page.Select(d => d.Id));
        await _access.DidNotReceiveWithAnyArgs().ReadScopesAsync(default!, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Картка_власного_документа_видна_чужого_ні_в_режимі_власника_Legacy_обидві()
    {
        _documents.FindAsync(Own, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(Doc(Own, Me));
        _documents.FindAsync(Foreign, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(Doc(Foreign, Other));
        var card = new GetDocumentHandler(_documents, _access, _user);

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(true).Build());
        Assert.NotNull(await card.HandleAsync(Own, Period, default));
        Assert.Null(await card.HandleAsync(Foreign, Period, default));

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(false).Build());
        Assert.NotNull(await card.HandleAsync(Foreign, Period, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task Мої_передачі_у_режимі_власника_очікує_валідації_лише_власний_документ_Legacy_обидва()
    {
        var store = Substitute.For<IEditAssignmentManagementStore>();
        store.ListMineAsync(Me, null, Arg.Any<CancellationToken>()).Returns(
        [
            Mine(Own, owner: Me),
            Mine(Foreign, owner: Other),
        ]);
        var handler = new Ecr.Application.Documents.EditAssignments.ListMyEditAssignmentsHandler(store, _access, _user, _clock);

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(true).Build());
        var owner = await handler.HandleAsync(null, null, default);
        Assert.Equal([Own], owner.AwaitingMyValidation.Select(a => a.DocumentId));

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(false).Build());
        var legacy = await handler.HandleAsync(null, null, default);
        Assert.Equal([Own, Foreign], legacy.AwaitingMyValidation.Select(a => a.DocumentId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task Власна_робота_власника_документа_у_режимі_власника_не_йде_в_чергу_валідації_Legacy_йде()
    {
        // Власник сам виконавець своєї передачі (MyStatus - не null): сам себе він не валідує (RequireReviewer).
        var store = Substitute.For<IEditAssignmentManagementStore>();
        store.ListMineAsync(Me, null, Arg.Any<CancellationToken>()).Returns(
        [
            Mine(Own, owner: Me) with { MyStatus = Domain.Enums.EditAssignmentRecipientStatus.Filled },
        ]);
        var handler = new Ecr.Application.Documents.EditAssignments.ListMyEditAssignmentsHandler(store, _access, _user, _clock);

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(true).Build());
        Assert.Empty((await handler.HandleAsync(null, null, default)).AwaitingMyValidation);

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(false).Build());
        Assert.Equal([Own], (await handler.HandleAsync(null, null, default)).AwaitingMyValidation.Select(a => a.DocumentId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task Прострочена_передача_виконавцеві_в_режимі_власника_видна_з_позначкою_без_кодів_закритого_аркуша()
    {
        // Виконавець без ролі: діючих надань немає (строк минув), межі читання документа закриті.
        MyEditAssignmentRow Row(long id, DateTime? until, EditAssignmentRecipientStatus status, string? sheet = "S1")
            => Mine(Foreign, owner: Other) with
            {
                AssignmentId = id,
                SheetCode = sheet,
                TableCode = sheet is null ? null : "T1",
                DelegatedByUserId = Other,
                IsOwnerOf = false,
                MyStatus = status,
                FilledCount = 0,
                ExpiresAt = until,
            };
        var store = Substitute.For<IEditAssignmentManagementStore>();
        store.ListMineAsync(Me, null, Arg.Any<CancellationToken>()).Returns(
        [
            Row(1, Now, EditAssignmentRecipientStatus.Assigned),
            Row(2, Now.AddDays(-1), EditAssignmentRecipientStatus.Returned, sheet: null),
            Row(3, Now.AddSeconds(1), EditAssignmentRecipientStatus.Assigned),
            Row(4, null, EditAssignmentRecipientStatus.Assigned),
            Row(5, Now.AddDays(-1), EditAssignmentRecipientStatus.Filled),
        ]);
        var handler = new Ecr.Application.Documents.EditAssignments.ListMyEditAssignmentsHandler(store, _access, _user, _clock);

        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }.Build());
        var mine = await handler.HandleAsync("assignee", null, default);
        Assert.Equal([1L, 2L], mine.AssignedToMe.Select(a => a.AssignmentId));
        Assert.All(mine.AssignedToMe, a => Assert.True(a.IsOverdue));
        Assert.Equal(Now, mine.AssignedToMe[0].ExpiresAt);
        Assert.Null(mine.AssignedToMe[0].Slice.SheetCode);
        Assert.Null(mine.AssignedToMe[0].Slice.TableCode);
        Assert.Empty(mine.AwaitingMyValidation);

        // Заборона проєкту сильніша; Legacy — як було (простроченої без доступу немає).
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
                .Deny(ResourceKind.Project, Project).Build());
        Assert.Empty((await handler.HandleAsync("assignee", null, default)).AssignedToMe);
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = Me }.Build());
        Assert.Empty((await handler.HandleAsync("assignee", null, default)).AssignedToMe);
    }

    private static MyEditAssignmentRow Mine(long documentId, int owner)
        => new(
            documentId * 10, documentId, Project, $"D{documentId}", SheetCode: null, TableCode: null, MonthNumber: null,
            PeriodKey: Period, IsExclusive: false, Note: null, DelegatedByUserId: Me, DelegatedByDisplayName: "me",
            Domain.Enums.EditAssignmentValidationStatus.NotValidated, MyStatus: null, MyReturnReason: null,
            MyStatusChangedAt: null, IsOwnerOf: true, RecipientCount: 1, FilledCount: 1, Version: [1])
        {
            DocumentOwnerUserId = owner,
        };

    // ── «Мої задачі»: черга «До погодження» (AC-12) ──────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task Черга_власник_бачить_подане_йому_чужого_ні_і_власник_іде_в_запит()
    {
        var queue = Queue([Candidate(10, Own, Me), Candidate(11, Foreign, Other)]);
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(Author(true).Build());

        var result = await QueueHandler(queue).HandleAsync(null, null, default);

        Assert.Equal([Own], result.Items.Select(i => i.DocumentId));
        await queue.Received(1).ListSubmittedAsync(
            Arg.Is<IReadOnlyCollection<int>>(p => p.Count == 0), Arg.Any<bool>(), Arg.Any<ApprovalQueueCursor?>(), Arg.Any<int>(),
            Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Is<OwnedDocumentsScope>(o => o.UserId == Me && o.ProjectIds.SequenceEqual(new[] { Project })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task Черга_суперкористувач_бачить_усе_погоджувач_за_роллю_нічого()
    {
        var queue = Queue([Candidate(10, Own, Me), Candidate(11, Foreign, Other)]);

        var supervisor = new AccessBuilder { UserId = Me, OwnerScopedProjects = OwnerScoped }
            .Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(supervisor);
        var all = await QueueHandler(queue).HandleAsync(null, null, default);
        Assert.Equal([Own, Foreign], all.Items.Select(i => i.DocumentId));

        // Роль Approver з грантом Approve на проєкт, але не власник і без ApproveAny — у режимі власника нічого (AC-4).
        var approver = new AccessBuilder { UserId = 55, OwnerScopedProjects = OwnerScoped }
            .Grant(ResourceKind.Project, Project, GrantLevel.Approve).Build();
        _user.UserId.Returns(55);
        _access.BuildProfileAsync(55, Arg.Any<CancellationToken>()).Returns(approver);
        var none = await QueueHandler(queue).HandleAsync(null, null, default);
        Assert.Empty(none.Items);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task Черга_Legacy_як_було_погоджувач_за_роллю_бачить_обидва_без_предикату_власника()
    {
        var queue = Queue([Candidate(10, Own, Me), Candidate(11, Foreign, Other)]);
        _access.BuildProfileAsync(Me, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = Me }.Grant(ResourceKind.Project, Project, GrantLevel.Approve).Build());

        var result = await QueueHandler(queue).HandleAsync(null, null, default);

        Assert.Equal([Own, Foreign], result.Items.Select(i => i.DocumentId));
        await queue.DidNotReceive().ListSubmittedAsync(
            Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<bool>(), Arg.Any<ApprovalQueueCursor?>(), Arg.Any<int>(),
            Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<OwnedDocumentsScope>(), Arg.Any<CancellationToken>());
    }

    private ListDocumentsHandler Handler() => new(_documents, _access, _user, _samples);

    private ListMyApprovalQueueHandler QueueHandler(IApprovalQueueStore queue)
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_snapshot);
        return new ListMyApprovalQueueHandler(queue, _access, metadata, _user);
    }

    /// <summary>Сховище черги: поверне кандидатів незалежно від предикату — фільтр обробника є другим рубежем.</summary>
    private IApprovalQueueStore Queue(IReadOnlyList<ApprovalQueueCandidate> rows)
    {
        var queue = Substitute.For<IApprovalQueueStore>();
        queue.ListProjectsAsync(Arg.Any<CancellationToken>()).Returns(
            [new ApprovalQueueProject(Project, "P10", _snapshot.TemplateVersionId, "T1", ProjectStatus.Active, false)]);
        queue.ListActiveRoutesAsync(Arg.Any<CancellationToken>()).Returns(new ApprovalQueueRoutes([], new Dictionary<int, string>()));
        queue.ListSubmittedAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<bool>(), Arg.Any<ApprovalQueueCursor?>(), Arg.Any<int>(),
                Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(rows);
        queue.ListSubmittedAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<bool>(), Arg.Any<ApprovalQueueCursor?>(), Arg.Any<int>(),
                Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<OwnedDocumentsScope>(), Arg.Any<CancellationToken>())
            .Returns(rows);
        queue.ListRecalculatedAfterSubmissionAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<long>());
        return queue;
    }

    private ApprovalQueueCandidate Candidate(long stateId, long documentId, int owner)
        => new(stateId, documentId, Project, $"D{documentId}", _sheet.Id, Period, DateTime.UnixEpoch.AddMinutes(stateId), Other, "x", null)
        {
            DocumentOwnerUserId = owner,
        };

    private DocumentReadScope Scope(AccessProfile profile, long documentId)
        => DocumentReadScope.For(profile, Project, _snapshot, documentId == Own ? Me : Other, documentId);

    private static bool Visible(AccessProfile profile, long documentId)
        => profile.SeesDocument(Project, documentId == Own ? Me : Other, documentId);

    private static DocumentSummary Doc(long id, int owner)
        => new(id, Project, $"D{id}", DateTime.UnixEpoch, 1, new Dictionary<string, string>()) { OwnerUserId = owner };
}

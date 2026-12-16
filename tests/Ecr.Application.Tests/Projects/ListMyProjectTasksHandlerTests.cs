// tests/Ecr.Application.Tests/Projects/ListMyProjectTasksHandlerTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects.MyTasks;
using Ecr.Application.Projects.Rollover;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 6, §9 п.5): «Завдання проєктів» у «Моїх завданнях» — для кожного виду: показано тому, кому
/// треба; зникає, щойно умову виконано; не показано без видимості чи права.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті, 16.12): прибрати <c>u.MyTasks</c> → червоніє «лише з поштою»; панель готовності
/// без <c>Manages</c>/<c>SeesDocumentsOf</c> → червоніють обидва «не керівнику»; ігнорувати кінець вікна → червоніє «вікно ще
/// відкрите». Правило цілі посилання: прибрати <c>Period.Configure</c> з <c>ActsOnLifecycle</c> → червоніють активація й
/// архівація «без права вкладки» (Period.Configure); прибрати права запису року з <c>AssignsYearSource</c> → червоніють
/// «джерело без права…» (Integration.Manage, Calculation.ManageSourceBinding).
/// </remarks>
public sealed class ListMyProjectTasksHandlerTests
{
    private const int UserId = 7;
    private const int OtherUserId = 8;
    private const int DraftId = 21;
    private const int PredecessorId = 20;
    private const int ClosedId = 30;
    private const int StreamProjectId = 40;
    private static readonly DateTime Now = new(2027, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly IMyProjectTasksStore _store = Substitute.For<IMyProjectTasksStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IProjectRolloverRecipientStore _recipients = Substitute.For<IProjectRolloverRecipientStore>();
    private readonly IArchiveReadinessStore _readiness = Substitute.For<IArchiveReadinessStore>();
    private readonly IClock _clock = Substitute.For<IClock>();

    public ListMyProjectTasksHandlerTests()
    {
        _user.UserId.Returns(UserId);
        _clock.UtcNow.Returns(Now);
        _recipients.ListAsync(Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns([]);
        _recipients.OwnerAsync(PredecessorId, Arg.Any<CancellationToken>()).Returns(UserId);
        _recipients.UsersAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(c => [.. c.Arg<IReadOnlyCollection<int>>().Select(id => new ProjectRolloverUserCard(id, $"u{id}", $"U{id}", null, true))]);
        _store.ListMissingYearSourcesAsync(Arg.Any<IReadOnlyDictionary<int, short>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([]);
        _readiness.ReadAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new ArchiveReadinessData([], [], 0, 0));
    }

    // ── «Активувати проєкт РРРР» ──

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Активація_чернетки_показана_отримувачу_з_каналом_Мої_завдання()
    {
        Projects(Draft());
        Manager(DraftId);

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.ActivateProject, item.Kind);
        Assert.Equal(DraftId, item.ProjectId);
        Assert.Equal("P-2027", item.ProjectCode);
        Assert.Equal(2027, item.Year);

        // ⚠ Отримувачі — попередника, як у листів переходу року.
        await _recipients.Received().ListAsync(PredecessorId, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Активація_зникає_коли_проєкт_активовано()
    {
        Projects(Draft() with { Status = ProjectStatus.Active, PeriodEnd = new DateOnly(2027, 12, 31) });
        Manager(DraftId);

        Assert.DoesNotContain(
            (await Handler().HandleAsync(null, null, default)).Items, i => i.Kind == ProjectTaskKind.ActivateProject);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Активація_не_показана_без_видимості_чернетки_і_розвязувач_не_питається()
    {
        Projects(Draft());
        Profile(b => b.Grant(ResourceKind.Project, PredecessorId, GrantLevel.Manage));

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _recipients.DidNotReceiveWithAnyArgs().ListAsync(default, default);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Активація_не_показана_отримувачу_лише_з_поштою_і_не_отримувачу()
    {
        Projects(Draft());
        Manager(DraftId);

        // Перелік проєкту: я — лише пошта, інший — «Мої завдання»; власник-запасний не потрібен.
        _recipients.ListAsync(PredecessorId, Arg.Any<CancellationToken>()).Returns(
            [new ProjectRolloverRecipientEntry(UserId, null, Email: true, MyTasks: false),
             new ProjectRolloverRecipientEntry(OtherUserId, null, Email: false, MyTasks: true)]);

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Активація_заборонений_проєкт_не_показаний()
    {
        Projects(Draft());
        Profile(b => Lifecycle(b, DraftId).Deny(ResourceKind.Project, DraftId));

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    // ── «Подати/погодити аркуші для архівації» ──

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Архівація_керівнику_з_лічильниками_без_знятих_і_фінальних()
    {
        Projects(Closed());
        Manager(ClosedId);
        _readiness.ReadAsync(ClosedId, Now, Arg.Any<CancellationToken>()).Returns(new ArchiveReadinessData(
            [
                Sheet(1, 202601, SheetPeriodStatus.NotSubmittedStatus),
                Sheet(2, 202602, SheetPeriodStatus.RejectedStatus),
                Sheet(3, 202603, SheetPeriodStatus.SubmittedStatus),
                Sheet(4, 202604, SheetPeriodStatus.NotSubmittedStatus) with { Waived = true },
                Sheet(5, 202605, SheetPeriodStatus.NotSubmittedStatus) with { NoWorkflow = true },

                // ✎ 16.12: ніколи не поданий не рахується (рішення власника — блокують лише подані колись).
                Sheet(6, 202606, SheetPeriodStatus.NotSubmittedStatus) with { EverSubmitted = false },
            ],
            [], 0, 0));

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.ArchiveSheets, item.Kind);
        Assert.Equal(ClosedId, item.ProjectId);
        Assert.Equal(2026, item.Year);
        Assert.Equal(2, item.NotSubmitted);
        Assert.Equal(1, item.SubmittedNotApproved);
        _readiness.Received().DiscardChanges();
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Архівація_зникає_коли_все_погоджено_або_знято()
    {
        Projects(Closed());
        Manager(ClosedId);
        _readiness.ReadAsync(ClosedId, Now, Arg.Any<CancellationToken>()).Returns(new ArchiveReadinessData(
            [Sheet(4, 202604, SheetPeriodStatus.NotSubmittedStatus) with { Waived = true }], [], 1, 0));

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Архівація_вікно_ще_відкрите_не_завдання_і_факти_не_читаються()
    {
        // Рік скінчився, але власне зміщення 60 днів тримає вікно відкритим до кінця лютого.
        Projects(Closed() with { WindowOffsetDays = 60 });
        Manager(ClosedId);

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _readiness.DidNotReceiveWithAnyArgs().ReadAsync(default, default, default);
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(GrantLevel.Approve, true)]
    [InlineData(GrantLevel.Manage, false)]
    public async Task Архівація_не_керівнику_не_показана(GrantLevel level, bool withPermission)
    {
        Projects(Closed());
        Profile(b =>
        {
            b.Grant(ResourceKind.Project, ClosedId, level)
                .Permission(ListMyProjectTasksHandler.ProjectRoutePermission)
                .Permission(ListMyProjectTasksHandler.DocumentViewPermission);
            if (withPermission)
            {
                b.Permission(ListMyProjectTasksHandler.ManagePermission);
            }
        });

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _readiness.DidNotReceiveWithAnyArgs().ReadAsync(default, default, default);
    }

    // ── «Призначити джерело на рік» ──

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Джерело_на_рік_керівнику_з_єдиним_потоком()
    {
        Projects(Stream());
        SourceAdmin(StreamProjectId);
        _store.ListMissingYearSourcesAsync(
                Arg.Is<IReadOnlyDictionary<int, short>>(d => d.Count == 1 && d[StreamProjectId] == 2027),
                ListMyProjectTasksHandler.MaxSourceRows, Arg.Any<CancellationToken>())
            .Returns([new MyTaskMissingSource(StreamProjectId, 501, "FLR-1")]);

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.AssignYearSource, item.Kind);
        Assert.Equal(1, item.Streams);
        Assert.Equal(501, item.CalcSubjectId);
        Assert.Equal("FLR-1", item.CalcSubjectCode);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Джерело_кілька_потоків_без_посилання_на_один()
    {
        Projects(Stream());
        SourceAdmin(StreamProjectId);
        _store.ListMissingYearSourcesAsync(Arg.Any<IReadOnlyDictionary<int, short>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new MyTaskMissingSource(StreamProjectId, 501, "FLR-1"), new MyTaskMissingSource(StreamProjectId, 502, "FLR-2")]);

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(2, item.Streams);
        Assert.Null(item.CalcSubjectId);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Джерело_зникає_коли_запис_року_є()
    {
        Projects(Stream());
        SourceAdmin(StreamProjectId);

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Джерело_керівнику_проєкту_без_прав_потоків_не_показане_сховище_не_питається()
    {
        // ⛔ Керівник проєкту з усіма правами вкладок, але без прав запису року — призначити джерело не зможе.
        Projects(Stream());
        Manager(StreamProjectId);

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _store.DidNotReceiveWithAnyArgs().ListMissingYearSourcesAsync(default!, default, default);
    }

    // ── Ціль посилання відкривається (правило: без 403 на сторінці завдання) ──

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("Period.Configure")]
    [InlineData("Document.View")]
    [InlineData("Project.Manage")]
    public async Task Активація_без_права_вкладки_Lifecycle_не_показана(string missing)
    {
        Projects(Draft());
        Profile(b => Lifecycle(b, DraftId, missing));

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _recipients.DidNotReceiveWithAnyArgs().ListAsync(default, default);
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("Period.Configure")]
    [InlineData("Document.View")]
    public async Task Архівація_без_права_вкладки_Lifecycle_не_показана(string missing)
    {
        Projects(Closed());
        Profile(b => Lifecycle(b, ClosedId, missing));
        _readiness.ReadAsync(ClosedId, Now, Arg.Any<CancellationToken>()).Returns(new ArchiveReadinessData(
            [Sheet(1, 202601, SheetPeriodStatus.SubmittedStatus)], [], 0, 0));

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _readiness.DidNotReceiveWithAnyArgs().ReadAsync(default, default, default);
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("Calculation.View")]
    [InlineData("Integration.Manage")]
    [InlineData("Calculation.ManageSourceBinding")]
    public async Task Джерело_без_права_сторінки_чи_запису_року_не_показане(string missing)
    {
        Projects(Stream());
        Profile(b => SourceAdmin(b, StreamProjectId, missing));
        _store.ListMissingYearSourcesAsync(Arg.Any<IReadOnlyDictionary<int, short>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new MyTaskMissingSource(StreamProjectId, 501, "FLR-1")]);

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Джерело_заборонений_проєкт_не_показаний()
    {
        Projects(Stream());
        Profile(b => SourceAdmin(b, StreamProjectId).Deny(ResourceKind.Project, StreamProjectId));
        _store.ListMissingYearSourcesAsync(Arg.Any<IReadOnlyDictionary<int, short>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new MyTaskMissingSource(StreamProjectId, 501, "FLR-1")]);

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    // ── Загальне ──

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Симуляція_порожня_без_звернень_до_сховища()
    {
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = UserId }.Grant(ResourceKind.Project, DraftId, GrantLevel.Manage)
                .Build(simulation: true, simulatedFor: OtherUserId));

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _store.DidNotReceiveWithAnyArgs().ListProjectsAsync(default, default);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Сторінки_за_курсором_вид_за_видом()
    {
        Projects(Draft(), Closed(), Stream());
        Profile(b => SourceAdmin(Lifecycle(Lifecycle(b, DraftId), ClosedId), StreamProjectId));
        _readiness.ReadAsync(ClosedId, Now, Arg.Any<CancellationToken>()).Returns(new ArchiveReadinessData(
            [Sheet(1, 202601, SheetPeriodStatus.SubmittedStatus)], [], 0, 0));
        _store.ListMissingYearSourcesAsync(Arg.Any<IReadOnlyDictionary<int, short>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new MyTaskMissingSource(StreamProjectId, 501, "FLR-1")]);

        var first = await Handler().HandleAsync(2, null, default);
        Assert.Equal([ProjectTaskKind.ActivateProject, ProjectTaskKind.ArchiveSheets], first.Items.Select(i => i.Kind));
        Assert.NotNull(first.NextCursor);

        var second = await Handler().HandleAsync(2, first.NextCursor, default);
        Assert.Equal([ProjectTaskKind.AssignYearSource], second.Items.Select(i => i.Kind));
        Assert.Null(second.NextCursor);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Зіпсований_курсор_422()
    {
        Profile(_ => { });

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(null, "9.1", default));
        Assert.Equal("err.ECR-REQ-0422.projectTasksCursorInvalid", error.Details!["messageKey"]);
    }

    private ListMyProjectTasksHandler Handler()
        => new(_store, _access, _user, new ProjectRolloverRecipientResolver(_recipients), _readiness, _clock);

    private void Profile(Action<AccessBuilder> setup)
    {
        var builder = new AccessBuilder { UserId = UserId };
        setup(builder);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }

    /// <summary>Керівник проєкту з правами вкладки «Lifecycle» (маршрут, перелік і календар, кнопки).</summary>
    private void Manager(int projectId) => Profile(b => Lifecycle(b, projectId));

    /// <summary>Адміністратор потоків: сторінка «Зовнішні розрахунки», обидва права запису року, видимий проєкт.</summary>
    private void SourceAdmin(int projectId) => Profile(b => SourceAdmin(b, projectId));

    private static AccessBuilder Lifecycle(AccessBuilder b, int projectId, string? skip = null)
    {
        b.Grant(ResourceKind.Project, projectId, GrantLevel.Manage);
        return Grant(b, skip, ListMyProjectTasksHandler.ManagePermission, ListMyProjectTasksHandler.ProjectRoutePermission,
            ListMyProjectTasksHandler.DocumentViewPermission);
    }

    private static AccessBuilder SourceAdmin(AccessBuilder b, int projectId, string? skip = null)
    {
        b.Grant(ResourceKind.Project, projectId, GrantLevel.Read);
        return Grant(b, skip, [ListMyProjectTasksHandler.CalculationViewPermission,
            .. ListMyProjectTasksHandler.SourceYearWritePermissions]);
    }

    private static AccessBuilder Grant(AccessBuilder b, string? skip, params string[] permissions)
    {
        foreach (var permission in permissions.Where(p => p != skip))
        {
            b.Permission(permission);
        }

        return b;
    }

    private void Projects(params MyTaskProject[] projects)
        => _store.ListProjectsAsync(ListMyProjectTasksHandler.MaxProjects, Arg.Any<CancellationToken>()).Returns(projects);

    private static MyTaskProject Draft()
        => new(DraftId, "P-2027", ProjectStatus.Draft, new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), 0, "Asia/Almaty", PredecessorId);

    private static MyTaskProject Closed()
        => new(ClosedId, "Q-2026", ProjectStatus.Active, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 0, "Asia/Almaty", null);

    private static MyTaskProject Stream()
        => new(StreamProjectId, "S-2027", ProjectStatus.Active, new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), 0, "Asia/Almaty", null);

    private static SheetPeriodStatus Sheet(long id, int periodKey, int status)
        => new(id, $"DOC-{id}", id, "S1", new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet" }), 1, periodKey, status, false, false,
            EverSubmitted: true);
}

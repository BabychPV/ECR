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
/// «джерело без права…» (Integration.Manage, Calculation.ManageSourceBinding). ✎ §7.7 «без наступника»: прибрати
/// <c>IsNewYearDue</c> → червоніє «ще не настав»; прибрати перевірку наступника → червоніє «наступник є»; прибрати
/// <c>covered</c> → червоніє «не двічі»; прибрати ворота прав → червоніє «без права… сховище не питається».
/// </remarks>
public sealed class ListMyProjectTasksHandlerTests
{
    private const int UserId = 7;
    private const int OtherUserId = 8;
    private const int DraftId = 21;
    private const int PredecessorId = 20;
    private const int ClosedId = 30;
    private const int StreamProjectId = 40;
    private const int LastSourceId = 50;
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
        _store.ListLastYearSourcesAsync(Arg.Any<short>(), Arg.Any<short>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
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

    /// <summary>The recipients of twenty drafts are read, several queries each; with one more the answer says of how many.</summary>
    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    [Trait("Requirement", "project-window")]
    public async Task The_drafts_not_checked_are_named_by_number(int count, bool cut)
    {
        var drafts = Enumerable.Range(0, count).Select(i => Draft() with { Id = 400 + i, Code = $"D-{i}" }).ToArray();
        Projects(drafts);
        Profile(b =>
        {
            foreach (var draft in drafts)
            {
                Lifecycle(b, draft.Id);
            }
        });

        var answer = await Handler().HandleAsync(null, null, default);

        Assert.Equal(20, answer.Items.Count(i => i.Kind == ProjectTaskKind.ActivateProject));
        Assert.Equal(cut ? new Ecr.Application.Common.ListPart(20, 21) : null, answer.ActivationPart);
    }

    /// <summary>The readiness of ten ended projects is read; with one more the answer says of how many.</summary>
    [Theory]
    [InlineData(ListMyProjectTasksHandler.MaxArchiveChecks, false)]
    [InlineData(ListMyProjectTasksHandler.MaxArchiveChecks + 1, true)]
    [Trait("Requirement", "project-window")]
    public async Task The_ended_projects_not_checked_are_named_by_number(int ended, bool cut)
    {
        var projects = Enumerable.Range(0, ended).Select(i => Closed() with { Id = 300 + i, Code = $"E-{i}" }).ToArray();
        Projects(projects);
        Profile(b =>
        {
            foreach (var project in projects)
            {
                Lifecycle(b, project.Id);
            }
        });

        var answer = await Handler().HandleAsync(null, null, default);

        Assert.Equal(cut ? new Ecr.Application.Common.ListPart(ended - 1, ended) : null, answer.ArchivePart);
        await _readiness.Received(ListMyProjectTasksHandler.MaxArchiveChecks)
            .ReadAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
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
                Sheet(1, 202601, SheetPeriodStatus.DraftStatus),
                Sheet(2, 202602, SheetPeriodStatus.RejectedStatus),
                Sheet(3, 202603, SheetPeriodStatus.SubmittedStatus),
                Sheet(4, 202604, SheetPeriodStatus.DraftStatus) with { Waived = true },
                Sheet(5, 202605, SheetPeriodStatus.DraftStatus) with { NoWorkflow = true },

                // ✎ 16.12: ніколи не поданий не рахується (рішення власника — блокують лише подані колись).
                Sheet(6, 202606, SheetPeriodStatus.DraftStatus) with { EverSubmitted = false },
            ],
            [], 0, 0));

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.ArchiveSheets, item.Kind);
        Assert.Equal(ClosedId, item.ProjectId);
        Assert.Equal(2026, item.Year);
        Assert.Equal(2, item.Returned);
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
            [Sheet(4, 202604, SheetPeriodStatus.DraftStatus) with { Waived = true }], [], 1, 0));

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
                int.MaxValue, Arg.Any<CancellationToken>())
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

    // ── «Проєкт-джерело без наступника» (§7.7) ──

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_показано_коли_новий_рік_почався()
    {
        Projects();
        SourceAdmin(LastSourceId);
        LastYears(LastYear());

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.SourceProjectNoSuccessor, item.Kind);
        Assert.Equal(LastSourceId, item.ProjectId);
        Assert.Equal("S-2026", item.ProjectCode);
        Assert.Equal(2027, item.Year);
        Assert.Equal(1, item.Streams);
        Assert.Equal(501, item.CalcSubjectId);
        Assert.Equal("FLR-1", item.CalcSubjectCode);

        // ⚠ Останній рік — минулий чи поточний; одна межа рядків.
        await _store.Received(1).ListLastYearSourcesAsync(2026, 2027, int.MaxValue, Arg.Any<CancellationToken>());

        // Курсор після цього виду розбирається (вид 4).
        Assert.Empty((await Handler().HandleAsync(null, $"4.{LastSourceId}", default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_кілька_потоків_один_рядок_на_проєкт_джерело()
    {
        Projects();
        SourceAdmin(LastSourceId);
        LastYears(LastYear(), LastYear() with { CalcSubjectId = 502, CalcSubjectCode = "FLR-2" });

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(2, item.Streams);
        Assert.Null(item.CalcSubjectId);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_ще_не_настав_до_переходу_року_і_початку_року()
    {
        // Останній рік — поточний (2027): рядка переходу немає, 2028 ще не почався — наступник ще може з'явитися сам.
        Projects();
        SourceAdmin(LastSourceId);
        LastYears(LastYear() with { Year = 2027, SourcePeriodEnd = new DateOnly(2027, 12, 31) });

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_показано_після_переходу_року_ще_до_нового_року()
    {
        // Перехід року відбувся без наступника (чернетку видалено, проєкт вручну, збій) — є рядок doc.ProjectRollover.
        Projects();
        SourceAdmin(LastSourceId);
        LastYears(LastYear() with { Year = 2027, SourcePeriodEnd = new DateOnly(2027, 12, 31), RolloverRecorded = true });

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.SourceProjectNoSuccessor, item.Kind);
        Assert.Equal(2028, item.Year);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_межа_нового_року_в_поясі_майданчика()
    {
        // 31.12.2026 20:00 UTC: в Алмати (UTC+5) уже 01.01.2027, у UTC — ще ні.
        _clock.UtcNow.Returns(new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc));
        Projects();
        SourceAdmin(LastSourceId);
        LastYears(LastYear());

        Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        LastYears(LastYear() with { SourceTimeZoneId = "UTC" });
        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_зникає_коли_запис_нового_року_є()
    {
        // Запис на 2027 додано: останній рік став 2027, а 2028 ще не настав.
        Projects();
        SourceAdmin(LastSourceId);
        LastYears(LastYear() with { Year = 2027 });

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Наступник_є_потік_іде_в_призначити_джерело_на_наступника()
    {
        // Наступник (S-2027) є, а запису 2027 немає й потік до нього не прив'язаний.
        Projects(Stream());
        Profile(b => SourceAdmin(SourceAdmin(b, StreamProjectId), LastSourceId));
        LastYears(LastYear() with { SuccessorProjectId = StreamProjectId });

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.AssignYearSource, item.Kind);
        Assert.Equal(StreamProjectId, item.ProjectId);
        Assert.Equal(2027, item.Year);
        Assert.Equal(501, item.CalcSubjectId);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Наступник_є_але_невидимий_завдання_немає()
    {
        Projects(Stream());
        SourceAdmin(LastSourceId);
        LastYears(LastYear() with { SuccessorProjectId = StreamProjectId });

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_не_двічі_якщо_потік_уже_в_призначити_джерело()
    {
        Projects(Stream());
        Profile(b => SourceAdmin(SourceAdmin(b, StreamProjectId), LastSourceId));
        _store.ListMissingYearSourcesAsync(Arg.Any<IReadOnlyDictionary<int, short>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new MyTaskMissingSource(StreamProjectId, 501, "FLR-1")]);
        LastYears(LastYear());

        var item = Assert.Single((await Handler().HandleAsync(null, null, default)).Items);

        Assert.Equal(ProjectTaskKind.AssignYearSource, item.Kind);
        Assert.Equal(1, item.Streams);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_багаторічний_проєкт_джерело_покриває_новий_рік()
    {
        Projects();
        SourceAdmin(LastSourceId);
        LastYears(LastYear() with { SourcePeriodEnd = new DateOnly(2027, 12, 31) });

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData("Calculation.View")]
    [InlineData("Integration.Manage")]
    [InlineData("Calculation.ManageSourceBinding")]
    public async Task Без_наступника_без_права_сторінки_чи_запису_року_не_показане_сховище_не_питається(string missing)
    {
        Projects();
        Profile(b => SourceAdmin(b, LastSourceId, missing));
        LastYears(LastYear());

        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);
        await _store.DidNotReceiveWithAnyArgs().ListLastYearSourcesAsync(default, default, default, default);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_наступника_невидимий_чи_заборонений_проєкт_джерело_не_показаний()
    {
        Projects();
        Profile(b => SourceAdmin(b, StreamProjectId));
        LastYears(LastYear());
        Assert.Empty((await Handler().HandleAsync(null, null, default)).Items);

        Profile(b => SourceAdmin(b, LastSourceId).Deny(ResourceKind.Project, LastSourceId));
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

    private void LastYears(params MyTaskLastYearSource[] rows)
        => _store.ListLastYearSourcesAsync(Arg.Any<short>(), Arg.Any<short>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(rows);

    /// <summary>Потік FLR-1: останній рік із джерелом — 2026 (проєкт S-2026, наступника немає, переходу року не було).</summary>
    private static MyTaskLastYearSource LastYear()
        => new(501, "FLR-1", 2026, LastSourceId, "S-2026", new DateOnly(2026, 12, 31), "Asia/Almaty", false, null);

    private void Projects(params MyTaskProject[] projects)
        => _store.ListProjectsAsync(int.MaxValue, Arg.Any<CancellationToken>()).Returns(projects);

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

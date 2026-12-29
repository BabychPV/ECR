using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (план 12.12, етап 7, §10.1–10.2): оцінювач готовності року, ручна й автоматична позначка
/// «заархівовано», дія «не подається».
/// </summary>
public sealed class ArchiveReadinessTests
{
    private static readonly DateTime Feb2026 = new(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Після вікна 2026 року (кінець року + 45 днів типового зміщення).</summary>
    private static readonly DateTime June2027 = new(2027, 6, 1, 9, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowEnd = new(2027, 2, 15, 0, 0, 0, DateTimeKind.Utc);

    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IArchiveReadinessStore _store = Substitute.For<IArchiveReadinessStore>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IProjectWindowStore _settings = Substitute.For<IProjectWindowStore>();
    private readonly IArchiveReadinessNotifier _notifier = Substitute.For<IArchiveReadinessNotifier>();

    public ArchiveReadinessTests()
    {
        _clock.UtcNow.Returns(Feb2026);
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Project.Manage")
                .Grant(ResourceKind.Project, 10, GrantLevel.Manage)
                .Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        ReadableSheets.Arrange(_access, 10);
        _store.ReadAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(Data());
        _store.FindTargetAsync(Arg.Any<long>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(call => new SheetWaiverTarget(call.ArgAt<long>(0), 10, "DOC-1", true, "F1"));
    }

    // ───────────────────────── оцінювач ─────────────────────────

    /// <remarks>✎ 16.12: типово аркуш колись подавали (<paramref name="everSubmitted"/>): стан 0 — повернутий у чернетку.</remarks>
    private static SheetPeriodStatus Sheet(
        int status, bool waived = false, bool noWorkflow = false, long documentId = 1, long sheetId = 100, int periodKey = 202601,
        bool everSubmitted = true)
        => new(
            documentId, $"DOC-{documentId}", sheetId, "F1", new LocalizedText(new Dictionary<string, string> { ["en"] = "Pumps", ["ru"] = "Насосы" }),
            1, periodKey, status, noWorkflow, waived, everSubmitted);

    private static ArchiveReadinessData Data(
        IReadOnlyList<SheetPeriodStatus>? sheets = null, IReadOnlyList<int>? reopens = null, int recalcs = 0, int syncs = 0)
        => new(sheets ?? [], reopens ?? [], recalcs, syncs);

    private static ArchiveReadiness Evaluate(
        ArchiveReadinessData data, DateTime? now = null, IReadOnlyList<int>? open = null)
        => ArchiveReadinessRule.Evaluate(new ArchiveReadinessFacts(now ?? June2027, WindowEnd, open ?? [], data));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    public void Вікно_закрите_і_все_погоджене_чи_зняте_рік_готовий()
    {
        var readiness = Evaluate(Data([Sheet(SheetPeriodStatus.DraftStatus, waived: true), Sheet(3, waived: true, sheetId: 101)]));

        Assert.True(readiness.IsReady);
        Assert.Empty(readiness.Blockers(ArchiveMode.Automatic));
        Assert.Empty(readiness.Blockers(ArchiveMode.Manual));
        Assert.Equal(2, readiness.WaivedSheets);
    }

    /// <remarks>
    /// ⛔ МУТАЦІЙНИЙ ДОКАЗ (виконано 14.12): у <c>ArchiveReadinessRule.Evaluate</c> прибрати умову <c>!s.Waived</c> з
    /// переліку не поданих — червоний перший рядок теорії (знятий аркуш блокує).
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    [InlineData("waived-draft", true)]
    [InlineData("draft", false)]
    [InlineData("never-submitted", true)]
    [InlineData("waived-never-submitted", true)]
    [InlineData("rejected-without-flag", false)]
    [InlineData("rejected", false)]
    [InlineData("waived-rejected", true)]
    [InlineData("submitted", false)]
    [InlineData("waived-submitted", false)]
    [InlineData("no-workflow", true)]
    public void Кожна_гілка_стану_аркуша(string kind, bool ready)
    {
        var sheet = kind switch
        {
            "waived-draft" => Sheet(0, waived: true),
            "draft" => Sheet(0),
            "never-submitted" => Sheet(0, everSubmitted: false),
            "waived-never-submitted" => Sheet(0, waived: true, everSubmitted: false),
            // ⚠ Відхилений без позначки сховища (дані до позначки) — все одно поданий колись.
            "rejected-without-flag" => Sheet(3, everSubmitted: false),
            "rejected" => Sheet(3),
            "waived-rejected" => Sheet(3, waived: true),
            "submitted" => Sheet(1),
            // ⚠ Сховище позначку для поданого не ставить; навіть якщо стоїть — поданий лишається поданим.
            "waived-submitted" => Sheet(1, waived: true),
            "no-workflow" => Sheet(2, noWorkflow: true),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        var readiness = Evaluate(Data([sheet]));

        Assert.Equal(ready, readiness.IsReady);
        Assert.Equal(kind is "submitted" or "waived-submitted", readiness.SubmittedNotApproved.Count == 1);
        Assert.Equal(kind is "draft" or "rejected" or "rejected-without-flag", readiness.Returned.Count == 1);
    }

    /// <summary>
    /// ✎ Рішення власника 16.12: готовність = усі ПОДАНІ аркуші погоджені. Ніколи не поданий не блокує ні автоматичну, ні
    /// ручну позначку й не потрапляє в переліки; повернутий у чернетку блокує, знімається; відхилений знімається; поданий
    /// і не погоджений блокує обидві.
    /// </summary>
    /// <remarks>
    /// Мутації (написано, локально не прогнано — ПК зайнятий): у <c>Evaluate</c> замінити <c>s.IsReturned</c> на
    /// <c>s.IsDraftOrRejected</c> → червоніє перший рядок; <c>WasSubmitted</c> без <c>EverSubmitted</c> → червоніє другий.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    public void Блокують_лише_подані_колись_аркуші()
    {
        var never = Evaluate(Data([Sheet(0, everSubmitted: false), Sheet(0, everSubmitted: false, documentId: 2)]));
        Assert.True(never.IsReady);
        Assert.Empty(never.Returned);
        Assert.Empty(never.Blockers(ArchiveMode.Manual));

        var returned = Evaluate(Data([Sheet(0, everSubmitted: true), Sheet(0, everSubmitted: false, documentId: 2)]));
        Assert.Equal([ArchiveBlocker.Returned], returned.Blockers(ArchiveMode.Automatic));
        Assert.Equal([1L], returned.Returned.Select(s => s.DocumentId));
        Assert.True(Evaluate(Data([Sheet(0, waived: true)])).IsReady);

        Assert.True(Evaluate(Data([Sheet(3, waived: true)])).IsReady);

        var submitted = Evaluate(Data([Sheet(1, everSubmitted: true)]));
        Assert.Equal([ArchiveBlocker.SubmittedNotApproved], submitted.Blockers(ArchiveMode.Automatic));
        Assert.Equal([ArchiveBlocker.SubmittedNotApproved], submitted.Blockers(ArchiveMode.Manual));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    public void Кожна_перешкода_окремо_і_що_з_неї_бачить_кнопка()
    {
        // Вікно відкрите (рівно на межі — вже закрите).
        Assert.Equal([ArchiveBlocker.WindowOpen], Evaluate(Data(), now: WindowEnd.AddTicks(-1)).Blockers(ArchiveMode.Automatic));
        Assert.Empty(Evaluate(Data(), now: WindowEnd).Blockers(ArchiveMode.Automatic));
        Assert.Empty(Evaluate(Data(), now: WindowEnd.AddTicks(-1)).Blockers(ArchiveMode.Manual));

        Assert.Equal([ArchiveBlocker.OpenPeriods], Evaluate(Data(), open: [202612]).Blockers(ArchiveMode.Automatic));
        Assert.Equal([ArchiveBlocker.OpenPeriods], Evaluate(Data(), open: [202612]).Blockers(ArchiveMode.Manual));

        Assert.Equal([ArchiveBlocker.DocumentReopens], Evaluate(Data(reopens: [202603])).Blockers(ArchiveMode.Automatic));
        Assert.Equal([ArchiveBlocker.DocumentReopens], Evaluate(Data(reopens: [202603])).Blockers(ArchiveMode.Manual));

        Assert.Equal([ArchiveBlocker.Returned], Evaluate(Data([Sheet(0)])).Blockers(ArchiveMode.Automatic));
        Assert.Empty(Evaluate(Data([Sheet(0)])).Blockers(ArchiveMode.Manual));

        Assert.Equal([ArchiveBlocker.SubmittedNotApproved], Evaluate(Data([Sheet(1)])).Blockers(ArchiveMode.Automatic));
        Assert.Equal([ArchiveBlocker.SubmittedNotApproved], Evaluate(Data([Sheet(1)])).Blockers(ArchiveMode.Manual));

        Assert.Equal([ArchiveBlocker.Recalculations], Evaluate(Data(recalcs: 1)).Blockers(ArchiveMode.Automatic));
        Assert.Empty(Evaluate(Data(recalcs: 1)).Blockers(ArchiveMode.Manual));

        Assert.Equal([ArchiveBlocker.StreamSyncs], Evaluate(Data(syncs: 2)).Blockers(ArchiveMode.Automatic));
        Assert.Empty(Evaluate(Data(syncs: 2)).Blockers(ArchiveMode.Manual));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Перелік_впорядкований_за_періодом_і_документом_без_повторів_ключів()
    {
        var readiness = Evaluate(
            Data([Sheet(0, documentId: 2, periodKey: 202602), Sheet(0, documentId: 1, periodKey: 202602), Sheet(0, periodKey: 202601)],
                reopens: [202605, 202603, 202605]),
            open: [202612, 202611, 202612]);

        Assert.Equal([202601, 202602, 202602], readiness.Returned.Select(s => s.PeriodKey));
        Assert.Equal(["DOC-1", "DOC-1", "DOC-2"], readiness.Returned.Select(s => s.DocumentName));
        Assert.Equal([202603, 202605], readiness.DocumentReopenPeriodKeys);
        Assert.Equal([202611, 202612], readiness.OpenPeriodKeys);
    }

    // ───────────────────────── позначка ─────────────────────────

    private Project ArrangeClosed()
    {
        var project = ProjectBuilder.Project(timeZoneId: "UTC");
        ProjectBuilder.Attach(
            project, Ecr.Domain.Services.PeriodCalendar.Build(project, ProjectBuilder.Policy(), TimeZoneInfo.Utc, []));
        project.Activate(Feb2026);
        foreach (var period in project.Periods)
        {
            period.TransitionTo(PeriodState.Open, Feb2026);
            period.TransitionTo(PeriodState.Grace, Feb2026);
            period.TransitionTo(PeriodState.Closed, Feb2026);
        }

        _periods.FindProjectAsync(project.Id, Arg.Any<CancellationToken>()).Returns(project);
        _periods.GetPeriodStatesAsync(project.Id, null, Arg.Any<CancellationToken>())
            .Returns(project.Periods.Select(p => new PeriodStateRef(p.PeriodKeyValue, p.State)).ToList());
        return project;
    }

    private ArchiveProjectHandler Manual()
        => new(_periods, _access, _user, _uow, _clock, readiness: _store, audit: _audit);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    public async Task Кнопка_відмовляє_за_поданих_непогоджених_з_переліком()
    {
        var project = ArrangeClosed();
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(Data([Sheet(1, documentId: 7, periodKey: 202603), Sheet(0, documentId: 8)]));

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Manual().HandleAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.archiveSubmittedNotApproved", error.Details!["messageKey"]);
        Assert.Equal("1", error.Details["count"]);
        Assert.Equal("DOC-7 / F1 (202603)", error.Details["sheets"]);
        var sheets = Assert.IsType<LocalizedText>(error.Details["sheetNames"]);
        Assert.Equal("DOC-7 / Pumps (202603)", sheets.Get("en"));
        Assert.Equal("DOC-7 / Насосы (202603)", sheets.Get("ru"));
        Assert.Equal(ProjectStatus.Active, project.Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1, §10.6 п. 5")]
    public async Task Не_подані_кнопку_не_блокують_а_позначка_пишеться_в_журнал()
    {
        var project = ArrangeClosed();
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(Data([Sheet(0), Sheet(3, waived: true, sheetId: 101)]));

        await Manual().HandleAsync(project.Id, CancellationToken.None);

        Assert.Equal(ProjectStatus.Archived, project.Status);
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.EntityType == "Project" && r.EntityId == project.Id && r.Operation == "Archive"
                && r.ChangedByUserId == 9 && r.ChangeReason!.Contains("audit.reason.projectArchived")
                && r.NewJson!.Contains("\"mode\":\"Manual\"") && r.NewJson.Contains("\"waivedSheets\":1")),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// §10.7: місяць повторно відкрито між читанням проєкту й замком рядків періодів — позначка відмовляє, а не архівує
    /// проєкт із відкритим місяцем.
    /// </summary>
    /// <remarks>
    /// Підміна сховища віддає під замком свіжий стан <c>Grace</c> (повторне відкриття, закомічене конкурентом), тоді як
    /// агрегат прочитано з <c>Closed</c>. Мутація: прибрати звірку свіжих станів у <c>ProjectArchiving.ArchiveAsync</c> —
    /// проєкт стає <c>Archived</c>, червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.7")]
    public async Task Гонка_з_повторним_відкриттям_місяця_позначка_відмовляє()
    {
        var project = ArrangeClosed();
        var reopened = project.Periods[2].PeriodKeyValue;
        var lockCalls = 0;
        _periods.LockAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lockCalls++;
            return Task.FromResult<Period?>(null);
        });
        _periods.GetPeriodStatesAsync(project.Id, null, Arg.Any<CancellationToken>())
            .Returns(_ => project.Periods
                .Select(p => new PeriodStateRef(p.PeriodKeyValue, p.PeriodKeyValue == reopened ? PeriodState.Grace : PeriodState.Closed))
                .ToList());

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Manual().HandleAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.archivePeriodsChanged", error.Details!["messageKey"]);
        Assert.Equal([reopened], (IEnumerable<int>)error.Details["periodKeys"]!);
        Assert.Equal(ProjectStatus.Active, project.Status);
        Assert.Equal(project.Periods.Count, lockCalls);
    }

    // ───────────────────────── автоматична позначка ─────────────────────────

    private ProjectAutoArchiveRunner Runner()
        => new(_periods, _store, _settings, _uow, _clock, audit: _audit, notifier: _notifier);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    public async Task Автопозначка_вимкнена_лише_явним_0_і_тоді_нічого_не_читає()
    {
        _settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("0");

        var summary = await Runner().RunAsync(CancellationToken.None);

        Assert.False(summary.Enabled);
        await _store.DidNotReceive().ListAutoArchiveCandidatesAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());

        // ✎ Рішення власника 15.12: рядка немає — увімкнено; вимикає лише «0»/«false».
        Assert.True(ProjectAutoArchiveRunner.ParseEnabled(null));
        Assert.True(ProjectAutoArchiveRunner.ParseEnabled("yes"));
        Assert.True(ProjectAutoArchiveRunner.ParseEnabled(" 1 "));
        Assert.False(ProjectAutoArchiveRunner.ParseEnabled(" 0 "));
        Assert.False(ProjectAutoArchiveRunner.ParseEnabled("false"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    public async Task Автопозначка_типово_увімкнена_рядка_немає_прогін_шукає_кандидатів()
    {
        _settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns((string?)null);
        _store.ListAutoArchiveCandidatesAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([]);

        var summary = await Runner().RunAsync(CancellationToken.None);

        Assert.True(summary.Enabled);
        await _store.Received(1).ListAutoArchiveCandidatesAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1")]
    public async Task Автопозначка_готового_року_від_системи_і_повідомлення_про_неготовий()
    {
        var project = ArrangeClosed();
        _clock.UtcNow.Returns(June2027);
        _settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("1");
        _store.ListAutoArchiveCandidatesAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([project.Id]);

        // Спершу не готовий: аркуш не подано.
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Data([Sheet(0)]));
        var first = await Runner().RunAsync(CancellationToken.None);

        Assert.Empty(first.Archived);
        Assert.Equal([ArchiveBlocker.Returned], Assert.Single(first.NotReady).Blockers);
        Assert.Equal(ProjectStatus.Active, project.Status);
        await _notifier.Received(1).NotReadyAsync(project.Id, project.Code, Arg.Any<ArchiveReadiness>(), Arg.Any<CancellationToken>());

        // Знято з очікування — рік готовий: позначка від системи (0), той самий журнал.
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Data([Sheet(0, waived: true)]));
        var second = await Runner().RunAsync(CancellationToken.None);

        Assert.Equal(project.Id, Assert.Single(second.Archived).ProjectId);
        Assert.Equal(ProjectStatus.Archived, project.Status);
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.Operation == "Archive" && r.ChangedByUserId == 0 && r.ChangeReason!.Contains("audit.reason.projectAutoArchived")),
            Arg.Any<CancellationToken>());
        await _notifier.Received(1).ArchivedAsync(project.Id, project.Code, Arg.Any<CancellationToken>());
    }

    /// <summary>F325: a project whose move to another version has not ended is left alone and named, and the run goes on with the next one.</summary>
    /// <remarks>Mutation: throw instead of <c>VersionMove: true</c> in <c>ProjectArchiving</c> - the project is among the errors.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task A_project_with_an_unfinished_move_is_left_alone_and_the_run_goes_on()
    {
        var project = ArrangeClosed();
        const int moving = 777;
        _periods.FindProjectAsync(moving, Arg.Any<CancellationToken>()).Returns(project);
        _periods.IsVersionMoveUnfinishedAsync(project.Id, Arg.Any<CancellationToken>()).Returns(true, false);
        _clock.UtcNow.Returns(June2027);
        _settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("1");
        _store.ListAutoArchiveCandidatesAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([moving, project.Id]);
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Data([]));

        var summary = await Runner().RunAsync(CancellationToken.None);

        Assert.Equal(project.Code, Assert.Single(summary.Moving).Code);
        Assert.Single(summary.Archived);
        Assert.Empty(summary.Errors);
        Assert.Empty(summary.NotReady);
    }

    /// <summary>
    /// ✎ порція 2 (P2, ризик №6): листи — ВСЕРЕДИНІ транзакції позначки, перед її <c>SaveChanges</c>; «не готовий» —
    /// після відкидання зсунутих станів періодів і з власним <c>SaveChanges</c> (інакше лист губився б у <c>DiscardChanges</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.1, порція 2 P2")]
    public async Task Листи_автопозначки_в_транзакції_позначки_перед_збереженням()
    {
        var project = ArrangeClosed();
        _clock.UtcNow.Returns(June2027);
        _settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("1");
        _store.ListAutoArchiveCandidatesAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([project.Id]);
        var inTransaction = false;
        var log = new List<string>();
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                inTransaction = true;
                try
                {
                    await call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1));
                }
                finally
                {
                    inTransaction = false;
                }
            });
        _uow.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            log.Add($"save:{inTransaction}");
            return 1;
        });
        _store.When(s => s.DiscardChanges()).Do(_ => log.Add($"discard:{inTransaction}"));
        _notifier.NotReadyAsync(project.Id, project.Code, Arg.Any<ArchiveReadiness>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                log.Add($"notReady:{inTransaction}");
                return Task.CompletedTask;
            });
        _notifier.ArchivedAsync(project.Id, project.Code, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                log.Add($"archived:{inTransaction}:{project.Status}");
                return Task.CompletedTask;
            });

        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Data([Sheet(0)]));
        await Runner().RunAsync(CancellationToken.None);
        Assert.Equal(["discard:True", "notReady:True", "save:True", "discard:False"], log);

        log.Clear();
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Data([Sheet(0, waived: true)]));
        await Runner().RunAsync(CancellationToken.None);
        Assert.Equal(["archived:True:Archived", "save:True", "discard:False"], log);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Автопозначка_не_чіпає_проєкт_з_відкритим_вікном()
    {
        var project = ArrangeClosed();
        _clock.UtcNow.Returns(new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc));
        _settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("1");
        _store.ListAutoArchiveCandidatesAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns([project.Id]);

        var summary = await Runner().RunAsync(CancellationToken.None);

        Assert.Empty(summary.Archived);
        Assert.Empty(summary.NotReady);
        Assert.Equal(ProjectStatus.Active, project.Status);
    }

    // ───────────────────────── «не подається» ─────────────────────────

    private ArchiveReadinessHandlers Waivers() => new(_periods, _store, _settings, _access, _user, _uow, _audit, _clock);

    /// <remarks>Мутація: прибрати відмову для поданого/погодженого в <c>ArchiveReadinessHandlers.CreateAsync</c> — червоні 1 і 2.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.2")]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(3, true)]
    public async Task Зняти_можна_лише_не_поданий(int status, bool allowed)
    {
        var project = ArrangeClosed();
        _store.DocumentSheetStatesAsync(project.Id, 1, Arg.Any<CancellationToken>()).Returns([Sheet(status)]);
        var request = new CreateSheetWaiverRequest(1, 100, 202601, "Unit idle");

        if (!allowed)
        {
            var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
                () => Waivers().CreateAsync(project.Id, request, CancellationToken.None));
            Assert.Equal("err.ECR-PRD-0409.waiverSubmittedOrApproved", error.Details!["messageKey"]);
            Assert.Equal("F1 (202601)", error.Details["sheets"]);
            Assert.Equal("Pumps (202601)", Assert.IsType<LocalizedText>(error.Details["sheetNames"]).Get("en"));
            _store.DidNotReceive().Add(Arg.Any<SheetPeriodWaiver>());
            await _audit.DidNotReceive().WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>());
            return;
        }

        var created = await Waivers().CreateAsync(project.Id, request, CancellationToken.None);

        Assert.Equal("Unit idle", created.Reason);
        _store.Received(1).Add(Arg.Is<SheetPeriodWaiver>(w =>
            w.DocumentId == 1 && w.DocumentSheetId == 100 && w.PeriodKeyValue == 202601 && w.CreatedByUserId == 9));
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.EntityType == "SheetPeriodWaiver" && r.Operation == "Waive"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.2")]
    public async Task Зняття_на_рік_відмовляє_якщо_хоч_один_місяць_поданий()
    {
        var project = ArrangeClosed();
        _store.DocumentSheetStatesAsync(project.Id, 1, Arg.Any<CancellationToken>())
            .Returns([Sheet(0, periodKey: 202601), Sheet(2, periodKey: 202602)]);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Waivers().CreateAsync(project.Id, new CreateSheetWaiverRequest(1, null, null, "Closed"), CancellationToken.None));

        Assert.Equal("F1 (202602)", error.Details!["sheets"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.2")]
    public async Task Відмови_дії_архівований_дубль_чужий_період_порожня_причина_нічого_знімати()
    {
        var project = ArrangeClosed();
        _store.DocumentSheetStatesAsync(project.Id, 1, Arg.Any<CancellationToken>()).Returns([Sheet(0)]);

        // Порожня причина — доменна відмова 422 (до транзакції).
        var empty = await Assert.ThrowsAsync<DomainException>(
            () => Waivers().CreateAsync(project.Id, new CreateSheetWaiverRequest(1, 100, 202601, "  "), CancellationToken.None));
        Assert.Equal("err.ECR-PRD-0422.waiverReasonRequired", empty.Details!["messageKey"]);

        // Період не з проєкту.
        var foreign = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Waivers().CreateAsync(project.Id, new CreateSheetWaiverRequest(1, 100, 209901, "r"), CancellationToken.None));
        Assert.Equal("err.ECR-PRD-0422.waiverPeriodNotInProject", foreign.Details!["messageKey"]);

        // Нічого знімати: аркуша у версії немає (без подання — фінальний).
        _store.DocumentSheetStatesAsync(project.Id, 1, Arg.Any<CancellationToken>()).Returns([Sheet(2, noWorkflow: true)]);
        var nothing = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Waivers().CreateAsync(project.Id, new CreateSheetWaiverRequest(1, 100, 202601, "r"), CancellationToken.None));
        Assert.Equal("err.ECR-REQ-0422.waiverNothingToWaive", nothing.Details!["messageKey"]);

        // Дубль.
        _store.ActiveWaiverExistsAsync(1, 100, 202601, Arg.Any<CancellationToken>()).Returns(true);
        var duplicate = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Waivers().CreateAsync(project.Id, new CreateSheetWaiverRequest(1, 100, 202601, "r"), CancellationToken.None));
        Assert.Equal("err.ECR-PRD-0409.waiverExists", duplicate.Details!["messageKey"]);

        // Архівований проєкт.
        project.Archive(Feb2026);
        var archived = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Waivers().CreateAsync(project.Id, new CreateSheetWaiverRequest(1, 100, 202601, "r"), CancellationToken.None));
        Assert.Equal("err.ECR-PRD-0409.projectArchivedWaiver", archived.Details!["messageKey"]);

        _store.DidNotReceive().Add(Arg.Any<SheetPeriodWaiver>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.2")]
    public async Task Повернення_в_очікування_пише_журнал_і_повтор_нічого_не_робить()
    {
        var project = ArrangeClosed();
        var waiver = SheetPeriodWaiver.Create(1, 100, 202601, "Unit idle", 9, Feb2026);
        _store.FindWaiverAsync(5, Arg.Any<CancellationToken>()).Returns(waiver);

        await Waivers().RevokeAsync(project.Id, 5, CancellationToken.None);
        await Waivers().RevokeAsync(project.Id, 5, CancellationToken.None);

        Assert.False(waiver.IsActive);
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.Operation == "Revoke" && r.ChangeReason!.Contains("audit.reason.sheetWaiverRevoked")),
            Arg.Any<CancellationToken>());
    }

    // ───────────────────────── рік в архіві ─────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "project-window §10.6 п. 1")]
    public async Task Рік_перенесений_в_архів_відмова_до_транзакції()
    {
        var check = Substitute.For<IArchivedYearCheck>();
        check.ArchivedPeriodKeysAsync(202701, 202712, Arg.Any<CancellationToken>()).Returns([202703]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => ArchivedYearGuard.EnsureNotArchivedAsync(
                check, new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), CancellationToken.None));

        Assert.Equal("ECR-PRJ-0422", error.ErrorCode);
        Assert.Equal("err.ECR-PRJ-0422.yearArchived", error.Details!["messageKey"]);
        Assert.Equal("2027", error.Details["year"]);

        // Рік не в архіві — нічого.
        await ArchivedYearGuard.EnsureNotArchivedAsync(
            check, new DateOnly(2028, 1, 1), new DateOnly(2028, 12, 31), CancellationToken.None);
    }
}

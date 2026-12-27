using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8a, §10.5): «Повернути в роботу» заархівований проєкт — право, причина, вікно ≥ сьогодні
/// + 7 днів, два шляхи (рік не переносився — одразу; перенесено — запит нічного повернення).
/// </summary>
/// <remarks>
/// Мутації (локально, 15.12): прибрати <c>PermissionCheck.RequireAsync(…Project.Unarchive…)</c> — червоний
/// «Без_права_Project_Unarchive…»; прибрати перевірку «вікно ≥ сьогодні + 7» — червоний «Закоротке_вікно…»; гілка «рік
/// перенесено» без черги (одразу <c>Active</c>) — червоний «Рік_уже_в_архіві…».
/// ✎ archive-tails: скасування без перевірки вікна обслуговування — червоний «Скасування_під_вікном…».
/// </remarks>
[Trait("Requirement", "project-window")]
public sealed class UnarchiveProjectTests
{
    private const int UserId = 9;
    private const int LongOffset = 400; // кінець 2026 + 400 днів = лютий 2028: далі за сьогодні + 7.

    private static readonly DateTime Now = new(2027, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IProjectTemplateStore _templates = Substitute.For<IProjectTemplateStore>();
    private readonly IArchivedYearCheck _archived = Substitute.For<IArchivedYearCheck>();
    private readonly IArchiveRestoreQueue _queue = Substitute.For<IArchiveRestoreQueue>();
    private readonly IProjectWindowStore _windows = Substitute.For<IProjectWindowStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IArchiveTransferNotifier _notifier = Substitute.For<IArchiveTransferNotifier>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();

    public UnarchiveProjectTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(UserId);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _templates.ListAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        _archived.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        _queue.EnqueueAsync(Arg.Any<ArchiveRestoreRequest>(), Arg.Any<CancellationToken>()).Returns(77L);
        Profile(new AccessBuilder { UserId = UserId }.Permission("Project.Unarchive"));
    }

    [Fact]
    public async Task Рік_не_переносився_проєкт_одразу_в_роботі_вікно_журнал_лист()
    {
        var project = ArrangeArchived();

        var result = await Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("  Виправлення звіту  ", LongOffset), CancellationToken.None);

        Assert.Equal(UnarchiveProjectHandler.ActiveState, result.State);
        Assert.Null(result.RestoreRequestId);
        Assert.Equal(2026, result.Year);
        Assert.Equal(ProjectStatus.Active, project.Status);
        Assert.Null(project.ClosedAt);
        Assert.Equal(LongOffset, project.WindowOffsetDays);
        Assert.True(result.Window.WindowEndsAtUtc >= Now.AddDays(7));
        _windows.Received(1).AddChange(Arg.Is<ProjectWindowChange>(c => c.NewOffsetDays == LongOffset && c.Reason == "Виправлення звіту"));
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.Operation == ProjectUnarchiving.AuditOperation && r.ChangeReason == "Виправлення звіту" && r.ChangedByUserId == UserId),
            Arg.Any<CancellationToken>());
        await _notifier.Received(1).TransferAsync(
            ArchiveTransferMail.Unarchived, Arg.Is<IReadOnlyList<int>>(ids => ids.Single() == project.Id),
            Arg.Is<IReadOnlyDictionary<string, string>>(a => a["year"] == "2026" && a["reason"] == "Виправлення звіту"),
            Arg.Any<CancellationToken>());
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _queue.DidNotReceiveWithAnyArgs().EnqueueAsync(default!, default);
        await _archived.Received(1).ArchivedPeriodKeysAsync(202601, 202612, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The second press after a return whose last step failed: the year is hot, but manual marks may still lie in the wrong
    /// month. They are moved before the project is opened; when they cannot be, it stays archived.
    /// </summary>
    [Fact]
    public async Task A_hot_year_is_opened_only_after_its_manual_marks_are_moved()
    {
        var project = ArrangeArchived();
        var marks = Substitute.For<IManualMarkProtection>();
        marks.MoveAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new ConcurrencyConflictException("ECR-DOC-4091", "busy")));

        await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler(marks: marks).HandleAsync(project.Id, new UnarchiveProjectRequest("again", LongOffset), CancellationToken.None));
        Assert.Equal(ProjectStatus.Archived, project.Status);

        var statusWhenMoved = ProjectStatus.Active;
        marks.MoveAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            statusWhenMoved = project.Status;
            return Task.CompletedTask;
        });
        await Handler(marks: marks).HandleAsync(project.Id, new UnarchiveProjectRequest("again", LongOffset), CancellationToken.None);
        Assert.Equal((ProjectStatus.Archived, ProjectStatus.Active), (statusWhenMoved, project.Status));
    }

    [Fact]
    public async Task Рік_уже_в_архіві_ставиться_нічне_повернення_проєкт_поки_в_архіві()
    {
        var project = ArrangeArchived();
        _archived.ArchivedPeriodKeysAsync(202601, 202612, Arg.Any<CancellationToken>()).Returns([202601, 202602]);

        var result = await Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("Перерахунок", LongOffset), CancellationToken.None);

        Assert.Equal(UnarchiveProjectHandler.PendingRestoreState, result.State);
        Assert.Equal(77L, result.RestoreRequestId);
        Assert.Equal(ProjectStatus.Archived, project.Status);
        Assert.Null(project.WindowOffsetDays); // вікно зміниться лише після нічного повернення
        await _queue.Received(1).EnqueueAsync(
            Arg.Is<ArchiveRestoreRequest>(r => r.Year == 2026 && r.ProjectId == project.Id && r.RequestedBy == UserId && r.Reason == "Перерахунок" && r.WindowOffsetDays == LongOffset),
            Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.Operation == ProjectUnarchiving.RequestAuditOperation && r.NewJson!.Contains("\"restoreRequestId\":77", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        _windows.DidNotReceiveWithAnyArgs().AddChange(default!);
        await _notifier.DidNotReceiveWithAnyArgs().TransferAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task Повторний_запит_поки_повернення_чекає_409()
    {
        var project = ArrangeArchived();
        _archived.ArchivedPeriodKeysAsync(202601, 202612, Arg.Any<CancellationToken>()).Returns([202601]);
        _queue.FindPendingAsync(project.Id, Arg.Any<CancellationToken>())
            .Returns(new ArchiveRestoreRequest(5, 2026, project.Id, UserId, "раніше", null, Now));

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("ще раз", LongOffset), CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.unarchivePending", error.Details!["messageKey"]);
        await _queue.DidNotReceiveWithAnyArgs().EnqueueAsync(default!, default);
    }

    /// <summary>
    /// H14: with numbers to mark the press starts a job and changes nothing itself. While it runs the next press starts none. The job asks the rights
    /// of the person again: taken away meanwhile, the project stays in the archive.
    /// </summary>
    /// <remarks>Mutations: start a job for every press; leave the checks out of the job.</remarks>
    [Fact]
    [Trait("Finding", "H14")]
    public async Task A_long_return_is_one_job_that_asks_the_rights_again()
    {
        var project = ArrangeArchived();
        var typed = Substitute.For<IFieldMapConversionStore>();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        _queue.IsReturnUnfinishedAsync(2026, Arg.Any<CancellationToken>()).Returns(true);
        jobs.ListRecentAsync(Arg.Any<JobListFilter>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        jobs.EnqueueCoalescedAsync<IUnarchiveProjectJob>(default!, default, default).ReturnsForAnyArgs("job-1");
        var request = new UnarchiveProjectRequest("again", LongOffset);

        var first = await Handler(typed: typed, jobs: jobs).HandleAsync(project.Id, request, CancellationToken.None);
        jobs.ListRecentAsync(Arg.Any<JobListFilter>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new JobSummary("job-1", UnarchiveProjectHandler.ReturnJobCode, "Running", 40, Now, Now)]);
        var second = await Handler(typed: typed, jobs: jobs).HandleAsync(project.Id, request, CancellationToken.None);

        Assert.Equal((UnarchiveProjectHandler.ReturningState, "job-1"), (first.State, first.JobId));
        Assert.Equal((UnarchiveProjectHandler.ReturningState, "job-1"), (second.State, second.JobId));
        await jobs.Received(1).EnqueueCoalescedAsync<IUnarchiveProjectJob>(
            UnarchiveProjectTarget.Of(project.Id), Arg.Any<object?>(), Arg.Any<CancellationToken>(), UserId);
        Assert.Equal(ProjectStatus.Archived, project.Status);

        // The other managers read why it was refused: about the one who started it, not "you", and without a name.
        Profile(new AccessBuilder { UserId = UserId });
        var refused = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler(typed: typed, jobs: jobs).RunQueuedAsync(
            project.Id, request, "job-1", (_, _, _, _) => Task.CompletedTask, CancellationToken.None));
        Assert.Equal("err.ECR-AUTH-0403.unarchiveStarterLostRight", refused.Details!["messageKey"]);
        Assert.Single(refused.Details!);
        Assert.Equal(ProjectStatus.Archived, project.Status);
        await typed.DidNotReceiveWithAnyArgs().KeepHumanCellsOfReturnedMonthsAsync(default, default, default, default, default);
    }

    /// <summary>The job marks the twelve months, tells its progress before each, and opens the project; run once more, it finds it open and does nothing.</summary>
    /// <remarks>Mutation: take an open project for a failure of the job.</remarks>
    [Fact]
    [Trait("Finding", "H14")]
    public async Task The_job_marks_every_month_and_a_second_run_does_nothing()
    {
        var project = ArrangeArchived();
        var typed = Substitute.For<IFieldMapConversionStore>();
        _queue.IsReturnUnfinishedAsync(2026, Arg.Any<CancellationToken>()).Returns(true);
        List<int> percents = [];
        var request = new UnarchiveProjectRequest("again", LongOffset);
        for (var run = 0; run < 2; run++)
        {
            var ended = await Handler(typed: typed).RunQueuedAsync(
                project.Id, request, "job-1",
                (percent, _, _, _) =>
                {
                    percents.Add(percent);
                    return Task.CompletedTask;
                },
                CancellationToken.None);
            Assert.Equal((project.Code, false), ended);
        }

        Assert.Equal(ProjectStatus.Active, project.Status);
        Assert.Equal(13, percents.Count);
        Assert.Equal(percents.Order(), percents);
        Assert.InRange(percents[^1], 80, 99);
        await typed.ReceivedWithAnyArgs(12).KeepHumanCellsOfReturnedMonthsAsync(default, default, default, default, default);
    }

    /// <summary>
    /// Two servers can queue a return each in one instant. The second one starts when the first is over: stopped or failed meanwhile, the second does
    /// nothing either, and says so; an end before it was queued, or of a return queued after it (this one is a repeat), does not hold it.
    /// </summary>
    /// <remarks>Mutations: leave the look out; compare with the start instead of the time it was queued; look only at the newest return.</remarks>
    [Theory]
    [Trait("Finding", "H14")]
    [InlineData("Cancelled", -5, 10, "err.ECR-JOB-0409.unarchiveStoppedBefore")]
    [InlineData("Failed", -5, 10, "err.ECR-JOB-0409.unarchiveStoppedBefore")]
    [InlineData("Running", -5, 10, "err.ECR-PRD-0409.unarchiveRunning")]
    [InlineData("Cancelled", -50, -10, null)]
    [InlineData("Cancelled", 5, 10, null)]
    [InlineData("Succeeded", -5, 10, null)]
    public async Task A_return_that_waited_behind_a_stopped_one_does_nothing(string first, int firstQueued, int firstEnded, string? refusal)
    {
        var project = ArrangeArchived();
        var typed = Substitute.For<IFieldMapConversionStore>();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var queued = Now.AddMinutes(-60);
        _queue.IsReturnUnfinishedAsync(2026, Arg.Any<CancellationToken>()).Returns(true);
        jobs.ListRecentAsync(Arg.Any<JobListFilter>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
        [
            new JobSummary("job-2", UnarchiveProjectHandler.ReturnJobCode, "Running", 1, Now, Now, CreatedAt: queued),
            new JobSummary(
                "job-1", UnarchiveProjectHandler.ReturnJobCode, first, 40, queued.AddMinutes(firstEnded), queued, CreatedAt: queued.AddMinutes(firstQueued)),
        ]);

        var run = Handler(typed: typed, jobs: jobs).RunQueuedAsync(
            project.Id, new UnarchiveProjectRequest("again", LongOffset), "job-2", (_, _, _, _) => Task.CompletedTask, CancellationToken.None);

        if (refusal is null)
        {
            Assert.Equal((project.Code, false), await run);
            Assert.Equal(ProjectStatus.Active, project.Status);
            return;
        }

        var refused = await Assert.ThrowsAnyAsync<EcrException>(() => run);
        Assert.Equal(refusal, refused.Details!["messageKey"]);
        Assert.Equal(ProjectStatus.Archived, project.Status);
        Assert.Empty(typed.ReceivedCalls());
    }

    /// <summary>
    /// The page shows the return that runs, although another one ended later; only without a running one the last that did not open the project. The
    /// button to stop it is for its author and for those who may stop the jobs of others.
    /// </summary>
    /// <remarks>Mutations: show the newest; offer the stop to everybody who manages the project; offer it for a return that is over.</remarks>
    [Theory]
    [Trait("Finding", "H14")]
    [InlineData("Running", UserId, false, "job-1", true)]
    [InlineData("Queued", UserId, false, "job-1", true)]
    [InlineData("Running", UserId + 1, false, "job-1", false)]
    [InlineData("Running", UserId + 1, true, "job-1", true)]
    [InlineData("Cancelled", UserId, true, "job-2", false)]
    public async Task The_state_shows_the_return_that_runs_and_who_may_stop_it(string first, int author, bool stopsOthers, string shown, bool mayStop)
    {
        var project = ArrangeArchived();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var access = new AccessBuilder { UserId = UserId }.Permission("Project.Manage").Grant(ResourceKind.Project, project.Id, GrantLevel.Manage);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns((stopsOthers ? access.Permission("System.RunJob") : access).Build());
        _queue.IsReturnUnfinishedAsync(2026, Arg.Any<CancellationToken>()).Returns(true);
        jobs.GetStatusAsync("job-2", Arg.Any<CancellationToken>()).Returns(new JobStatus("job-2", "Failed", 3, null, "busy"));
        jobs.ListRecentAsync(Arg.Any<JobListFilter>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
        [
            new JobSummary("job-2", UnarchiveProjectHandler.ReturnJobCode, "Failed", 3, Now, Now, CreatedAt: Now, CreatedByUserId: UserId),
            new JobSummary("job-1", UnarchiveProjectHandler.ReturnJobCode, first, 40, Now.AddMinutes(-1), Now, CreatedAt: Now, CreatedByUserId: author),
        ]);

        var state = (await Handler(jobs: jobs).GetStateAsync(project.Id, CancellationToken.None)).Return;

        Assert.Equal((shown, mayStop), (state?.JobId, state?.MayStop));
    }

    [Fact]
    public async Task Без_права_Project_Unarchive_403_навіть_з_Manage_і_грантом()
    {
        var project = ArrangeArchived();
        Profile(new AccessBuilder { UserId = UserId });

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("причина", LongOffset), CancellationToken.None));

        Assert.Equal("Project.Unarchive", denied.Details!["permission"]);
        Assert.Equal(ProjectStatus.Archived, project.Status);
        await _uow.DidNotReceiveWithAnyArgs().ExecuteInTransactionAsync(default!, default);
    }

    [Fact]
    public async Task Без_гранта_Manage_на_проєкт_403()
    {
        var project = ArrangeArchived();
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Project.Unarchive").Permission("Project.Manage")
                .Grant(ResourceKind.Project, project.Id, GrantLevel.Write).Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("причина", LongOffset), CancellationToken.None));

        Assert.Equal("err.ECR-AUTH-0403.noProjectManageGrant", denied.Details!["messageKey"]);
        Assert.Equal(ProjectStatus.Archived, project.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Без_причини_422(string? reason)
    {
        var project = ArrangeArchived();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(project.Id, new UnarchiveProjectRequest(reason, LongOffset), CancellationToken.None));

        Assert.Equal("err.ECR-REQ-0422.unarchiveReasonRequired", error.Details!["messageKey"]);
        Assert.Equal(ProjectStatus.Archived, project.Status);
    }

    [Fact]
    public async Task Закоротке_вікно_422_з_мінімальною_датою()
    {
        var project = ArrangeArchived();

        // Типове зміщення системи (ProjectWindowSettings.DefaultOffsetDays): годинник — через 10 днів після кінця вікна 2026.
        var late = new DateTime(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc).AddDays(ProjectWindowSettings.DefaultOffsetDays + 10);
        _clock.UtcNow.Returns(late);
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("причина", null), CancellationToken.None));

        Assert.Equal("err.ECR-REQ-0422.unarchiveWindowTooShort", error.Details!["messageKey"]);
        Assert.Equal(late.AddDays(7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), error.Details!["minDate"]);
        Assert.Equal(ProjectStatus.Archived, project.Status);
        await _uow.DidNotReceiveWithAnyArgs().ExecuteInTransactionAsync(default!, default);
    }

    [Fact]
    public async Task Не_заархівований_проєкт_409()
    {
        var project = ArrangeArchived(archive: false);

        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("причина", LongOffset), CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.unarchiveNotArchived", error.Details!["messageKey"]);
    }

    [Fact]
    public async Task Нічне_завершення_повертає_проєкт_і_закриває_запит_тією_самою_транзакцією()
    {
        var project = ArrangeArchived();
        var request = new ArchiveRestoreRequest(5, 2026, project.Id, 42, "Перерахунок", LongOffset, Now.AddDays(-1));

        var unarchived = await Core().CompleteRestoreAsync(request, Now, CancellationToken.None);

        Assert.True(unarchived);
        Assert.Equal(ProjectStatus.Active, project.Status);
        Assert.Equal(LongOffset, project.WindowOffsetDays);
        await _queue.Received(1).CompleteAsync(5, ArchiveRestoreStatus.Done, Now, null, Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.Operation == ProjectUnarchiving.AuditOperation && r.ChangedByUserId == 42 && r.NewJson!.Contains("\"restoredFromArchive\":true", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());

        // Проєкт уже в роботі (повернули іншим шляхом) — лише закриття запиту, без другого журналу й листа.
        _audit.ClearReceivedCalls();
        _notifier.ClearReceivedCalls();
        Assert.False(await Core().CompleteRestoreAsync(request with { Id = 6 }, Now, CancellationToken.None));
        await _queue.Received(1).CompleteAsync(6, ArchiveRestoreStatus.Done, Now, null, Arg.Any<CancellationToken>());
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
        await _notifier.DidNotReceiveWithAnyArgs().TransferAsync(default, default!, default!, default);
    }

    /// <summary>
    /// ✎ restore-tails (П9, нічна перевірка): запит просив вікно, яке на ніч повернення вже закінчувалось би раніше за
    /// день повернення + 7 — зміщення продовжено мінімально (останній день — 17.03.2027), журнал із суфіксом і прапорцем,
    /// рядок зміни вікна з причиною людини, лист «повернуто, вікно продовжено».
    /// </summary>
    /// <remarks>Мутація: <c>CompleteRestoreAsync</c> без перевірки — червоний (зміщення 60, лист <c>Unarchived</c>).</remarks>
    [Fact]
    public async Task Нічне_завершення_продовжує_закоротке_вікно_до_дня_повернення_плюс_7()
    {
        var project = ArrangeArchived();
        var request = new ArchiveRestoreRequest(5, 2026, project.Id, 42, "Перерахунок", 60, Now.AddDays(-20));

        Assert.True(await Core().CompleteRestoreAsync(request, Now, CancellationToken.None));

        // 31.12.2026 + 76 днів = 17.03.2027: кінець вікна 18.03 00:00 UTC ≥ 10.03 09:00 + 7 днів; 75 днів уже мало.
        Assert.Equal(76, project.WindowOffsetDays);
        _windows.Received(1).AddChange(Arg.Is<ProjectWindowChange>(c => c.NewOffsetDays == 76 && c.Reason == "Перерахунок"));
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.Operation == ProjectUnarchiving.AuditOperation
                && r.ChangeReason == "Перерахунок" + ProjectUnarchiving.ExtendedReasonSuffix("2027-03-17")
                && r.NewJson!.Contains("\"windowExtended\":true", StringComparison.Ordinal)
                && r.NewJson!.Contains("\"requestedWindowOffsetDays\":60", StringComparison.Ordinal)
                && r.NewJson!.Contains("\"windowOffsetDays\":76", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _notifier.Received(1).TransferAsync(
            ArchiveTransferMail.UnarchivedWindowExtended, Arg.Is<IReadOnlyList<int>>(ids => ids.Single() == project.Id),
            Arg.Is<IReadOnlyDictionary<string, string>>(a => a["windowEnds"] == "2027-03-17" && a["reason"] == "Перерахунок"),
            Arg.Any<CancellationToken>());
        await _notifier.DidNotReceive().TransferAsync(
            ArchiveTransferMail.Unarchived, Arg.Any<IReadOnlyList<int>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        await _queue.Received(1).CompleteAsync(5, ArchiveRestoreStatus.Done, Now, null, Arg.Any<CancellationToken>());
    }

    /// <summary>✎ restore-tails: досить довге вікно лишається як просили — без суфікса, прапорець <c>false</c>, лист звичайний.</summary>
    [Fact]
    public async Task Нічне_завершення_довгого_вікна_не_продовжує()
    {
        var project = ArrangeArchived();
        var request = new ArchiveRestoreRequest(5, 2026, project.Id, 42, "Перерахунок", LongOffset, Now.AddDays(-1));

        _ = await Core().CompleteRestoreAsync(request, Now, CancellationToken.None);

        Assert.Equal(LongOffset, project.WindowOffsetDays);
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.ChangeReason == "Перерахунок" && r.NewJson!.Contains("\"windowExtended\":false", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _notifier.Received(1).TransferAsync(
            ArchiveTransferMail.Unarchived, Arg.Any<IReadOnlyList<int>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// F-10 (нічний прогін L9, 16.12): журнал <c>Unarchive</c> без автопродовження писав <c>requestedWindowOffsetDays:null</c>,
    /// хоча людина просила 400 і вікно стало 400. Запитане зміщення — в журналі завжди; <c>windowExtended</c> лишається
    /// <c>false</c> (продовження перевіркою П9 не було), старе зміщення — в <c>OldJson</c>.
    /// </summary>
    /// <remarks>Мутація: повернути <c>extension?.RequestedOffsetDays</c> — червоний на обох шляхах.</remarks>
    [Fact]
    public async Task Журнал_повернення_без_продовження_пише_запитане_зміщення()
    {
        var project = ArrangeArchived();
        _ = await Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("Виправлення", LongOffset), CancellationToken.None);

        var nightly = ArrangeArchived();
        var request = new ArchiveRestoreRequest(5, 2026, nightly.Id, 42, "Перерахунок", LongOffset, Now.AddDays(-1));
        _ = await Core().CompleteRestoreAsync(request, Now, CancellationToken.None);

        await _audit.Received(2).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.Operation == ProjectUnarchiving.AuditOperation
                && r.NewJson!.Contains("\"windowExtended\":false", StringComparison.Ordinal)
                && r.NewJson!.Contains("\"requestedWindowOffsetDays\":400", StringComparison.Ordinal)
                && r.NewJson!.Contains("\"windowOffsetDays\":400", StringComparison.Ordinal)
                && r.OldJson!.Contains("\"windowOffsetDays\":null", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Домен_відмовляє_поки_рік_переноситься()
    {
        var project = ArrangeArchived();
        typeof(Project).GetProperty(nameof(Project.IsArchiving))!.SetValue(project, true);

        var error = Assert.Throws<DomainException>(() => project.Unarchive(Now));

        Assert.Equal("err.ECR-PRD-0409.unarchiveInProgress", error.Details!["messageKey"]);
        Assert.Equal(ProjectStatus.Archived, project.Status);
    }

    [Fact]
    public async Task Режим_власника_без_видимості_всіх_документів_403_з_текстом_повернення()
    {
        var project = ArrangeArchived();
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId, OwnerScopedProjects = new HashSet<int> { project.Id } }
                .Permission("Project.Unarchive").Permission("Project.Manage")
                .Grant(ResourceKind.Project, project.Id, GrantLevel.Manage).Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(project.Id, new UnarchiveProjectRequest("причина", LongOffset), CancellationToken.None));
        var cancelDenied = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().CancelAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-AUTH-0403.unarchiveNeedsViewAll", denied.Details!["messageKey"]);
        Assert.Equal("err.ECR-AUTH-0403.unarchiveNeedsViewAll", cancelDenied.Details!["messageKey"]);
        Assert.Equal(ProjectStatus.Archived, project.Status);
        await _uow.DidNotReceiveWithAnyArgs().ExecuteInTransactionAsync(default!, default);
    }

    // ── ✎ restore-retry: автоматичний повтор нічного повернення ──────────────────

    /// <summary>
    /// ✎ restore-retry: перший технічний збій — запит НЕ закривається (повтор, спроба + 1, остання помилка), лист «буде повтор»
    /// тому, хто просив, і власнику — наступна ніч буде спробою 2 з 3; листа «не вдалося» немає.
    /// </summary>
    /// <remarks>Мутація: <c>WillRetry</c> завжди <c>false</c> — червоний (запит <c>Failed</c> після першого збою).</remarks>
    [Fact]
    public async Task Перший_збій_повернення_запит_лишається_в_черзі_лист_про_повтор()
    {
        var request = new ArchiveRestoreRequest(5, 2026, 11, 42, "Перерахунок", LongOffset, Now.AddDays(-1));
        _queue.RetryAsync(5, "SQL 1205", Arg.Any<CancellationToken>()).Returns(true);

        var retried = await Core().FailRestoreAsync(request, ArchiveRestoreStatus.Failed, "SQL 1205", "LAND2026", Now, CancellationToken.None);

        Assert.True(retried);
        await _queue.Received(1).RetryAsync(5, "SQL 1205", Arg.Any<CancellationToken>());
        await _queue.DidNotReceiveWithAnyArgs().CompleteAsync(default, default!, default, default, default);
        await _notifier.Received(1).RestoreAsync(
            ArchiveTransferMail.RestoreRetrying, 11, 42,
            Arg.Is<IReadOnlyDictionary<string, string>>(a =>
                a["attempt"] == "2" && a["maxAttempts"] == "3" && a["error"] == "SQL 1205" && a["projects"] == "LAND2026" && a["year"] == "2026"),
            Arg.Any<CancellationToken>());
        await _notifier.DidNotReceiveWithAnyArgs().TransferAsync(default, default!, default!, default);
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>✎ restore-retry: третій збій (дві спроби вже були) — остаточний <c>Failed</c> і лист «не вдалося» зі спробами.</summary>
    [Fact]
    public async Task Третій_збій_повернення_остаточний_Failed_і_лист_зі_спробами()
    {
        var request = new ArchiveRestoreRequest(5, 2026, 11, 42, "Перерахунок", LongOffset, Now.AddDays(-3), Attempts: 2);

        var retried = await Core().FailRestoreAsync(request, ArchiveRestoreStatus.Failed, "TimeoutException", "LAND2026", Now, CancellationToken.None);

        Assert.False(retried);
        await _queue.DidNotReceiveWithAnyArgs().RetryAsync(default, default!, default);
        await _queue.Received(1).CompleteAsync(5, ArchiveRestoreStatus.Failed, Now, "TimeoutException", Arg.Any<CancellationToken>());
        await _notifier.Received(1).TransferAsync(
            ArchiveTransferMail.RestoreFailed,
            Arg.Is<IReadOnlyList<int>>(p => p.Count == 1 && p[0] == 11),
            Arg.Is<IReadOnlyDictionary<string, string>>(a => a["attempts"] == "3" && a["error"] == "TimeoutException"),
            Arg.Any<CancellationToken>());
        await _notifier.DidNotReceiveWithAnyArgs().RestoreAsync(default, default, default, default!, default);
    }

    /// <summary>✎ restore-retry: відмова запобіжника (50015) не повторюється — навіть перша: <c>Refused</c> і лист «не вдалося».</summary>
    [Fact]
    public async Task Відмова_запобіжника_не_повторюється()
    {
        var request = new ArchiveRestoreRequest(5, 2026, 11, 42, "Перерахунок", LongOffset, Now.AddDays(-1));

        var retried = await Core().FailRestoreAsync(request, ArchiveRestoreStatus.Refused, "SQL 50015", "LAND2026", Now, CancellationToken.None);

        Assert.False(retried);
        await _queue.DidNotReceiveWithAnyArgs().RetryAsync(default, default!, default);
        await _queue.Received(1).CompleteAsync(5, ArchiveRestoreStatus.Refused, Now, "SQL 50015", Arg.Any<CancellationToken>());
        await _notifier.Received(1).TransferAsync(
            ArchiveTransferMail.RestoreFailed, Arg.Any<IReadOnlyList<int>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(a => a["attempts"] == "1"), Arg.Any<CancellationToken>());
        await _notifier.DidNotReceiveWithAnyArgs().RestoreAsync(default, default, default, default!, default);
    }

    /// <summary>✎ restore-retry: запит скасовано, поки ніч падала, — повтору немає, листа теж.</summary>
    [Fact]
    public async Task Збій_скасованого_запиту_без_повтору_й_листа()
    {
        var request = new ArchiveRestoreRequest(5, 2026, 11, 42, "Перерахунок", LongOffset, Now.AddDays(-1), Attempts: 1);
        _queue.RetryAsync(5, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);

        Assert.False(await Core().FailRestoreAsync(request, ArchiveRestoreStatus.Failed, "SQL 1205", "LAND2026", Now, CancellationToken.None));

        await _notifier.DidNotReceiveWithAnyArgs().RestoreAsync(default, default, default, default!, default);
        await _notifier.DidNotReceiveWithAnyArgs().TransferAsync(default, default!, default!, default);
        await _uow.DidNotReceiveWithAnyArgs().SaveChangesAsync(default);
    }

    [Theory]
    [InlineData(ArchiveRestoreStatus.Failed, 0, true)]
    [InlineData(ArchiveRestoreStatus.Failed, 1, true)]
    [InlineData(ArchiveRestoreStatus.Failed, 2, false)]
    [InlineData(ArchiveRestoreStatus.Refused, 0, false)]
    [InlineData(ArchiveRestoreStatus.Cancelled, 0, false)]
    public void Повтор_лише_технічного_збою_до_трьох_спроб(string status, int attemptsBefore, bool expected)
    {
        Assert.Equal(3, ArchiveRestoreRetry.MaxAttempts);
        Assert.Equal(expected, ArchiveRestoreRetry.WillRetry(status, attemptsBefore));
    }

    /// <summary>✎ restore-retry: стан для вкладки — чекаючий запит після збою показує кількість спроб.</summary>
    [Fact]
    public async Task Стан_повернення_показує_спроби_чекаючого_запиту()
    {
        var project = ArrangeArchived();
        _queue.FindPendingAsync(project.Id, Arg.Any<CancellationToken>())
            .Returns(new ArchiveRestoreRequest(5, 2026, project.Id, 3, "раніше", LongOffset, Now.AddDays(-2), Attempts: 1));

        var state = await Handler().GetStateAsync(project.Id, CancellationToken.None);

        Assert.Equal(new UnarchivePendingView(5, 2026, LongOffset, Now.AddDays(-2), 1), state.Pending);
    }

    // ── ✎ archive-tails: скасування поставленого повернення ─────────────────────

    [Fact]
    public async Task Скасування_закриває_запит_Cancelled_журнал_проєкт_у_архіві()
    {
        var project = ArrangeArchived();
        _queue.FindPendingAsync(project.Id, Arg.Any<CancellationToken>())
            .Returns(new ArchiveRestoreRequest(5, 2026, project.Id, 3, "раніше", LongOffset, Now.AddHours(-2)));
        _queue.CompleteAsync(5, ArchiveRestoreStatus.Cancelled, Now, null, Arg.Any<CancellationToken>()).Returns(true);

        await Handler().CancelAsync(project.Id, CancellationToken.None);

        await _queue.Received(1).CompleteAsync(5, ArchiveRestoreStatus.Cancelled, Now, null, Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r =>
                r.Operation == UnarchiveProjectHandler.CancelAuditOperation && r.EntityId == project.Id && r.ChangedByUserId == UserId
                && r.OldJson!.Contains("\"restoreRequestId\":5", StringComparison.Ordinal)
                && r.NewJson!.Contains("\"status\":\"Cancelled\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        Assert.Equal(ProjectStatus.Archived, project.Status);
    }

    [Fact]
    public async Task Скасування_без_поставленого_повернення_409()
    {
        var project = ArrangeArchived();

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Handler().CancelAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.unarchiveNotPending", error.Details!["messageKey"]);
        await _queue.DidNotReceiveWithAnyArgs().CompleteAsync(default, default!, default, default, default);
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
    }

    [Fact]
    public async Task Скасування_коли_запит_уже_не_чекає_409_без_журналу()
    {
        var project = ArrangeArchived();
        _queue.FindPendingAsync(project.Id, Arg.Any<CancellationToken>())
            .Returns(new ArchiveRestoreRequest(5, 2026, project.Id, 3, "раніше", null, Now));
        _queue.CompleteAsync(5, ArchiveRestoreStatus.Cancelled, Now, null, Arg.Any<CancellationToken>()).Returns(false);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Handler().CancelAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.unarchiveNotPending", error.Details!["messageKey"]);
        await _audit.DidNotReceiveWithAnyArgs().WriteStructureChangeAsync(default!, default);
    }

    [Fact]
    public async Task Скасування_під_вікном_обслуговування_409_черга_не_чіпається()
    {
        var project = ArrangeArchived();
        var window = Substitute.For<IMaintenanceWindow>();
        window.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(new MaintenanceWindowStatus(MaintenanceWindowState.Announced, 2026, Now.AddMinutes(10), Now.AddHours(3)));

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler(window).CancelAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.unarchiveCancelTooLate", error.Details!["messageKey"]);
        await _queue.DidNotReceiveWithAnyArgs().FindPendingAsync(default, default);
        await _queue.DidNotReceiveWithAnyArgs().CompleteAsync(default, default!, default, default, default);
    }

    [Fact]
    public async Task Скасування_без_права_Project_Unarchive_403()
    {
        var project = ArrangeArchived();
        Profile(new AccessBuilder { UserId = UserId });

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().CancelAsync(project.Id, CancellationToken.None));

        Assert.Equal("Project.Unarchive", denied.Details!["permission"]);
        await _queue.DidNotReceiveWithAnyArgs().CompleteAsync(default, default!, default, default, default);
    }

    [Fact]
    public async Task Скасування_без_гранта_Manage_403()
    {
        var project = ArrangeArchived();
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Project.Unarchive").Permission("Project.Manage")
                .Grant(ResourceKind.Project, project.Id, GrantLevel.Write).Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().CancelAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-AUTH-0403.noProjectManageGrant", denied.Details!["messageKey"]);
        await _queue.DidNotReceiveWithAnyArgs().CompleteAsync(default, default!, default, default, default);
    }

    private void Profile(AccessBuilder builder)
        => _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(builder.Permission("Project.Manage").Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build());

    private Project ArrangeArchived(bool archive = true)
    {
        var project = ProjectBuilder.Project(timeZoneId: "UTC");
        ProjectBuilder.Attach(project, Ecr.Domain.Services.PeriodCalendar.Build(project, ProjectBuilder.Policy(), TimeZoneInfo.Utc, []));
        project.Activate(Now);
        foreach (var period in project.Periods)
        {
            period.TransitionTo(PeriodState.Open, Now);
            period.TransitionTo(PeriodState.Grace, Now);
            period.TransitionTo(PeriodState.Closed, Now);
        }

        if (archive)
        {
            project.Archive(Now.AddDays(-30));
        }

        _periods.FindProjectAsync(project.Id, Arg.Any<CancellationToken>()).Returns(project);
        _templates.LockProjectAsync(project.Id, Arg.Any<CancellationToken>())
            .Returns(_ => new ProjectTemplateLockFacts(project.Status, project.IsArchiving, project.PeriodKind, null));
        return project;
    }

    private ProjectUnarchiving Core() => new(_periods, _windows, _queue, _uow, _audit, _notifier);

    private UnarchiveProjectHandler Handler(
        IMaintenanceWindow? maintenance = null, IManualMarkProtection? marks = null, IFieldMapConversionStore? typed = null,
        IBackgroundJobScheduler? jobs = null)
        => new(
            Core(), _periods, _templates, _archived, _queue, _access, _user, _uow, _audit, _clock, maintenance: maintenance, manualMarks: marks,
            typedNumbers: typed, jobs: jobs);
}

// tests/Ecr.Application.Tests/Security/AdminBypassTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// AC-45 (P-1130-ADMIN-LITERAL, людина: «Роль адміністратора може буквально все»): носій <c>Document.AdministerAll</c> обходить
/// закритий період, явну заборону, заборону власної роботи й роль кроку — у Legacy і режимі власника, зі слідом; архів,
/// симуляція, ще не відкритий період, обчислювана комірка, заблокований рядок, незакриті помилки — як для всіх.
/// </summary>
/// <remarks>⛔ МУТАЦІЇ M70–M99: кожна гілка обходу окремо, знята чи роздана всім, — усі червоні.</remarks>
public sealed class AdminBypassTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Other = 99;

    private static readonly PeriodKey Period = new(202601);

    public static TheoryData<bool> Modes => new() { true, false };

    private static AccessBuilder Who(bool ownerScoped)
        => new() { UserId = Me, OwnerScopedProjects = ownerScoped ? new HashSet<int> { Project } : new HashSet<int>() };

    private static AccessBuilder Admin(bool ownerScoped) => Who(ownerScoped).Permission(AccessProfile.AdministerAllPermission);

    private static (AccessProfile Profile, AdminBypassJournal Journal) Armed(AccessBuilder builder)
    {
        var journal = new AdminBypassJournal();
        return (builder.Build().ForAdministrator(new HashSet<int> { Project }, journal), journal);
    }

    private static CellAccessContext Cell(
        PeriodState period = PeriodState.Open, DocumentStatus sheet = DocumentStatus.Draft,
        ProjectStatus project = ProjectStatus.Active, bool computed = false)
        => AccessBuilder.Cell(period: period, sheet: sheet, project: project, computed: computed) with
        {
            DocumentOwnerUserId = Other, Period = Period, SheetCode = "S1",
        };

    private static AdminBypassNote Note(AdminBypassKind kind) => new(kind, Project, AccessBuilder.SheetId, Period.Value);

    [Theory]
    [MemberData(nameof(Modes))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Закритий_період_правка_й_подання_адміністратора_зі_слідом_решті_відмова(bool ownerScoped)
    {
        var (admin, journal) = Armed(Admin(ownerScoped));
        Assert.True(EditRules.CanEdit(admin, Cell(PeriodState.Closed)).IsAllowed);
        Assert.Equal(Note(AdminBypassKind.ClosedPeriod), Assert.Single(journal.Pending));

        (admin, journal) = Armed(Admin(ownerScoped));
        Assert.True(EditRules.CanSubmit(admin, Cell(PeriodState.Closed) with { TableDefId = 0, ColumnDefId = 0 }, false).IsAllowed);
        Assert.Equal(Note(AdminBypassKind.ClosedPeriod), Assert.Single(journal.Pending));

        // Відкритий період — не обхід: сліду немає.
        (admin, journal) = Armed(Admin(ownerScoped));
        Assert.True(EditRules.CanEdit(admin, Cell()).IsAllowed);
        Assert.Empty(journal.Pending);

        // Решта: Manage із правами супервізора — як було.
        var manager = Who(ownerScoped).Grant(ResourceKind.Project, Project, GrantLevel.Manage)
            .Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        Assert.Equal(EditDenyReason.PeriodClosed, EditRules.CanEdit(manager, Cell(PeriodState.Closed)).Reason);
        Assert.Equal(EditDenyReason.PeriodClosed, EditRules.CanSubmit(manager, Cell(PeriodState.Closed), false).Reason);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Тверді_відмови_лишаються_й_адміністраторові(bool ownerScoped)
    {
        var admin = Admin(ownerScoped).Build();

        Assert.Equal(EditDenyReason.ProjectArchived, EditRules.CanEdit(admin, Cell(PeriodState.Closed, project: ProjectStatus.Archived)).Reason);
        Assert.Equal(EditDenyReason.ProjectArchived, EditRules.CanSubmit(admin, Cell(PeriodState.Closed, project: ProjectStatus.Archived), false).Reason);
        Assert.Equal(EditDenyReason.ArchivingInProgress, EditRules.CanEdit(admin, Cell(PeriodState.Closed) with { IsArchiving = true }).Reason);
        Assert.Equal(EditDenyReason.PeriodNotOpenYet, EditRules.CanEdit(admin, Cell(PeriodState.Scheduled)).Reason);
        Assert.Equal(EditDenyReason.DocumentApproved, EditRules.CanEdit(admin, Cell(sheet: DocumentStatus.Approved)).Reason);
        Assert.Equal(EditDenyReason.CalculatedCell, EditRules.CanEdit(admin, Cell(computed: true)).Reason);
        Assert.Equal(EditDenyReason.RowLocked, EditRules.CanEdit(admin, Cell() with { RowLockedByOther = true }).Reason);
        Assert.Equal(EditDenyReason.BusinessRule, EditRules.CanSubmit(admin, Cell(PeriodState.Closed), hasBlockingErrors: true).Reason);
        Assert.Equal(EditDenyReason.SimulationReadOnly, EditRules.CanEdit(Admin(ownerScoped).Build(simulation: true), Cell(PeriodState.Closed)).Reason);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Явна_заборона_на_адміністратора_не_діє_й_лишає_слід_решті_діє(bool ownerScoped)
    {
        foreach (var (kind, id) in new[]
                 {
                     (ResourceKind.Project, Project), (ResourceKind.Sheet, AccessBuilder.SheetId),
                     (ResourceKind.Table, AccessBuilder.TableId), (ResourceKind.Column, AccessBuilder.ColumnId),
                 })
        {
            var (admin, journal) = Armed(Admin(ownerScoped).Deny(kind, id));
            Assert.Equal(GrantLevel.Manage, EditRules.Effective(admin, Cell()));
            Assert.Equal(Note(AdminBypassKind.Deny), Assert.Single(journal.Pending));
            Assert.False(admin.DeniesProject(Project));
            Assert.Empty(admin.DeniedProjectIds());

            var denied = Who(ownerScoped).Grant(ResourceKind.Project, Project, GrantLevel.Manage)
                .Permission(AccessProfile.ViewAllPermission).Deny(kind, id).Build();
            Assert.Equal(GrantLevel.None, EditRules.Effective(denied, Cell() with { DocumentOwnerUserId = Me }));
        }

        // Рівень проєкту (команди проєкту): заборону знято, слід — без аркуша; інший проєкт — без сліду.
        var (project, notes) = Armed(Admin(ownerScoped).Deny(ResourceKind.Project, Project));
        Assert.Equal(GrantLevel.Manage, project.LevelFor(ResourceKind.Project, Project));
        Assert.Equal(new AdminBypassNote(AdminBypassKind.Deny, Project), Assert.Single(notes.Pending));
        Assert.Equal(GrantLevel.Manage, project.LevelFor(ResourceKind.Project, 555));
        Assert.Single(notes.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Заборони_ролей_з_областю_звужених_і_довідників_на_адміністратора_не_діють(bool onlyNarrowed)
    {
        var key = $"{ResourceKind.Sheet}:{AccessBuilder.SheetId}";
        var narrowed = new NarrowedAccess(
            new HashSet<string> { "S1" }, null, null, new Dictionary<string, GrantLevel>(), new HashSet<string> { key },
            new HashSet<int>(), new HashSet<string>());

        AccessProfile Profile(params string[] permissions) => new()
        {
            CacheKey = "k",
            UserId = Me,
            SecurityStamp = "s",
            Permissions = permissions.ToHashSet(),
            Grants = new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{Project}"] = GrantLevel.Manage },
            Denies = new HashSet<string> { "Registry:5" },
            RoleIds = new HashSet<int>(),
            OwnerScopedProjectIds = new HashSet<int>(),
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [Project] = new ScopedProjectAccess(
                    new Dictionary<string, GrantLevel>(), onlyNarrowed ? new HashSet<string>() : new HashSet<string> { key },
                    new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed = onlyNarrowed ? [narrowed] : [],
                    RegistryDenies = new HashSet<int> { 6 },
                },
            },
        };

        Assert.Equal(GrantLevel.None, EditRules.Effective(Profile(), Cell()));
        var journal = new AdminBypassJournal();
        var admin = Profile(AccessProfile.AdministerAllPermission).ForAdministrator(new HashSet<int> { Project }, journal);
        Assert.Equal(GrantLevel.Manage, EditRules.Effective(admin, Cell()));
        Assert.Equal(Note(AdminBypassKind.Deny), Assert.Single(journal.Pending));

        // Аркуш без заборони — обходу не було.
        journal.Clear();
        EditRules.Effective(admin, Cell() with { SheetCode = "S2", SheetDefId = 21 });
        Assert.Empty(journal.Pending);

        Assert.Empty(admin.Denies);
        Assert.Empty(admin.Scoped[Project].Denies);
        Assert.Empty(admin.Scoped[Project].RegistryDenies);
        Assert.All(admin.Scoped[Project].Narrowed, l => Assert.Empty(l.Denies));
        Assert.Single(admin.DeclaredDenies);
        Assert.Single(admin.DeclaredScoped[Project].RegistryDenies);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Власна_робота_AC17_адміністратор_зі_слідом_супервізор_ні()
    {
        var work = Cell(sheet: DocumentStatus.Submitted) with { TableDefId = 0, ColumnDefId = 0, WorksOnSheetAsParticipant = true };

        var (admin, journal) = Armed(Admin(ownerScoped: true));
        Assert.True(EditRules.CanApprove(admin, work).IsAllowed);
        Assert.Equal(Note(AdminBypassKind.OwnWork), Assert.Single(journal.Pending));

        // Не виконавець — не обхід.
        (admin, journal) = Armed(Admin(ownerScoped: true));
        Assert.True(EditRules.CanApprove(admin, work with { WorksOnSheetAsParticipant = false }).IsAllowed);
        Assert.Empty(journal.Pending);

        var supervisor = Who(ownerScoped: true)
            .Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission).Build();
        Assert.False(EditRules.CanApprove(supervisor, work).IsAllowed);

        // Отримувач передачі валідовує власну роботу — теж обхід зі слідом.
        var document = new EditAssignmentDocumentRef(1, Project, "DOC-1", Other, ProjectStatus.Active, false);
        var assignment = new EditAssignment(
            1, EditAssignmentSlice.Create("S1", null, null, null), false, Other, Guid.NewGuid(), Other, DateTime.UnixEpoch);
        (admin, journal) = Armed(Admin(ownerScoped: true));
        EditAssignmentAccess.RequireReviewer(admin, document, assignment);
        Assert.Empty(journal.Pending);
        assignment.AddRecipient(Me, Other, DateTime.UnixEpoch);
        EditAssignmentAccess.RequireReviewer(admin, document, assignment);
        Assert.Equal(new AdminBypassNote(AdminBypassKind.OwnWork, Project), Assert.Single(journal.Pending));
        Assert.Throws<AccessDeniedException>(() => EditAssignmentAccess.RequireReviewer(supervisor, document, assignment));
    }

    /// <summary>
    /// ✎ b25a: сід дає SystemAdministrator ще й ActAsDeputy/ViewAll/ApproveAny ('%'), але адміністратор — не заступник:
    /// обхід власної роботи лишає слід (рівно один), ексклюзивний зріз виконавця його замикає, як до заступництва.
    /// ⛔ Мутація: прибрати <c>!AdministersAll</c> з <see cref="AccessProfile.ActsAsDeputyIn"/> — обидва твердження червоні.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Адміністратор_із_правами_заступника_не_заступник_слід_і_замок_лишаються()
    {
        AccessBuilder FullAdmin() => Admin(ownerScoped: true)
            .Permission(AccessProfile.ActAsDeputyPermission)
            .Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission);

        var work = Cell(sheet: DocumentStatus.Submitted) with { TableDefId = 0, ColumnDefId = 0, WorksOnSheetAsParticipant = true };
        var (admin, journal) = Armed(FullAdmin());
        Assert.False(admin.ActsAsDeputyIn(Project));
        Assert.True(EditRules.CanApprove(admin, work).IsAllowed);
        Assert.Equal(Note(AdminBypassKind.OwnWork), Assert.Single(journal.Pending));

        var now = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var fact = new EditAssignmentFact(
            "F1", null, null, null, IsExclusive: true, IsValidated: false, DelegatorActive: true, DelegatedByUserId: Other,
            ExpiresAt: null, MyProgress: null, GrantLevel.Write);
        var slice = new EditSliceFacts("F1", "T1", new PeriodKey(202603), ColumnIsMonth: false, ColumnMonthNumber: null);
        Assert.Equal(
            EditDenyReason.LockedByOwner,
            EditAssignmentGuard.Evaluate(Me, Other, false, [fact], slice, now, admin.ActsAsDeputyIn(Project)).Lock);

        // Заступник без адміністрування — як було.
        var deputy = Who(ownerScoped: true)
            .Permission(AccessProfile.ActAsDeputyPermission).Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission).Build();
        Assert.True(deputy.ActsAsDeputyIn(Project));
        Assert.True(EditRules.CanApprove(deputy, work).IsAllowed);
        Assert.Equal(
            EditDenyReason.None,
            EditAssignmentGuard.Evaluate(Me, Other, false, [fact], slice, now, deputy.ActsAsDeputyIn(Project)).Lock);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Роль_кроку_маршруту_Legacy_адміністратор_зі_слідом_решта_ні()
    {
        var submitted = Cell(sheet: DocumentStatus.Submitted) with { TableDefId = 0, ColumnDefId = 0 };

        var (admin, journal) = Armed(Admin(ownerScoped: false));
        Assert.True(EditRules.CanApprove(admin, submitted, requiredRoleId: 3, alternativeRoleId: 4).IsAllowed);
        Assert.True(EditRules.CanReopen(admin, submitted, requiredRoleId: 3).IsAllowed);
        Assert.Equal(Note(AdminBypassKind.StepRole), Assert.Single(journal.Pending));

        // Має роль кроку або маршруту немає — не обхід.
        (admin, journal) = Armed(Admin(ownerScoped: false).Role(3));
        Assert.True(EditRules.CanApprove(admin, submitted, requiredRoleId: 3).IsAllowed);
        Assert.True(EditRules.CanApprove(admin, submitted).IsAllowed);
        Assert.Empty(journal.Pending);

        var approver = Who(ownerScoped: false).Grant(ResourceKind.Project, Project, GrantLevel.Manage).Build();
        Assert.False(EditRules.CanApprove(approver, submitted, requiredRoleId: 3).IsAllowed);
        Assert.False(EditRules.CanReopen(approver, submitted, requiredRoleId: 3).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Повернення_аркуша_в_закритому_періоді_адміністратор_так_архів_ні()
    {
        var closed = TestPeriods.Closed(Project, Period);
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.LockPeriodAsync(1, Period, Arg.Any<CancellationToken>()).Returns(closed);

        var (admin, journal) = Armed(Admin(ownerScoped: false));
        await ClosedPeriodGuard.RequireNotClosedAsync(workflow, 1, Period, DateTime.UnixEpoch, admin, Project, default);
        Assert.Equal(new AdminBypassNote(AdminBypassKind.ClosedPeriod, Project, 0, Period.Value), Assert.Single(journal.Pending));

        var other = Who(ownerScoped: false).Grant(ResourceKind.Project, Project, GrantLevel.Manage).Build();
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => ClosedPeriodGuard.RequireNotClosedAsync(workflow, 1, Period, DateTime.UnixEpoch, other, Project, default));
        Assert.Equal("err.ECR-PRD-4223.reopenPeriodFirst", refused.Details!["messageKey"]);

        workflow.IsDocumentProjectArchivedOrArchivingAsync(1, Arg.Any<CancellationToken>()).Returns(true);
        refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => ClosedPeriodGuard.RequireNotClosedAsync(workflow, 1, Period, DateTime.UnixEpoch, admin, Project, default));
        Assert.Equal("err.ECR-PRD-4223.projectArchived", refused.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Подання_закритий_період_у_переліку_адміністратора_але_не_цільовий()
    {
        var calendar = new SubmissionCalendar(
            ProjectStatus.Active, false, PeriodKind.Monthly,
            [
                new SubmissionCalendarPeriod(202601, PeriodState.Closed, DocumentStatus.Draft),
                new SubmissionCalendarPeriod(202602, PeriodState.Open, DocumentStatus.Draft),
                new SubmissionCalendarPeriod(202603, PeriodState.Scheduled, DocumentStatus.Draft),
            ]);

        var admin = SubmissionPeriodSelector.Choose(calendar, includeClosed: true);
        Assert.Equal([202601, 202602], admin.Periods.Select(p => p.PeriodKey));
        Assert.True(admin.Periods[0].Submittable);
        Assert.Equal(202602, admin.TargetPeriodKey);
        Assert.Null(admin.NextPeriodKey);
        Assert.Equal([202602], SubmissionPeriodSelector.Choose(calendar).Periods.Select(p => p.PeriodKey));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Копії_профілю_не_втрачають_оголошених_заборон()
    {
        var admin = Admin(ownerScoped: true).Deny(ResourceKind.Project, Project).Build();
        var integration = new AccessProfile
        {
            CacheKey = "integration",
            UserId = Me,
            SecurityStamp = "s",
            Permissions = admin.Permissions,
            Grants = admin.Grants,
            Denies = admin.DeclaredDenies,
            RoleIds = admin.RoleIds,
            OwnerScopedProjectIds = admin.OwnerScopedProjectIds,
            IsIntegrationWriter = true,
        };
        Assert.False(integration.AdministersAll);
        Assert.True(integration.DeniesProject(Project));
        Assert.False(integration.Bypasses(AdminBypassKind.ClosedPeriod, Project));
        Assert.Equal(GrantLevel.None, EditRules.Effective(integration, Cell()));
        Assert.Equal(EditDenyReason.PeriodClosed, EditRules.CanEdit(integration, Cell(PeriodState.Closed)).Reason);

        var participant = new AccessBuilder { UserId = Me, Participant = true }
            .Permission(AccessProfile.AdministerAllPermission).Deny(ResourceKind.Project, Project).Build();
        Assert.Single(participant.WithoutParticipations().DeclaredDenies);

        // Не адміністратор — той самий об'єкт, без набору проєктів і журналу.
        var plain = Who(ownerScoped: false).Build();
        Assert.Same(plain, plain.ForAdministrator(new HashSet<int> { Project }, new AdminBypassJournal()));
        Assert.Empty(plain.ProjectsSeenWithoutGrant());
        Assert.Equal([Project], Admin(false).Build().ForAdministrator(new HashSet<int> { Project }, null).ProjectsSeenWithoutGrant());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Журнал_одна_подія_на_дію_читання_без_сліду_без_обходу_нічого()
    {
        var audit = Substitute.For<IAuditWriter>();
        SecurityEventRecord? written = null;
        audit.WriteSecurityEventAsync(Arg.Do<SecurityEventRecord>(e => written = e), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Me);
        user.CorrelationId.Returns("corr-1");
        var journal = new AdminBypassJournal();
        var recorder = new AdminBypassRecorder(journal, audit, new TestClock(DateTime.UnixEpoch), user);

        await recorder.WriteAsync(default);
        Assert.Null(written);

        for (var i = 0; i < 1000; i++)
        {
            journal.Note(Note(AdminBypassKind.ClosedPeriod));
        }

        journal.Note(Note(AdminBypassKind.Deny));
        Assert.True(recorder.HasPending);
        await recorder.WriteAsync(default);
        recorder.Committed();
        await recorder.WriteAsync(default);

        await audit.Received(1).WriteSecurityEventAsync(Arg.Any<SecurityEventRecord>(), Arg.Any<CancellationToken>());
        Assert.Equal((AdminBypassRecorder.EventType, Me, "corr-1"), (written!.EventType, written.ChangedByUserId, written.CorrelationId));
        Assert.Contains("\"bypass\":[\"ClosedPeriod\",\"Deny\"]", written.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"scopeCount\":2", written.DetailsJson, StringComparison.Ordinal);
        Assert.Contains("\"periodKey\":202601", written.DetailsJson, StringComparison.Ordinal);

        // Відкат: до Committed обходи лишаються (повтор транзакції запише їх знову).
        journal.Note(Note(AdminBypassKind.OwnWork));
        await recorder.WriteAsync(default);
        Assert.True(recorder.HasPending);

        // Читання: журнал знято з обліку.
        journal.Disarm();
        journal.Note(Note(AdminBypassKind.ClosedPeriod));
        Assert.False(recorder.HasPending);
    }

    /// <summary>✎ access-med AC-1 (M1): заборона довідника не діє на адміністратора й лишає слід; решті діє; чужий довідник — без сліду.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public void Заборона_довідника_на_адміністратора_не_діє_і_лишає_слід(bool viaProject)
    {
        var (admin, journal) = Armed(Admin(false).Deny(ResourceKind.Registry, 5));
        Assert.False(viaProject ? RegistryAccess.IsDeniedIn(admin, 5, Project) : RegistryAccess.IsDenied(admin, 5));
        Assert.Contains(new AdminBypassNote(AdminBypassKind.Deny, viaProject ? Project : 0), journal.Pending);

        // Довідник без заборони — обходу не було.
        journal.Clear();
        Assert.False(RegistryAccess.IsDenied(admin, 6));
        Assert.Empty(journal.Pending);

        // Перелік заборонених: адміністратор — порожній, слід є.
        Assert.Empty(RegistryAccess.DeniedIds(admin));
        Assert.Equal(new AdminBypassNote(AdminBypassKind.Deny, 0), Assert.Single(journal.Pending));

        // Решта: заборона діє.
        var denied = Who(false).Permission("Registry.View").Deny(ResourceKind.Registry, 5).Build();
        Assert.True(RegistryAccess.IsDenied(denied, 5));
        Assert.Equal([5], RegistryAccess.DeniedIds(denied));
    }

    private static class TestPeriods
    {
        public static Domain.Entities.Documents.Period Closed(int projectId, PeriodKey key)
        {
            var period = new Domain.Entities.Documents.Period(
                projectId, key, 1, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
            period.AdvanceTo(PeriodState.Closed, DateTime.UnixEpoch);
            return period;
        }
    }
}

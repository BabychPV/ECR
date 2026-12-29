using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Projects.Rollover;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P2): листи «рік не готовий» / «заархівовано» — перелік аркушів із посиланнями, мова
/// адресата, адресати (власник → ролі з керуванням, без переліку переходу року), приборкання повторів (відбиток причин +
/// 7 днів).
/// </summary>
/// <remarks>
/// Мутації (локально, 15.12): без раннього виходу «ті самі причини» / відбиток не звіряється / 70 днів замість 7 — червоний
/// «Ті_самі_причини…»; адресати через повний <c>ResolveAsync</c> (перелік переходу року) — червоний «Без_активного_власника…»;
/// «не готовий» без <c>SaveChanges</c> у транзакції чи «заархівовано» після <c>SaveChanges</c> — червоний
/// <c>ArchiveReadinessTests.Листи_автопозначки_в_транзакції…</c> і (перше) два тести <c>ArchiveReadinessMailTests</c>.
/// </remarks>
public sealed class ArchiveReadinessMailNotifierTests
{
    private const int ProjectId = 70;
    private const int Owner = 5;

    private static readonly DateTime Now = new(2027, 3, 1, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2027, 2, 15, 0, 0, 0, DateTimeKind.Utc);

    private readonly IProjectRolloverRecipientStore _projects = Substitute.For<IProjectRolloverRecipientStore>();
    private readonly ISheetWorkflowMailStore _mailboxes = Substitute.For<ISheetWorkflowMailStore>();
    private readonly INotificationOutbox _outbox = Substitute.For<INotificationOutbox>();
    private readonly FakeNotices _notices = new();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly List<(string Code, string Subject, string Body, string? To)> _queued = [];

    private readonly FakeUiStringCatalog _catalog = new FakeUiStringCatalog()
        .Add("en", ArchiveReadinessMailNotifier.NotReadySubjectKey, "Project {code} not ready")
        .Add("en", ArchiveReadinessMailNotifier.NotReadyBodyKey, "Reasons: {reasons}. Sheets ({count}):{sheets}Open {link}")
        .Add("en", ArchiveReadinessMailNotifier.SheetLineKey, "- {document} / {sheet} ({period}): {status} - {link}")
        .Add("en", ArchiveReadinessMailNotifier.StatusReturnedKey, "returned for rework")
        .Add("en", ArchiveReadinessMailNotifier.StatusSubmittedKey, "submitted, not approved")
        .Add("en", ArchiveReadinessMailNotifier.MoreSheetsKey, "... and {count} more")
        .Add("en", ArchiveReadinessMailNotifier.NotShownKey, "... and {count} more, not shown to you")
        .Add("en", ArchiveReadinessMailNotifier.ReasonKey(ArchiveBlocker.Returned), "returned sheets")
        .Add("en", ArchiveReadinessMailNotifier.ReasonKey(ArchiveBlocker.SubmittedNotApproved), "unapproved sheets")
        .Add("en", ArchiveReadinessMailNotifier.ArchivedSubjectKey, "Project {code} archived")
        .Add("en", ArchiveReadinessMailNotifier.ArchivedBodyKey, "Archived {code}: {link}")
        .Add("ru", ArchiveReadinessMailNotifier.NotReadySubjectKey, "Проект {code} не готов")
        .Add("ru", ArchiveReadinessMailNotifier.NotReadyBodyKey, "Причины: {reasons}.{sheets}")
        .Add("ru", ArchiveReadinessMailNotifier.SheetLineKey, "- {document} {sheet} {period}: {status}")
        .Add("ru", ArchiveReadinessMailNotifier.StatusReturnedKey, "возвращён")
        .Add("ru", ArchiveReadinessMailNotifier.StatusSubmittedKey, "подан, не согласован")
        .Add("ru", ArchiveReadinessMailNotifier.ReasonKey(ArchiveBlocker.Returned), "возвращённые листы")
        .Add("ru", ArchiveReadinessMailNotifier.ReasonKey(ArchiveBlocker.SubmittedNotApproved), "несогласованные листы");

    public ArchiveReadinessMailNotifierTests()
    {
        _clock.UtcNow.Returns(Now);
        _projects.OwnerAsync(ProjectId, Arg.Any<CancellationToken>()).Returns((int?)Owner);
        _projects.UsersAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(0)
                .Select(id => new ProjectRolloverUserCard(id, $"u{id}", $"User {id}", $"u{id}@example.test", true)).ToList());
        _projects.ProjectLink(ProjectId).Returns("/projects/70/lifecycle");
        _mailboxes.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(0)
                .Select(id => new SheetMailbox(id, $"u{id}@example.test", id == Owner ? "en" : "ru")).ToList());
        _mailboxes.SheetLink(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<string>())
            .Returns(call => $"/documents/{call.ArgAt<long>(0)}?periodKey={call.ArgAt<PeriodKey>(1).Value}");
        _outbox.EnqueueAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _queued.Add((call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<string?>(3)));
                return Task.CompletedTask;
            });
    }

    private ArchiveReadinessMailNotifier Notifier()
        => new(new ProjectRolloverRecipientResolver(_projects), _projects, _mailboxes, _catalog, _outbox, _notices, _clock);

    private static SheetPeriodStatus Sheet(int status, long documentId = 1, long sheetId = 100, int periodKey = 202601, short copy = 1)
        => new(
            documentId, $"DOC-{documentId}", sheetId, "F1", new LocalizedText(new Dictionary<string, string> { ["en"] = "F1" }),
            copy, periodKey, status, NoWorkflow: false, Waived: false, EverSubmitted: true);

    private static ArchiveReadiness Readiness(IReadOnlyList<SheetPeriodStatus> sheets, int recalcs = 0)
        => ArchiveReadinessRule.Evaluate(new ArchiveReadinessFacts(Now, WindowEnd, [], new ArchiveReadinessData(sheets, [], recalcs, 0)));

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Лист_не_готовий_перелічує_аркуші_зі_станом_і_посиланням_власнику_його_мовою()
    {
        var readiness = Readiness([Sheet(0, 1, 100, 202601), Sheet(1, 2, 200, 202602, copy: 2)]);

        await Notifier().NotReadyAsync(ProjectId, "P-2026", readiness, CancellationToken.None);

        var mail = Assert.Single(_queued);
        Assert.Equal((ArchiveReadinessMailNotifier.NotReadyEventCode, "Project P-2026 not ready", "u5@example.test"), (mail.Code, mail.Subject, mail.To));
        Assert.Equal(
            "Reasons: returned sheets; unapproved sheets. Sheets (2):\n"
            + "- DOC-2 / F1 #2 (202602): submitted, not approved - /documents/2?periodKey=202602\n"
            + "- DOC-1 / F1 (202601): returned for rework - /documents/1?periodKey=202601\n"
            + "Open /projects/70/lifecycle",
            mail.Body);

        // ⛔ Відбиток причин записано разом із листом.
        var notice = Assert.Single(_notices.Rows);
        Assert.Equal((ProjectId, ArchiveNoticeKind.NotReady), notice.Key);
        Assert.Equal(ArchiveReadinessMailNotifier.BlockersHash(readiness), notice.Value.BlockersHash);
        Assert.Equal(Now, notice.Value.SentAt);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Понад_20_аркушів_хвіст_числом()
    {
        var sheets = Enumerable.Range(1, 23).Select(i => Sheet(0, i, 100 + i)).ToList();

        await Notifier().NotReadyAsync(ProjectId, "P", Readiness(sheets), CancellationToken.None);

        var body = Assert.Single(_queued).Body;
        Assert.Equal(ProjectArchiving.MaxListedSheets, body.Split('\n').Count(l => l.StartsWith("- DOC-", StringComparison.Ordinal)));
        Assert.Contains("Sheets (23):", body, StringComparison.Ordinal);
        Assert.Contains("\n... and 3 more\n", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Ті_самі_причини_без_повтору_до_7_днів_зміна_причин_і_7_днів_дають_лист()
    {
        var notifier = Notifier();
        var readiness = Readiness([Sheet(0)], recalcs: 2);
        await notifier.NotReadyAsync(ProjectId, "P", readiness, CancellationToken.None);
        Assert.Single(_queued);

        // Наступні прогони: те саме (лічильник перерахунків інший — лише факт входить у відбиток).
        _clock.UtcNow.Returns(Now.AddDays(6).AddHours(23));
        await notifier.NotReadyAsync(ProjectId, "P", Readiness([Sheet(0)], recalcs: 5), CancellationToken.None);
        Assert.Single(_queued);

        // Аркуш подано: причини змінились — лист одразу.
        _clock.UtcNow.Returns(Now.AddDays(1));
        await notifier.NotReadyAsync(ProjectId, "P", Readiness([Sheet(1)], recalcs: 5), CancellationToken.None);
        Assert.Equal(2, _queued.Count);
        Assert.Contains("submitted, not approved", _queued[1].Body, StringComparison.Ordinal);

        // Ті самі причини: 7 днів від ОСТАННЬОГО листа — ще ні, а за мить після — так.
        _clock.UtcNow.Returns(Now.AddDays(8).AddMinutes(-1));
        await notifier.NotReadyAsync(ProjectId, "P", Readiness([Sheet(1)], recalcs: 1), CancellationToken.None);
        Assert.Equal(2, _queued.Count);
        _clock.UtcNow.Returns(Now.AddDays(8));
        await notifier.NotReadyAsync(ProjectId, "P", Readiness([Sheet(1)], recalcs: 1), CancellationToken.None);
        Assert.Equal(3, _queued.Count);
        Assert.Equal(Now.AddDays(8), _notices.Rows[(ProjectId, ArchiveNoticeKind.NotReady)].SentAt);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Відбиток_не_залежить_від_порядку_і_бачить_кожен_аркуш()
    {
        var a = Readiness([Sheet(0, 1, 100), Sheet(0, 2, 200)]);
        var b = Readiness([Sheet(0, 2, 200), Sheet(0, 1, 100)]);
        Assert.Equal(ArchiveReadinessMailNotifier.BlockersHash(a), ArchiveReadinessMailNotifier.BlockersHash(b));
        Assert.Equal(32, ArchiveReadinessMailNotifier.BlockersHash(a).Length);
        Assert.NotEqual(ArchiveReadinessMailNotifier.BlockersHash(a), ArchiveReadinessMailNotifier.BlockersHash(Readiness([Sheet(0, 1, 100)])));
        Assert.NotEqual(
            ArchiveReadinessMailNotifier.BlockersHash(a),
            ArchiveReadinessMailNotifier.BlockersHash(Readiness([Sheet(0, 1, 100), Sheet(0, 2, 200, 202602)])));
        Assert.NotEqual(
            ArchiveReadinessMailNotifier.BlockersHash(Readiness([Sheet(0)])),
            ArchiveReadinessMailNotifier.BlockersHash(Readiness([Sheet(0)], recalcs: 1)));
    }

    /// <summary>
    /// Перейменування 16.12 (<c>NotSubmitted</c> → <see cref="ArchiveBlocker.Returned"/>) не змінює відбитків, збережених у
    /// <c>sys_ecr.ArchiveNotice</c>: причина входить давнім словом, інакше кожен проєкт із повернутими аркушами отримав би
    /// позачерговий лист. Мутація: <c>"B:" + b</c> без підміни — червоний.
    /// </summary>
    [Fact]
    [Trait("Requirement", "project-window")]
    public void Відбиток_повернутих_той_самий_що_до_перейменування()
    {
        var readiness = Readiness([Sheet(0)]);

        Assert.Equal([ArchiveBlocker.Returned], readiness.Blockers(ArchiveMode.Automatic));
        Assert.Equal(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("B:NotSubmitted\nN:1|100|202601")),
            ArchiveReadinessMailNotifier.BlockersHash(readiness));
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_активного_власника_ролі_з_керуванням_кожному_своєю_мовою_перелік_переходу_року_не_читається()
    {
        _projects.OwnerAsync(ProjectId, Arg.Any<CancellationToken>()).Returns((int?)null);
        _projects.RolesWithPermissionAsync(ProjectRolloverRecipientResolver.ManagePermission, Arg.Any<CancellationToken>())
            .Returns([40]);
        _projects.RoleHoldersAsync(Arg.Is<IReadOnlyCollection<int>>(r => r.Single() == 40), ProjectId, Arg.Any<CancellationToken>())
            .Returns([Owner, 8]);

        await Notifier().NotReadyAsync(ProjectId, "P", Readiness([Sheet(0)]), CancellationToken.None);

        Assert.Equal(2, _queued.Count);
        Assert.Contains(_queued, m => m is { To: "u5@example.test", Subject: "Project P not ready" });
        Assert.Contains(_queued, m => m.To == "u8@example.test" && m.Subject == "Проект P не готов" && m.Body.Contains("возвращён", StringComparison.Ordinal));
        await _projects.DidNotReceiveWithAnyArgs().ListAsync(default, default);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Немає_адресата_з_поштою_відбиток_не_пишеться()
    {
        _mailboxes.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);

        await Notifier().NotReadyAsync(ProjectId, "P", Readiness([Sheet(0)]), CancellationToken.None);

        Assert.Empty(_queued);
        Assert.Empty(_notices.Rows);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Заархівовано_лист_і_відбиток_забуто()
    {
        await Notifier().NotReadyAsync(ProjectId, "P", Readiness([Sheet(0)]), CancellationToken.None);
        Assert.Single(_notices.Rows);

        await Notifier().ArchivedAsync(ProjectId, "P", CancellationToken.None);

        Assert.Equal(
            (ArchiveReadinessMailNotifier.ArchivedEventCode, "Project P archived", "Archived P: /projects/70/lifecycle"),
            (_queued[1].Code, _queued[1].Subject, _queued[1].Body));
        Assert.Empty(_notices.Rows);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public void Коди_подій_і_ключі_причин()
    {
        Assert.Equal(
            [
                "project.archive.notReady", "project.archive.archived",
                "archive.transfer.announced", "archive.transfer.done", "archive.transfer.deferred", "archive.transfer.failed",
                "archive.transfer.unarchived", "archive.transfer.restoreFailed", // ✎ P8a: повернення з архіву
                "archive.transfer.restoreAnnounced", "archive.transfer.restoreDeferred", // ✎ restore-tails: ніч повернення
                "archive.transfer.unarchivedWindowExtended", // ✎ restore-tails: вікно продовжено (П9)
                "archive.transfer.restoreRetrying", // ✎ restore-retry: збій, буде повтор наступної ночі
            ],
            ArchiveReadinessMailNotifier.EventCodes);
        Assert.Equal(
            "notifications.projectArchiveNotReady.reason.submittedNotApproved",
            ArchiveReadinessMailNotifier.ReasonKey(ArchiveBlocker.SubmittedNotApproved));
    }

    /// <summary>
    /// ✎ P7a: лист нічного перенесення — один на адресата, навіть коли він власник кількох проєктів року; код події і
    /// підстановки за видом; відбитків «не готовий» не чіпає.
    /// </summary>
    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Лист_перенесення_один_на_власника_кількох_проєктів_року()
    {
        _projects.OwnerAsync(71, Arg.Any<CancellationToken>()).Returns((int?)Owner);
        _catalog.Add("en", ArchiveReadinessMailNotifier.TransferSubjectKey(ArchiveTransferMail.Done), "Year {year} archived")
            .Add("en", ArchiveReadinessMailNotifier.TransferBodyKey(ArchiveTransferMail.Done), "{projects}: {rowsMoved} rows in {duration}");

        await Notifier().TransferAsync(
            ArchiveTransferMail.Done, [ProjectId, 71],
            new Dictionary<string, string> { ["year"] = "2060", ["projects"] = "P70, P71", ["rowsMoved"] = "12", ["duration"] = "00:01:02" },
            CancellationToken.None);

        var mail = Assert.Single(_queued);
        Assert.Equal(
            ("archive.transfer.done", "Year 2060 archived", "P70, P71: 12 rows in 00:01:02", "u5@example.test"),
            (mail.Code, mail.Subject, mail.Body, mail.To));
        Assert.Equal("notifications.archiveTransfer.deferred.subject", ArchiveReadinessMailNotifier.TransferSubjectKey(ArchiveTransferMail.Deferred));
        Assert.Empty(_notices.Rows);
    }

    /// <summary>
    /// ⛔ S-4 (аудит 17.12): лист перенесення року — кожному адресату лише коди проєктів, які ВІН бачить; власник, що проєкту
    /// не бачить (призначений довільно), листа не отримує зовсім.
    /// </summary>
    /// <remarks>Мутація (червоніє): без фільтра видимості в резолвері й нотифікаторі — один лист «P70, P72, P73» усім трьом.</remarks>
    [Fact]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "S-4")]
    public async Task Лист_перенесення_лише_з_проєктами_які_бачить_адресат()
    {
        _projects.OwnerAsync(72, Arg.Any<CancellationToken>()).Returns((int?)6);
        _projects.OwnerAsync(73, Arg.Any<CancellationToken>()).Returns((int?)8); // 8 без грантів, але явний власник P73 — бачить лише P73
        var access = Substitute.For<Ecr.Application.Security.IAccessDecisionService>();
        access.BuildProfileAsync(Owner, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Owner }.Grant(Ecr.Domain.Enums.ResourceKind.Project, ProjectId, Ecr.Domain.Enums.GrantLevel.Read).Build());
        access.BuildProfileAsync(6, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 6 }.Grant(Ecr.Domain.Enums.ResourceKind.Project, 72, Ecr.Domain.Enums.GrantLevel.Manage).Build());
        access.BuildProfileAsync(8, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 8 }.Build());
        _catalog.Add("en", ArchiveReadinessMailNotifier.TransferSubjectKey(ArchiveTransferMail.Done), "Year {year} archived")
            .Add("en", ArchiveReadinessMailNotifier.TransferBodyKey(ArchiveTransferMail.Done), "{projects}: {rowsMoved} rows")
            .Add("ru", ArchiveReadinessMailNotifier.TransferSubjectKey(ArchiveTransferMail.Done), "Год {year} в архиве")
            .Add("ru", ArchiveReadinessMailNotifier.TransferBodyKey(ArchiveTransferMail.Done), "{projects}: {rowsMoved} строк");
        var notifier = new ArchiveReadinessMailNotifier(
            new ProjectRolloverRecipientResolver(_projects, access), _projects, _mailboxes, _catalog, _outbox, _notices, _clock);

        await notifier.TransferAsync(
            ArchiveTransferMail.Done, [ProjectId, 72, 73],
            new Dictionary<string, string> { ["year"] = "2060", ["projects"] = "P70, P72, P73", ["rowsMoved"] = "12" },
            CancellationToken.None);

        Assert.Equal(
            [("u5@example.test", "P70: 12 rows"), ("u6@example.test", "P72: 12 строк"), ("u8@example.test", "P73: 12 строк")],
            _queued.Select(m => (m.To!, m.Body)).OrderBy(m => m.Item1));
    }

    /// <summary>H03: a move that a person can help says why and what to do; the number of the server stays for the reasons without a text.</summary>
    [Theory]
    [Trait("Finding", "H03")]
    [InlineData("SQL 50022", "busy: P70 2060")]
    [InlineData("SQL 50023", "no key: P70 2060")]
    [InlineData("SQL 50010", "failed: SQL 50010")]
    public async Task A_failed_move_tells_its_reason_in_words(string reason, string body)
    {
        _catalog.Add("en", "notifications.archiveTransfer.failed.subject", "Year {year} failed")
            .Add("en", "notifications.archiveTransfer.failed.body", "failed: {reason}")
            .Add("en", "notifications.archiveTransfer.failedInUse.body", "busy: {projects} {year}")
            .Add("en", "notifications.archiveTransfer.failedLostKey.body", "no key: {projects} {year}");

        await Notifier().TransferAsync(
            ArchiveTransferMail.Failed, [ProjectId],
            new Dictionary<string, string> { ["year"] = "2060", ["projects"] = "P70", ["reason"] = reason },
            CancellationToken.None);

        var mail = Assert.Single(_queued);
        Assert.Equal(("archive.transfer.failed", "Year 2060 failed", body), (mail.Code, mail.Subject, mail.Body));
    }

    /// <summary>H04: a return that waits for another session says so and what to do; work that did not finish keeps its text.</summary>
    [Theory]
    [Trait("Finding", "H04")]
    [InlineData("SQL 50025", "held: P70 2060")]
    [InlineData("job-1", "running: job-1")]
    public async Task A_postponed_return_tells_its_reason_in_words(string reason, string body)
    {
        _catalog.Add("en", "notifications.archiveTransfer.restoreDeferred.subject", "Return {year} postponed")
            .Add("en", "notifications.archiveTransfer.restoreDeferred.body", "running: {reason}")
            .Add("en", "notifications.archiveTransfer.restoreDeferredHeld.body", "held: {projects} {year}");

        await Notifier().RestoreAsync(
            ArchiveTransferMail.RestoreDeferred, ProjectId, Owner,
            new Dictionary<string, string> { ["year"] = "2060", ["projects"] = "P70", ["reason"] = reason },
            CancellationToken.None);

        var mail = Assert.Single(_queued);
        Assert.Equal(("archive.transfer.restoreDeferred", "Return 2060 postponed", body), (mail.Code, mail.Subject, mail.Body));
    }

    /// <summary>
    /// ✎ restore-tails: лист ночі повернення — тому, хто просив (навіть без керування проєктом), і власнику; кожному його
    /// мовою; той, хто просив, і є власником — один лист.
    /// </summary>
    /// <remarks>Мутація: без <c>requestedBy</c> в адресатах — червоний (лише лист власнику).</remarks>
    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Лист_ночі_повернення_тому_хто_просив_і_власнику()
    {
        const int requester = 12;
        _catalog.Add("en", ArchiveReadinessMailNotifier.TransferSubjectKey(ArchiveTransferMail.RestoreAnnounced), "{projects} returns tonight")
            .Add("en", ArchiveReadinessMailNotifier.TransferBodyKey(ArchiveTransferMail.RestoreAnnounced), "Year {year} at {startsAt}")
            .Add("ru", ArchiveReadinessMailNotifier.TransferSubjectKey(ArchiveTransferMail.RestoreAnnounced), "{projects} возвращается")
            .Add("ru", ArchiveReadinessMailNotifier.TransferBodyKey(ArchiveTransferMail.RestoreAnnounced), "Год {year} в {startsAt}");
        var args = new Dictionary<string, string> { ["year"] = "2026", ["projects"] = "P70", ["startsAt"] = "2027-03-02 04:00 UTC", ["reason"] = "" };

        await Notifier().RestoreAsync(ArchiveTransferMail.RestoreAnnounced, ProjectId, requester, args, CancellationToken.None);

        Assert.Equal(
            [
                ("archive.transfer.restoreAnnounced", "P70 возвращается", "Год 2026 в 2027-03-02 04:00 UTC", "u12@example.test"),
                ("archive.transfer.restoreAnnounced", "P70 returns tonight", "Year 2026 at 2027-03-02 04:00 UTC", "u5@example.test"),
            ],
            _queued.OrderBy(q => q.To, StringComparer.Ordinal));

        _queued.Clear();
        await Notifier().RestoreAsync(ArchiveTransferMail.RestoreAnnounced, ProjectId, Owner, args, CancellationToken.None);
        Assert.Equal("u5@example.test", Assert.Single(_queued).To);
        Assert.Equal("notifications.archiveTransfer.restoreDeferred.body", ArchiveReadinessMailNotifier.TransferBodyKey(ArchiveTransferMail.RestoreDeferred));
        Assert.Empty(_notices.Rows);
    }

    /// <summary>Сховище відбитків у пам'яті.</summary>
    private sealed class FakeNotices : IArchiveNoticeStore
    {
        public Dictionary<(int, ArchiveNoticeKind), ArchiveNotice> Rows { get; } = [];

        public Task<ArchiveNotice?> FindAsync(int projectId, ArchiveNoticeKind kind, CancellationToken ct)
            => Task.FromResult(Rows.GetValueOrDefault((projectId, kind)));

        public Task SaveAsync(int projectId, ArchiveNoticeKind kind, ArchiveNotice notice, CancellationToken ct)
        {
            Rows[(projectId, kind)] = notice;
            return Task.CompletedTask;
        }

        public Task ClearAsync(int projectId, CancellationToken ct)
        {
            foreach (var key in Rows.Keys.Where(k => k.Item1 == projectId).ToList())
            {
                Rows.Remove(key);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>F314: the period is named by the kind of the project, in the language of the reader.</summary>
    [Theory]
    [Trait("Finding", "F314")]
    [InlineData(PeriodKind.Monthly, "February 2026")]
    [InlineData(PeriodKind.Quarterly, "Q2 2026")]
    [InlineData(PeriodKind.Custom, "Period 2 of 2026")]
    public async Task The_mail_names_a_period_by_the_kind_of_the_project(PeriodKind kind, string expected)
    {
        _catalog.Add("en", "periods.monthOf", "{month} {year}").Add("en", "periods.month.2", "February")
            .Add("en", "periods.quarterOf", "Q{quarter} {year}").Add("en", "periods.customOf", "Period {sequence} of {year}");

        await Notifier().NotReadyAsync(
            ProjectId, "P", Readiness([Sheet(0, periodKey: 202602)]) with { PeriodKind = kind }, CancellationToken.None);

        Assert.Contains($"- DOC-1 / F1 ({expected}): returned", Assert.Single(_queued).Body, StringComparison.Ordinal);
    }

    /// <summary>M6: each person is told of the sheets that person sees on the page, and of their number.</summary>
    [Fact]
    [Trait("Finding", "M6")]
    public async Task Without_an_owner_each_person_is_told_of_the_sheets_that_person_sees()
    {
        const int Manager = 11;
        const int WithoutSheet = 12;
        const int WithoutDocument = 13;
        foreach (var user in new[] { Manager, WithoutSheet, WithoutDocument })
        {
            _mailboxes.MailboxesAsync(Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(user)), Arg.Any<CancellationToken>())
                .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(0).Select(id => new SheetMailbox(id, $"u{id}@example.test", "en")).ToList());
        }

        _projects.OwnerAsync(ProjectId, Arg.Any<CancellationToken>()).Returns((int?)null);
        _projects.RolesWithPermissionAsync(ProjectRolloverRecipientResolver.ManagePermission, Arg.Any<CancellationToken>()).Returns([40]);
        _projects.RoleHoldersAsync(Arg.Any<IReadOnlyCollection<int>>(), ProjectId, Arg.Any<CancellationToken>())
            .Returns([Manager, WithoutSheet, WithoutDocument]);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var profile = new AccessBuilder { UserId = call.Arg<int>() }.Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage);
                return (call.Arg<int>() == WithoutSheet ? profile.Deny(ResourceKind.Sheet, 902) : profile).Build();
            });
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(
                id => id,
                id => call.Arg<AccessProfile>().UserId == WithoutDocument && id == 1 ? EditDecision.Deny(EditDenyReason.NoGrant) : EditDecision.Allow()));
        access.ReadScopesAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(
                id => id, _ => DocumentReadScope.For(call.Arg<AccessProfile>(), ProjectId, TwoSheets())));
        var notifier = new ArchiveReadinessMailNotifier(
            new ProjectRolloverRecipientResolver(_projects, access), _projects, _mailboxes, _catalog, _outbox, _notices, _clock);

        await notifier.NotReadyAsync(
            ProjectId, "P", Readiness([Sheet(0, 1, 100), Sheet(0, 2, 200) with { SheetCode = "F2" }]), CancellationToken.None);

        string BodyOf(int user) => Assert.Single(_queued, q => q.To!.Split(',').Contains($"u{user}@example.test")).Body;
        Assert.Contains("Sheets (2):\n- DOC-1 / F1 (202601)", BodyOf(Manager), StringComparison.Ordinal);
        Assert.Contains("- DOC-2 / F2 (202601)", BodyOf(Manager), StringComparison.Ordinal);
        Assert.Contains("Sheets (2):\n- DOC-1 / F1 (202601)", BodyOf(WithoutSheet), StringComparison.Ordinal);
        Assert.DoesNotContain("F2", BodyOf(WithoutSheet), StringComparison.Ordinal);
        Assert.Contains("Sheets (2):\n- DOC-2 / F2 (202601)", BodyOf(WithoutDocument), StringComparison.Ordinal);
        Assert.DoesNotContain("DOC-1", BodyOf(WithoutDocument), StringComparison.Ordinal);
        Assert.Single(_notices.Rows);
    }

    /// <summary>
    /// Every manager is denied the sheets, and a recalculation holds the year too: each is told the reasons and the number, and the next run, with the same
    /// reasons, reads no rights.
    /// </summary>
    [Fact]
    public async Task Who_sees_none_of_the_sheets_is_told_the_reasons_and_the_number_once()
    {
        _projects.OwnerAsync(ProjectId, Arg.Any<CancellationToken>()).Returns((int?)null);
        _projects.RolesWithPermissionAsync(ProjectRolloverRecipientResolver.ManagePermission, Arg.Any<CancellationToken>()).Returns([40]);
        _projects.RoleHoldersAsync(Arg.Any<IReadOnlyCollection<int>>(), ProjectId, Arg.Any<CancellationToken>()).Returns([11, 12]);
        var (notifier, access) = WithoutF1();
        var readiness = Readiness([Sheet(0, 1, 100), Sheet(1, 2, 200)], recalcs: 1);

        await notifier.NotReadyAsync(ProjectId, "P", readiness, CancellationToken.None);

        var mail = Assert.Single(_queued);
        Assert.Equal("u11@example.test,u12@example.test", mail.To);
        Assert.Contains("unapproved sheets", mail.Body, StringComparison.Ordinal);
        Assert.Contains(ArchiveReadinessMailNotifier.ReasonKey(ArchiveBlocker.Recalculations), mail.Body, StringComparison.Ordinal);
        Assert.Contains("Sheets (2):\n... and 2 more, not shown to you\nOpen", mail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("DOC-", mail.Body, StringComparison.Ordinal);
        Assert.Single(_notices.Rows);

        access.ClearReceivedCalls();
        await notifier.NotReadyAsync(ProjectId, "P", readiness, CancellationToken.None);

        Assert.Single(_queued);
        Assert.Empty(access.ReceivedCalls());
    }

    /// <summary>Nobody has an address: no rights to sheets are read, and the notice is not recorded, so that the mail goes once an address is entered.</summary>
    [Fact]
    public async Task Without_an_address_no_rights_are_read_and_nothing_is_recorded()
    {
        var (notifier, access) = WithoutF1();
        _mailboxes.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);

        await notifier.NotReadyAsync(ProjectId, "P", Readiness([Sheet(0, 1, 100)]), CancellationToken.None);

        Assert.Empty(access.ReceivedCalls());
        Assert.Empty(_queued);
        Assert.Empty(_notices.Rows);
    }

    /// <summary>The owner named in the project is always written to, by the same rule: the sheets the owner sees and the number of the others.</summary>
    [Theory]
    [InlineData("F2", "Sheets (2):\n- DOC-2 / F2 (202601): submitted, not approved - /documents/2?periodKey=202601\n... and 1 more, not shown to you\nOpen")]
    [InlineData("F1", "Sheets (2):\n... and 2 more, not shown to you\nOpen")]
    public async Task The_owner_is_told_of_the_sheets_the_owner_sees_and_of_the_number_of_the_rest(string second, string list)
    {
        var (notifier, _) = WithoutF1();

        await notifier.NotReadyAsync(
            ProjectId, "P", Readiness([Sheet(0, 1, 100), Sheet(1, 2, 200) with { SheetCode = second }]), CancellationToken.None);

        var mail = Assert.Single(_queued);
        Assert.Equal("u5@example.test", mail.To);
        Assert.Contains(list, mail.Body, StringComparison.Ordinal);
        Assert.Single(_notices.Rows);
    }

    /// <summary>Two managers, one of whom does not see F1 in one of the months: two mails, each with its own list and its own number of the rest.</summary>
    [Fact]
    public async Task A_right_limited_to_some_months_gives_the_sheets_of_these_months()
    {
        const int WithoutMonth = 11;
        const int WithoutF2 = 12;
        _projects.OwnerAsync(ProjectId, Arg.Any<CancellationToken>()).Returns((int?)null);
        _projects.RolesWithPermissionAsync(ProjectRolloverRecipientResolver.ManagePermission, Arg.Any<CancellationToken>()).Returns([40]);
        _projects.RoleHoldersAsync(Arg.Any<IReadOnlyCollection<int>>(), ProjectId, Arg.Any<CancellationToken>()).Returns([WithoutMonth, WithoutF2]);
        var (notifier, access) = WithoutF1();
        AccessBuilder Manager(int id) => new AccessBuilder { UserId = id }
            .Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage).Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage);
        access.BuildProfileAsync(WithoutMonth, Arg.Any<CancellationToken>())
            .Returns(Documents.NarrowedReader.ClosedIn(Manager(WithoutMonth).Build(), 202602, $"Sheet:{ReadableSheets.F1}"));
        access.BuildProfileAsync(WithoutF2, Arg.Any<CancellationToken>()).Returns(Manager(WithoutF2).Deny(ResourceKind.Sheet, ReadableSheets.F2).Build());
        ReadableSheets.Arrange(access, AccessBuilder.ProjectId);

        await notifier.NotReadyAsync(
            ProjectId, "P",
            Readiness(
            [
                Sheet(1), Sheet(1, periodKey: 202602),
                Sheet(1, 2, 200) with { SheetCode = "F2" }, Sheet(1, 2, 200, 202602) with { SheetCode = "F2" }, Sheet(1, 2, 200, 202603) with { SheetCode = "F2" },
            ]),
            CancellationToken.None);

        Assert.Equal(2, _queued.Count);
        string BodyOf(int user) => Assert.Single(_queued, q => q.To == $"u{user}@example.test").Body;
        Assert.Contains("DOC-1 / F1 (202601)", BodyOf(WithoutMonth), StringComparison.Ordinal);
        Assert.DoesNotContain("DOC-1 / F1 (202602)", BodyOf(WithoutMonth), StringComparison.Ordinal);
        Assert.Contains("DOC-2 / F2 (202602)", BodyOf(WithoutMonth), StringComparison.Ordinal);
        Assert.Contains("\n... and 1 more, not shown to you\n", BodyOf(WithoutMonth), StringComparison.Ordinal);
        Assert.Contains("DOC-1 / F1 (202602)", BodyOf(WithoutF2), StringComparison.Ordinal);
        Assert.DoesNotContain("DOC-2", BodyOf(WithoutF2), StringComparison.Ordinal);
        Assert.Contains("\n... and 3 more, not shown to you\n", BodyOf(WithoutF2), StringComparison.Ordinal);
    }

    /// <summary>A notifier whose people manage the project and are denied the sheet F1; all of them read English.</summary>
    private (ArchiveReadinessMailNotifier Notifier, IAccessDecisionService Access) WithoutF1()
    {
        _mailboxes.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(0).Select(id => new SheetMailbox(id, $"u{id}@example.test", "en")).ToList());
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => new AccessBuilder { UserId = call.Arg<int>() }
                .Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage).Deny(ResourceKind.Sheet, ReadableSheets.F1).Build());
        ReadableSheets.Arrange(access, ProjectId);
        return (
            new ArchiveReadinessMailNotifier(
                new ProjectRolloverRecipientResolver(_projects, access), _projects, _mailboxes, _catalog, _outbox, _notices, _clock),
            access);
    }

    private static TemplateVersionSnapshot TwoSheets()
    {
        static SheetDef Of(string code, int id)
        {
            var sheet = new SheetDef(1, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), id);
            typeof(Entity<int>).GetProperty("Id")!.SetValue(sheet, id);
            return sheet;
        }

        return new TemplateVersionSnapshot(
            1, PresentationRevision: 1, Sheets: [Of("F1", 901), Of("F2", 902)],
            ColumnsById: new Dictionary<int, ColumnDef>(), RowsByKey: new Dictionary<(int, string), RowDef>());
    }
}

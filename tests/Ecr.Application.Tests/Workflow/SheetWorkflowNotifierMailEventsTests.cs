// tests/Ecr.Application.Tests/Workflow/SheetWorkflowNotifierMailEventsTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// ✎ b50 (вимога людини 05.12): подання → власнику або чинному заступнику; затвердження → супервізору; повернення →
/// тому, кому доручено заповнення; кожна подія вмикається правилом матриці; без повторів і без людей без доступу.
/// </summary>
/// <remarks>
/// ⚠ «Рядки черги» тут — виклики <see cref="INotificationOutbox"/> (той самий шлях, що в проді; справжня черга — у
/// <c>WorkflowTransactionTests.SheetMail</c>). Рішення про доступ — підставні, як у <c>SheetWorkflowNotifierTests</c>.
/// </remarks>
public sealed class SheetWorkflowNotifierMailEventsTests
{
    private const long DocumentId = 501;
    private const int SheetId = AccessBuilder.SheetId;
    private const int ProjectId = AccessBuilder.ProjectId;
    private const int StepRoleId = 77;
    private const int Actor = 9;
    private const int Owner = 30;
    private static readonly PeriodKey Period = new(202601);
    private static readonly DateTime At = new(2026, 2, 3, 10, 15, 0, DateTimeKind.Utc);

    private readonly INotificationDispatchStore _rules = Substitute.For<INotificationDispatchStore>();
    private readonly ISheetWorkflowMailStore _store = Substitute.For<ISheetWorkflowMailStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IUiStringCatalog _catalog = Substitute.For<IUiStringCatalog>();
    private readonly INotificationOutbox _outbox = Substitute.For<INotificationOutbox>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();

    private readonly List<(string EventCode, string Subject, string Recipients)> _queued = [];

    public SheetWorkflowNotifierMailEventsTests()
    {
        Enable(NotificationEventKind.SheetSubmitted, NotificationEventKind.SheetReturned, NotificationEventKind.SheetApproved);

        _store.GetFactsAsync(DocumentId, SheetId, Period, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new SheetMailFacts(
                ProjectId, "DOC-1", new LocalizedText(new Dictionary<string, string> { ["en"] = "Boiler house" }),
                "S1", new LocalizedText(new Dictionary<string, string> { ["en"] = "Emissions" }),
                "202601 (2026-01-01 – 2026-01-31)", Owner, "Olena"));
        _store.SheetLink(DocumentId, Period, "S1").Returns("https://ecr.example/documents/501");
        _store.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SheetMailbox>)
                [.. call.Arg<IReadOnlyCollection<int>>().Order().Select(id => new SheetMailbox(id, $"u{id}@x.kz", "en"))]);
        _store.ParticipantsAsync(
                Arg.Any<long>(), Arg.Any<string>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<GrantLevel>>(),
                Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<int>>([]);
        _store.CurrentDeputiesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([]);
        _store.CurrentSupervisorsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([]);
        _store.OwnerModeApproversAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<int[]>([]);
        _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([]);

        _access.AnswerBatchesOneByOne();
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => new AccessBuilder { UserId = call.Arg<int>() }.Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), DocumentId, SheetId, Period, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        _access.CurrentApprovalStepAsync(DocumentId, SheetId, Period, Arg.Any<CancellationToken>())
            .Returns(new ApprovalStepView(StepId: 5, Ordinal: 2, RoleId: StepRoleId, NextStepId: 6, TotalSteps: 3));
        _documents.HasSheetAsync(DocumentId, SheetId, Arg.Any<CancellationToken>()).Returns(true);

        _catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new UiStringCatalog(call.Arg<string>(), 1, new Dictionary<string, string>
            {
                [SheetWorkflowNotifier.SubmittedSubjectKey] = "submitted {document}",
                [SheetWorkflowNotifier.ApprovedSubjectKey] = "approved {document}",
                [SheetWorkflowNotifier.ReturnedSubjectKey] = "returned {document}",
            }));

        _outbox.EnqueueAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask)
            .AndDoes(call => _queued.Add((call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<string?>(3)!)));
    }

    // ───────────────────────── AC-0: подано → власнику і чинному заступнику ─────────────────────────

    /// <remarks>
    /// ⛔ Мутація AC-0: прибрати блок «✎ b50» у <c>SubmittedCoreAsync</c> (informed: власник + заступники) — 30 і 60
    /// не в переліку, падає. Подавач (9) заступник теж — лист про власну дію не йде.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task AC0_подання_шле_власнику_і_чинному_заступнику_без_права_погодити_і_без_подавача()
    {
        _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20]);
        _store.OwnerModeApproversAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<int[]>([Owner]);
        _store.CurrentDeputiesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([60, Actor]);
        DenyApprove(Owner, 60); // власник і заступник не погоджувачі кроку — лист їм інформаційний

        await Notifier().SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);

        var item = Assert.Single(_queued);
        Assert.Equal(SheetWorkflowNotifier.SubmittedEventCode, item.EventCode);
        Assert.Equal("u20@x.kz,u30@x.kz,u60@x.kz", item.Recipients);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task AC0_у_Legacy_власник_і_заступник_листа_про_подання_не_отримують()
    {
        // Legacy: сховище не дає ні власника (OwnerModeApprovers порожній), ні заступників — лише погоджувачі кроку.
        _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20]);

        await Notifier().SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);

        Assert.Equal("u20@x.kz", Assert.Single(_queued).Recipients);
    }

    // ───────────────────────── AC-1: затверджено → супервізору ─────────────────────────

    /// <remarks>
    /// ⛔ Мутація AC-1: прибрати <c>ApprovedAsync</c>/<c>ApprovedCoreAsync</c> (або виклик у <c>ApproveSheetHandler</c>) —
    /// черга порожня, падає. Прибрати <c>candidates.Remove(approverId)</c> — 40 отримує лист про власну дію, падає.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task AC1_затвердження_шле_супервізорам_проєкту_без_того_хто_затвердив()
    {
        _store.CurrentSupervisorsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([70, 71, 40]);

        await Notifier().ApprovedAsync(DocumentId, SheetId, Period, 40, At, CancellationToken.None);

        var item = Assert.Single(_queued);
        Assert.Equal(SheetWorkflowNotifier.ApprovedEventCode, item.EventCode);
        Assert.Equal("approved DOC-1 — Boiler house", item.Subject);
        Assert.Equal("u70@x.kz,u71@x.kz", item.Recipients);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    public void AC1_подія_затверджено_зареєстрована_в_матриці_правил_і_має_шаблон()
    {
        // Матриця правил будується з `Enum.GetValues<NotificationEventKind>()` — подія мусить бути в переліку, а лист —
        // мати ключі шаблону в каталозі (інакше в тему потрапив би сам ключ).
        Assert.Contains(NotificationEventKind.SheetApproved, Enum.GetValues<NotificationEventKind>());
        Assert.Equal("sheet.approved", SheetWorkflowNotifier.ApprovedEventCode);
        Assert.Equal("notifications.sheetApproved.subject", SheetWorkflowNotifier.ApprovedSubjectKey);
        Assert.Equal("notifications.sheetApproved.body", SheetWorkflowNotifier.ApprovedBodyKey);
    }

    // ───────────────────────── AC-2: повернуто → виконавцю заповнення ─────────────────────────

    /// <remarks>
    /// ⛔ Мутація AC-2: прибрати <c>candidates.UnionWith(…ParticipantsAsync(Write, Submit))</c> у <c>ReturnedCoreAsync</c> —
    /// виконавець передачі (33) без листа, падає.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task AC2_повернення_шле_виконавцю_кому_призначено_заповнення_і_власнику()
    {
        _store.ParticipantsAsync(
                DocumentId, "S1", Period,
                Arg.Is<IReadOnlyCollection<GrantLevel>>(l => l.Order().SequenceEqual(new[] { GrantLevel.Write, GrantLevel.Submit })),
                Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<int>>([33]);

        await Notifier().ReturnedAsync(DocumentId, SheetId, Period, 40, At, "Fix", CancellationToken.None);

        var item = Assert.Single(_queued);
        Assert.Equal(SheetWorkflowNotifier.ReturnedEventCode, item.EventCode);
        Assert.Equal("u30@x.kz,u33@x.kz", item.Recipients);
    }

    // ───────────────────────── AC-3: налаштовується правилом матриці ─────────────────────────

    public static TheoryData<string, string> Events => new()
    {
        { "submitted", "SheetSubmitted" },
        { "approved", "SheetApproved" },
        { "returned", "SheetReturned" },
    };

    /// <remarks>
    /// ⛔ Мутація AC-3: у <c>IsEnabledAsync</c> повернути <c>true</c> — лист іде без правила й за вимкненого, падає.
    /// Кожна подія вмикається САМЕ своїм правилом: правило сусідньої події листа не вмикає.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Events))]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task AC3_кожна_подія_вмикається_лише_власним_правилом(string action, string kindName)
    {
        var kind = Enum.Parse<NotificationEventKind>(kindName);
        Arrange(action);

        // Вимкнене правило цієї події → жодного рядка черги.
        SetRules(new NotificationRule(kind, 1, NotificationSeverity.Info, isEnabled: false));
        await RunAsync(action);
        Assert.Empty(_queued);

        // Увімкнене правило ІНШОЇ події → теж нічого.
        var other = Enum.GetValues<NotificationEventKind>().First(k => k != kind && k >= NotificationEventKind.SheetSubmitted);
        SetRules(new NotificationRule(other, 1, NotificationSeverity.Info));
        await RunAsync(action);
        Assert.Empty(_queued);

        // Контроль: власне правило ввімкнено → рівно один рядок.
        SetRules(new NotificationRule(kind, 1, NotificationSeverity.Info));
        await RunAsync(action);
        Assert.Single(_queued);
    }

    // ───────────────────────── AC-4: без повторів і без людей без доступу ─────────────────────────

    /// <remarks>
    /// ⛔ Мутація AC-4 (повтори): прибрати <c>informed.ExceptWith(recipients)</c>, <c>recipients.Distinct()</c> і
    /// <c>DistinctBy(m =&gt; m.Email)</c> в <c>EnqueueAsync</c> — 20 (погоджувач і заступник одночасно) двічі, а дві
    /// облікові записи з однією адресою — два листи, падає.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task AC4_людина_з_кількома_ролями_отримує_один_лист_і_одна_адреса_один_раз()
    {
        _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20, 21]);
        _store.OwnerModeApproversAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<int[]>([Owner, 20]);
        _store.CurrentDeputiesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20, Owner]);
        _store.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SheetMailbox>)
            [
                .. call.Arg<IReadOnlyCollection<int>>().Order()
                    .Select(id => new SheetMailbox(id, id == 21 ? "U20@x.kz" : $"u{id}@x.kz", "en")),
            ]);

        await Notifier().SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);

        // 20 — погоджувач, власний-режим і заступник водночас; 21 — друга скринька з тією самою адресою (регістр інший).
        Assert.Equal("u20@x.kz,u30@x.kz", Assert.Single(_queued).Recipients);
    }

    /// <remarks>
    /// ⛔ Мутація AC-4 (доступ): прибрати <c>SeesSheetAsync</c> у блоці informed «подано» і в <c>ApprovedCoreAsync</c> —
    /// заступник 60 і супервізор 71 без доступу до документа отримують лист, падає.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "b50-workflow-email")]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task AC4_без_доступу_до_документа_листа_немає_ні_про_подання_ні_про_затвердження()
    {
        _store.CurrentDeputiesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([60, 61]);
        _store.OwnerModeApproversAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<int[]>([Owner]);
        _store.CurrentSupervisorsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([70, 71]);
        DenyApprove(Owner, 60, 61);
        foreach (var hidden in new[] { 60, 71 })
        {
            _access.CanReadDocumentAsync(Arg.Is<AccessProfile>(p => p.UserId == hidden), DocumentId, Arg.Any<CancellationToken>())
                .Returns(EditDecision.Deny(EditDenyReason.NoGrant));
        }

        await Notifier().SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);
        await Notifier().ApprovedAsync(DocumentId, SheetId, Period, 40, At, CancellationToken.None);

        Assert.Equal(2, _queued.Count);
        Assert.Equal("u30@x.kz,u61@x.kz", _queued.Single(q => q.EventCode == SheetWorkflowNotifier.SubmittedEventCode).Recipients);
        Assert.Equal("u70@x.kz", _queued.Single(q => q.EventCode == SheetWorkflowNotifier.ApprovedEventCode).Recipients);
    }

    // ────────────────────────────── збірка ──────────────────────────────

    private void Arrange(string action)
    {
        _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20]);
        _store.CurrentSupervisorsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([70]);
        _ = action;
    }

    private Task RunAsync(string action)
    {
        _queued.Clear();

        return action switch
        {
            "submitted" => Notifier().SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None),
            "approved" => Notifier().ApprovedAsync(DocumentId, SheetId, Period, 40, At, CancellationToken.None),
            _ => Notifier().ReturnedAsync(DocumentId, SheetId, Period, 40, At, "x", CancellationToken.None),
        };
    }

    private SheetWorkflowNotifier Notifier() => new(_rules, _store, _access, _documents, _catalog, _outbox, _uow);

    private void SetRules(params NotificationRule[] rules)
        => _rules.GetPlanAsync(Arg.Any<CancellationToken>())
            .Returns(new NotificationDispatchPlan("r", [Channel(1)], rules));

    private void Enable(params NotificationEventKind[] kinds)
        => SetRules([.. kinds.Select(k => new NotificationRule(k, 1, NotificationSeverity.Info))]);

    private void DenyApprove(params int[] userIds)
        => _access.CanApproveAsync(
                Arg.Is<AccessProfile>(p => userIds.Contains(p.UserId)), DocumentId, SheetId, Period,
                Arg.Any<CancellationToken>())
            .Returns(EditDecision.Deny(EditDenyReason.NoGrant, "не ваша черга"));

    private static NotificationChannel Channel(int id)
    {
        var channel = new NotificationChannel(NotificationChannelKind.Smtp, $"c{id}", "{}", At, byUserId: null);
        channel.Update(channel.Name, channel.SettingsJson, true, At, byUserId: null);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(channel, id);
        return channel;
    }
}

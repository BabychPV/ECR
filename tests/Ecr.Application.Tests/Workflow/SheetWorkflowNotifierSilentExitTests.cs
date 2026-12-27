// tests/Ecr.Application.Tests/Workflow/SheetWorkflowNotifierSilentExitTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// ✎ fx-workflow-mail-silent (16.12): лист матриці ввімкнений, а не поставлений — це рядок журналу з причиною й
/// лічильниками (кандидатів N, бачать аркуш V, без пошти M), а не тиша.
/// </summary>
/// <remarks>
/// Випадок людини: копія live, у жодного користувача немає <c>Email</c> — подання/повернення не ставили листа й нічого
/// не писали. Тут — те саме правило на синтетичному документі: кожна гілка мовчазного виходу пише СВІЙ рядок.
/// </remarks>
public sealed class SheetWorkflowNotifierSilentExitTests
{
    private const long DocumentId = 7001;
    private const int SheetId = AccessBuilder.SheetId;
    private const int StepRoleId = 91;
    private const int Actor = 5;
    private const int Owner = 60;
    private static readonly PeriodKey Period = new(202603);
    private static readonly DateTime At = new(2026, 3, 4, 8, 0, 0, DateTimeKind.Utc);

    private readonly INotificationDispatchStore _rules = Substitute.For<INotificationDispatchStore>();
    private readonly ISheetWorkflowMailStore _store = Substitute.For<ISheetWorkflowMailStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IUiStringCatalog _catalog = Substitute.For<IUiStringCatalog>();
    private readonly INotificationOutbox _outbox = Substitute.For<INotificationOutbox>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly RecordingLogger<SheetWorkflowNotifier> _log = new();

    public SheetWorkflowNotifierSilentExitTests()
    {
        Enable(NotificationEventKind.SheetSubmitted, NotificationEventKind.SheetReturned, NotificationEventKind.SheetApproved);

        _store.GetFactsAsync(DocumentId, SheetId, Period, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new SheetMailFacts(
                AccessBuilder.ProjectId, "D-X", null, "SX", null, "202603", Owner, "Actor"));
        _store.SheetLink(DocumentId, Period, "SX").Returns("/documents/7001");
        _store.ParticipantsAsync(
                Arg.Any<long>(), Arg.Any<string>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<GrantLevel>>(),
                Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<int>>([]);
        _store.OwnerModeApproversAsync(DocumentId, Arg.Any<CancellationToken>()).Returns([]);
        _store.CurrentDeputiesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([]);
        _store.CurrentSupervisorsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([]);
        _store.RoleHoldersAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([]);

        // За замовчуванням ніхто не має пошти — як на копії live 16.12.
        _store.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<SheetMailbox>>([]);

        _access.AnswerBatchesOneByOne();
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => new AccessBuilder { UserId = call.Arg<int>() }.Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), DocumentId, SheetId, Period, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        _access.CurrentApprovalStepAsync(DocumentId, SheetId, Period, Arg.Any<CancellationToken>())
            .Returns(new ApprovalStepView(StepId: 1, Ordinal: 1, RoleId: StepRoleId, NextStepId: null, TotalSteps: 1));
        _documents.HasSheetAsync(DocumentId, SheetId, Arg.Any<CancellationToken>()).Returns(true);
        _catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new UiStringCatalog(call.Arg<string>(), 1, new Dictionary<string, string>()));
    }

    /// <summary>Кожна гілка мовчазного виходу — свій рядок журналу з причиною й числами.</summary>
    /// <remarks>
    /// ⛔ ДОКАЗ (локально, мутація): прибрати виклик журналу в будь-якій гілці <c>SheetWorkflowNotifier</c> — рядок
    /// цієї гілки падає (рядка з причиною немає).
    /// </remarks>
    [Theory]
    [InlineData("submitted-no-candidates", "no-candidates", "кандидатів 0, бачать аркуш 0, без пошти 0")]
    [InlineData("submitted-nobody-sees", "nobody-sees-sheet", "кандидатів 2, бачать аркуш 0, без пошти 0")]
    [InlineData("submitted-no-email", "no-email", "кандидатів 2, бачать аркуш 0, без пошти 2")]
    [InlineData("returned-no-email", "no-email", "кандидатів 1, бачать аркуш 0, без пошти 1")]
    [InlineData("returned-workflow-none", "workflow-none", "кандидатів 0, бачать аркуш 0, без пошти 0")]
    [InlineData("returned-no-facts", "no-facts", "кандидатів 0, бачать аркуш 0, без пошти 0")]
    [InlineData("approved-no-candidates", "no-candidates", "кандидатів 0, бачать аркуш 0, без пошти 0")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-451")]
    public async Task Мовчазний_вихід_пише_причину_і_лічильники(string scenario, string reason, string counts)
    {
        var call = Arrange(scenario);

        await call(Notifier());

        await _outbox.DidNotReceiveWithAnyArgs().EnqueueAsync(default!, default!, default!, default, default);
        var line = Assert.Single(_log.Records, r => r.Message.Contains("не поставлено", StringComparison.Ordinal));
        Assert.Contains(reason, line.Message, StringComparison.Ordinal);
        Assert.Contains(counts, line.Message, StringComparison.Ordinal);
        Assert.Contains(DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture), line.Message, StringComparison.Ordinal);

        // ⚠ «Немає адрес» — дія адміністратора (заповнити пошту): Warning. Решта — законний стан: Information.
        Assert.Equal(reason == "no-email" ? LogLevel.Warning : LogLevel.Information, line.Level);
    }

    /// <summary>Лист пішов не всім: адресати без пошти названі числом, лист — тим, у кого адреса є.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-451")]
    public async Task Частина_адресатів_без_пошти_лист_іде_решті_і_рядок_називає_пропущених()
    {
        _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20, 21, 22]);
        _store.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<SheetMailbox>>([new SheetMailbox(20, "a@x.kz", "en")]);

        await Notifier().SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);

        await _outbox.Received(1).EnqueueAsync(
            SheetWorkflowNotifier.SubmittedEventCode, Arg.Any<string>(), Arg.Any<string>(), "a@x.kz",
            Arg.Any<CancellationToken>());
        var line = Assert.Single(_log.Records);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("без пошти 2", line.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ огляд #1289 (LOW): кандидати без пошти не займають місць у межі <see cref="SheetWorkflowNotifier.MaxCandidates"/>
    /// і не коштують перевірки права — лист доходить тому, в кого адреса є, хоч би скільки перед ним було людей без неї.
    /// </summary>
    /// <remarks>⛔ ДОКАЗ: до виправлення межа бере перших 200 за Id (усі без пошти) — адресат з поштою за межею, листа немає.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-451")]
    public async Task Кандидати_без_пошти_не_витісняють_адресата_з_межі()
    {
        const int WithEmail = 900_000;
        var holders = Enumerable.Range(100, SheetWorkflowNotifier.MaxCandidates + 1).Append(WithEmail).ToList();
        _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>(holders);
        _store.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SheetMailbox>)[.. call.Arg<IReadOnlyCollection<int>>()
                .Where(id => id == WithEmail).Select(id => new SheetMailbox(id, "approver@x.kz", "en"))]);

        await Notifier().SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);

        await _outbox.Received(1).EnqueueAsync(
            SheetWorkflowNotifier.SubmittedEventCode, Arg.Any<string>(), Arg.Any<string>(), "approver@x.kz",
            Arg.Any<CancellationToken>());
        await _access.DidNotReceive().BuildProfileAsync(100, Arg.Any<CancellationToken>());
        Assert.Contains(_log.Records, r => r.Message.Contains(
            $"без пошти {SheetWorkflowNotifier.MaxCandidates + 1}", StringComparison.Ordinal));
    }

    /// <summary>AC-1: вимкнене правило — ні звернень до сховища, ні рядка журналу.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-451")]
    public async Task Вимкнене_правило_нічого_не_питає_і_не_пише()
    {
        Enable();

        var notifier = Notifier();
        await notifier.SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);
        await notifier.ReturnedAsync(DocumentId, SheetId, Period, Actor, At, "r", CancellationToken.None);
        await notifier.ApprovedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);

        Assert.Empty(_log.Records);
        await _store.DidNotReceiveWithAnyArgs().GetFactsAsync(default, default, default, default, default);
    }

    private Func<SheetWorkflowNotifier, Task> Arrange(string scenario)
    {
        switch (scenario)
        {
            case "submitted-no-candidates":
                return Submit;
            case "submitted-nobody-sees":
                _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20, 21]);
                _store.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                    .Returns<IReadOnlyList<SheetMailbox>>([new SheetMailbox(20, "a@x.kz", "en"), new SheetMailbox(21, "b@x.kz", "en")]);
                _access.CanApproveAsync(Arg.Any<AccessProfile>(), DocumentId, SheetId, Period, Arg.Any<CancellationToken>())
                    .Returns(EditDecision.Deny(EditDenyReason.NoGrant, "ні"));
                return Submit;
            case "submitted-no-email":
                _store.RoleHoldersAsync(StepRoleId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([20, 21]);
                return Submit;
            case "returned-no-email":
                return Return;
            case "returned-workflow-none":
                _documents.GetWorkflowModeForPeriodAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>())
                    .Returns(WorkflowMode.None);
                return Return;
            case "returned-no-facts":
                _store.GetFactsAsync(DocumentId, SheetId, Period, Arg.Any<int>(), Arg.Any<CancellationToken>())
                    .Returns((SheetMailFacts?)null);
                return Return;
            case "approved-no-candidates":
                return n => n.ApprovedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        static Task Submit(SheetWorkflowNotifier n)
            => n.SubmittedAsync(DocumentId, SheetId, Period, Actor, At, CancellationToken.None);

        static Task Return(SheetWorkflowNotifier n)
            => n.ReturnedAsync(DocumentId, SheetId, Period, Actor, At, "fix", CancellationToken.None);
    }

    private SheetWorkflowNotifier Notifier()
        => new(_rules, _store, _access, _documents, _catalog, _outbox, _uow, jobs: null, logger: _log);

    private void Enable(params NotificationEventKind[] kinds)
    {
        var channel = new NotificationChannel(NotificationChannelKind.Smtp, "mail", "{}", At, byUserId: null);
        channel.Update(channel.Name, channel.SettingsJson, true, At, byUserId: null);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(channel, 1);

        _rules.GetPlanAsync(Arg.Any<CancellationToken>())
            .Returns(new NotificationDispatchPlan(
                "r", [channel], [.. kinds.Select(k => new NotificationRule(k, 1, NotificationSeverity.Info))]));
    }
}

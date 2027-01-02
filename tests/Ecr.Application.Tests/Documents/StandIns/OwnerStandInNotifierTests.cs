// tests/Ecr.Application.Tests/Documents/StandIns/OwnerStandInNotifierTests.cs
using Ecr.Application.Documents.StandIns;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Enums;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents.StandIns;

/// <summary>F384: the letter to the owner when somebody else decides who works in their place.</summary>
public sealed class OwnerStandInNotifierTests
{
    private const int Owner = 3;
    private const int Person = 4;
    private const int Manager = 5;
    private static readonly DateTime At = new(2027, 3, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly StandInProject Project = new(7, "NORTH2027", DocumentAccessMode.OwnerScoped, ProjectStatus.Active, false, "UTC");

    private readonly INotificationDispatchStore _rules = Substitute.For<INotificationDispatchStore>();
    private readonly ISheetWorkflowMailStore _mail = Substitute.For<ISheetWorkflowMailStore>();
    private readonly IEditAssignmentManagementStore _people = Substitute.For<IEditAssignmentManagementStore>();
    private readonly IUiStringCatalog _catalog = Substitute.For<IUiStringCatalog>();
    private readonly INotificationOutbox _outbox = Substitute.For<INotificationOutbox>();

    public OwnerStandInNotifierTests()
    {
        Rules(NotificationEventKind.OwnerStandInChanged);
        _mail.MailboxesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SheetMailbox>)[.. call.Arg<IReadOnlyCollection<int>>().Select(id => new SheetMailbox(id, $"u{id}@example.com", "en"))]);
        _people.GetUsersAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<int, EditAssignmentUserRef>
        {
            [Person] = new(Person, "B. Example", null, true), [Manager] = new(Manager, "M. Example", null, true),
        });
        _catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new UiStringCatalog("en", 1, new Dictionary<string, string>
        {
            [OwnerStandInNotifier.SubjectKey] = "Stand-in in {project}",
            [OwnerStandInNotifier.BodyKey] = "{by}: {action} {standIn}, {firstDay} to {lastDay}, {documents}. {approval}",
            ["notifications.ownerStandInChanged.set"] = "set",
            ["notifications.ownerStandInChanged.changed"] = "changed",
            ["notifications.ownerStandInChanged.ended"] = "ended",
            ["notifications.ownerStandInChanged.allDocuments"] = "all",
            ["notifications.ownerStandInChanged.mayApprove"] = "approves",
            ["notifications.ownerStandInChanged.mayNotApprove"] = "does not approve",
        }));
    }

    [Theory]
    [InlineData(OwnerStandInLetter.Set, null, true, "M. Example: set B. Example, 2027-03-03 to 2027-03-14, all. approves")]
    [InlineData(OwnerStandInLetter.Changed, 2, false, "M. Example: changed B. Example, 2027-03-03 to 2027-03-14, 2. does not approve")]
    [InlineData(OwnerStandInLetter.Ended, null, false, "M. Example: ended B. Example, 2027-03-03 to 2027-03-14, all. does not approve")]
    [Trait("Requirement", "F384")]
    public async Task Somebody_else_decides_and_the_owner_alone_gets_a_letter(OwnerStandInLetter what, int? documents, bool mayApprove, string text)
    {
        await Letters().QueueAsync(what, Entry(documents, mayApprove), Project, Manager, CancellationToken.None);

        await _outbox.Received(1).EnqueueAsync(
            OwnerStandInNotifier.EventCode, "Stand-in in NORTH2027", text, $"u{Owner}@example.com", Arg.Any<CancellationToken>());
        Assert.Single(_outbox.ReceivedCalls());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "F384")]
    public async Task No_letter_about_an_own_decision_nor_without_a_rule(bool byOwner)
    {
        if (!byOwner)
        {
            Rules(NotificationEventKind.SheetSubmitted);
        }

        await Letters().QueueAsync(OwnerStandInLetter.Set, Entry(null, false), Project, byOwner ? Owner : Manager, CancellationToken.None);

        Assert.Empty(_outbox.ReceivedCalls());
    }

    private OwnerStandInNotifier Letters() => new(_rules, _mail, _people, _catalog, _outbox);

    private static OwnerStandIn Entry(int? documents, bool mayApprove)
        => OwnerStandIn.Create(
            Project.Id, Owner, Person,
            new OwnerStandInTerms(
                new DateOnly(2027, 3, 3), new DateOnly(2027, 3, 14),
                documents is { } n ? [.. Enumerable.Range(1, n).Select(i => (long)i)] : null, mayApprove),
            Manager, new DateOnly(2027, 3, 1), At);

    private void Rules(NotificationEventKind kind)
    {
        var channel = new NotificationChannel(NotificationChannelKind.Smtp, "mail", "{}", At, byUserId: null);
        channel.Update(channel.Name, channel.SettingsJson, isEnabled: true, At, byUserId: null);
        _rules.GetPlanAsync(Arg.Any<CancellationToken>()).Returns(new NotificationDispatchPlan(
            "r", [channel], [new NotificationRule(kind, channel.Id, NotificationSeverity.Info)]));
    }
}

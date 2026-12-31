// src/Ecr.Application/Documents/StandIns/OwnerStandInNotifier.cs
using System.Globalization;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Notifications;

namespace Ecr.Application.Documents.StandIns;

/// <summary>What happened to an entry, for the letter.</summary>
public enum OwnerStandInLetter
{
    /// <summary>A person was set.</summary>
    Set = 0,

    /// <summary>The days, the documents or the approval were changed.</summary>
    Changed = 1,

    /// <summary>It was ended before the last day.</summary>
    Ended = 2,
}

/// <summary>
/// F384: a letter to the owner when somebody else sets, changes or ends the entry of a person who works in their place. Only by a rule that sends
/// <see cref="NotificationEventKind.OwnerStandInChanged"/> to a mail channel; an owner without a mailbox finds it in the journal.
/// </summary>
public sealed class OwnerStandInNotifier(
    INotificationDispatchStore rules, ISheetWorkflowMailStore mailboxes, IEditAssignmentManagementStore people, IUiStringCatalog catalog,
    INotificationOutbox outbox)
{
    /// <summary>Code of the event in the queue.</summary>
    public const string EventCode = "ownerStandIn.changed";

    /// <summary>Key of the subject.</summary>
    public const string SubjectKey = "notifications.ownerStandInChanged.subject";

    /// <summary>Key of the text.</summary>
    public const string BodyKey = "notifications.ownerStandInChanged.body";

    /// <summary>Whether a rule sends these letters: the page promises a letter only then.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> SendsAsync(CancellationToken ct)
        => (await rules.GetPlanAsync(ct).ConfigureAwait(false))
            .TargetsOf(NotificationEventKind.OwnerStandInChanged, NotificationSeverity.Info).Any(c => c.Kind == NotificationChannelKind.Smtp);

    /// <summary>Puts the letter in the queue; saved by the caller together with the entry.</summary>
    /// <param name="what">What happened.</param>
    /// <param name="entry">The entry as it is now.</param>
    /// <param name="project">Its project.</param>
    /// <param name="byUserId">Who did it.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task QueueAsync(OwnerStandInLetter what, OwnerStandIn entry, StandInProject project, int byUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(project);
        if (byUserId == entry.OwnerUserId)
        {
            return;
        }

        if (!await SendsAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        var names = await people.GetUsersAsync([entry.StandInUserId, byUserId], ct).ConfigureAwait(false);
        _ = await ProjectMailQueue
            .EnqueueAsync(mailboxes, catalog, outbox, EventCode, SubjectKey, BodyKey, [entry.OwnerUserId], Values, ct)
            .ConfigureAwait(false);

        Dictionary<string, string> Values(UiStringCatalog texts)
        {
            string Text(string key) => texts.Strings.GetValueOrDefault(key, key);

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["action"] = what switch
                {
                    OwnerStandInLetter.Set => Text("notifications.ownerStandInChanged.set"),
                    OwnerStandInLetter.Changed => Text("notifications.ownerStandInChanged.changed"),
                    _ => Text("notifications.ownerStandInChanged.ended"),
                },
                ["by"] = Name(byUserId),
                ["standIn"] = Name(entry.StandInUserId),
                ["project"] = project.Code,
                ["firstDay"] = OwnerStandInRules.Day(entry.FirstDay),
                ["lastDay"] = OwnerStandInRules.Day(entry.LastDay),
                ["documents"] = entry.AllDocuments
                    ? Text("notifications.ownerStandInChanged.allDocuments")
                    : entry.Documents.Count.ToString(CultureInfo.InvariantCulture),
                ["approval"] = entry.MayApprove
                    ? Text("notifications.ownerStandInChanged.mayApprove")
                    : Text("notifications.ownerStandInChanged.mayNotApprove"),
            };
        }

        string Name(int userId) => names.GetValueOrDefault(userId)?.DisplayName ?? "#" + userId.ToString(CultureInfo.InvariantCulture);
    }
}

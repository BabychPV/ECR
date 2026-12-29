using Ecr.Application.Ports;
using Ecr.Application.Workflow;

namespace Ecr.Application.Projects.Rollover;

/// <summary>
/// ✎ project-window (етап 6; етап 7, порція 2): постановка адресного листа проєкту в чергу <c>itg.NotificationOutbox</c> —
/// спільна для листів переходу року (<see cref="ProjectRolloverNotifier"/>) і архіву
/// (<see cref="Archive.ArchiveReadinessMailNotifier"/>).
/// </summary>
/// <remarks>
/// ⛔ Без власного <c>SaveChanges</c>: рядок черги комітить той самий виклик, що фіксує подію. Текст — шаблон каталогу рядків
/// мовою КОЖНОГО адресата; дві облікові записи з однією адресою — один лист; адреси — порціями стовпця черги.
/// </remarks>
public static class ProjectMailQueue
{
    /// <summary>Довжина теми в черзі (<c>itg.NotificationOutbox.Subject</c>).</summary>
    private const int SubjectMaxLength = 400;

    /// <summary>Кладе лист у чергу користувачам із поштою.</summary>
    /// <param name="mailboxes">Адреси й мови користувачів.</param>
    /// <param name="catalog">Каталог рядків.</param>
    /// <param name="outbox">Черга.</param>
    /// <param name="eventCode">Код події черги.</param>
    /// <param name="subjectKey">Ключ теми.</param>
    /// <param name="bodyKey">Ключ тексту.</param>
    /// <param name="userIds">Адресати (Id користувачів із каналом «пошта»).</param>
    /// <param name="args">Підстановки <c>{name}</c> за рядками каталогу мови адресатів.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки рядків черги додано (0 — немає адресатів із поштою).</returns>
    public static async Task<int> EnqueueAsync(
        ISheetWorkflowMailStore mailboxes,
        IUiStringCatalog catalog,
        INotificationOutbox outbox,
        string eventCode,
        string subjectKey,
        string bodyKey,
        IReadOnlyCollection<int> userIds,
        Func<UiStringCatalog, Dictionary<string, string>> args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mailboxes);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(userIds);
        ArgumentNullException.ThrowIfNull(args);
        if (userIds.Count == 0)
        {
            return 0;
        }

        // Дві облікові записи з однією адресою — один лист.
        var boxes = (await mailboxes.MailboxesAsync(userIds, ct).ConfigureAwait(false))
            .DistinctBy(m => m.Email, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var queued = 0;
        foreach (var group in boxes.GroupBy(m => m.Language, StringComparer.OrdinalIgnoreCase))
        {
            var texts = await catalog.GetAsync(group.Key, ct).ConfigureAwait(false);
            var strings = texts.Strings;
            var values = args(texts);

            string Fill(string key)
                => values.Aggregate(
                    strings.GetValueOrDefault(key, key),
                    (acc, arg) => acc.Replace("{" + arg.Key + "}", arg.Value, StringComparison.Ordinal));

            var subject = Fill(subjectKey)
                .Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
            if (subject.Length > SubjectMaxLength)
            {
                subject = subject[..SubjectMaxLength];
            }

            var body = Fill(bodyKey);
            foreach (var chunk in SheetWorkflowNotifier.Chunks(group.Select(m => m.Email)))
            {
                await outbox.EnqueueAsync(eventCode, subject, body, chunk, ct).ConfigureAwait(false);
                queued++;
            }
        }

        return queued;
    }
}

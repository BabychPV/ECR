// src/Ecr.Application/Projects/Rollover/ProjectRolloverNotifier.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;

namespace Ecr.Application.Projects.Rollover;

/// <summary>
/// ✎ project-window (етап 6, §9 п.3–4): листи переходу року — «чернетку наступного року створено», «нагадування: чернетку
/// не активовано», «дані PI без активного проєкту». Адресати — <see cref="ProjectRolloverRecipientResolver"/> (канал «пошта»).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Лист кладеться в чергу <c>itg.NotificationOutbox</c> з ЯВНИМИ адресатами і БЕЗ власного <c>SaveChanges</c>: рядок
/// черги комітить той самий виклик, що фіксує подію (рядок переходу, <c>RemindedAt</c>, журнал завдання). Відкат події —
/// листа немає; немає коміту листа — немає й події (наступний прогін повторить).
/// </para>
/// <para>
/// Пошта не налаштована — рядок лишається в черзі <c>Pending</c> (<c>OutboxDispatcher</c> без транспорту нічого не
/// чіпає) і піде, щойно SMTP з'явиться. Адресат без адреси пошти листа не отримує (канал «Мої завдання» — наступна порція).
/// </para>
/// <para>
/// Текст — шаблон каталогу рядків мовою КОЖНОГО адресата (як листи аркуша, <see cref="SheetWorkflowNotifier"/>).
/// </para>
/// </remarks>
public sealed class ProjectRolloverNotifier(
    ProjectRolloverRecipientResolver resolver,
    IProjectRolloverRecipientStore store,
    ISheetWorkflowMailStore mailboxes,
    IUiStringCatalog catalog,
    INotificationOutbox outbox)
{
    /// <summary>Код події черги «чернетку наступного року створено».</summary>
    public const string CreatedEventCode = "project.rollover.created";

    /// <summary>Код події черги «нагадування: чернетку не активовано».</summary>
    public const string ReminderEventCode = "project.rollover.reminder";

    /// <summary>Код події черги «дані PI без активного проєкту».</summary>
    public const string UnownedEventCode = "project.rollover.unowned";

    /// <summary>Усі коди подій переходу року (для «відправити зараз»).</summary>
    public static readonly IReadOnlyList<string> EventCodes = [CreatedEventCode, ReminderEventCode, UnownedEventCode];

    /// <summary>Ключі шаблону «створено».</summary>
    public const string CreatedSubjectKey = "notifications.projectRolloverCreated.subject";

    /// <inheritdoc cref="CreatedSubjectKey"/>
    public const string CreatedBodyKey = "notifications.projectRolloverCreated.body";

    /// <summary>Примітка листа «створено»: для шаблонів опубліковано новішу версію (<c>{templates}</c>).</summary>
    public const string NewerTemplatesKey = "notifications.projectRolloverCreated.newerTemplates";

    /// <summary>Ключі шаблону «нагадування».</summary>
    public const string ReminderSubjectKey = "notifications.projectRolloverReminder.subject";

    /// <inheritdoc cref="ReminderSubjectKey"/>
    public const string ReminderBodyKey = "notifications.projectRolloverReminder.body";

    /// <summary>Ключі шаблону «дані PI без активного проєкту».</summary>
    public const string UnownedSubjectKey = "notifications.projectRolloverUnowned.subject";

    /// <inheritdoc cref="UnownedSubjectKey"/>
    public const string UnownedBodyKey = "notifications.projectRolloverUnowned.body";

    /// <summary>Довжина теми в черзі (<c>itg.NotificationOutbox.Subject</c>).</summary>
    private const int SubjectMaxLength = 400;

    /// <summary>Лист «чернетку наступного року створено» (з приміткою про новішу версію шаблону, якщо є).</summary>
    /// <param name="predecessorId">Попередник (його отримувачі).</param>
    /// <param name="predecessorCode">Код попередника.</param>
    /// <param name="successorId">Чернетка.</param>
    /// <param name="successorCode">Код чернетки.</param>
    /// <param name="year">Рік чернетки.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки рядків черги додано (0 — немає адресатів із поштою).</returns>
    public async Task<int> DraftCreatedAsync(
        int predecessorId, string predecessorCode, int successorId, string successorCode, int year, CancellationToken ct)
    {
        var newer = await store.TemplatesWithNewerVersionAsync(successorId, ct).ConfigureAwait(false);
        return await EnqueueAsync(
            CreatedEventCode, CreatedSubjectKey, CreatedBodyKey, predecessorId,
            strings => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["code"] = successorCode,
                ["predecessor"] = predecessorCode,
                ["year"] = Year(year),
                ["link"] = store.ProjectLink(successorId),
                ["templateNote"] = newer.Count == 0
                    ? string.Empty
                    : strings.GetValueOrDefault(NewerTemplatesKey, NewerTemplatesKey)
                        .Replace("{templates}", string.Join(", ", newer), StringComparison.Ordinal),
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Лист «нагадування: чернетку наступного року не активовано».</summary>
    /// <param name="predecessorId">Попередник (його отримувачі).</param>
    /// <param name="predecessorCode">Код попередника.</param>
    /// <param name="successorId">Чернетка.</param>
    /// <param name="successorCode">Код чернетки.</param>
    /// <param name="year">Рік чернетки.</param>
    /// <param name="ct">Скасування.</param>
    public Task<int> ReminderAsync(
        int predecessorId, string predecessorCode, int successorId, string successorCode, int year, CancellationToken ct)
        => EnqueueAsync(
            ReminderEventCode, ReminderSubjectKey, ReminderBodyKey, predecessorId,
            _ => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["code"] = successorCode,
                ["predecessor"] = predecessorCode,
                ["year"] = Year(year),
                ["link"] = store.ProjectLink(successorId),
            },
            ct);

    /// <summary>Лист «дані PI без активного проєкту».</summary>
    /// <param name="predecessorId">Попередник (його отримувачі й потоки).</param>
    /// <param name="predecessorCode">Код попередника.</param>
    /// <param name="year">Рік без активного власника.</param>
    /// <param name="rows">Скільки рядків потоків без власника.</param>
    /// <param name="ct">Скасування.</param>
    public Task<int> UnownedDataAsync(int predecessorId, string predecessorCode, int year, int rows, CancellationToken ct)
        => EnqueueAsync(
            UnownedEventCode, UnownedSubjectKey, UnownedBodyKey, predecessorId,
            _ => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["predecessor"] = predecessorCode,
                ["year"] = Year(year),
                ["rows"] = rows.ToString(CultureInfo.InvariantCulture),
                ["link"] = store.ProjectLink(predecessorId),
            },
            ct);

    private static string Year(int year) => year.ToString(CultureInfo.InvariantCulture);

    private async Task<int> EnqueueAsync(
        string eventCode, string subjectKey, string bodyKey, int projectId,
        Func<IReadOnlyDictionary<string, string>, Dictionary<string, string>> args, CancellationToken ct)
    {
        var recipients = await resolver.ResolveAsync(projectId, ct).ConfigureAwait(false);
        var mailUsers = recipients.Users.Where(u => u.Email).Select(u => u.UserId).ToList();
        if (mailUsers.Count == 0)
        {
            return 0;
        }

        // Дві облікові записи з однією адресою — один лист.
        var boxes = (await mailboxes.MailboxesAsync(mailUsers, ct).ConfigureAwait(false))
            .DistinctBy(m => m.Email, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var queued = 0;
        foreach (var group in boxes.GroupBy(m => m.Language, StringComparer.OrdinalIgnoreCase))
        {
            var strings = (await catalog.GetAsync(group.Key, ct).ConfigureAwait(false)).Strings;
            var values = args(strings);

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

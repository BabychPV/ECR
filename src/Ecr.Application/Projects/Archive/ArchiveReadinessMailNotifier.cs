using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects.Archive;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P2): листи про готовність року до архіву — реалізація
/// <see cref="IArchiveReadinessNotifier"/>: «рік не готовий» (перелік аркушів «повернуто на доопрацювання / подано, не погоджено» з
/// посиланнями) і «проєкт заархівовано автоматично».
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Виклик — ЛИШЕ всередині транзакції позначки (<see cref="ProjectArchiving.ArchiveAsync"/>, порт
/// <see cref="ProjectArchivingPorts.Notifier"/>): рядок черги (<see cref="INotificationOutbox"/>, без власного
/// <c>SaveChanges</c>) і відбиток причин (<see cref="IArchiveNoticeStore"/>) комітяться разом із позначкою (чи порожньою
/// транзакцією «не готовий») — або не комітиться нічого.
/// </para>
/// <para>
/// Приборкання повторів (рішення власника П8): лист «не готовий» іде, лише коли змінився перелік причин
/// (<see cref="BlockersHash"/>) або від останнього листа минуло <see cref="RepeatAfter"/>. Завдання ходить щогодини —
/// без цього адресат отримував би лист щогодини.
/// </para>
/// <para>
/// Адресати — запасна частина ланцюжка переходу року (<see cref="ProjectRolloverRecipientResolver.ResolveOwnerOrManagersAsync"/>):
/// власник, без нього — ролі з керуванням (прямі призначення). Перелік отримувачів переходу року сюди не входить —
/// його підказка в інтерфейсі описує лише листи переходу року.
/// </para>
/// <para>⚠ Дані не рухаються: лист не читає й не пише <c>arc.*</c>.</para>
/// </remarks>
public sealed class ArchiveReadinessMailNotifier(
    ProjectRolloverRecipientResolver resolver,
    IProjectRolloverRecipientStore projects,
    ISheetWorkflowMailStore mailboxes,
    IUiStringCatalog catalog,
    INotificationOutbox outbox,
    IArchiveNoticeStore notices,
    IClock clock) : IArchiveReadinessNotifier, IArchiveTransferNotifier
{
    /// <summary>Код події черги «рік не готовий до архіву».</summary>
    public const string NotReadyEventCode = "project.archive.notReady";

    /// <summary>Код події черги «проєкт заархівовано автоматично».</summary>
    public const string ArchivedEventCode = "project.archive.archived";

    /// <summary>
    /// ✎ P7a: префікс кодів подій нічного перенесення: <c>archive.transfer.{announced,done,deferred,failed}</c>; ✎ P8a/restore-tails —
    /// і повернення: <c>{unarchived,restoreFailed,restoreAnnounced,restoreDeferred,unarchivedWindowExtended}</c>; ✎ restore-retry —
    /// <c>restoreRetrying</c>.
    /// </summary>
    public const string TransferEventPrefix = "archive.transfer.";

    /// <summary>Усі коди подій архіву (для «відправити зараз»).</summary>
    public static readonly IReadOnlyList<string> EventCodes =
    [
        NotReadyEventCode, ArchivedEventCode,
        .. Enum.GetValues<ArchiveTransferMail>().Select(TransferEventCode),
    ];

    /// <summary>Код події листа перенесення.</summary>
    /// <param name="kind">Вид.</param>
    public static string TransferEventCode(ArchiveTransferMail kind) => TransferEventPrefix + Camel(kind);

    /// <summary>Ключ теми листа перенесення: <c>notifications.archiveTransfer.{kind}.subject</c>.</summary>
    /// <param name="kind">Вид.</param>
    public static string TransferSubjectKey(ArchiveTransferMail kind) => $"notifications.archiveTransfer.{Camel(kind)}.subject";

    /// <summary>Ключ тексту листа перенесення: <c>notifications.archiveTransfer.{kind}.body</c>.</summary>
    /// <param name="kind">Вид.</param>
    public static string TransferBodyKey(ArchiveTransferMail kind) => $"notifications.archiveTransfer.{Camel(kind)}.body";

    /// <summary>Key of the text for the arguments of the mail: a failure that a person can help has a text of its own (why, what to do).</summary>
    /// <param name="kind">Kind.</param>
    /// <param name="args">Arguments of the mail.</param>
    /// <remarks>
    /// The numbers are those the procedures of the archive throw: 50022 - the tables were in use, 50023 - a foreign key is missing, 50025 - another
    /// session holds the archive.
    /// </remarks>
    private static string TransferBodyKey(ArchiveTransferMail kind, IReadOnlyDictionary<string, string> args)
        => (kind, args.GetValueOrDefault("reason")) switch
        {
            (ArchiveTransferMail.Failed, "SQL 50022") => "notifications.archiveTransfer.failedInUse.body",
            (ArchiveTransferMail.Failed, "SQL 50023") => "notifications.archiveTransfer.failedLostKey.body",
            (ArchiveTransferMail.RestoreDeferred, "SQL 50025") => "notifications.archiveTransfer.restoreDeferredHeld.body",
            _ => TransferBodyKey(kind),
        };

    /// <summary>Ключі шаблону «не готовий».</summary>
    public const string NotReadySubjectKey = "notifications.projectArchiveNotReady.subject";

    /// <inheritdoc cref="NotReadySubjectKey"/>
    public const string NotReadyBodyKey = "notifications.projectArchiveNotReady.body";

    /// <summary>Рядок переліку аркушів: <c>{document} {sheet} {period} {status} {link}</c>.</summary>
    public const string SheetLineKey = "notifications.projectArchiveNotReady.sheetLine";

    /// <summary>Стан аркуша «повернуто на доопрацювання».</summary>
    public const string StatusReturnedKey = "notifications.projectArchiveNotReady.statusReturned";

    /// <summary>Стан аркуша «подано, не погоджено».</summary>
    public const string StatusSubmittedKey = "notifications.projectArchiveNotReady.statusSubmitted";

    /// <summary>Хвіст переліку понад <see cref="ProjectArchiving.MaxListedSheets"/>: <c>{count}</c>.</summary>
    public const string MoreSheetsKey = "notifications.projectArchiveNotReady.more";

    /// <summary>End of the list for a person who does not see all the sheets: <c>{count}</c> of those not shown.</summary>
    public const string NotShownKey = "notifications.projectArchiveNotReady.notShown";

    /// <summary>Префікс ключа причини: <c>…reason.{ArchiveBlocker}</c> (ім'я переліку з малої).</summary>
    public const string ReasonKeyPrefix = "notifications.projectArchiveNotReady.reason.";

    /// <summary>Ключі шаблону «заархівовано».</summary>
    public const string ArchivedSubjectKey = "notifications.projectArchived.subject";

    /// <inheritdoc cref="ArchivedSubjectKey"/>
    public const string ArchivedBodyKey = "notifications.projectArchived.body";

    /// <summary>Слово причини <see cref="ArchiveBlocker.Returned"/> у відбитку (<see cref="BlockersHash"/>) — давнє, незмінне.</summary>
    public const string ReturnedHashToken = "NotSubmitted";

    /// <summary>Повтор листа з тими самими причинами (П8: раз на 7 днів).</summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromDays(7);

    /// <summary>Ключ каталогу причини.</summary>
    /// <param name="blocker">Причина.</param>
    public static string ReasonKey(ArchiveBlocker blocker)
    {
        var name = blocker.ToString();
        return ReasonKeyPrefix + char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Відбиток переліку причин (SHA-256): види причин, незакриті місяці, місяці винятків документів і КОЖЕН аркуш×період
    /// «повернуто на доопрацювання» / «подано, не погоджено». Лічильники перерахунків і синхронізацій входять лише фактом (вони
    /// змінюються щохвилини — лист щогодини через них не потрібен). Порядок не важить.
    /// <para>
    /// ⚠ Відбиток лежить у <c>sys_ecr.ArchiveNotice</c>: причина <see cref="ArchiveBlocker.Returned"/> входить давнім словом
    /// <see cref="ReturnedHashToken"/> (до перейменування 16.12 — <c>NotSubmitted</c>), щоб збережені відбитки не змінились
    /// і лист не пішов позачергово лише через нову назву.
    /// </para>
    /// </summary>
    /// <param name="readiness">Оцінка готовності.</param>
    public static byte[] BlockersHash(ArchiveReadiness readiness)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        static string Sheet(string tag, SheetPeriodStatus s)
            => string.Create(CultureInfo.InvariantCulture, $"{tag}:{s.DocumentId}|{s.DocumentSheetId}|{s.PeriodKey}");

        var lines = readiness.Blockers(ArchiveMode.Automatic)
            .Select(b => "B:" + (b == ArchiveBlocker.Returned ? ReturnedHashToken : b.ToString()))
            .Concat(readiness.OpenPeriodKeys.Select(k => string.Create(CultureInfo.InvariantCulture, $"O:{k}")))
            .Concat(readiness.DocumentReopenPeriodKeys.Select(k => string.Create(CultureInfo.InvariantCulture, $"R:{k}")))
            .Concat(readiness.Returned.Select(s => Sheet("N", s)))
            .Concat(readiness.SubmittedNotApproved.Select(s => Sheet("S", s)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
    }

    /// <inheritdoc />
    public async Task NotReadyAsync(int projectId, string projectCode, ArchiveReadiness readiness, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        var now = clock.UtcNow;
        var hash = BlockersHash(readiness);
        var last = await notices.FindAsync(projectId, ArchiveNoticeKind.NotReady, ct).ConfigureAwait(false);
        if (last is not null && last.BlockersHash.AsSpan().SequenceEqual(hash) && now - last.SentAt < RepeatAfter)
        {
            return;
        }

        // ⚠ Подані-непогоджені — першими: їх закриває погоджувач однією дією.
        var sheets = readiness.SubmittedNotApproved.Concat(readiness.Returned).ToList();
        var blockers = readiness.Blockers(ArchiveMode.Automatic);
        var recipients = await resolver.ResolveOwnerOrManagersAsync(projectId, ct).ConfigureAwait(false);
        var users = recipients.Users.Where(u => u.Email).Select(u => u.UserId).ToList();
        var reachable = users.Count == 0 ? [] : await mailboxes.MailboxesAsync(users, ct).ConfigureAwait(false);
        if (reachable.Count == 0)
        {
            // Nobody has an address: no rights to sheets are read, and nothing is recorded, so that the mail goes as soon as an address is entered.
            return;
        }

        var queued = 0;
        foreach (var (group, seen) in await BySheetsSeenAsync([.. reachable.Select(m => m.UserId)], sheets, ct).ConfigureAwait(false))
        {
            queued += await ProjectMailQueue
                .EnqueueAsync(
                    mailboxes, catalog, outbox, NotReadyEventCode, NotReadySubjectKey, NotReadyBodyKey, group,
                    texts => NotReadyArgs(texts, projectId, projectCode, readiness, blockers, seen, sheets.Count), ct)
                .ConfigureAwait(false);
        }

        // ⚠ Адресата з поштою немає — відбиток не пишеться: щойно пошту вкажуть, лист піде наступним прогоном.
        if (queued > 0)
        {
            await notices.SaveAsync(projectId, ArchiveNoticeKind.NotReady, new ArchiveNotice(hash, now), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// People with the same list of sheets get one mail. The mail follows the visibility rule of the page, for the owner of the project too: a person is
    /// told of the sheets that person sees and of how many more hold the year. Who sees none of them is told the reasons and the number.
    /// </summary>
    private async Task<List<(List<int> Users, IReadOnlyList<SheetPeriodStatus> Sheets)>> BySheetsSeenAsync(
        List<int> users, List<SheetPeriodStatus> sheets, CancellationToken ct)
    {
        var groups = new List<(List<int> Users, IReadOnlyList<SheetPeriodStatus> Sheets)>();
        foreach (var user in users)
        {
            var seen = await resolver.SheetsSeenAsync(user, sheets, ct).ConfigureAwait(false);
            var same = groups.FindIndex(g => g.Sheets.SequenceEqual(seen));
            if (same < 0)
            {
                groups.Add(([user], seen));
            }
            else
            {
                groups[same].Users.Add(user);
            }
        }

        return groups;
    }

    private Dictionary<string, string> NotReadyArgs(
        UiStringCatalog texts, int projectId, string projectCode, ArchiveReadiness readiness, IReadOnlyList<ArchiveBlocker> blockers,
        IReadOnlyList<SheetPeriodStatus> sheets, int total)
    {
        string Text(string key) => texts.Strings.GetValueOrDefault(key, key);
        var listed = sheets.Take(ProjectArchiving.MaxListedSheets).ToList();
        var lines = listed.Select(s => Text(SheetLineKey)
            .Replace("{document}", s.DocumentName, StringComparison.Ordinal)
            .Replace("{sheet}", SheetLabel(s), StringComparison.Ordinal)
            .Replace("{period}", PeriodName(texts, readiness, s.PeriodKey), StringComparison.Ordinal)
            .Replace(
                "{status}",
                Text(s.IsSubmittedNotApproved ? StatusSubmittedKey : StatusReturnedKey),
                StringComparison.Ordinal)
            .Replace("{link}", mailboxes.SheetLink(s.DocumentId, new PeriodKey(s.PeriodKey), s.SheetCode), StringComparison.Ordinal));
        var more = sheets.Count - listed.Count;

        // ⚠ Шаблон — один рядок; переноси навколо переліку (лист — простий текст) додає код.
        if (more > 0)
        {
            lines = lines.Append(Text(MoreSheetsKey).Replace("{count}", Count(more), StringComparison.Ordinal));
        }

        if (total > sheets.Count)
        {
            lines = lines.Append(Text(NotShownKey).Replace("{count}", Count(total - sheets.Count), StringComparison.Ordinal));
        }

        var list = "\n" + string.Join('\n', lines) + "\n";

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["code"] = projectCode,
            ["reasons"] = string.Join("; ", blockers.Select(b => Text(ReasonKey(b)))),
            ["count"] = Count(total),
            ["sheets"] = list,
            ["link"] = projects.ProjectLink(projectId),
        };
    }

    /// <inheritdoc />
    public async Task ArchivedAsync(int projectId, string projectCode, CancellationToken ct)
    {
        _ = await EnqueueAsync(
            ArchivedEventCode, ArchivedSubjectKey, ArchivedBodyKey, projectId,
            _ => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["code"] = projectCode,
                ["link"] = projects.ProjectLink(projectId),
            },
            ct).ConfigureAwait(false);

        // Повернення з архіву (P8) і нова неготовність — знову з першого листа.
        await notices.ClearAsync(projectId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Адресати — власник кожного проєкту року (без нього — ролі з керуванням), без повторів: партиція спільна, тож лист
    /// про рік однаково стосується всіх його проєктів. ⚠ Без власного <c>SaveChanges</c> — коміт робить диригент.
    /// </remarks>
    public async Task TransferAsync(
        ArchiveTransferMail kind, IReadOnlyList<int> projectIds, IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        ArgumentNullException.ThrowIfNull(args);
        var ids = projectIds.Distinct().ToList();
        var users = new SortedSet<int>();
        foreach (var projectId in ids)
        {
            var recipients = await resolver.ResolveOwnerOrManagersAsync(projectId, ct).ConfigureAwait(false);
            users.UnionWith(recipients.Users.Where(u => u.Email).Select(u => u.UserId));
        }

        // ⛔ S-4 (аудит 17.12): `{projects}` кожному адресату — лише коди проєктів року, які ВІН бачить; інші — ні кодом, ні
        // числом. Коди — з `args["projects"]` у порядку `projectIds` (так їх складає диригент); не зійшлося — без кодів.
        var codes = args.TryGetValue("projects", out var joined) ? joined.Split(", ") : [];
        var byProjects = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var user in users)
        {
            var seen = new List<string>();
            for (var i = 0; i < ids.Count; i++)
            {
                if (codes.Length == ids.Count && await resolver.SeesProjectAsync(user, ids[i], ct).ConfigureAwait(false))
                {
                    seen.Add(codes[i]);
                }
            }

            var list = codes.Length == ids.Count ? string.Join(", ", seen) : string.Empty;
            if (!byProjects.TryGetValue(list, out var group))
            {
                byProjects[list] = group = [];
            }

            group.Add(user);
        }

        foreach (var (list, group) in byProjects)
        {
            _ = await ProjectMailQueue
                .EnqueueAsync(
                    mailboxes, catalog, outbox, TransferEventCode(kind), TransferSubjectKey(kind), TransferBodyKey(kind, args), group,
                    _ => new Dictionary<string, string>(args, StringComparer.Ordinal) { ["projects"] = list }, ct)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ restore-tails: адресати — той, хто попросив (навіть без керування проєктом), і власник проєкту (без нього — ролі з
    /// керуванням), без повторів; адреси без пошти відсіює <see cref="ProjectMailQueue"/>. ⚠ Без власного <c>SaveChanges</c>.
    /// </remarks>
    public async Task RestoreAsync(
        ArchiveTransferMail kind, int projectId, int requestedBy, IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        var recipients = await resolver.ResolveOwnerOrManagersAsync(projectId, ct).ConfigureAwait(false);
        var users = new SortedSet<int>(recipients.Users.Where(u => u.Email).Select(u => u.UserId)) { requestedBy };
        _ = await ProjectMailQueue
            .EnqueueAsync(
                mailboxes, catalog, outbox, TransferEventCode(kind), TransferSubjectKey(kind), TransferBodyKey(kind, args), users,
                _ => new Dictionary<string, string>(args, StringComparer.Ordinal), ct)
            .ConfigureAwait(false);
    }

    private static string Camel(ArchiveTransferMail kind)
    {
        var name = kind.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string PeriodName(UiStringCatalog texts, ArchiveReadiness readiness, int periodKey)
    {
        var key = periodKey.ToString(CultureInfo.InvariantCulture);
        return UiStringResolver.PeriodName(texts, readiness.PeriodKind.ToString(), key) ?? key;
    }

    private static string SheetLabel(SheetPeriodStatus sheet)
        => sheet.CopyOrdinal > 1
            ? string.Create(CultureInfo.InvariantCulture, $"{sheet.SheetCode} #{sheet.CopyOrdinal}")
            : sheet.SheetCode;

    private async Task<int> EnqueueAsync(
        string eventCode, string subjectKey, string bodyKey, int projectId,
        Func<UiStringCatalog, Dictionary<string, string>> args, CancellationToken ct)
    {
        var recipients = await resolver.ResolveOwnerOrManagersAsync(projectId, ct).ConfigureAwait(false);
        var mailUsers = recipients.Users.Where(u => u.Email).Select(u => u.UserId).ToList();
        return await ProjectMailQueue
            .EnqueueAsync(mailboxes, catalog, outbox, eventCode, subjectKey, bodyKey, mailUsers, args, ct)
            .ConfigureAwait(false);
    }
}

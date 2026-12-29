using System.Globalization;
using System.Text.Json;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Розсилання сповіщень про події робочого процесу і збоїв.
/// </summary>
/// <remarks>
/// Сповіщення — не транзакційна частина операції: якщо пошта недоступна,
/// подання документа все одно відбулося. Тому задача читає чергу подій, а не
/// викликається зсередини use-case.
///
/// ⚠ Задача робить дві речі: **зводить збої** в <c>itg.MaintenanceRun</c> і
/// **відправляє чергу** <c>itg.NotificationOutbox</c>.
/// <para>
/// ⛔ Транспорт доставки лишається за замовником (`P-13`): правила «кому що
/// надсилати» видно лише тоді, коли лист прийшов не тому. Поки відправника не
/// зареєстровано, події <b>лишаються в черзі</b> зі станом <c>Pending</c>, і
/// задача каже, скільки їх накопичилося. Мовчазна «успішна» доставка була б
/// гіршою за її відсутність: події зникали б, а система рапортувала б про
/// надіслані листи.
/// </para>
/// <para>
/// ⚠ `BE-34`: поруч із чергою процесу стоїть розсилка КАНАЛАМИ з бази
/// (<see cref="Notifications.NotificationDispatcher"/>). Це не другий транспорт
/// «про всяк випадок»: конфігурація процесу (`Smtp:*`) — запасний шлях першого
/// запуску, а канали заводить адміністратор в інтерфейсі, не чіпаючи
/// розгортання. Тому обидва шляхи отримують ОДИН і той самий перелік збоїв.
/// </para>
/// </remarks>
public sealed class NotificationJob(
    EcrDbContext db,
    IClock clock,
    Integration.OutboxDispatcher outbox,
    Notifications.NotificationDispatcher channels,
    IUiStringCatalog catalog) : IBackgroundJob
{
    /// <summary>Код задачі в журналі обслуговування.</summary>
    public static string Code => "notification";

    /// <summary>
    /// Скільки збоїв входить у зведення.
    /// </summary>
    /// <remarks>
    /// Сто рядків у зведенні — це вже не сповіщення, а інцидент: читати їх
    /// ніхто не буде, а сам факт переповнення важливіший за перелік.
    /// The places are shared out among the kinds of failures (<see cref="ShareOut"/>); what is left out is counted in the letter.
    /// </remarks>
    public const int MaxDigestItems = 100;

    /// <summary>
    /// How precisely the failures without a line of their own belong to the event of a channel: in steps of this many, rounded up.
    /// </summary>
    /// <remarks>
    /// While something fails all the time, their exact number differs in nearly every run, and "the same event was sent a moment ago" would
    /// never hold. Many more failures than before are still another event.
    /// </remarks>
    public const int UnnamedStep = 100;

    /// <summary>
    /// Наскільки глибоко дивитися назад, якщо задача працює вперше.
    /// </summary>
    /// <remarks>
    /// Доба, а не «все». Перший запуск інакше вивалив би зведення за весь
    /// час існування журналу — і його б закрили, не читаючи.
    /// </remarks>
    public static TimeSpan FirstRunLookback => TimeSpan.FromDays(1);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var now = clock.UtcNow;
        var since = await SinceAsync(now, ct).ConfigureAwait(false);

        var run = new MaintenanceRun(Code, now);
        db.MaintenanceRuns.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // ⛔ Q-240: власний прогін зведення теж мусить закриватися при падінні.
        // У ЧУЖЕ зведення він не потрапить ніколи (`JobCode != Code` нижче —
        // сповіщати про себе нема кому), але рядок `Running` навічно псує
        // `SinceAsync` сусіднім прогонам і робить журнал обслуговування
        // неправдивим у єдиному місці, де стан задач узагалі видно.
        try
        {
            await RunAsync(run, now, since, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await MaintenanceRunFailure.RecordAsync(db, run, ex, clock.UtcNow).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Власне зведення й розсилка; прогін уже відкрито.</summary>
    /// <param name="run">Відкритий прогін журналу обслуговування.</param>
    /// <param name="now">Момент початку прогону.</param>
    /// <param name="since">Від якого моменту брати збої.</param>
    /// <param name="progress">Прогрес задачі.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task RunAsync(
        MaintenanceRun run, DateTime now, DateTime since, IJobProgress progress, CancellationToken ct)
    {
        await progress.ReportKeyAsync(20, "jobs.notificationReadingCollectionFailures", ct).ConfigureAwait(false);

        // Ідентифікатор перетворюється на рядок ВЖЕ після вибірки: усередині
        // запиту це був би виклик, який SQL Server форматує за своєю мовою.
        var failedRuns = db.CollectionRuns
            .AsNoTracking()
            .Where(r => r.FinishedAt >= since && r.Status != "Succeeded");

        // A source that refuses the sign-in needs a person, the others often recover by themselves: many of those must not hide it.
        var refusedRuns = failedRuns.Where(r => r.ErrorMessage != null
            && (r.ErrorMessage.Contains(CollectionFailure.AuthenticationRefusedKey)
                || r.ErrorMessage.Contains(CollectionFailure.AuthenticationMarker)));
        var otherRuns = failedRuns.Where(r => r.ErrorMessage == null
            || (!r.ErrorMessage.Contains(CollectionFailure.AuthenticationRefusedKey)
                && !r.ErrorMessage.Contains(CollectionFailure.AuthenticationMarker)));

        var failed = await refusedRuns.OrderByDescending(r => r.FinishedAt).Take(MaxDigestItems)
            .Concat(otherRuns.OrderByDescending(r => r.FinishedAt).Take(MaxDigestItems))
            .Select(r => new { r.SourceEntityId, r.Status, r.ErrorMessage, r.FinishedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        failed = [.. failed.OrderByDescending(r => r.FinishedAt)];

        // ⛔ ІНТ-3.3, D-118: ознака здоров'я — журнал покриття, а не тиша.
        // Матеріалізація, що ПРОПУСТИЛА інтервал (період закрито, стеля точок),
        // завершується успішно — у `JobProgress` вона не `Failed`, тож запит
        // матеріалізації нижче її не бачить. Єдиний слід — рядок
        // `itg.CollectionCoverage` зі статусом.
        //
        // ⚠ `ConflictKeptManual` свідомо поза зведенням: ручне значення в
        // комірці перемогло зібране — це очікувана поведінка («людина має
        // рацію»), її видно в стрічці подій UI, а не в листі про збої.
        // `SkippedWriteConflict` і `SkippedNeedsConfirmation` — навпаки, У
        // зведенні: значення не записано, і людина правки не робила.
        //
        // ⚠ `RegistryAutoCreated` (D-212) — теж поза зведенням: синк `External`
        // створив запис за політикою, це робота, а не збій; видно в журналі UI.
        //
        // ⚠ Групування (сутність, період, статус) — у базі: 5 000 пропусків
        // того самого періоду — ОДИН рядок із лічильником, а не сто рядків,
        // що витіснили б із зведення решту збоїв (`MaxDigestItems`).
        //
        // Errors before warnings: a channel that takes only errors must hear about them however many warnings there are.
        var coverageGroups = db.CollectionCoverages
            .AsNoTracking()
            .Where(c => c.Status != null
                        && c.CoveredFrom >= since
                        && c.Status != CollectionCoverage.ConflictKeptManual
                        && c.Status != CollectionCoverage.PointsRemoved
                        && c.Status != CollectionCoverage.RegistryAutoCreated)
            .GroupBy(c => new { c.SourceEntityId, c.PeriodKey, c.Status })
            .Select(g => new
            {
                g.Key.SourceEntityId,
                g.Key.PeriodKey,
                g.Key.Status,
                Count = g.Count(),
                At = g.Max(c => c.CoveredFrom),
                Details = g.Min(c => c.Details),
            });
        var coverage = await coverageGroups
            .OrderBy(g => CoverageBelowError.Contains(g.Status!))
            .ThenByDescending(g => g.At)
            .Take(MaxDigestItems)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⚠ Коди сутностей читаються ОДНИМ запитом на всі збої. Джерело у
        // зведенні має бути назване так, як його знає адміністратор, а не
        // числом: за `42` він не знайде нічого (`H-20`).
        var sourceIds = failed.Select(r => r.SourceEntityId)
            .Concat(coverage.Select(c => c.SourceEntityId))
            .Distinct()
            .ToList();

        var sourceCodes = sourceIds.Count == 0
            ? []
            : await db.SourceEntities
                .AsNoTracking()
                .Where(e => sourceIds.Contains(e.Id))
                .OrderBy(e => e.Id)
                .Take(sourceIds.Count)
                .Select(e => new { e.Id, e.Code })
                .ToDictionaryAsync(e => e.Id, e => e.Code, ct)
                .ConfigureAwait(false);

        // ⚠ U12: причину прогону збирач пише конвертом (ключ + параметри), а не
        // готовим реченням. У лист іде ТЕКСТ, резолвлений мовою листа; старі
        // рядки (сирий текст до U12) резолвер повертає як є. Вид рядка
        // (`KindOf`) — за СИРИМ значенням: ознака відмови в автентифікації живе
        // в ньому, а не в перекладі.
        var reasons = await JobProgressMessageResolver
            .ResolveManyAsync(catalog, DigestLanguage, [.. failed.Select(r => r.ErrorMessage)], ct)
            .ConfigureAwait(false);

        var collection = failed
            .Select((r, i) => new DigestItem(
                KindOf(r.ErrorMessage),
                sourceCodes.GetValueOrDefault(
                    r.SourceEntityId, r.SourceEntityId.ToString(CultureInfo.InvariantCulture)),
                r.Status,
                reasons[i],
                r.FinishedAt))
            .ToList();

        await progress.ReportKeyAsync(60, "jobs.notificationReadingMaintenanceFailures", ct).ConfigureAwait(false);

        // The newest of each job and status: findings of one check and its failure are different events (EventKindOf).
        var failedMaintenance = db.MaintenanceRuns
            .AsNoTracking()
            .Where(r => r.FinishedAt >= since && r.Status != "Succeeded" && r.JobCode != Code);
        var maintenance = (await failedMaintenance
                .Select(r => new { r.JobCode, r.Status })
                .Distinct()
                .SelectMany(k => failedMaintenance
                    .Where(r => r.JobCode == k.JobCode && r.Status == k.Status)
                    .OrderByDescending(r => r.FinishedAt)
                    .Take(MaxDigestItems))
                .Select(r => new { r.JobCode, r.Status, r.DetailsJson, r.FinishedAt })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .OrderByDescending(r => r.FinishedAt)
            .Select(r => new DigestItem(MaintenanceKind, r.JobCode, r.Status, r.DetailsJson, r.FinishedAt))
            .ToList();

        // ⛔ Q-235: матеріалізація (`MaterializeCollectedDataJob`) не пише НІ в
        // `itg.CollectionRun` (це не збір), НІ в `itg.MaintenanceRun` (вона не
        // ставиться через `ScheduleAsync`, а через `EnqueueAsync` — на кожен
        // документ+таблицю окремо). Єдиний слід її провалу — `itg.JobProgress`
        // (`QuartzJobAdapter.FinishAsync`, стан `Failed`, після вичерпання
        // ретраїв). Без цього запиту точки зібрано, а в комірки вони не
        // потрапили — і жодне зведення про це не сказало б ні слова: рівно та
        // сама тиша, яку решта цієї задачі свідомо не дозволяє (ІНТ-3.3).
        //
        // ⛔ ФВ-12.4/12.5 (Q-149, REQ-CLOSURE №36): провал перерахунку, імпорту, експорту й
        // знімка звіту — так само лише в `itg.JobProgress` зі станом `Failed` (після вичерпання
        // ретраїв). Клієнт уже отримав `202`/`200`, а без цього запиту збій бачив би лише той,
        // хто відкрив `/admin/jobs`: дані не перераховано, файл не вивантажено — і тиша.
        // ⚠ Кількість спроб («3 ретраї = 4 спроби») цей запит не змінює — лише повідомляє про
        // кінцевий `Failed`; проміжні спроби (`Requeue`) станом `Failed` не позначаються.
        //
        // Both in one read, the newest of each kind of job.
        var alertedCodes = AlertedJobKinds.Keys.Append(MaterializeJobCode).ToArray();
        var failedJobs = db.JobProgresses
            .AsNoTracking()
            .Where(p => p.UpdatedAt >= since && p.State == "Failed" && alertedCodes.Contains(p.JobCode));
        var failedJobRows = (await failedJobs
                .Select(p => p.JobCode)
                .Distinct()
                .SelectMany(code => failedJobs
                    .Where(p => p.JobCode == code)
                    .OrderByDescending(p => p.UpdatedAt)
                    .Take(MaxDigestItems))
                .Select(p => new { p.JobId, p.JobCode, p.State, p.Error, p.UpdatedAt, p.DocumentId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .OrderBy(p => p.JobCode != MaterializeJobCode)
            .ThenByDescending(p => p.UpdatedAt)
            .ToList();

        // The error of a job is an envelope as well (key and parameters): the mail gets the sentence, with the periods named by the kind of the
        // project of the document.
        var documentKinds = await PeriodKindsAsync(failedJobRows.Select(p => p.DocumentId), ct).ConfigureAwait(false);
        var jobErrors = await JobProgressMessageResolver
            .ResolveManyAsync(
                catalog, DigestLanguage, [.. failedJobRows.Select(p => p.Error)], ct,
                [.. failedJobRows.Select(p => p.DocumentId is { } id ? documentKinds.GetValueOrDefault(id) : null)])
            .ConfigureAwait(false);
        var jobFailures = failedJobRows
            .Select((p, i) => new DigestItem(
                p.JobCode == MaterializeJobCode ? MaterializationKind : AlertedJobKinds[p.JobCode],
                p.JobId, p.State, jobErrors[i], p.UpdatedAt))
            .ToList();

        // ⛔ Y4-04: `Details` подій покриття — конверт (`CoverageDetails.Encode`,
        // `CollectionRunner.Reason`), а рамка рядка й тема листа були українськими
        // літералами. Лист мовою каталогу за замовчуванням (`DigestLanguage`), як і
        // причини прогонів вище: конверт резолвиться, рамка — з каталогу, а без
        // каталогу — англійський запасний шаблон, той самий, що в сіді.
        var coverageKinds = await CoveragePeriodKinds
            .ReadAsync(db, coverage.Select(c => (c.SourceEntityId, c.PeriodKey)), ct).ConfigureAwait(false);
        IReadOnlyList<PeriodKind> KindsOf(int sourceEntityId, int? periodKey)
            => periodKey is { } key && coverageKinds.TryGetValue((sourceEntityId, key), out var kinds) ? kinds : [];
        var coverageDetails = await JobProgressMessageResolver
            .ResolveManyAsync(
                catalog, DigestLanguage, [.. coverage.Select(c => c.Details)], ct,
                [.. coverage.Select(c => KindsOf(c.SourceEntityId, c.PeriodKey) is [var only] ? only.ToString() : null)])
            .ConfigureAwait(false);

        var strings = await DigestStringsAsync(ct).ConfigureAwait(false);

        var coverageItems = coverage
            .Select((c, i) => new DigestItem(
                CoverageKind,
                sourceCodes.GetValueOrDefault(
                    c.SourceEntityId, c.SourceEntityId.ToString(CultureInfo.InvariantCulture)),
                c.Status!,
                Localized(
                    strings,
                    "notifications.digest.coverageLine",
                    CoverageLineFallback,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["period"] = c.PeriodKey is { } key ? CoveragePeriodName(strings, key, KindsOf(c.SourceEntityId, key)) : string.Empty,
                        ["count"] = c.Count.ToString(CultureInfo.InvariantCulture),
                        ["details"] = coverageDetails[i] ?? string.Empty,
                    }),
                c.At))
            .ToList();

        var (items, omitted) = ShareOut([.. collection, .. maintenance, .. jobFailures, .. coverageItems]);

        // How many of a kind there were in all is asked only when its list is full, at most once for each read above.
        if (collection.Count >= MaxDigestItems)
        {
            var refused = failed.Count(r => MentionsRefusal(r.ErrorMessage));
            Omit(omitted, AuthenticationKind, NotificationEventKind.CollectionFailed,
                refused < MaxDigestItems ? 0 : await refusedRuns.CountAsync(ct).ConfigureAwait(false) - refused);
            Omit(omitted, CollectionKind, NotificationEventKind.CollectionFailed,
                failed.Count - refused < MaxDigestItems
                    ? 0
                    : await otherRuns.CountAsync(ct).ConfigureAwait(false) - (failed.Count - refused));
        }

        if (coverage.Count >= MaxDigestItems)
        {
            // By the seriousness too: a channel is told only of those it takes.
            var counts = await coverageGroups
                .Select(g => new { g.SourceEntityId, g.PeriodKey, g.Status })
                .Distinct()
                .GroupBy(g => g.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var status in counts)
            {
                Omit(omitted, CoverageKind, NotificationEventKind.CollectionFailed,
                    status.Count - coverage.Count(c => c.Status == status.Status), SeverityOf(CoverageKind, status.Status!));
            }
        }

        if (maintenance.Count >= MaxDigestItems)
        {
            var counts = await failedMaintenance
                .GroupBy(r => new { r.JobCode, r.Status })
                .Select(g => new { g.Key.JobCode, g.Key.Status, Count = g.Count() })
                .Where(g => g.Count > MaxDigestItems)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var full in counts)
            {
                Omit(omitted, MaintenanceKind, EventKindOf(MaintenanceKind, full.JobCode, full.Status), full.Count - MaxDigestItems);
            }
        }

        if (jobFailures.Count >= MaxDigestItems)
        {
            var counts = await failedJobs
                .GroupBy(p => p.JobCode)
                .Select(g => new { JobCode = g.Key, Count = g.Count() })
                .Where(g => g.Count > MaxDigestItems)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var full in counts)
            {
                var kind = full.JobCode == MaterializeJobCode ? MaterializationKind : AlertedJobKinds[full.JobCode];
                Omit(omitted, kind, EventKindOf(kind), full.Count - MaxDigestItems);
            }
        }

        var omittedCount = omitted.Values.Sum();

        // ⛔ Нуль адресатів — не помилка, а СТАН, який має бути видно (`D-125`).
        // Мовчазна система без адресатів і мовчазна система без збоїв ззовні
        // однакові; різницю показує лише цей рядок.
        //
        // ⚠ Перевіряється навіть коли транспорт не налаштований: спершу
        // виявиться, що писати нікому, і лише потім — що нічим.
        var subscriberCount = await db.Users
            .AsNoTracking()
            .CountAsync(u => u.ReceivesAlerts && u.IsActive && u.Email != null, ct)
            .ConfigureAwait(false);

        if (subscriberCount == 0)
        {
            items.Add(new DigestItem(
                "recipients",
                "sec.User.ReceivesAlerts",
                "None",
                Localized(strings, "notifications.digest.noRecipients", NoRecipientsFallback, null),
                now));
        }

        // ⚠ Порожнє зведення теж записується, зі статусом «Succeeded».
        // Задача, що мовчить, коли все добре, і задача, що не запускалася,
        // ззовні виглядають однаково — а це різні стани.
        run.Complete(
            items.Count == 0 ? "Succeeded" : "Degraded",
            JsonSerializer.Serialize(
                new Digest(since, now, items.Count, items, [.. ByKind(omitted).Select(o => new DigestRest(o.Kind, o.Count))]), Options),
            clock.UtcNow);

        // ⛔ У чергу йдуть САМЕ ЗБОЇ і одним листом на прогін (`D-119`).
        // Лист на кожну подію — шум; шум вимикають разом із корисними листами.
        // Інформаційний рядок про відсутність адресатів у лист не потрапляє:
        // писати нікому про те, що писати нікому, безглуздо.
        var failures = items.Where(i => i.Kind != "recipients").ToList();

        if (failures.Count > 0)
        {
            db.NotificationOutbox.Add(new Domain.Entities.Integration.NotificationOutboxItem(
                "maintenance.failures",
                Subject(strings, failures.Count + omittedCount),
                string.Join(
                    Environment.NewLine,
                    failures.Select(f => $"[{f.Kind}] {f.Subject}: {f.Status}. {f.Details}")
                        .Concat(ByKind(omitted).Select(o => MoreLine(strings, o.Kind, o.Count)))),
                recipients: null,
                now));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // ⛔ `BE-34`. Одне повідомлення на ГРУПУ збоїв, а не на кожен збій — та
        // сама причина, що й у черзі вище (`D-119`): лист на подію є шум, а шум
        // вимикають разом із корисним. Груп рівно стільки, скільки різних подій
        // матриці правил, бо адміністратор має змогу надіслати «збій збору» в
        // один канал, а «збій задачі» — в інший.
        //
        // ⚠ CL-5: відправлене каналами входить у `sent` підсумку. Інакше розсилка
        // ЛИШЕ каналом (Teams без `Smtp:*`) читалася б як «збої є, відправлено 0» —
        // `SucceededWithErrors` у `/jobs` і жовта картка `jobs`, хоча лист дійшов.
        var channelSent = 0;

        foreach (var group in failures.GroupBy(f => EventKindOf(f.Kind, f.Subject, f.Status)))
        {
            var severities = group.Select(f => SeverityOf(f.Kind, f.Status))
                .Concat(omitted.Keys.Where(o => o.Event == group.Key).Select(o => o.Severity))
                .Distinct()
                .ToList();
            var dispatched = await channels
                .DispatchAsync(group.Key, severities, from => MessageFrom(group, from, severities.Max()), ct)
                .ConfigureAwait(false);

            channelSent += dispatched.Sent;
        }

        await progress.ReportKeyAsync(80, "jobs.notificationSendingQueue", ct).ConfigureAwait(false);

        var (outboxSent, pending) = await outbox.FlushAsync(ct).ConfigureAwait(false);
        var sent = outboxSent + channelSent;

        await progress
            .ReportKeyAsync(
                100,
                "jobs.notificationDone",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["count"] = (items.Count + omittedCount).ToString(CultureInfo.InvariantCulture),
                    // ⚠ CL-5: збоїв для ДОСТАВКИ, без інформаційного рядка «адресатів немає».
                    // Шаблон `jobs.notificationDone` його не показує; читає `JobCompletionWarning`.
                    [JobCompletionWarning.FailuresParam] = (failures.Count + omittedCount).ToString(CultureInfo.InvariantCulture),
                    ["sent"] = sent.ToString(CultureInfo.InvariantCulture),
                    ["pending"] = pending.ToString(CultureInfo.InvariantCulture),
                },
                ct)
            .ConfigureAwait(false);

        // The message of an event for a channel that takes this seriousness and more.
        NotificationEvent MessageFrom(IGrouping<NotificationEventKind, DigestItem> group, NotificationSeverity from, NotificationSeverity highest)
        {
            var named = group.Where(f => SeverityOf(f.Kind, f.Status) >= from).ToList();
            var rest = ByKind(omitted.Where(o => o.Key.Event == group.Key && o.Key.Severity >= from)).ToList();
            var restCount = rest.Sum(o => o.Count);
            var steps = (restCount + UnnamedStep - 1) / UnnamedStep;
            string[] unnamed = steps > 0 ? [string.Create(CultureInfo.InvariantCulture, $"+{steps * UnnamedStep}")] : [];
            return new NotificationEvent(
                group.Key,
                highest,
                // The failures that are only counted belong to the event too, but not their exact number.
                EventKeyOf(group.Key, named.Select(f => f.Subject).Concat(unnamed)),
                Subject(strings, named.Count + restCount),
                string.Join(
                    Environment.NewLine,
                    named.Select(f => $"[{f.Kind}] {f.Subject}: {f.Status}. {f.Details}").Concat(rest.Select(o => MoreLine(strings, o.Kind, o.Count)))));
        }
    }

    /// <summary>
    /// Divides <see cref="MaxDigestItems"/> places among the kinds of failures: first one place for each, then the second, and so on.
    /// </summary>
    /// <remarks>
    /// Many failures of one kind must not take away the message about another: the kinds go to different channels, and the next run
    /// begins after this one, so what is neither named nor counted here is never told. A kind is what a person treats separately:
    /// the event of the matrix, the kind of the line, the seriousness and, for maintenance, the job.
    /// </remarks>
    /// <param name="failures">Failures; inside a kind the most important first.</param>
    /// <returns>The lines of the digest in the given order, and how many of each kind were left out.</returns>
    private static (List<DigestItem> Items, Dictionary<(NotificationEventKind Event, string Kind, NotificationSeverity Severity), int> Omitted) ShareOut(
        List<DigestItem> failures)
    {
        var placed = failures
            .Select((item, order) => (Item: item, Order: order))
            .GroupBy(f => (
                EventKindOf(f.Item.Kind, f.Item.Subject, f.Item.Status),
                f.Item.Kind,
                SeverityOf(f.Item.Kind, f.Item.Status),
                f.Item.Kind == MaintenanceKind ? f.Item.Subject : string.Empty))
            .SelectMany(kind => kind.Select((f, place) => (f.Item, f.Order, Place: place)))
            .OrderBy(f => f.Place)
            .ThenBy(f => f.Order)
            .ToList();

        var omitted = new Dictionary<(NotificationEventKind Event, string Kind, NotificationSeverity Severity), int>();
        foreach (var kind in placed.Skip(MaxDigestItems).GroupBy(
                     f => (EventKindOf(f.Item.Kind, f.Item.Subject, f.Item.Status), f.Item.Kind, SeverityOf(f.Item.Kind, f.Item.Status))))
        {
            omitted[kind.Key] = kind.Count();
        }

        return ([.. placed.Take(MaxDigestItems).OrderBy(f => f.Order).Select(f => f.Item)], omitted);
    }

    /// <summary>The condition of the read of refused sign-ins, for the rows that were read.</summary>
    private static bool MentionsRefusal(string? errorMessage)
        => errorMessage is not null
           && (errorMessage.Contains(CollectionFailure.AuthenticationRefusedKey, StringComparison.Ordinal)
               || errorMessage.Contains(CollectionFailure.AuthenticationMarker, StringComparison.Ordinal));

    /// <summary>How many of each kind were left out, whatever their event and seriousness.</summary>
    private static IEnumerable<(string Kind, int Count)> ByKind(
        IEnumerable<KeyValuePair<(NotificationEventKind Event, string Kind, NotificationSeverity Severity), int>> omitted)
        => omitted.OrderBy(o => o.Key).GroupBy(o => o.Key.Kind).Select(k => (k.Key, k.Sum(o => o.Value)));

    /// <summary>Adds failures that were not even read to those left out; between two reads the number may have changed, so not below zero.</summary>
    private static void Omit(
        Dictionary<(NotificationEventKind Event, string Kind, NotificationSeverity Severity), int> omitted, string kind,
        NotificationEventKind eventKind, int count, NotificationSeverity severity = NotificationSeverity.Error)
    {
        if (count > 0)
        {
            omitted[(eventKind, kind, severity)] = omitted.GetValueOrDefault((eventKind, kind, severity)) + count;
        }
    }

    /// <summary>The line about failures of a kind that have no line of their own.</summary>
    private static string MoreLine(UiStringCatalog? strings, string kind, int count)
        => $"[{kind}] " + Localized(
            strings,
            "notifications.digest.more",
            MoreFallback,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["count"] = count.ToString(CultureInfo.InvariantCulture) });

    /// <summary>The line about the shortened part: the en text of <c>notifications.digest.more</c>.</summary>
    internal const string MoreFallback =
        "and {count} more of this kind. The list is shortened; see all of them in ECR: collection on the Sources page, the rest on the Jobs page.";

    /// <summary>Kind of the line about a maintenance job.</summary>
    private const string MaintenanceKind = "maintenance";

    /// <summary>
    /// Вид рядка зведення для відмови джерела в автентифікації (<c>H-20</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Рядок із цим видом означає, що збір не почнеться взагалі, доки не
    /// втрутиться людина. Решта видів означає «даних поки немає»; сплутати їх —
    /// це чекати на наздоганяння, якого не буде.
    /// </remarks>
    public const string AuthenticationKind = "collection.auth";

    /// <summary>Мова, якою в лист резолвиться причина прогону збору (U12).</summary>
    /// <remarks>
    /// ⚠ Судження: лист — ОДИН на всіх адресатів (<c>recipients: null</c>, політика
    /// <c>sec.User.ReceivesAlerts</c>), і мови адресата модель не зберігає. Тому —
    /// базова мова каталогу, на яку падає будь-який відсутній переклад
    /// (<see cref="Application.Localization.UiStringResolver.DefaultLanguage"/>).
    /// Лист мовою кожного адресата — окрема зміна черги сповіщень.
    /// </remarks>
    public const string DigestLanguage = Application.Localization.UiStringResolver.DefaultLanguage;

    /// <summary>Запасна тема зведення — en-значення <c>notifications.digest.subject</c> у сіді.</summary>
    internal const string SubjectFallback = "ECR: failures in the period — {count}";

    /// <summary>Запасна рамка рядка покриття — en-значення <c>notifications.digest.coverageLine</c>.</summary>
    internal const string CoverageLineFallback = "period {period}: {count} events; {details}";

    /// <summary>Запасний рядок «немає адресатів» — en-значення <c>notifications.digest.noRecipients</c>.</summary>
    internal const string NoRecipientsFallback =
        "Alerts are sent to nobody: no active user has alerts turned on and an email address.";

    /// <summary>
    /// Каталог мови листа; <c>null</c>, якщо каталог недоступний (Y4-04).
    /// </summary>
    /// <remarks>
    /// ⛔ Той самий принцип, що й у <see cref="JobProgressMessageResolver"/>: зведення
    /// збоїв не має падати вдруге через локалізацію — без каталогу йдуть англійські
    /// запасні шаблони.
    /// </remarks>
    private async Task<UiStringCatalog?> DigestStringsAsync(CancellationToken ct)
    {
        try
        {
            return await catalog.GetScopedAsync(DigestLanguage, UiStringScope.Private, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Причина — у ⛔ вище: лист без перекладу кращий за лист, якого немає.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// The period as each project that takes the values calls it: <c>February 2026</c>, or <c>February 2026 / Q2 2026</c> when a source feeds
    /// projects of different kinds.
    /// </summary>
    private static string CoveragePeriodName(UiStringCatalog? strings, int periodKey, IReadOnlyList<PeriodKind> kinds)
    {
        var raw = periodKey.ToString(CultureInfo.InvariantCulture);
        if (strings is null)
        {
            return raw;
        }

        IEnumerable<PeriodKind> named = kinds.Count == 0 ? [PeriodKind.Monthly] : kinds;
        return string.Join(
            " / ",
            named.Select(k => Application.Localization.UiStringResolver.PeriodName(strings, k.ToString(), raw) ?? raw).Distinct(StringComparer.Ordinal));
    }

    /// <summary>Kinds of the periods of the documents, in one command; none without documents.</summary>
    private async Task<Dictionary<long, string>> PeriodKindsAsync(IEnumerable<long?> documentIds, CancellationToken ct)
    {
        var ids = documentIds.OfType<long>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var kinds = await db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .Join(db.Projects.AsNoTracking(), d => d.ProjectId, p => p.Id, (d, p) => new { d.Id, p.PeriodKind })
            .ToListAsync(ct).ConfigureAwait(false);
        return kinds.ToDictionary(k => k.Id, k => k.PeriodKind.ToString());
    }

    /// <summary>Тема листа й повідомлення каналу зі зведенням збоїв.</summary>
    private static string Subject(UiStringCatalog? strings, int count)
        => Localized(
            strings,
            "notifications.digest.subject",
            SubjectFallback,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["count"] = count.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Текст за ключем каталогу мови листа або запасний шаблон, з підстановками.</summary>
    private static string Localized(
        UiStringCatalog? strings, string key, string fallback, IReadOnlyDictionary<string, string>? parameters)
    {
        var template = strings?.Strings is { } map && map.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value)
            ? value
            : fallback;

        return Application.Localization.UiStringResolver.Format(
            template,
            parameters is null ? null : Application.Localization.RowKeyText.Humanize(parameters, strings?.LanguageCode, strings));
    }

    /// <summary>Звичайний вид рядка про збій збору.</summary>
    public const string CollectionKind = "collection";

    /// <summary>
    /// Вид рядка зведення для провалу перенесення в комірки (<c>Q-235</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий від <see cref="CollectionKind"/> навмисно: збір і
    /// матеріалізація — різні задачі з різною ціною відмови
    /// (`MaterializeCollectedDataJob`, D-118) — «точки зібрано, але в комірки
    /// не потрапили» вимагає іншої дії, ніж «джерело не віддало даних».
    /// </remarks>
    public const string MaterializationKind = "materialize";

    /// <summary>
    /// Код задачі матеріалізації в <c>itg.JobProgress</c> — тим самим рядком,
    /// яким її ставить <c>CollectionJob.EnqueueMaterializationAsync</c>
    /// (<c>jobs.EnqueueCoalescedAsync&lt;IMaterializeCollectedDataJob&gt;</c>).
    /// </summary>
    private static readonly string MaterializeJobCode =
        typeof(IMaterializeCollectedDataJob).FullName!;

    /// <summary>
    /// Задачі, чий кінцевий <c>Failed</c> потрапляє в зведення (<c>ФВ-12.4/12.5</c>): код у
    /// <c>itg.JobProgress</c> (повне ім'я маркера) → вид рядка зведення.
    /// </summary>
    /// <remarks>
    /// ⚠ Перелік явний, а не «усі Failed»: збір і матеріалізація мають власні види, а
    /// службові задачі (узгодженість, пошук осиротілих) — власні шляхи. Вид рядка не збігається
    /// з <see cref="CollectionKind"/>, тож <see cref="EventKindOf(string)"/> відносить їх до
    /// <see cref="NotificationEventKind.JobFailed"/> — «збій задачі», а не «збій збору».
    /// </remarks>
    public static IReadOnlyDictionary<string, string> AlertedJobKinds { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [typeof(IRecalculationJob).FullName!] = "recalculation",
            [typeof(IFormulaRecalculationJob).FullName!] = "formula-recalculation",
            [typeof(IExcelImportJob).FullName!] = "excel-import",
            [typeof(IExcelExportJob).FullName!] = "excel-export",
        };

    /// <summary>
    /// Вид рядка зведення за текстом відмови прогону.
    /// </summary>
    /// <param name="errorMessage">Текст із <c>itg.CollectionRun.ErrorMessage</c>.</param>
    /// <returns><see cref="AuthenticationKind"/> або <see cref="CollectionKind"/>.</returns>
    /// <remarks>
    /// ⛔ Відмова в автентифікації дістає ВЛАСНИЙ вид рядка (<c>H-20</c>). У
    /// спільному <c>collection</c> вона читалася б як «зібрано 0 рядків» і
    /// нічим не відрізнялася б від джерела, яке просто мовчить, — а лікують ці
    /// два стани по-різному: перше править адміністратор, друге минає само.
    ///
    /// ⚠ Окремий метод, а не вираз усередині проєкції, саме щоб це правило
    /// можна було перевірити без бази.
    /// </remarks>
    public static string KindOf(string? errorMessage)
        => CollectionFailure.IsAuthenticationRefusal(errorMessage)
            ? AuthenticationKind
            : CollectionKind;

    /// <summary>
    /// Подія матриці правил за видом рядка зведення (<c>BE-34</c>).
    /// </summary>
    /// <param name="digestKind">Вид рядка: <see cref="CollectionKind"/> та сусіди.</param>
    /// <remarks>
    /// ⚠ Збій ЗБОРУ і збій ЗАДАЧІ — різні події матриці, бо їх лікують різні
    /// люди: перше — той, хто відповідає за джерело, друге — той, хто за
    /// сервер. Відмова джерела в автентифікації (<see cref="AuthenticationKind"/>)
    /// лишається збоєм збору: адресат той самий, хоч дія і термінова.
    /// </remarks>
    public static NotificationEventKind EventKindOf(string digestKind)
        => digestKind is CollectionKind or AuthenticationKind or CoverageKind
            ? NotificationEventKind.CollectionFailed
            : NotificationEventKind.JobFailed;

    /// <summary>
    /// Подія матриці за видом, темою і статусом рядка: уточнює <see cref="EventKindOf(string)"/>
    /// для подій, що мають власну клітинку матриці (ФВ-12.5, REQ-CLOSURE №36).
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього правило «ExportFailed / PartitionsRunningOut / ConsistencyIssuesFound → канал»
    /// можна було налаштувати, але воно ніколи не спрацьовувало: усі три йшли як
    /// <see cref="NotificationEventKind.JobFailed"/>. ⚠ Лише <c>Degraded</c> (знахідки, мала
    /// запас партицій) — власна подія; падіння самої перевірки (<c>Failed</c>) — збій задачі.
    /// </remarks>
    public static NotificationEventKind EventKindOf(string digestKind, string subject, string status)
    {
        if (digestKind == "excel-export")
        {
            return NotificationEventKind.ExportFailed;
        }

        if (digestKind == MaintenanceKind && status == "Degraded")
        {
            if (subject == PartitionCheckJob.Code)
            {
                return NotificationEventKind.PartitionsRunningOut;
            }

            if (subject == ConsistencyCheckJob.Code)
            {
                return NotificationEventKind.ConsistencyIssuesFound;
            }
        }

        return EventKindOf(digestKind);
    }

    /// <summary>
    /// Вид рядка зведення для події журналу покриття (<c>ІНТ-3.3</c>, <c>D-118</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Подія матриці — <see cref="NotificationEventKind.CollectionFailed"/>, а
    /// не <see cref="NotificationEventKind.JobFailed"/>: задача відпрацювала, а
    /// пропуск лікує той, хто відповідає за джерело й мапінг (стеля точок,
    /// закритий період), а не той, хто за сервер.
    /// </remarks>
    public const string CoverageKind = "coverage";

    /// <summary>
    /// Серйозність рядка зведення для матриці правил (<c>BE-34</c>).
    /// </summary>
    /// <param name="digestKind">Вид рядка.</param>
    /// <param name="status">Статус рядка.</param>
    /// <remarks>
    /// ⚠ Попередження — події покриття, де значення не записано, але причина
    /// відома й не є дефектом:
    /// <list type="bullet">
    /// <item><see cref="CollectionCoverage.SkippedPeriodClosed"/> — період закрито
    /// навмисно, людина вирішує, чи відкривати його;</item>
    /// <item><see cref="CollectionCoverage.SkippedWriteConflict"/> — рядок
    /// змінювали під час запису; значення не втрачено, наступний прогін
    /// спробує знову, і стан зазвичай минає сам;</item>
    /// <item><see cref="CollectionCoverage.SkippedNeedsConfirmation"/> — правило
    /// періоду вимагає підтвердження людини: потрібна дія, але це робота за
    /// правилом, а не збій.</item>
    /// </list>
    /// Стеля точок (<see cref="CollectionCoverage.SkippedPointCeiling"/>) —
    /// помилка: інтервал не згорнуто через конфігурацію, і сам він не мине.
    /// Події синку довідника (<c>D-212</c>): <see cref="CollectionCoverage.RegistryAutoCreated"/>
    /// — інформація (синк зробив свою роботу за політикою <c>External</c>);
    /// <see cref="CollectionCoverage.RegistryElementUnlinked"/>,
    /// <see cref="CollectionCoverage.RegistryDeactivated"/>,
    /// <see cref="CollectionCoverage.RegistryReactivated"/>,
    /// <see cref="CollectionCoverage.RegistryRuleViolation"/>,
    /// <see cref="CollectionCoverage.RegistryExternalKeyRelinked"/> — попередження:
    /// довідник змінився або чекає рішення людини, але це не збій.
    /// D2-02: <see cref="CollectionCoverage.PartialCoverage"/> (число записано, але
    /// неповне) і <see cref="CollectionCoverage.SkippedNoData"/> (даних за скінчений
    /// період немає, комірку не оновлено) — попередження: людина звіряє джерело.
    /// Решта рядків зведення — збої, як і раніше.
    /// A channel gets the lines that are at least as serious as its rule asks for, and is told how many more of those there are.
    /// </remarks>
    public static NotificationSeverity SeverityOf(string digestKind, string status)
        => digestKind != CoverageKind
            ? NotificationSeverity.Error
            : status is CollectionCoverage.RegistryAutoCreated or CollectionCoverage.SkippedDependency
                ? NotificationSeverity.Info
                : CoverageBelowError.Contains(status)
                    ? NotificationSeverity.Warning
                    : NotificationSeverity.Error;

    /// <summary>Statuses of coverage that are not errors (<see cref="SeverityOf"/>); a list, because the read puts errors first.</summary>
    private static readonly List<string> CoverageBelowError =
    [
        CollectionCoverage.RegistryAutoCreated,
        CollectionCoverage.SkippedDependency,
        CollectionCoverage.SkippedPeriodClosed,
        CollectionCoverage.SkippedWriteConflict,
        CollectionCoverage.SkippedNeedsConfirmation,
        CollectionCoverage.RegistryElementUnlinked,
        CollectionCoverage.RegistryDeactivated,
        CollectionCoverage.RegistryReactivated,
        CollectionCoverage.RegistryRuleViolation,
        CollectionCoverage.RegistryExternalKeyRelinked,
        CollectionCoverage.PartialCoverage,
        CollectionCoverage.SkippedNoData,
    ];

    /// <summary>
    /// Ключ дедуплікації: той самий НАБІР збоїв дає той самий ключ.
    /// </summary>
    /// <param name="kind">Подія матриці правил.</param>
    /// <param name="subjects">Що саме збоїло — джерела, коди задач.</param>
    /// <remarks>
    /// ⛔ Довгий набір згортається у відбиток, а НЕ обрізається. Обрізання дало
    /// б один ключ різним наборам збоїв: новий збій, що не вліз у двісті
    /// символів, придушувався б як «та сама подія» — тиха втрата рівно того
    /// сповіщення, заради якого все це й існує.
    /// </remarks>
    public static string EventKeyOf(NotificationEventKind kind, IEnumerable<string> subjects)
    {
        ArgumentNullException.ThrowIfNull(subjects);

        var joined = string.Join(
            "|", subjects.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        var key = $"{kind}:{joined}";

        if (key.Length <= NotificationDelivery.EventKeyMaxLength)
        {
            return key;
        }

        var digest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(joined));

        return $"{kind}:{Convert.ToHexString(digest)[..32]}";
    }

    /// <summary>Налаштування серіалізації зведення; спільні на всі виклики.</summary>
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Найдовше вікно, яке наздоганяє прогін після серії власних збоїв (J1-02).
    /// </summary>
    /// <remarks>
    /// Тиждень: після довгого простою зведення не тягне в один лист увесь журнал, а
    /// збої старші за тиждень уже видно на екранах обслуговування.
    /// </remarks>
    public static TimeSpan MaxCatchUp => TimeSpan.FromDays(7);

    /// <summary>Від якого моменту брати збої.</summary>
    /// <remarks>
    /// ⚠ Межа — початок ПОПЕРЕДНЬОГО прогону цієї задачі, а не «останні N
    /// годин». Розклад можуть змінити, задачу — перезапустити руками, і фіксоване
    /// вікно тоді або пропустило б збої, або показало б їх удруге.
    ///
    /// ⛔ J1-02: лише ЗАВЕРШЕНОГО і не <c>Failed</c> прогону. Прогін комітиться ДО роботи,
    /// тож той, що впав (дедлок, таймаут скану, обрив з'єднання) до коміту листа, лишав
    /// своє <c>StartedAt</c> межею для наступного — і збої його вікна не потрапляли ні
    /// в лист, ні в канали, а про сам збій зведення мовчить (<c>JobCode != Code</c>).
    /// Тепер наступний прогін бере вікно невдалого на себе. Ціна — можливий дубль, якщо
    /// прогін упав ПІСЛЯ коміту листа (at-least-once), але не тиша. Те саме для
    /// <c>Running</c>, що загинув разом із процесом (<c>FinishedAt</c> порожній).
    /// </remarks>
    private async Task<DateTime> SinceAsync(DateTime now, CancellationToken ct)
    {
        var previous = await db.MaintenanceRuns
            .AsNoTracking()
            .Where(r => r.JobCode == Code
                        && r.FinishedAt != null
                        && r.Status != MaintenanceRunFailure.FailedStatus)
            .OrderByDescending(r => r.StartedAt)
            .Take(1)
            .Select(r => (DateTime?)r.StartedAt)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (previous is null)
        {
            return now - FirstRunLookback;
        }

        var floor = now - MaxCatchUp;
        return previous.Value < floor ? floor : previous.Value;
    }

    /// <summary>Зведення за період.</summary>
    /// <param name="Since">Початок вікна.</param>
    /// <param name="Until">Кінець вікна.</param>
    /// <param name="Count">Скільки збоїв увійшло.</param>
    /// <param name="Items">Самі збої.</param>
    /// <param name="Omitted">Failures without a line of their own.</param>
    private sealed record Digest(
        DateTime Since, DateTime Until, int Count, IReadOnlyList<DigestItem> Items, IReadOnlyList<DigestRest> Omitted);

    /// <summary>Failures of one kind that have no line of their own in the digest.</summary>
    /// <param name="Kind">Kind of the line.</param>
    /// <param name="Count">How many.</param>
    private sealed record DigestRest(string Kind, int Count);

    /// <summary>Один збій у зведенні.</summary>
    /// <param name="Kind">Звідки: <c>collection</c> або <c>maintenance</c>.</param>
    /// <param name="Subject">Що саме: сутність джерела або код задачі.</param>
    /// <param name="Status">Статус прогону.</param>
    /// <param name="Details">Подробиці — без стеків (ФВ-6.11).</param>
    /// <param name="At">Коли завершився.</param>
    private sealed record DigestItem(
        string Kind, string Subject, string Status, string? Details, DateTime? At);
}

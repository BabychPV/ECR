// src/Ecr.Application/Workflow/SheetWorkflowNotifier.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Application.Workflow;

/// <summary>
/// ✎ D-451: листи «Аркуш подано» (погоджувачам поточного кроку) і «Аркуш повернуто» (власнику документа й
/// учасникам із наданням Write/Submit) — рішення людини 24.10, за замовчуванням вимкнені.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Вмикає лист ІСНУЮЧА матриця правил: подія <see cref="NotificationEventKind.SheetSubmitted"/> /
/// <see cref="NotificationEventKind.SheetReturned"/> × УВІМКНЕНИЙ канал пошти (<see cref="NotificationChannelKind.Smtp"/>),
/// межа серйозності — <c>Info</c>. Правил на ці події сід не створює, тож оновлена інсталяція не починає слати.
/// Лист АДРЕСНИЙ: адресати каналу (явні адреси й ролі) його не отримують — канал лише каже «пошта ввімкнена».
/// Правило на канал Teams ігнорується: картка в груповий чат показала б аркуш тим, хто його не бачить.
/// </para>
/// <para>
/// ⛔ Подія кладеться в ЧЕРГУ <c>itg.NotificationOutbox</c> (<see cref="INotificationOutbox"/>, той самий шлях, що й
/// листи передач зрізу), а надсилає її <c>NotificationJob</c> → <c>OutboxDispatcher</c>: стан доставки (Sent/Failed,
/// спроби) — у рядку черги, не в журналі доставок матриці.
/// ✎ D-451 (рішення координатора 24.10): година — пізно для «повернуто», тож після постановки ставиться разова
/// задача <see cref="IOutboxFlushJob"/> ЗЛИТТЯМ на одну ціль — сплеск подань дає один прогін, лист іде за
/// секунди-хвилину. Збій постановки задачі листа не губить: його забере щогодинний прогін.
/// </para>
/// <para>
/// ⛔ ПІСЛЯ коміту дії і без права її валити (той самий принцип, що <c>PeriodStateJob.NotifyAsync</c>): будь-який збій
/// тут — запис у журнал сервера, а подання/повернення вже зафіксоване й лишається успішним. Ціна — процес, убитий
/// між комітом дії й постановкою листа, лист втрачає; лист інформаційний, а не умова дії. Збір адресатів
/// ВСЕРЕДИНІ транзакції подання тримав би виняткове блокування аркуша на час N рішень про доступ.
/// </para>
/// <para>
/// ⛔ Адресатів вирішує <see cref="IAccessDecisionService"/> профілем КОЖНОГО кандидата: «подано» — той, кому
/// <c>CanApproveAsync</c> дозволяє погодити аркуш зараз (роль поточного кроку маршруту + грант ≥ Approve, у тому
/// числі учасник із наданням Approve, D-444), «повернуто» — той, хто бачить документ і аркуш. Сховище дає лише
/// передфільтр кандидатів. Хто діяв — листа про власну дію не отримує.
/// </para>
/// </remarks>
public sealed partial class SheetWorkflowNotifier(
    INotificationDispatchStore rules,
    ISheetWorkflowMailStore store,
    IAccessDecisionService access,
    IDocumentStore documents,
    IUiStringCatalog catalog,
    INotificationOutbox outbox,
    IUnitOfWork uow,

    // ✎ D-451: разова задача «відправити зараз» (злиттям) після постановки; `null` — тестові фабрики без черги задач.
    IBackgroundJobScheduler? jobs = null,
    ILogger<SheetWorkflowNotifier>? logger = null)
{
    /// <summary>Код події черги для «подано».</summary>
    public const string SubmittedEventCode = "sheet.submitted";

    /// <summary>Код події черги для «повернуто».</summary>
    public const string ReturnedEventCode = "sheet.returned";

    /// <summary>Ключі шаблону «подано» в каталозі рядків.</summary>
    public const string SubmittedSubjectKey = "notifications.sheetSubmitted.subject";

    /// <inheritdoc cref="SubmittedSubjectKey"/>
    public const string SubmittedBodyKey = "notifications.sheetSubmitted.body";

    /// <summary>✎ b50: код події черги для «затверджено».</summary>
    public const string ApprovedEventCode = "sheet.approved";

    /// <summary>✎ b50: ключі шаблону «затверджено» в каталозі рядків.</summary>
    public const string ApprovedSubjectKey = "notifications.sheetApproved.subject";

    /// <inheritdoc cref="ApprovedSubjectKey"/>
    public const string ApprovedBodyKey = "notifications.sheetApproved.body";

    /// <summary>Ключі шаблону «повернуто» в каталозі рядків.</summary>
    public const string ReturnedSubjectKey = "notifications.sheetReturned.subject";

    /// <inheritdoc cref="ReturnedSubjectKey"/>
    public const string ReturnedBodyKey = "notifications.sheetReturned.body";

    /// <summary>
    /// The most candidates whose rights are asked for one mail. J06: the only person who may approve can stand behind hundreds of others, so
    /// all are asked, <see cref="CandidatesPerBatch"/> at a time.
    /// </summary>
    /// <remarks>⚠ Обрізання — не мовчазне: попередження в журнал сервера з числом відкинутих.</remarks>
    public const int MaxCandidates = 5_000;

    /// <summary>People whose rights are asked together: the profiles are one batch, and the right to approve is another.</summary>
    private const int CandidatesPerBatch = 200;

    /// <summary>Довжина теми в черзі (<c>itg.NotificationOutbox.Subject</c>).</summary>
    private const int SubjectMaxLength = 400;

    /// <summary>Довжина переліку адрес у черзі (<c>itg.NotificationOutbox.Recipients</c>).</summary>
    private const int RecipientsMaxLength = 4000;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "D-451: лист {EventCode} не поставлено (документ {DocumentId}, аркуш {SheetDefId}, період {PeriodKey}); дія лишається успішною.")]
    private static partial void LogFailed(
        ILogger logger, string eventCode, long documentId, int sheetDefId, int periodKey, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "D-451: лист {EventCode} — кандидатів {Count}, перевірено перших {Max}; решта без листа (документ {DocumentId}).")]
    private static partial void LogTruncated(ILogger logger, string eventCode, int count, int max, long documentId);

    /// <summary>
    /// ✎ fx-workflow-mail-silent (16.12): лист увімкнений, але не поставлений — причина й числа в журнал сервера.
    /// </summary>
    /// <remarks>
    /// ⛔ Копія live: у жодного користувача не було <c>Email</c>, подання/повернення не ставили листа і не писали НІЧОГО —
    /// для адміна це виглядало як «пошта зламана», хоча тест SMTP доходив. «Немає адрес» — дія адміна: Warning.
    /// </remarks>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "D-451: лист {EventCode} не поставлено: {Reason} (документ {DocumentId}, аркуш {SheetDefId}, період {PeriodKey}; кандидатів {Candidates}, бачать аркуш {Visible}, без пошти {WithoutEmail}). Заповніть пошту користувачів (Адміністрування → Користувачі) або увімкніть синхронізацію з AD.")]
    private static partial void LogNoMailbox(
        ILogger logger, string eventCode, string reason, long documentId, int sheetDefId, int periodKey,
        int candidates, int visible, int withoutEmail);

    /// <summary>Лист не поставлено з законної причини (немає кандидатів, ніхто не бачить аркуш, версія без погодження).</summary>
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "D-451: лист {EventCode} не поставлено: {Reason} (документ {DocumentId}, аркуш {SheetDefId}, період {PeriodKey}; кандидатів {Candidates}, бачать аркуш {Visible}, без пошти {WithoutEmail}).")]
    private static partial void LogSkipped(
        ILogger logger, string eventCode, string reason, long documentId, int sheetDefId, int periodKey,
        int candidates, int visible, int withoutEmail);

    /// <summary>Лист поставлено, але частина адресатів без пошти — їх названо числом.</summary>
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "D-451: лист {EventCode} поставлено {Sent} адресатам; без пошти {WithoutEmail} (документ {DocumentId}, аркуш {SheetDefId}, період {PeriodKey}).")]
    private static partial void LogPartial(
        ILogger logger, string eventCode, int sent, int withoutEmail, long documentId, int sheetDefId, int periodKey);

    /// <summary>Причини мовчазного виходу — стабільні слова журналу (за ними шукає адмін і тест).</summary>
    internal static class SkipReason
    {
        public const string NoFacts = "no-facts";
        public const string NoCandidates = "no-candidates";
        public const string NobodySeesSheet = "nobody-sees-sheet";
        public const string NoEmail = "no-email";
        public const string WorkflowNone = "workflow-none";
    }

    private void Skipped(
        string eventCode, string reason, long documentId, int sheetDefId, PeriodKey periodKey,
        int candidates = 0, int visible = 0, int withoutEmail = 0)
        => LogSkipped(Logger, eventCode, reason, documentId, sheetDefId, periodKey.Value, candidates, visible, withoutEmail);

    /// <summary>Лист «Аркуш подано» погоджувачам поточного кроку; викликається ПІСЛЯ коміту подання.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="submitterId">Хто подав (листа не отримує).</param>
    /// <param name="at">Момент подання, UTC.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⛔ Не кидає ніколи: збій — у журнал сервера.</remarks>
    public Task SubmittedAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int submitterId, DateTime at, CancellationToken ct)
        => SafelyAsync(
            SubmittedEventCode, documentId, sheetDefId, periodKey,
            () => SubmittedCoreAsync(documentId, sheetDefId, periodKey, submitterId, at, ct));

    /// <summary>
    /// ✎ b50: лист «Аркуш затверджено» супервізорам документа; викликається ПІСЛЯ коміту ОСТАТОЧНОГО затвердження.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="approverId">Хто затвердив (листа не отримує).</param>
    /// <param name="at">Момент затвердження, UTC.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⛔ Не кидає ніколи: збій — у журнал сервера.</remarks>
    public Task ApprovedAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int approverId, DateTime at, CancellationToken ct)
        => SafelyAsync(
            ApprovedEventCode, documentId, sheetDefId, periodKey,
            () => ApprovedCoreAsync(documentId, sheetDefId, periodKey, approverId, at, ct));

    /// <summary>Лист «Аркуш повернуто» власнику й учасникам Write/Submit; викликається ПІСЛЯ коміту повернення.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="returnerId">Хто повернув (листа не отримує).</param>
    /// <param name="at">Момент повернення, UTC.</param>
    /// <param name="reason">Причина повернення.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⛔ Не кидає ніколи: збій — у журнал сервера.</remarks>
    public Task ReturnedAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int returnerId, DateTime at, string? reason,
        CancellationToken ct)
        => SafelyAsync(
            ReturnedEventCode, documentId, sheetDefId, periodKey,
            () => ReturnedCoreAsync(documentId, sheetDefId, periodKey, returnerId, at, reason, ct));

    private async Task SafelyAsync(
        string eventCode, long documentId, int sheetDefId, PeriodKey periodKey, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Лист — не умова дії: подання/повернення вже закомічене (D-451).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFailed(Logger, eventCode, documentId, sheetDefId, periodKey.Value, ex);
        }
    }

    private ILogger Logger => logger ?? NullLogger<SheetWorkflowNotifier>.Instance;

    private async Task SubmittedCoreAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int submitterId, DateTime at, CancellationToken ct)
    {
        if (!await IsEnabledAsync(NotificationEventKind.SheetSubmitted, ct).ConfigureAwait(false))
        {
            return;
        }

        var facts = await store.GetFactsAsync(documentId, sheetDefId, periodKey, submitterId, ct).ConfigureAwait(false);
        if (facts is null)
        {
            Skipped(SubmittedEventCode, SkipReason.NoFacts, documentId, sheetDefId, periodKey);
            return;
        }

        // ⛔ Кандидати — носії ролі ПОТОЧНОГО кроку (маршрут той самий, що бачить `CanApproveAsync`); маршруту
        // немає — носії ролей із грантом Approve. Плюс учасники з наданням Approve (D-444): роль кроку їм однаково
        // потрібна, і перевіряє її саме рішення нижче, а не цей перелік.
        var step = await access.CurrentApprovalStepAsync(documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);
        var candidates = new HashSet<int>(
            step is null
                ? await store.ApproverRoleHoldersAsync(ct).ConfigureAwait(false)
                : await store.RoleHoldersAsync(step.RoleId, ct).ConfigureAwait(false));

        // ✎ B155: крок маршруту шаблону задовольняє й загальний Approver — його носії теж кандидати (рішення нижче).
        if (step?.AlternativeRoleId is { } alternative)
        {
            candidates.UnionWith(await store.RoleHoldersAsync(alternative, ct).ConfigureAwait(false));
        }

        candidates.UnionWith(await store
            .ParticipantsAsync(documentId, facts.SheetCode, periodKey, [GrantLevel.Approve], ct)
            .ConfigureAwait(false));

        // ✎ P-1129-ACCESS (3a): у режимі власника погоджує власник документа і суперкористувач (роль кроку не діє) —
        // вони кандидати; рішення нижче те саме. Legacy — порожньо.
        candidates.UnionWith(await store.OwnerModeApproversAsync(documentId, ct).ConfigureAwait(false) ?? []);

        // Who works in place of the owner is asked to approve only where they may; otherwise the letter tells them, as it tells the owner.
        var standIns = await store.CurrentStandInsAsync(documentId, ct).ConfigureAwait(false) ?? [];
        candidates.UnionWith(standIns.Where(s => s.MayApprove).Select(s => s.UserId));

        candidates.Remove(submitterId);
        var total = candidates.Count;
        var withoutEmail = await KeepMailboxesAsync(candidates, ct).ConfigureAwait(false);

        // The route of the sheet is read already: the batches do not read it again.
        var recipients = await WhoMayApproveAsync(
            candidates, new KnownStepRole(step?.RoleId, step?.AlternativeRoleId), documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);

        // ✎ b50 (вимога 05.12: «при поданні — власнику або тому, хто заміняє»): власник документа і ЧИННІ заступники
        // (режим власника, ValidFrom/ValidTo) отримують лист про подання й без права погодити — їм це інформація, а не
        // дія. Видимість аркуша — та сама перевірка; подавач листа про власну дію не отримує. Повтори знімає `Distinct`.
        var informed = new HashSet<int>(
            await store.CurrentDeputiesAsync(documentId, ct).ConfigureAwait(false) ?? []);
        if (await store.OwnerModeApproversAsync(documentId, ct).ConfigureAwait(false) is { Length: > 0 })
        {
            informed.Add(facts.OwnerUserId);
        }

        informed.UnionWith(standIns.Select(s => s.UserId));

        informed.Remove(submitterId);
        informed.ExceptWith(recipients);
        var informedTotal = informed.Count;
        withoutEmail += await KeepMailboxesAsync(informed, ct).ConfigureAwait(false);
        recipients.AddRange(
            await WhoSeesAsync(SubmittedEventCode, informed, documentId, sheetDefId, periodKey, ct).ConfigureAwait(false));

        await EnqueueAsync(
            SubmittedEventCode, SubmittedSubjectKey, SubmittedBodyKey, documentId, sheetDefId, periodKey, facts, at,
            reason: null, total + informedTotal, withoutEmail, recipients, ct).ConfigureAwait(false);
    }

    private async Task ReturnedCoreAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int returnerId, DateTime at, string? reason,
        CancellationToken ct)
    {
        if (!await IsEnabledAsync(NotificationEventKind.SheetReturned, ct).ConfigureAwait(false))
        {
            return;
        }

        // ✎ B138 (дизайн B75): аркуш версії без подання й затвердження нікому не «повертається» - повернення в роботу
        // старого стану (перенос версії) лишається дією без листа. Перевірка ПІСЛЯ правила: без правила - 0 звернень.
        if (await documents.GetWorkflowModeForPeriodAsync(documentId, periodKey.Value, ct).ConfigureAwait(false)
            == WorkflowMode.None)
        {
            Skipped(ReturnedEventCode, SkipReason.WorkflowNone, documentId, sheetDefId, periodKey);
            return;
        }

        var facts = await store.GetFactsAsync(documentId, sheetDefId, periodKey, returnerId, ct).ConfigureAwait(false);
        if (facts is null)
        {
            Skipped(ReturnedEventCode, SkipReason.NoFacts, documentId, sheetDefId, periodKey);
            return;
        }

        // ⛔ Власник (D-443: `CreatedByUserId`, змінюється передачею власності) + учасники, що заповнюють або
        // подають цей аркуш (D-443: Write — передача місяця, Submit — ще й подання). Approve-учасник — погоджувач,
        // не автор, і про повернення, яке, можливо, сам зробив, листа не потребує.
        var candidates = new HashSet<int> { facts.OwnerUserId };
        candidates.UnionWith(await store
            .ParticipantsAsync(documentId, facts.SheetCode, periodKey, [GrantLevel.Write, GrantLevel.Submit], ct)
            .ConfigureAwait(false));
        candidates.UnionWith((await store.CurrentStandInsAsync(documentId, ct).ConfigureAwait(false) ?? []).Select(s => s.UserId));
        candidates.Remove(returnerId);
        var total = candidates.Count;
        var withoutEmail = await KeepMailboxesAsync(candidates, ct).ConfigureAwait(false);

        var recipients = await WhoSeesAsync(ReturnedEventCode, candidates, documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);

        await EnqueueAsync(
            ReturnedEventCode, ReturnedSubjectKey, ReturnedBodyKey, documentId, sheetDefId, periodKey, facts, at, reason,
            total, withoutEmail, recipients, ct).ConfigureAwait(false);
    }

    private async Task ApprovedCoreAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int approverId, DateTime at, CancellationToken ct)
    {
        if (!await IsEnabledAsync(NotificationEventKind.SheetApproved, ct).ConfigureAwait(false))
        {
            return;
        }

        var facts = await store.GetFactsAsync(documentId, sheetDefId, periodKey, approverId, ct).ConfigureAwait(false);
        if (facts is null)
        {
            Skipped(ApprovedEventCode, SkipReason.NoFacts, documentId, sheetDefId, periodKey);
            return;
        }

        // ✎ b50 (вимога 05.12: «апрув — лист супервізору»): ЧИННІ супервізори документа (режим власника). Хто затвердив —
        // листа про власну дію не отримує; без доступу до аркуша — теж.
        var candidates = new HashSet<int>(
            await store.CurrentSupervisorsAsync(documentId, ct).ConfigureAwait(false) ?? []);
        candidates.Remove(approverId);
        var total = candidates.Count;
        var withoutEmail = await KeepMailboxesAsync(candidates, ct).ConfigureAwait(false);

        var recipients = await WhoSeesAsync(ApprovedEventCode, candidates, documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);

        await EnqueueAsync(
            ApprovedEventCode, ApprovedSubjectKey, ApprovedBodyKey, documentId, sheetDefId, periodKey, facts, at,
            reason: null, total, withoutEmail, recipients, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ огляд #1289: лишає в переліку лише тих, у кого є адреса, і повертає, скількох прибрано. Кандидати без пошти не
    /// займають місць у межі <see cref="MaxCandidates"/> і не коштують перевірки права — їх лише названо числом у журналі.
    /// </summary>
    private async Task<int> KeepMailboxesAsync(HashSet<int> candidates, CancellationToken ct)
    {
        if (candidates.Count == 0)
        {
            return 0;
        }

        var before = candidates.Count;
        var withEmail = (await store.MailboxesAsync(candidates, ct).ConfigureAwait(false)).Select(m => m.UserId);
        candidates.IntersectWith(withEmail);

        return before - candidates.Count;
    }

    /// <summary>Чи є ввімкнене правило «подія → увімкнений канал пошти», що пропускає <c>Info</c>.</summary>
    private async Task<bool> IsEnabledAsync(NotificationEventKind kind, CancellationToken ct)
    {
        var plan = await rules.GetPlanAsync(ct).ConfigureAwait(false);

        return plan.TargetsOf(kind, NotificationSeverity.Info).Any(c => c.Kind == NotificationChannelKind.Smtp);
    }

    /// <summary>Who of the candidates may approve the sheet and sees it.</summary>
    private async Task<List<int>> WhoMayApproveAsync(
        HashSet<int> candidates, KnownStepRole step, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
    {
        var found = new List<int>();
        foreach (var portion in Capped(SubmittedEventCode, candidates, documentId).Chunk(CandidatesPerBatch))
        {
            var profiles = await ProfilesAsync(portion, ct).ConfigureAwait(false);
            var decisions = await access
                .CanApproveManyAsync(profiles, documentId, sheetDefId, periodKey, sheetCopyId: null, step, ct).ConfigureAwait(false);

            // The decision refuses who does not see the document; what is left is a sheet closed to a role.
            found.AddRange(await WhoSeesSheetAsync(profiles, decisions, documentId, sheetDefId, periodKey, ct).ConfigureAwait(false));
        }

        return found;
    }

    /// <summary>Who of the candidates sees the document and the sheet.</summary>
    private async Task<List<int>> WhoSeesAsync(
        string eventCode, HashSet<int> candidates, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
    {
        var found = new List<int>();
        foreach (var portion in Capped(eventCode, candidates, documentId).Chunk(CandidatesPerBatch))
        {
            var profiles = await ProfilesAsync(portion, ct).ConfigureAwait(false);
            var decisions = await ReadDecisionsAsync(profiles, documentId, ct).ConfigureAwait(false);
            found.AddRange(await WhoSeesSheetAsync(profiles, decisions, documentId, sheetDefId, periodKey, ct).ConfigureAwait(false));
        }

        return found;
    }

    /// <summary>Whether each of the people sees the document; empty - there is nobody to ask about, or no such document.</summary>
    private async Task<IReadOnlyList<EditDecision>> ReadDecisionsAsync(List<AccessProfile> profiles, long documentId, CancellationToken ct)
    {
        if (profiles.Count == 0)
        {
            return [];
        }

        try
        {
            return await access.CanReadDocumentOfManyAsync(profiles, documentId, ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            return [];
        }
    }

    /// <summary>The profiles of a portion in its order; a person whose account is switched off has none and gets no mail.</summary>
    private async Task<List<AccessProfile>> ProfilesAsync(int[] userIds, CancellationToken ct)
    {
        var profiles = await access.BuildProfilesAsync(userIds, ct).ConfigureAwait(false);

        return [.. userIds.Where(profiles.ContainsKey).Select(id => profiles[id])];
    }

    /// <summary>
    /// Who of the people with a positive decision sees the sheet: the check of the sheet routes (<see cref="Documents.DocumentVisibility"/>).
    /// A document that has just been deleted gives no mail.
    /// </summary>
    private async Task<IEnumerable<int>> WhoSeesSheetAsync(
        List<AccessProfile> profiles, IReadOnlyList<EditDecision> decisions, long documentId, int sheetDefId, PeriodKey periodKey,
        CancellationToken ct)
    {
        var allowed = profiles.Take(decisions.Count).Where((_, i) => decisions[i].IsAllowed).ToList();
        try
        {
            var seen = await Documents.DocumentVisibility
                .WhoSeesSheetAsync(documents, access, allowed, documentId, sheetDefId, periodKey, ct).ConfigureAwait(false);

            return seen.Select(p => p.UserId);
        }
        catch (NotFoundException)
        {
            return [];
        }
    }

    private IEnumerable<int> Capped(string eventCode, HashSet<int> candidates, long documentId)
    {
        if (candidates.Count > MaxCandidates)
        {
            LogTruncated(Logger, eventCode, candidates.Count, MaxCandidates, documentId);
        }

        return candidates.Order().Take(MaxCandidates);
    }

    /// <summary>
    /// Лист кожному адресату ЙОГО мовою (як ролі каналу, <c>D-263</c>): групи за мовою, у кожній — шаблон каталогу
    /// з підстановками. Усі рядки черги — одним <c>SaveChanges</c>.
    /// </summary>
    private async Task EnqueueAsync(
        string eventCode, string subjectKey, string bodyKey, long documentId, int sheetDefId, PeriodKey periodKey,
        SheetMailFacts facts, DateTime at, string? reason, int candidates, int withoutEmail, List<int> recipients,
        CancellationToken ct)
    {
        if (recipients.Count == 0)
        {
            if (candidates > 0 && withoutEmail == candidates)
            {
                LogNoMailbox(
                    Logger, eventCode, SkipReason.NoEmail, documentId, sheetDefId, periodKey.Value, candidates, 0,
                    withoutEmail);
                return;
            }

            Skipped(
                eventCode, candidates == 0 ? SkipReason.NoCandidates : SkipReason.NobodySeesSheet, documentId,
                sheetDefId, periodKey, candidates, 0, withoutEmail);
            return;
        }

        // ✎ b50: одна людина через кілька ролей — один лист (за Id); дві облікові записи з однією адресою — теж один.
        // Адресу перевіряємо ще раз: її могли стерти між відбором кандидатів і цим кроком.
        var visible = recipients.Distinct().ToList();
        var found = await store.MailboxesAsync(visible, ct).ConfigureAwait(false);
        withoutEmail += visible.Count - found.Select(m => m.UserId).Distinct().Count();
        var mailboxes = found.DistinctBy(m => m.Email, StringComparer.OrdinalIgnoreCase).ToList();
        if (mailboxes.Count == 0)
        {
            LogNoMailbox(
                Logger, eventCode, SkipReason.NoEmail, documentId, sheetDefId, periodKey.Value, candidates,
                visible.Count, withoutEmail);
            return;
        }

        if (withoutEmail > 0)
        {
            LogPartial(Logger, eventCode, mailboxes.Count, withoutEmail, documentId, sheetDefId, periodKey.Value);
        }

        var link = store.SheetLink(documentId, periodKey, facts.SheetCode);

        foreach (var group in mailboxes.GroupBy(m => m.Language, StringComparer.OrdinalIgnoreCase))
        {
            var texts = await catalog.GetAsync(group.Key, ct).ConfigureAwait(false);
            var strings = texts.Strings;
            var args = UiStringResolver.WithLocalizedPeriods(texts, Args(facts, group.Key, at, reason, link));

            string Fill(string key)
                => args.Aggregate(
                    strings.GetValueOrDefault(key, key),
                    (acc, arg) => acc.Replace("{" + arg.Key + "}", arg.Value, StringComparison.Ordinal));

            var subject = OneLine(Fill(subjectKey));
            if (subject.Length > SubjectMaxLength)
            {
                subject = subject[..SubjectMaxLength];
            }

            var body = Fill(bodyKey);

            foreach (var chunk in Chunks(group.Select(m => m.Email)))
            {
                await outbox.EnqueueAsync(eventCode, subject, body, chunk, ct).ConfigureAwait(false);
            }
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        // ⚠ ПІСЛЯ збереження рядків черги: задача, що стартувала б раніше, не побачила б їх.
        if (jobs is not null)
        {
            await jobs
                .EnqueueCoalescedAsync<IOutboxFlushJob>(OutboxFlushTarget.SheetMail, payload: null, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Підстановки шаблону мовою адресата.</summary>
    /// <remarks>
    /// ⚠ Лист — простий текст (<c>MailMessage.IsBodyHtml</c> не ставиться), тож значення не кодуються як HTML.
    /// Час — UTC з позначкою: мови часового поясу адресата система не знає.
    /// </remarks>
    internal static Dictionary<string, string> Args(
        SheetMailFacts facts, string language, DateTime at, string? reason, string link)
    {
        var name = facts.DocumentName?.Get(language);
        var document = string.IsNullOrWhiteSpace(name) ? facts.DocumentKey : $"{facts.DocumentKey} — {name}";
        var sheet = facts.SheetName?.Get(language) is { Length: > 0 } sheetName ? sheetName : facts.SheetCode;

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document"] = document,
            ["sheet"] = sheet,
            ["period"] = facts.PeriodLabel,
            [UiStringResolver.PeriodKindDetail] = facts.PeriodKind ?? nameof(PeriodKind.Monthly),
            ["by"] = facts.ActorName,
            ["at"] = at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC",
            ["reason"] = reason?.Trim() ?? string.Empty,
            ["link"] = link,
        };
    }

    /// <summary>Тема без переносів рядка: <c>MailMessage.Subject</c> їх не приймає.</summary>
    private static string OneLine(string text)
        => text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>Адреси через кому порціями, що вміщаються в стовпець черги.</summary>
    internal static IEnumerable<string> Chunks(IEnumerable<string> emails)
    {
        var current = new List<string>();
        var length = 0;

        foreach (var email in emails)
        {
            var add = email.Length + (current.Count == 0 ? 0 : 1);
            if (current.Count > 0 && length + add > RecipientsMaxLength)
            {
                yield return string.Join(',', current);
                current.Clear();
                length = 0;
                add = email.Length;
            }

            current.Add(email);
            length += add;
        }

        if (current.Count > 0)
        {
            yield return string.Join(',', current);
        }
    }
}

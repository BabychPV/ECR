using Ecr.Application.Common;
using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>
/// Повернення поданого аркуша в <c>Draft</c> для правки (ФВ-5.20a, D-67).
/// </summary>
/// <remarks>
/// Повторне подання створює **новий** зріз; старий лишається `Submitted`
/// назавжди і не перераховується ніколи (ФВ-9.17). Саме тому правка поданої
/// форми — окрема дія з причиною, а не просто редагування.
/// </remarks>
public sealed class ReopenDocumentHandler(
    IWorkflowStore workflow,
    IAccessDecisionService access,
    IUnitOfWork uow,
    ICurrentUser currentUser,
    IClock clock,
    IDocumentStore documents,

    // ✎ D-451: лист «Аркуш повернуто» — ПІСЛЯ коміту, без права валити дію; `null` — тестові фабрики без пошти.
    SheetWorkflowNotifier? notifier = null,
    // D-462: повернутий аркуш знову редагований — комірки наздоганяють сирий шар (SheetMaterializationTrigger);
    // `null` — тестові фабрики обробника без черги.
    IMaterializationScheduler? materialization = null,
    // ✎ B80 (N2a, T-B): повернення аркуша-джерела ІЗ ЗАТВЕРДЖЕНОГО — перерахунок залежних (лише за ApprovedOnly),
    // ПІСЛЯ коміту; `null` — тестові фабрики обробника.
    ISourceApprovalChangeTrigger? sourceTrigger = null,
    // ✎ B80 (N5, D-554): повернення аркуша-джерела ІЗ ЗАТВЕРДЖЕНОГО, що зачепить затверджені залежні місяці, — за політикою
    // зв'язки (підтвердження впливу / причина / відмова), запис підтвердження в журнал безпеки; `null` — тестові фабрики.
    ISourceImpactAssessor? sourceImpact = null,
    IAuditWriter? audit = null,
    // A sheet returned from approved: the runs since the approval skipped it, so its month is calculated once more.
    IUnlockedMonthRecalculation? unlocked = null,

    // integ-recalc-self-heal (A4): the dependents' recalculation as an intent in the reopen transaction; `null` — the old
    // after-commit trigger call.
    IRecalcOutbox? recalcOutbox = null,

    // R4: a returned month gets the rows added to the year while it was approved; `null` - test factories without month columns.
    IRowStore? rows = null,
    ISheetEditGate? sheetGate = null,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>Право, без якого повернення в роботу неможливе (ФВ-6.12).</summary>
    public const string Permission = "Document.Reopen";

    /// <summary>
    /// Чи має профіль право <see cref="Permission"/> для цього документа: глобально або (⛔ ФВ-6.14) роллю з областю
    /// проєкту ЦЬОГО документа; проєкт питається лише тоді, коли права немає глобально. ✎ D-6: те саме правило дає
    /// підказку «що можна повернути» по місяцях річного аркуша (<see cref="MonthDecisionRights"/>).
    /// </summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<bool> HasPermissionAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);

        return PermissionCheck.IsGranted(profile, Permission)
               || (await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false) is { } documentProject
                   && PermissionCheck.IsGrantedIn(profile, Permission, documentProject));
    }

    internal static AccessDeniedException PermissionDenied()
        => new(
            "ECR-ACCS-0403", $"Permission {Permission} required.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.permission",
                ["permission"] = Permission,
            });

    /// <summary>
    /// ✎ P-1201-OWNER-REOPEN: ЄДИНЕ правило «чи може повертати в роботу аркуші цього документа» — право
    /// (<see cref="HasPermissionAsync"/>) або режим власника й власник ЦЬОГО документа. Саме рішення про аркуш (заборона,
    /// архів, стан, роль кроку) — окремо, <c>CanReopenOfAsync</c>. Ним же рахується <c>CanReturn</c> місяців річного аркуша.
    /// </summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="documents">Сховище документів (власник документа).</param>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<bool> MayReturnAsync(
        IAccessDecisionService access, IDocumentStore documents, AccessProfile profile, long documentId, CancellationToken ct)
        => await HasPermissionAsync(access, profile, documentId, ct).ConfigureAwait(false)
           || await OwnsInOwnerModeAsync(documents, profile, documentId, ct).ConfigureAwait(false);

    /// <summary>Whether the person may return the sheet for editing: the right to return at all, and the decision about this sheet.</summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="documents">Documents.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheet">The sheet, or a copy of it.</param>
    /// <param name="period">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<bool> MayReopenAsync(
        IAccessDecisionService access, IDocumentStore documents, AccessProfile profile, long documentId, (int DefId, long? CopyId) sheet,
        PeriodKey period, CancellationToken ct)
        => await MayReturnAsync(access, documents, profile, documentId, ct).ConfigureAwait(false)
           && (await access.CanReopenOfAsync(profile, documentId, sheet.DefId, period, sheet.CopyId, ct).ConfigureAwait(false)).IsAllowed;

    /// <summary>Документ проєкту режиму власника, і викликач — його власник або працює замість нього (Legacy — <c>false</c> без запиту).</summary>
    private static async Task<bool> OwnsInOwnerModeAsync(
        IDocumentStore documents, AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (profile.OwnerScopedProjectIds.Count == 0)
        {
            return false;
        }

        var document = await documents.FindAsync(documentId, new PeriodKeyFilter(null), ct).ConfigureAwait(false);
        return document?.OwnerUserId is { } owner
               && profile.IsOwnerScoped(document.ProjectId)
               && !profile.IsSimulation
               && (owner == profile.UserId || profile.StandInFor(document.ProjectId, owner, documentId) is not null);
    }

    /// <summary>Повертає аркуш у <c>Draft</c>.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="reason">Причина; обов'язкова.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">Період закритий — <c>ECR-PRD-4223</c>.</exception>
    public Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, string reason, CancellationToken ct)
        => HandleAsync(documentId, sheetDefId, periodKey, reason, sheetCopyId: null, ct);

    /// <summary>Повертає аркуш або його КОПІЮ в <c>Draft</c> (RS: власний стан копії за період).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="reason">Причина; обов'язкова.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">Період закритий — <c>ECR-PRD-4223</c>.</exception>
    public Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, string reason, long? sheetCopyId, CancellationToken ct)
        => HandleAsync(documentId, sheetDefId, periodKey, reason, sheetCopyId, confirmedImpact: null, ct);

    /// <summary>
    /// Повертає аркуш або копію в <c>Draft</c>; <paramref name="confirmedImpact"/> — підтвердження впливу на залежні
    /// документи (B80 N5), коли повернення ІЗ затвердженого зачепить затверджені залежні місяці.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="reason">Причина; обов'язкова.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="confirmedImpact">Підтвердження впливу; <c>null</c> — немає.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, string reason, long? sheetCopyId,
        SourceImpactConfirmation? confirmedImpact, CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot reopen sheets.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // B-16: спільний валідатор зовнішнього ключа періоду (`PeriodKey.Parse`),
        // а не первинний конструктор — той нічого не перевіряє (він же матеріалізує
        // збережені значення), і `periodKey=0` доходив би далі як «звичайний період».
        var key = PeriodKey.Parse(periodKey);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // ⛔ S2 / B-08: видимість — ПЕРШОЮ, ще до функціонального права: відмова
        // «немає Document.Reopen» на невидимому документі теж підтверджувала б,
        // що він існує. Невидимий документ — `404`, як на кожному маршруті.
        await Documents.DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);

        // ⛔ Схований від читача аркуш — та сама відмова, що й аркуш поза складом, ДО гранта й стану.
        await Documents.DocumentVisibility
            .RequireSheetVisibleAsync(documents, access, profile, documentId, sheetDefId, key, ct).ConfigureAwait(false);

        // RS: копія має належати цьому аркушу документа.
        if (sheetCopyId is { } copy && !await documents.HasSheetCopyAsync(documentId, sheetDefId, copy, ct).ConfigureAwait(false))
        {
            throw Documents.DocumentVisibility.SheetNotInDocument(documentId, sheetDefId);
        }

        // Право небезпечне і тому перевіряється окремо від грантів: воно дає
        // змогу змінити вже подані числа (ФВ-6.12).
        // ✎ P-1129-ACCESS (3c) → P-1201-OWNER-REOPEN (людина 01.12): у режимі власника ВЛАСНИК повертає і поданий, і
        // ЗАТВЕРДЖЕНИЙ аркуш свого документа без права (власність звіряється ще раз під блокуванням нижче). Legacy — як було.
        var hasPermission = await HasPermissionAsync(access, profile, documentId, ct).ConfigureAwait(false);
        if (!hasPermission && !await OwnsInOwnerModeAsync(documents, profile, documentId, ct).ConfigureAwait(false))
        {
            throw PermissionDenied();
        }

        // ⛔ Q-173 (аудит фази 2, авторизація). Глобальне право вище каже «ця
        // людина взагалі може повертати аркуші в роботу»; рішення тут каже
        // «саме на ЦЕЙ документ». Submit і Approve того самого документа
        // перевіряють обидва рівні (CanSubmitAsync/CanApproveAsync) — Reopen,
        // що скасовує будь-яке з них, не мав перевіряти менше.
        var reopenDecision = await access.CanReopenOfAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct)
                                          .ConfigureAwait(false);
        if (!reopenDecision.IsAllowed)
        {
            // ✎ b31 (reopen-draft-status): право на повернення вже є (перевірено вище), тож аркуш не в Submitted/Approved —
            // це відмова СТАНУ (409 ECR-DOC-0409, як у ApprovalState.Reopen), а не прав (403). Чужому без права відмова — вище.
            if (reopenDecision.Reason == EditDenyReason.BusinessRule && !profile.IsIntegrationWriter)
            {
                var current = await workflow
                    .GetOrCreateOfAsync(documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false);
                if (current.Status == DocumentStatus.Draft)
                {
                    throw WrongState(current.Status);
                }
            }

            throw await ReopenDeniedAsync(documents, documentId, sheetDefId, sheetCopyId, reopenDecision, ct).ConfigureAwait(false);
        }

        // ⛔ Блокування періоду, перевірка стану і запис — В ОДНІЙ транзакції
        // (аудит 2026-09-16, §6.1). До цього фіксу транзакції не було зовсім, і
        // `UPDLOCK` не давав НІЧОГО: поза явною транзакцією він звільняється
        // щойно завершується сам `SELECT` — задовго до `Reopen` і до
        // `SaveChangesAsync`. Коментар обіцяв взаємовиключення з
        // `PeriodStateJob`, а блокування не трималося.
        //
        // Сценарій: `PeriodStateJob` читає період і вирішує закрити його; до
        // його коміту Reopen бачить ще Open, дозволяє і комітить; задача потім
        // комітить перехід у Closed, тихо перекриваючи Reopen — конфлікту
        // немає, бо в `Period` немає RowVersion.
        var reopenedFromApproved = false;
        // ✎ B80 N5: перекриття «й затверджені залежні» (право + причина перевірено в транзакції); після коміту — у тригер.
        ApprovedRecalculationOverride? approvedOverride = null;
        RecalcIntentRef? unlockedIntent = null;
        RecalcIntentRef? sourceIntent = null;
        await uow.WriteDocumentAsync(access, profile, documentId, async innerCt =>
        {
            reopenedFromApproved = false;
            approvedOverride = null;

            // R4: a row that is being added to the year holds the locks of all its months. The lock of this month makes one of the two
            // see the other: the row is there when the missing rows are read, or its handler finds this month open. First, as in a submit.
            var takesRowsOfYear = sheetCopyId is null && rows is not null && sheetGate is not null && monthRouter is { Enabled: true };
            if (takesRowsOfYear)
            {
                await sheetGate!.EnterStructureAsync(documentId, exclusive: false, innerCt).ConfigureAwait(false);
                await sheetGate.EnterEditAsync(documentId, sheetDefId, key, innerCt).ConfigureAwait(false);
            }

            // ⚠ Період береться з UPDLOCK ДО будь-яких змін (ФВ-1.10a) — тепер
            // блокування справді тримається до кінця транзакції.
            // ⛔ R5-W1 / W1-04: ЕФЕКТИВНИЙ стан періоду, а не збережений (F-08).
            var projectId = await access.DocumentProjectIdAsync(documentId, innerCt).ConfigureAwait(false) ?? 0;
            await ClosedPeriodGuard
                .RequireNotClosedAsync(workflow, documentId, key, clock.UtcNow, profile, projectId, innerCt)
                .ConfigureAwait(false);

            var state = await workflow
                .GetOrCreateOfAsync(documentId, sheetDefId, key, sheetCopyId, innerCt)
                .ConfigureAwait(false);

            // ⛔ C-8 (аудит 2026-11; як R5-W1 / W1-05 у Approve): роль кроку (P2-4/D-454) — ПІСЛЯ читання стану, у
            // тій самій транзакції. Рішення до транзакції лишається швидкою відмовою, але між ним і читанням стану
            // інший погоджувач міг закомітити крок N → N+1; тоді повернення в роботу роллю кроку N скасувало б
            // чужий підпис. Коміт до читання — рішення бачить новий крок і відмовляє; після — RowVersion (409).
            var inner = await access.CanReopenOfAsync(profile, documentId, sheetDefId, key, sheetCopyId, innerCt)
                .ConfigureAwait(false);
            if (!inner.IsAllowed)
            {
                if (inner.Reason == EditDenyReason.BusinessRule && !profile.IsIntegrationWriter && state.Status == DocumentStatus.Draft)
                {
                    throw WrongState(state.Status);
                }

                throw await ReopenDeniedAsync(documents, documentId, sheetDefId, sheetCopyId, inner, innerCt).ConfigureAwait(false);
            }

            var fromStatus = state.Status;
            var now = clock.UtcNow;

            // ⛔ Без права повертає лише ВЛАСНИК: власність, передану між рішенням і блокуванням, колишній власник не
            // використовує (рішення вище пропустило б його як суперкористувача погодження без Document.Reopen).
            if (!hasPermission && !await OwnsInOwnerModeAsync(documents, profile, documentId, innerCt).ConfigureAwait(false))
            {
                throw PermissionDenied();
            }

            // ✎ B80 (N5, D-554): повернення ІЗ затвердженого оригіналу — місяць джерела перестає бути затвердженим, затверджені
            // залежні застарівають; за політикою зв'язки потрібне підтвердження впливу. До зміни стану: відмова відкочує.
            if (sheetCopyId is null && fromStatus == DocumentStatus.Approved)
            {
                approvedOverride = await SourceImpactCheck
                    .EnsureConfirmedAsync(
                        sourceImpact, audit, documentId, sheetDefId, periodKey, SourceApprovalChange.Reopened,
                        confirmedImpact, userId, now, currentUser.CorrelationId, innerCt,
                        mayRecalculateApproved: PermissionCheck.IsGranted(profile, SourceImpactCheck.RecalculateApprovedPermission))
                    .ConfigureAwait(false);
            }

            var inPlaceOf = await access.OwnerInWhosePlaceAsync(
                profile, documentId, own => MayReopenAsync(access, documents, own, documentId, (sheetDefId, sheetCopyId), key, innerCt)).ConfigureAwait(false);

            var approvedAt = fromStatus == DocumentStatus.Approved ? state.ApprovedAt : null;
            var approvedRowMark = state.ApprovedRowMark;
            state.Reopen(userId, reason, now);

            // ✎ B80 (T-B): лише вихід із Approved і лише оригінал; Reopen поданого джерело залежних не міняв.
            reopenedFromApproved = sheetCopyId is null && fromStatus == DocumentStatus.Approved;

            // `BE-11`: перехід і його причина — у журнал тим самим комітом.
            await workflow.AddEventAsync(
                ApprovalEvent.For(state, fromStatus, ApprovalAction.Reopen, userId, now, reason)
                    .InPlaceOf(inPlaceOf),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // R4: the rows added to the year after the approval belong to the month again.
            if (fromStatus == DocumentStatus.Approved)
            {
                await workflow.ShowHiddenRowsAsync(state, innerCt).ConfigureAwait(false);
                if (takesRowsOfYear)
                {
                    await rows!
                        .AddMissingRowsOfYearAsync(documentId, sheetDefId, key, approvedRowMark, userId, now, currentUser.CorrelationId, innerCt)
                        .ConfigureAwait(false);
                }
            }

            // Stores the month itself too, when the queue does not take part in the transaction: a failure to queue is repeated by the outbox.
            // Point 61: a sheet that was only submitted was calculated all the time, except for a number that nothing gives any more.
            unlockedIntent = unlocked is null
                ? null
                : await unlocked
                    .MarkAsync(
                        approvedAt is { } approvedTime
                            ? new UnlockedMonths(projectId, documentId, [periodKey], new ReturnedSheet(sheetDefId, approvedTime))
                            : new UnlockedMonths(projectId, documentId, [periodKey], InsideOpenWindow: true),
                        innerCt)
                    .ConfigureAwait(false);

            // RS (Q5): збір пише лише в оригінал — для копії наздоганяти нічого.
            if (sheetCopyId is null)
            {
                await SheetMaterializationTrigger
                    .InsideTransactionAsync(materialization, documentId, sheetDefId, periodKey, innerCt)
                    .ConfigureAwait(false);
            }

            // integ-recalc-self-heal (A4): the dependents' recalculation commits with the reopen. ⛔ The intent is the last write of
            // every change: all of them take the locks of the job queue first and those of the outbox after.
            sourceIntent = await recalcOutbox
                .TryAddAsync(
                    reopenedFromApproved && sourceTrigger is not null
                        ? Calculations.RecalcIntents.ForSourceApproval(
                            documentId, sheetDefId, periodKey, SourceApprovalChange.Reopened, userId, approvedOverride, now)
                        : null,
                    innerCt)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // First after the commit: a failure of a later step must not lose the recalculation.
        if (unlocked is not null)
        {
            await unlocked.EnqueueAsync(unlockedIntent, CancellationToken.None).ConfigureAwait(false);
        }

        if (sheetCopyId is null)
        {
            await SheetMaterializationTrigger
                .AfterCommitAsync(materialization, documentId, sheetDefId, periodKey, ct)
                .ConfigureAwait(false);
        }

        // ✎ B80 (T-B): після коміту; тригер сам вирішує за зв'язкою (ApprovedOnly) і не кидає на збій постановки.
        if (reopenedFromApproved && sourceTrigger is not null)
        {
            await recalcOutbox
                .AfterCommitAsync(
                    sourceIntent,
                    () => approvedOverride is { } over
                        ? sourceTrigger.OnSourceSheetApprovalChangedAsync(
                            documentId, sheetDefId, periodKey, SourceApprovalChange.Reopened, userId, over, ct)
                        : sourceTrigger.OnSourceSheetApprovalChangedAsync(
                            documentId, sheetDefId, periodKey, SourceApprovalChange.Reopened, userId, ct),
                    ct)
                .ConfigureAwait(false);
        }

        // ✎ D-451: «повернути для правок» (`Submitted/Approved → Draft`, `ApprovalAction.Reopen`) — повернення
        // погоджувачем із правом `Document.Reopen` (кнопку клієнт показує лише тому, хто погоджує). Відкликання
        // автором — інший обробник (`RecallSheetHandler`, `ApprovalAction.Recall`) і листа не дає.
        // RS: лист про повернення КОПІЇ — разом із контрактом копій (коміт 8).
        if (notifier is not null && sheetCopyId is null)
        {
            await notifier.ReturnedAsync(documentId, sheetDefId, key, userId, clock.UtcNow, reason, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Аркуш не в Submitted/Approved: 409 — той самий код і ключ, що в <c>ApprovalState.Reopen</c>.</summary>
    private static DomainException WrongState(DocumentStatus status)
        => new(
            "ECR-DOC-0409",
            $"Відкривати можна лише поданий або затверджений аркуш; поточний стан — {status}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0409.reopenWrongState",
                ["status"] = status.ToString(),
            });

    /// <summary>Відмова рішення про повернення — та сама до транзакції й у ній (C-8).</summary>
    internal static async Task<AccessDeniedException> ReopenDeniedAsync(
        IDocumentStore documents, long documentId, int sheetDefId, long? sheetCopyId, EditDecision decision, CancellationToken ct)
        => new AccessDeniedException(
            "ECR-ACCS-0403",
            $"Повернення аркуша {sheetDefId} у роботу відхилено: {decision.Reason}.",
            await Documents.RefusedSheet.NameAsync(
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.reopenDenied",
                    ["sheetDefId"] = sheetDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["reason"] = decision.Reason.ToString(),
                    // PM-PASS-A-P3 п.7a: ключ каталогу, як у Approve/Submit - `detail` локалізується, а не сире ім'я enum.
                    // ✎ UI-тест 20.11: гранти — власний текст дії («немає права повернути лист у роботу»), а не «редагувати комірку».
                    ["reasonKey"] = DenyReasonKey(decision.Reason),
                },
                documents, documentId, sheetDefId, sheetCopyId, ct).ConfigureAwait(false));

    /// <summary>Ключ причини відмови повернення: гранти — текст дії, решта — загальний <c>deny.*</c>.</summary>
    /// <param name="reason">Причина рішення про права.</param>
    internal static string DenyReasonKey(EditDenyReason reason) => reason switch
    {
        EditDenyReason.NoGrant or EditDenyReason.InsufficientGrantLevel => "deny.reopen.NoRight",
        _ => $"deny.{reason}",
    };
}

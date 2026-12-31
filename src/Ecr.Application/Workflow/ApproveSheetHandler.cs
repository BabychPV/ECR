using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>Затвердження або відхилення аркуша за маршрутом (ФВ-5.13…ФВ-5.17).</summary>
public sealed class ApproveSheetHandler(
    IWorkflowStore workflow,
    IAccessDecisionService access,
    IUnitOfWork uow,
    ICurrentUser currentUser,
    IClock clock,
    IAuditWriter audit,
    IDocumentStore documents,

    // ✎ D-442: блокування аркуша під затвердження і новий зріз після правки погоджувача. У проді вприснуте
    // завжди (`DependencyInjection`); `null` — лише тестові фабрики обробника без сховищ комірок.
    ApprovalSnapshotRefresh? snapshotRefresh = null,

    // ✎ D-451: лист «Аркуш повернуто» після відхилення — ПІСЛЯ коміту, без права валити дію; `null` — тестові
    // фабрики обробника без пошти.
    SheetWorkflowNotifier? notifier = null,
    // D-462: повернутий аркуш знову редагований — комірки наздоганяють сирий шар (SheetMaterializationTrigger);
    // `null` — тестові фабрики обробника без черги.
    IMaterializationScheduler? materialization = null,
    // ✎ B80 (N2a, T-A): остаточне затвердження аркуша-джерела — перерахунок залежних (лише за ApprovedOnly), ПІСЛЯ
    // коміту; `null` — тестові фабрики обробника.
    ISourceApprovalChangeTrigger? sourceTrigger = null,
    // ✎ B80 (N2b, A3): споживач зв'язки ApprovedOnly не затверджується (на жодному кроці маршруту), поки місяць джерела
    // не затверджено; `null` — тестові фабрики обробника.
    ISourceMonthApprovalGate? sourceMonthGate = null,
    // ✎ B80 (N5, D-554): остаточне затвердження аркуша-джерела, що зачепить затверджені залежні місяці, — за політикою
    // зв'язки (підтвердження впливу / причина / відмова); `null` — тестові фабрики обробника.
    ISourceImpactAssessor? sourceImpact = null,
    // ✎ F5: місяць споживача, що ще чекає каскаду від зміни джерела (HSE400, D-566), не затверджується (на жодному кроці
    // маршруту); `null` — тестові фабрики обробника.
    ISourceCascadePendingGate? cascadeGate = null,
    // integ-recalc-self-heal (A4): the dependents' recalculation as an intent in the approval transaction; `null` — the old
    // after-commit trigger call.
    IRecalcOutbox? recalcOutbox = null,
    // fx-submitted-sheet-source-data: the decision belongs to the numbers the person saw; null only in factories of tests.
    Audit.SheetChangesSinceSubmission? changes = null,
    // Q-17: owner month of a column, for the texts of a refusal; `null` - test factories.
    IMonthColumnRouter? monthRouter = null,
    IMetadataCache? metadata = null,
    // R4: what the sheet is approved with (bindings, row mark), stored with the final step; `null` - test factories.
    IApprovedContentStore? approvedContent = null,
    // A decision to leave an approved value ends when another value is approved; `null` - test factories.
    IWaitingValueStore? waitingValues = null,
    // A sheet that got out of date is approved only with a confirmation of what changed; `null` - test factories.
    OutOfDateApproval? outOfDate = null,
    // The kind of the periods, for the names in a refusal; `null` - test factories.
    IPeriodStore? periods = null,
    // What a calculation of the document commits after the approval; `null` - test factories.
    IApprovalOrder? approvalOrder = null,

    // Point 61: a returned sheet may hold a number that nothing gives any more; `null` - test factories.
    IUnlockedMonthRecalculation? unlocked = null)
{
    /// <summary>✎ Аудит BL-1: ключ відмови «аркуш змінився, відколи погоджувач його відкрив».</summary>
    public const string StateChangedMessageKey = "err.ECR-DOC-0409.approvalStateChanged";

    /// <summary>
    /// ✎ Аудит BL-1: ревізія стану погодження у формі <c>statusRevision</c> живого опитування (<c>rowversion</c> рядка
    /// як 64-бітне число big-endian, 16 шістнадцяткових цифр); стану ще немає — нуль (як у <c>SheetChangeStore</c>).
    /// </summary>
    /// <param name="state">Стан аркуша.</param>
    /// <returns>Ревізія.</returns>
    internal static string RevisionOf(ApprovalState state)
        => (state.RowVersion is { Length: 8 } version
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(version)
                : 0UL)
            .ToString("x16", System.Globalization.CultureInfo.InvariantCulture);

    private static void EnsureSameRevision(ApprovalState state, string? expected)
    {
        if (expected is null)
        {
            return;
        }

        var current = RevisionOf(state);
        if (string.Equals(current, expected.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new ConcurrencyConflictException(
            Domain.Errors.ErrorCodes.DocumentSubmitted,
            "Стан аркуша змінився після того, як погоджувач його відкрив; рішення не прийнято.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = StateChangedMessageKey,
                ["statusRevision"] = current,
                ["sheetStatus"] = state.Status.ToString(),
            });
    }

    /// <summary>Затверджує або відхиляє аркуш.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="approved"><c>true</c> — затвердити, <c>false</c> — відхилити.</param>
    /// <param name="reason">Коментар; обов'язковий при відхиленні (ФВ-5.15).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, bool approved, string? reason, CancellationToken ct)
        => HandleAsync(documentId, sheetDefId, periodKey, approved, reason, sheetCopyId: null, ct);

    /// <summary>Затверджує або відхиляє аркуш чи його КОПІЮ (RS: власний стан копії за період).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="approved"><c>true</c> — затвердити, <c>false</c> — відхилити.</param>
    /// <param name="reason">Коментар; обов'язковий при відхиленні (ФВ-5.15).</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, bool approved, string? reason, long? sheetCopyId,
        CancellationToken ct)
        => HandleAsync(documentId, sheetDefId, periodKey, approved, reason, sheetCopyId, confirmedImpact: null, ct);

    /// <summary>
    /// Затверджує або відхиляє аркуш чи копію; <paramref name="confirmedImpact"/> — підтвердження впливу на залежні
    /// документи (B80 N5): сервер вимагає його, коли остаточне затвердження джерела зачепить затверджені залежні місяці.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="approved"><c>true</c> — затвердити, <c>false</c> — відхилити.</param>
    /// <param name="reason">Коментар; обов'язковий при відхиленні (ФВ-5.15).</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="confirmedImpact">Підтвердження впливу; <c>null</c> — немає.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, bool approved, string? reason, long? sheetCopyId,
        SourceImpactConfirmation? confirmedImpact, CancellationToken ct)
        => HandleAsync(
            documentId, sheetDefId, periodKey, approved, reason, sheetCopyId, confirmedImpact,
            expectedStatusRevision: null, ct);

    /// <summary>
    /// Затверджує або відхиляє аркуш чи копію ТАКИМ, яким його бачив погоджувач: <paramref name="expectedStatusRevision"/>
    /// — ревізія стану погодження з живого опитування (<c>statusRevision</c> у <c>GET …/changes</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="approved"><c>true</c> — затвердити, <c>false</c> — відхилити.</param>
    /// <param name="reason">Коментар; обов'язковий при відхиленні (ФВ-5.15).</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="confirmedImpact">Підтвердження впливу; <c>null</c> — немає.</param>
    /// <param name="expectedStatusRevision">
    /// ✎ Аудит BL-1: ревізія, яку бачив погоджувач; інша в транзакції — <c>409 approvalStateChanged</c>. <c>null</c> —
    /// не порівнюється (необов'язкове поле контракту: старий клієнт, місяць річного аркуша без живого опитування).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="seenChanges">
    /// The token of the list of changes since the submission the person had on the screen; anything written after it was read
    /// refuses the approval. <c>null</c> — compared with the state at the beginning of the request (a script; a rejection doesn't vouch
    /// for the numbers and isn't compared).
    /// </param>
    /// <param name="confirmedOutOfDate">Mark of the facts the person confirmed (<see cref="OutOfDateFacts.Hash"/>); <c>null</c> - nothing.</param>
    /// <exception cref="ConcurrencyConflictException">Стан аркуша змінився після того, як погоджувач його побачив.</exception>
    public async Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, bool approved, string? reason, long? sheetCopyId,
        SourceImpactConfirmation? confirmedImpact, string? expectedStatusRevision, CancellationToken ct,
        string? seenChanges = null, string? confirmedOutOfDate = null)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot approve.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // B-16: спільний валідатор (`PeriodKey.Parse`), не первинний
        // конструктор — той не перевіряє нічого, і невірний період доходив
        // би до затвердження мовчки.
        var key = PeriodKey.Parse(periodKey);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // ⛔ S2 / B-08: невидимий документ — `404`, як на кожному маршруті
        // документа, а не `403` з рішення про затвердження (той сам по собі каже,
        // що документ існує).
        await Documents.DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);

        // ⛔ Схований від читача аркуш — та сама відмова, що й аркуш поза складом, ДО гранта й стану:
        // «аркуш у стані Submitted, а не …» розповідало б про стан аркуша, якого читач не бачить.
        await Documents.DocumentVisibility
            .RequireSheetVisibleAsync(documents, access, profile, documentId, sheetDefId, key, ct).ConfigureAwait(false);

        // RS: копія має належати цьому аркушу документа — інакше та сама відмова, що й аркуш поза складом.
        if (sheetCopyId is { } copy && !await documents.HasSheetCopyAsync(documentId, sheetDefId, copy, ct).ConfigureAwait(false))
        {
            throw Documents.DocumentVisibility.SheetNotInDocument(documentId, sheetDefId);
        }

        // ✎ B75: версія без погодження — затверджувати нічого (422 workflowDisabled), до гранта й стану.
        await WorkflowModeGuard.EnsureEnabledAsync(documents, documentId, key, "Затвердження", ct).ConfigureAwait(false);

        // ⚠ Швидка відмова ДО транзакції — без блокувань і без читання стану.
        // Рішення, на яке справді спирається підпис, приймається ще раз
        // усередині транзакції (R5-W1 / W1-05, нижче).
        await RequireApproveAllowedAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false);

        // ⛔ `DAT-06`. Стан аркуша, запис у аудит і перерахунок статусу зрізу —
        // ОДНИМ комітом. Транзакції тут не було зовсім, і це не «на всяк
        // випадок»: `IAuditWriter` пише сирим `INSERT` по тому самому
        // підключенню й поза транзакцією комітить одразу
        // (`AuditWriter.CreateCommand`). Тобто `ApprovalStepPassed` лягав у
        // `aud.SecurityEvent` ОКРЕМИМ комітом, ще до `SaveChangesAsync`, —
        // і будь-який збій нижче лишав у журналі підпис під кроком, якого не
        // сталося. Проміжні підписи заводять саме заради відповідальності
        // (див. коментар нижче), і журнал, що розходиться зі станом, її не
        // фіксує, а підробляє.
        //
        // ⚠ `ExecuteInTransactionAsync` приєднується до вже відкритої
        // зовнішньої транзакції (`UnitOfWork.cs:174-178`), тож це обгортка, а
        // не переробка.
        //
        // ⛔ L6-15: стан аркуша читається ВСЕРЕДИНІ замикання. Стратегія повторів
        // (1205) виконує його вдруге; стан, прочитаний до транзакції й уже
        // змінений першою спробою (`ApproveStep`), на повторі дав би
        // `wrongState` замість затвердження.
        SubmittedSheetScope? changesScope = null;
        if (approved && changes is not null)
        {
            changesScope = seenChanges is null
                ? await changes.ScopeOfApproverAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false)
                : await changes.ScopeAsync(documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false);
            if (changesScope is not null)
            {
                seenChanges ??= await changes.SeenNowAsync(changesScope, ct).ConfigureAwait(false);
            }
        }

        var countedAhead = changesScope is null || seenChanges is null
            ? null
            : await changes!.CountAheadAsync(changesScope, seenChanges, ct).ConfigureAwait(false);
        var outOfDateAhead = approved && outOfDate is not null
            ? await outOfDate.FindAsync(profile, documentId, sheetDefId, key, ct, sheetCopyId).ConfigureAwait(false)
            : null;
        var finalApproved = false;
        RecalcIntentRef? sourceIntent = null;
        RecalcIntentRef? unlockedIntent = null;
        // ✎ B80 N5: перекриття «й затверджені залежні» (право + причина перевірено в транзакції); після коміту — у тригер.
        var approvedOverride = new System.Runtime.CompilerServices.StrongBox<ApprovedRecalculationOverride?>(null);
        await OtherMonthBusy.ByRightAsync(documentId, Documents.NamedMonths.For(access, profile, documents), () => uow.WriteDocumentAsync(access, profile, documentId,
            async innerCt =>
            {
                finalApproved = false;
                approvedOverride.Value = null;

                // ✎ D-442: ВИНЯТКОВЕ блокування аркуша — ПЕРШОЮ дією транзакції (порядок як у подання):
                // правка погоджувача, що вже пише, зафіксується до зрізу нижче, а нова чекатиме коміту
                // і під своїм спільним блокуванням побачить новий крок чи `Approved` — і відмову.
                if (snapshotRefresh is not null)
                {
                    await snapshotRefresh.EnterAsync(documentId, sheetDefId, key, innerCt, sheetCopyId).ConfigureAwait(false);
                }

                var state = await workflow.GetOrCreateOfAsync(documentId, sheetDefId, key, sheetCopyId, innerCt).ConfigureAwait(false);

                // ⛔ Аудит BL-1: рішення — про те, що бачив погоджувач. Аркуш відкликали, змінили й подали знову (чи інший
                // погоджувач пройшов крок, чи маршрут перезапустився) після того, як він його відкрив, — ревізія стану
                // інша, і підпис під невиданими числами не ставиться. Порівняння — тут, після виняткового блокування
                // аркуша, в тій самій транзакції, що й перехід; збереження з застарілим `RowVersion` і так падає 409.
                EnsureSameRevision(state, expectedStatusRevision);

                // Under the exclusive lock no write into the sheet is under way, so the comparison holds until the commit.
                if (changesScope is not null && seenChanges is not null)
                {
                    await changes!.EnsureSeenAsync(changesScope, state, seenChanges, countedAhead, innerCt).ConfigureAwait(false);
                }

                // ⛔ R5-W1 / W1-05 (TOCTOU): роль кроку маршруту — ПІСЛЯ читання
                // стану, у тій самій транзакції. Рішення до транзакції бачило
                // крок N; якщо інший погоджувач устиг закомітити крок N до
                // `GetOrCreateAsync`, тут уже читається крок N+1 зі свіжим
                // `RowVersion` — конфлікту немає, і погоджувач кроку N підписав
                // би крок N+1 (аж до остаточного `Approved` без директора).
                // Тепер: коміт ДО читання стану — рішення бачить новий крок і
                // відмовляє; коміт ПІСЛЯ — збереження падає на `RowVersion`
                // (409). На повторі після 1205 рішення теж перевиконується.
                await RequireApproveAllowedAsync(profile, documentId, sheetDefId, key, sheetCopyId, innerCt).ConfigureAwait(false);

                // ⚠ D-440: правило чотирьох очей (F-25, заборона самопогодження) скасоване безумовно —
                // той, хто подав, погоджує сам, якщо роль поточного кроку і грант це дають (рішення вище).
                // Слід лишається в журналі: `GetWorkflowHistoryHandler` позначає таке погодження.
                await ApproveCoreAsync(state, documentId, sheetDefId, periodKey, approved, reason, userId, sheetCopyId, profile, confirmedImpact, approvedOverride,
                    outOfDateAhead, confirmedOutOfDate, innerCt)
                    .ConfigureAwait(false);

                // ✎ B80 (T-A): лише ОСТАТОЧНИЙ крок (стан став Approved) і лише оригінал аркуша; проміжний крок — ні.
                finalApproved = approved && sheetCopyId is null && state.Status == DocumentStatus.Approved;

                // Point 61: a rejection returns the sheet to work, and a number that nothing gives any more was kept because it was submitted.
                unlockedIntent = approved || unlocked is null
                    ? null
                    : await unlocked
                        .MarkAsync(
                            new UnlockedMonths(
                                await access.DocumentProjectIdAsync(documentId, innerCt).ConfigureAwait(false) ?? 0, documentId, [periodKey],
                                InsideOpenWindow: true),
                            innerCt)
                        .ConfigureAwait(false);

                // ⛔ D-462: відхилення — аркуш знову редагований; черга в базі — постановка тут, останнім оператором.
                // RS (Q5): збір пише лише в оригінал — повернута копія наздоганяти сирий шар не має чого.
                if (!approved && sheetCopyId is null)
                {
                    await SheetMaterializationTrigger
                        .InsideTransactionAsync(materialization, documentId, sheetDefId, periodKey, innerCt)
                        .ConfigureAwait(false);
                }

                // integ-recalc-self-heal (A4): the dependents' recalculation commits with the final approval; the last write (see Reopen).
                sourceIntent = await recalcOutbox
                    .TryAddAsync(
                        finalApproved && sourceTrigger is not null
                            ? Calculations.RecalcIntents.ForSourceApproval(
                                documentId, sheetDefId, periodKey, SourceApprovalChange.Approved, userId, approvedOverride.Value, clock.UtcNow)
                            : null,
                        innerCt)
                    .ConfigureAwait(false);
            },
            ct), ct).ConfigureAwait(false);

        if (unlocked is not null)
        {
            await unlocked.EnqueueAsync(unlockedIntent, CancellationToken.None).ConfigureAwait(false);
        }

        if (!approved && sheetCopyId is null)
        {
            await SheetMaterializationTrigger
                .AfterCommitAsync(materialization, documentId, sheetDefId, periodKey, ct)
                .ConfigureAwait(false);
        }

        // ✎ B80 (T-A): після коміту; тригер сам вирішує за зв'язкою (ApprovedOnly) і не кидає на збій постановки.
        if (finalApproved && sourceTrigger is not null)
        {
            await recalcOutbox
                .AfterCommitAsync(
                    sourceIntent,
                    () => approvedOverride.Value is { } over
                        ? sourceTrigger.OnSourceSheetApprovalChangedAsync(
                            documentId, sheetDefId, periodKey, SourceApprovalChange.Approved, userId, over, ct)
                        : sourceTrigger.OnSourceSheetApprovalChangedAsync(
                            documentId, sheetDefId, periodKey, SourceApprovalChange.Approved, userId, ct),
                    ct)
                .ConfigureAwait(false);
        }

        // ✎ D-451: відхилення (`Submitted → Rejected`, `ApprovalAction.Reject`) — повернення погоджувачем; лист
        // власнику й учасникам Write/Submit, за ввімкненим правилом, ПІСЛЯ коміту. Затвердження листа не дає.
        // RS: лист про повернення КОПІЇ — разом із контрактом копій (коміт 8).
        if (!approved && notifier is not null && sheetCopyId is null)
        {
            await notifier.ReturnedAsync(documentId, sheetDefId, key, userId, clock.UtcNow, reason, ct)
                .ConfigureAwait(false);
        }

        // ✎ b50 (вимога 05.12): ОСТАТОЧНЕ затвердження оригіналу — лист супервізорам, за ввімкненим правилом
        // `SheetApproved`, ПІСЛЯ коміту; проміжний крок маршруту листа не дає (аркуш ще не затверджено).
        if (finalApproved && notifier is not null)
        {
            await notifier.ApprovedAsync(documentId, sheetDefId, key, userId, clock.UtcNow, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Повідомлення для тіла відмови затвердження через помилку формули.</summary>
    public const string FormulaErrorsMessageKey = "err.ECR-SUB-4221.formulaErrorsApprove";

    /// <summary>Refusal: a required column the template got after the submission is empty.</summary>
    public const string RequiredAddedMessageKey = "err.ECR-SUB-4221.requiredAddedAfterSubmission";

    /// <summary>Refusal: everything that stops the approval is outside what the approver may see.</summary>
    public const string HiddenIssuesMessageKey = "err.ECR-SUB-4221.hiddenIssuesApprove";

    /// <summary>
    /// ✎ C-1: відмова затвердження — 422 <c>ECR-SUB-4221</c>; комірки під забороною погоджувача не називаються
    /// (S6, <c>HiddenValidationIssues</c>, як у поданні).
    /// </summary>
    private async Task ThrowBlockedAsync(
        string messageKey, string problem, IReadOnlyList<Validation.ValidationMessage> errors, AccessProfile profile, long documentId, PeriodKey key,
        CancellationToken ct)
    {
        var anyPeriod = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = await Documents.MonthOwnerReadScope
            .InPeriodAsync(monthRouter, metadata, documentId, key, anyPeriod, ct).ConfigureAwait(false);
        var shown = Validation.HiddenValidationIssues.ForViewer([.. errors], m => Validation.HiddenValidationIssues.CanSee(readable, m));
        var onlyHidden = shown.Count == 1 && Validation.HiddenValidationIssues.IsPlaceholder(shown[0]);

        throw new BusinessRuleException(
            Domain.Errors.ErrorCodes.SubmitBlocked,
            onlyHidden
                ? "Затвердження неможливе: є зауваження поза вашою видимістю."
                : $"The sheet cannot be approved: {problem}: {shown.Count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = onlyHidden ? HiddenIssuesMessageKey : messageKey,
                ["columns"] = onlyHidden || messageKey != RequiredAddedMessageKey
                    ? null
                    : string.Join(", ", shown.Select(m => m.Params?.GetValueOrDefault("column")).OfType<string>().Distinct(StringComparer.Ordinal)),
                ["messages"] = shown
                    .Select(m => (object)new
                    {
                        m.RuleCode,
                        m.Message,
                        m.RowKey,
                        m.ColumnCode,
                        MessageKey = Validation.HiddenValidationIssues.IsPlaceholder(m) ? Validation.HiddenValidationIssues.MessageKey : null,
                    })
                    .ToList(),
                ["messageCount"] = onlyHidden ? null : shown.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <summary>Рішення про затвердження (грант, стан, роль поточного кроку маршруту); відмова — 403.</summary>
    private async Task RequireApproveAllowedAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey key, long? sheetCopyId, CancellationToken ct)
    {
        var decision = await access.CanApproveOfAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct)
                                   .ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            throw new AccessDeniedException(
                "ECR-ACCS-0403",
                $"Затвердження аркуша {sheetDefId} відхилено: {decision.Reason}.",
                await Documents.RefusedSheet.NameAsync(
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-ACCS-0403.approveDenied",
                        ["sheetDefId"] = sheetDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["reason"] = decision.Reason.ToString(),
                        // ✎ UI-тест 20.11: «немає гранту» для ЗАТВЕРДЖЕННЯ має власний текст — загальний `deny.NoGrant`
                        // говорить «немає права редагувати цю комірку» (як і в клієнті, `sheetDenial.ts`, D4).
                        ["reasonKey"] = DenyReasonKey(decision.Reason),
                    },
                    documents, documentId, sheetDefId, sheetCopyId, ct).ConfigureAwait(false));
        }
    }

    /// <summary>Ключ причини відмови затвердження/відхилення: гранти — текст дії, решта — загальний <c>deny.*</c>.</summary>
    /// <param name="reason">Причина рішення про права.</param>
    internal static string DenyReasonKey(EditDenyReason reason) => reason switch
    {
        EditDenyReason.NoGrant or EditDenyReason.InsufficientGrantLevel => NoRightReasonKey,
        _ => $"deny.{reason}",
    };

    /// <summary>Ключ каталогу: немає права затвердити або відхилити аркуш.</summary>
    internal const string NoRightReasonKey = "deny.approve.NoRight";

    /// <summary>Зміна стану, аудит проміжного кроку і статус зрізу — під транзакцією.</summary>
    private async Task ApproveCoreAsync(
        ApprovalState state,
        long documentId,
        int sheetDefId,
        int periodKey,
        bool approved,
        string? reason,
        int userId,
        long? sheetCopyId,
        AccessProfile profile,
        SourceImpactConfirmation? confirmedImpact,
        System.Runtime.CompilerServices.StrongBox<ApprovedRecalculationOverride?> approvedOverride,
        OutOfDateApproval.Ahead? outOfDateAhead,
        string? confirmedOutOfDate,
        CancellationToken ct)
    {
        var key = new PeriodKey(periodKey);
        var now = clock.UtcNow;

        // ⛔ After the moment and before anything is judged (see the port): a calculation is committed by now and judged below, or it is open.
        var calculationOpen = approved && approvalOrder is not null && await approvalOrder.EnterAsync(documentId, now, ct).ConfigureAwait(false);

        // `BE-11`: стан ДО дії — для журналу переходів.
        var fromStatus = state.Status;

        // Before the state changes: the question is about the sheet as it was.
        var inPlaceOf = await access.OwnerInWhosePlaceAsync(
            profile, documentId,
            async own => (await access.CanApproveOfAsync(own, documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false)).IsAllowed)
            .ConfigureAwait(false);

        if (approved)
        {
            // ✎ B80 (N2b, R3.1 A3): місяць документа-джерела не затверджено — затвердження неможливе на БУДЬ-ЯКОМУ кроці
            // маршруту (підписувати дані без затвердженого джерела немає сенсу; проміжний підпис теж). Відхилення
            // (approved = false) не блокується. Під блокуванням аркуша, до зрізу й зміни стану; за Any — нічого.
            await SourceMonthApprovalCheck
                .EnsureApprovedAsync(
                    sourceMonthGate, documentId, periodKey, "Затвердження", ct, Documents.SourceDocumentNames.For(access, profile))
                .ConfigureAwait(false);

            // ✎ F5: місяць ще чекає каскаду від зміни джерела — затверджений аркуш каскад не переписує, тож підпис закріпив
            // би застарілі числа. Будь-який крок маршруту; відхилення не блокується.
            await SourceCascadePendingCheck
                .EnsureNotPendingAsync(
                    cascadeGate, documentId, periodKey, "Затвердження", ct,
                    token => Documents.RecalculateDocumentHandler.MayRecalculateWholeAsync(access, profile, documentId, new(periodKey), token),
                    Documents.SourceDocumentNames.For(access, profile), Documents.NamedMonths.For(access, profile, documents),
                    new PeriodNames(periods, documentId))
                .ConfigureAwait(false);

            // On any step: every signature is given with this knowledge or not at all.
            var judged = outOfDateAhead is null
                ? null
                : await outOfDate!.EnsureConfirmedAsync(outOfDateAhead, confirmedOutOfDate, documentId, sheetDefId, key, ct)
                    .ConfigureAwait(false);

            // ⛔ Проміжний крок НЕ робить аркуш затвердженим (`ФВ-5.17`).
            // Документ, який став би `Approved` після першого підпису,
            // потрапив би у звітність для регулятора без решти погоджень
            // (`ФВ-10.11`) — а саме заради них маршрут і заводять.
            //
            // ⚠ Маршруту немає — `step` порожній, `nextStepId` теж, і
            // `ApproveStep` поводиться рівно як `Approve`: одноетапно, як було.
            var step = await access
                .CurrentApprovalStepOfAsync(documentId, sheetDefId, key, sheetCopyId, ct)
                .ConfigureAwait(false);

            // ✎ B80 (N5, D-554): лише ОСТАТОЧНЕ затвердження оригіналу аркуша змінює те, що бачать залежні; проміжний крок і
            // копія — ні. Під блокуванням аркуша, до зрізу й зміни стану: відмова відкочує транзакцію, аркуш не змінено.
            if (sheetCopyId is null && step is not { NextStepId: not null })
            {
                approvedOverride.Value = await SourceImpactCheck
                    .EnsureConfirmedAsync(
                        sourceImpact, audit, documentId, sheetDefId, periodKey, SourceApprovalChange.Approved,
                        confirmedImpact, userId, now, currentUser.CorrelationId, ct,
                        mayRecalculateApproved: PermissionCheck.IsGranted(profile, SourceImpactCheck.RecalculateApprovedPermission))
                    .ConfigureAwait(false);
            }

            // ✎ D-442: знімок даних — заново при погодженні, якщо погоджувач правив поданий аркуш (зріз
            // подання його правок не містить). ДО зміни стану: зріз не зберігся — аркуш не погоджено.
            // Автору на ознайомлення аркуш не повертається.
            if (snapshotRefresh is not null)
            {
                await snapshotRefresh.RefreshAsync(documentId, sheetDefId, key, userId, now, ct, sheetCopyId).ConfigureAwait(false);

                // ✎ C-1 (D-475; PO 12.11, дослівно: «якщо є помилки то затвердити теж не можна»): помилка формули
                // блокує й затвердження — той самий код і форма тіла, що в поданні (`ECR-SUB-4221`), свій messageKey.
                // Відхилення (approved = false) не блокується: повернути аркуш на виправлення можна завжди.
                var errors = await snapshotRefresh
                    .FormulaErrorMessagesAsync(sheetDefId, key, currentUser.Language, ct)
                    .ConfigureAwait(false);
                if (errors.Count > 0)
                {
                    await ThrowBlockedAsync(FormulaErrorsMessageKey, "formula errors", errors, profile, documentId, key, ct).ConfigureAwait(false);
                }

                // The document moved to a version with a new required column after the submission.
                var added = await snapshotRefresh.RequiredAddedAfterSubmissionAsync(key, currentUser.Language, ct).ConfigureAwait(false);
                if (added.Count > 0)
                {
                    await ThrowBlockedAsync(RequiredAddedMessageKey, "empty cells of required columns added after the submission", added, profile, documentId, key, ct)
                        .ConfigureAwait(false);
                }
            }

            state.ApproveStep(userId, now, step?.NextStepId);

            // R4: the final step only, for the original and for a sheet copy; under the exclusive lock of the sheet.
            if (state.Status == DocumentStatus.Approved && approvedContent is not null)
            {
                var content = await approvedContent
                    .CaptureAsync(sheetDefId, documentId, periodKey, sheetCopyId, ct).ConfigureAwait(false);
                state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            }

            if (state.Status == DocumentStatus.Approved && waitingValues is not null)
            {
                await waitingValues.EndDecisionsAsync(documentId, ct).ConfigureAwait(false);
            }

            // `BE-11`: проміжний крок — окрема дія, стан лишається `Submitted`.
            var action = step is { NextStepId: not null } ? ApprovalAction.ApproveStep : ApprovalAction.Approve;
            await workflow.AddEventAsync(
                ApprovalEvent.For(state, fromStatus, action, userId, now, judged?.KnownOutOfDate, step?.Ordinal)
                    .InPlaceOf(inPlaceOf),
                ct).ConfigureAwait(false);

            // A change that is being saved now has taken its moment already: later than the calculation, not later than this approval.
            // ⛔ Not of a copy: methodologies calculate the original only, and its moment, maybe from before a change the copy holds, is not the copy's.
            // An open calculation has taken its moment already too: then calculations count since the same moment, and a sheet without one gets that of its
            // submission. One mark too many is possible, none is lost. An approval with old numbers counts everything since their calculation as it is.
            if (state.Status == DocumentStatus.Approved && judged is { KnownOutOfDate: null }
                && ((sheetCopyId is null ? judged.Since : null) ?? (calculationOpen ? state.SubmittedAt : null)) is { } since && since < now)
            {
                await audit
                    .WriteStructureChangeAsync(
                        ApprovedNumbersRecord.Of(state, outOfDateAhead!.TemplateVersionId, since, calculationOpen, now, userId), ct)
                    .ConfigureAwait(false);
            }

            // ⛔ ПРОМІЖНИЙ крок пишеться в аудит окремо. На рядку стану є лише
            // `ApprovedByUserId` — один; після маршруту з трьох кроків там
            // лишиться останній, а перших двох не буде НІДЕ. Багатоетапність
            // заводять саме заради відповідальності, і втратити її разом із
            // проміжними підписами означало б зробити механізм гіршим за його
            // відсутність.
            //
            // ⚠ Останній крок не дублюється: його автор уже на рядку стану.
            if (step is { NextStepId: not null })
            {
                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        ChangedAt: now,
                        EventType: "ApprovalStepPassed",
                        TargetUserId: null,
                        TargetRoleId: step.RoleId,
                        DetailsJson: System.Text.Json.JsonSerializer.Serialize(new
                        {
                            documentId,
                            sheetDefId,
                            periodKey,
                            step = step.Ordinal,
                            of = step.TotalSteps,
                        }),
                        ChangedByUserId: userId,
                        CorrelationId: currentUser.CorrelationId),
                    ct).ConfigureAwait(false);
            }
        }
        else
        {
            // Домен вимагає коментаря сам; тут лише переклад порожнього рядка
            // в null, щоб повідомлення було про суть, а не про пробіли.
            state.Reject(userId, reason ?? string.Empty, now);

            // ⛔ `BE-11`: причина відхилення живе ТУТ. На рядку стану її зітре
            // наступне ж подання (`ApprovalState.Submit`).
            await workflow.AddEventAsync(
                ApprovalEvent.For(state, fromStatus, ApprovalAction.Reject, userId, now, state.RejectedReason)
                    .InPlaceOf(inPlaceOf),
                ct).ConfigureAwait(false);
        }

        // ⛔ Статус ДОКУМЕНТА не чіпається: його немає (D-93). Зведений стан
        // рахується запитом по wf.ApprovalState, і скалярне поле рано чи пізно
        // показало б Approved там, де половина аркушів у Draft.
        // ✎ P-1124-3 (D-609): перерахунок статусу зрізу звітності прибрано разом із зрізами.
        // Конфлікт `RowVersion` двох погоджувачів — 409 з `UnitOfWork`.
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

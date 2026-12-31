using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>Чи може поточний користувач відкликати аркуш (<c>BE-31</c>).</summary>
/// <param name="CanRecall">Рішення сервера; клієнт його не відтворює.</param>
public sealed record RecallAvailabilityDto(bool CanRecall);

/// <summary>
/// Відкликання поданого аркуша АВТОРОМ подання, доки жоден крок маршруту не
/// підписано (<c>BE-31</c>, рішення Q15-04): <c>Submitted → Draft</c> з причиною.
/// </summary>
/// <remarks>
/// ⛔ Право — ті самі повноваження, що для подання (<see cref="EditRules.MeetsSubmit(AccessProfile, CellAccessContext)"/>:
/// рівень <see cref="GrantLevel.Submit"/> АБО <see cref="GrantLevel.Write"/> разом із
/// проєктним правом <c>Document.Submit</c>, D-285), але НЕ <c>CanSubmitAsync</c>: те рішення
/// відмовляє на поданому аркуші ще до перевірки гранта. Рівень рахує те саме
/// <see cref="EditRules.Effective"/>.
///
/// ⚠ Зріз подання (<c>calc.SubmissionSnapshot</c>) лишається — це факт, що
/// подання було.
/// </remarks>
public sealed class RecallSheetHandler(
    IWorkflowStore workflow,
    IDocumentStore documents,
    IAccessDecisionService access,
    IUnitOfWork uow,
    ICurrentUser currentUser,
    IClock clock,
    // D-462: повернутий аркуш знову редагований — комірки наздоганяють сирий шар (SheetMaterializationTrigger);
    // `null` — тестові фабрики обробника без черги.
    IMaterializationScheduler? materialization = null,
    // Point 61: a returned sheet may hold a number that nothing gives any more; `null` - test factories.
    IUnlockedMonthRecalculation? unlocked = null)
{
    /// <summary>Відкликає аркуш.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="reason">Причина; обов'язкова.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="AccessDeniedException">Немає рівня <c>Submit</c> або відкликає не автор подання.</exception>
    /// <exception cref="ConcurrencyConflictException">Аркуш не поданий або крок уже підписано — <c>ECR-DOC-0409</c>.</exception>
    /// <exception cref="DomainException">Причина порожня — <c>ECR-DOC-0422</c>.</exception>
    public Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, string reason, CancellationToken ct)
        => HandleAsync(documentId, sheetDefId, periodKey, reason, sheetCopyId: null, ct);

    /// <summary>Відкликає аркуш або його КОПІЮ (RS: власний стан копії за період).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="reason">Причина; обов'язкова.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, string reason, long? sheetCopyId, CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot recall sheets.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // B-16: `Parse`, а не первинний конструктор — той самий валідатор, що
        // вже стоїть у `CanRecallAsync` НИЖЧЕ в цьому самому файлі. Було
        // непослідовно: перевірка «чи можна відкликати» (кнопка) відмовляла
        // на невірному періоді, а сама дія відкликання — ні.
        var key = PeriodKey.Parse(periodKey);

        // ⛔ S2 / B-08: видимість документа — ПЕРШОЮ, до перевірки складу, як у
        // `SubmitSheetHandler`: невидимий документ — `404 document`, а не
        // `404 sheetNotInDocument` чи `403 recallDenied`.
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        await Documents.DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);

        // ⛔ Та сама перевірка складу, що й у поданні: `GetOrCreateAsync` створює
        // рядок стану для БУДЬ-ЯКОГО ідентифікатора аркуша (`S-17`).
        if (!await documents.HasSheetAsync(documentId, sheetDefId, ct).ConfigureAwait(false)
            || (sheetCopyId is { } copy
                && !await documents.HasSheetCopyAsync(documentId, sheetDefId, copy, ct).ConfigureAwait(false)))
        {
            throw Documents.DocumentVisibility.SheetNotInDocument(documentId, sheetDefId);
        }

        // ⛔ Схований від читача аркуш — та сама відмова, що й аркуш поза складом, ДО гранта й стану.
        await Documents.DocumentVisibility
            .RequireSheetVisibleAsync(documents, access, profile, documentId, sheetDefId, key, ct).ConfigureAwait(false);

        // ✎ B75: версія без погодження — відкликати нічого (422 workflowDisabled), до гранта й стану.
        await WorkflowModeGuard.EnsureEnabledAsync(documents, documentId, key, "Відкликання", ct).ConfigureAwait(false);

        var projectId = await documents.FindProjectIdAsync(documentId, ct).ConfigureAwait(false);

        // ⛔ C-7: повний контекст рішення (код аркуша, період, участь) — як у поданні.
        if (projectId is null
            || !await access.HasSubmitGrantAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false))
        {
            throw new AccessDeniedException(
                "ECR-ACCS-0403",
                $"Відкликання аркуша {sheetDefId} відхилено: немає рівня Submit.",
                await Documents.RefusedSheet.NameAsync(
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-ACCS-0403.recallDenied",
                        ["sheetDefId"] = sheetDefId.ToString(CultureInfo.InvariantCulture),
                    },
                    documents, documentId, sheetDefId, sheetCopyId, ct).ConfigureAwait(false));
        }

        var firstStepId = await FirstStepIdAsync(documentId, projectId, key.Value, ct).ConfigureAwait(false);

        var inPlaceOf = await access.OwnerInWhosePlaceAsync(
            profile, documentId, own => access.HasSubmitGrantAsync(own, documentId, sheetDefId, key, sheetCopyId, ct)).ConfigureAwait(false);

        RecalcIntentRef? unlockedIntent = null;
        await uow.WriteDocumentAsync(access, profile, documentId, async innerCt =>
        {
            // ⚠ Той самий `UPDLOCK`, що й у `Reopen`: аркуш не має повернутися в
            // `Draft` у періоді, який паралельно закриває `PeriodStateJob`.
            // ⛔ R5-W1 / W1-04: ЕФЕКТИВНИЙ стан періоду, а не збережений (F-08).
            await ClosedPeriodGuard
                .RequireNotClosedAsync(workflow, documentId, key, clock.UtcNow, profile, projectId.Value, innerCt)
                .ConfigureAwait(false);

            var state = await workflow.GetOrCreateOfAsync(documentId, sheetDefId, key, sheetCopyId, innerCt).ConfigureAwait(false);

            // ⛔ Відкликає ЛИШЕ той, хто подав. Колега з тим самим грантом має
            // для цього `Reopen` — окреме право з окремим слідом. На неподаному
            // аркуші автора немає — там відмовляє домен (`409`).
            if (state.Status == DocumentStatus.Submitted && state.SubmittedByUserId != userId)
            {
                throw new AccessDeniedException(
                    "ECR-ACCS-0403", "A submission can be recalled only by the person who submitted it.",
                    new Dictionary<string, object?> { ["messageKey"] = "err.ECR-ACCS-0403.recallNotAuthor" });
            }

            var fromStatus = state.Status;
            var now = clock.UtcNow;

            // ⚠ Саме `ConcurrencyConflictException` (як `ECR-UOM-0409`): статус
            // відповіді береться з ТИПУ, а `DomainException` із того самого правила
            // в `ApprovalState.Recall` доїхав би як 422. Контракт §7 каже 409:
            // погоджувач устиг раніше — це конфлікт стану, а не невірні дані.
            if (!state.IsRecallable(firstStepId))
            {
                throw new ConcurrencyConflictException(
                    "ECR-DOC-0409",
                    $"Відкликати аркуш {sheetDefId} не можна: стан — {state.Status}, або погодження вже почалося.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = state.Status == DocumentStatus.Submitted
                            ? "err.ECR-DOC-0409.recallStepSigned"
                            : "err.ECR-DOC-0409.recallWrongState",
                        ["status"] = state.Status.ToString(),
                    });
            }

            state.Recall(reason, firstStepId);

            await workflow.AddEventAsync(
                ApprovalEvent.For(state, fromStatus, ApprovalAction.Recall, userId, now, reason)
                    .InPlaceOf(inPlaceOf),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // Point 61: a number that nothing gives any more was kept because the sheet was submitted.
            unlockedIntent = unlocked is null
                ? null
                : await unlocked
                    .MarkAsync(new UnlockedMonths(projectId.Value, documentId, [periodKey], InsideOpenWindow: true), innerCt).ConfigureAwait(false);

            // RS (Q5): збір пише лише в оригінал — для копії наздоганяти нічого.
            if (sheetCopyId is null)
            {
                await SheetMaterializationTrigger
                    .InsideTransactionAsync(materialization, documentId, sheetDefId, periodKey, innerCt)
                    .ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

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
    }

    /// <summary>Чи пропустив би <see cref="HandleAsync(long, int, int, string, long?, CancellationToken)"/> цього користувача саме зараз.</summary>
    /// <remarks>
    /// ⚠ Відповідає <c>false</c>, а не відмовою: це підказка для кнопки. Стан
    /// періоду сюди не входить — закритий період пояснює сама відмова дії.
    /// </remarks>
    public async Task<RecallAvailabilityDto> CanRecallAsync(
        long documentId, int sheetDefId, int periodKey, CancellationToken ct, long? sheetCopyId = null)
    {
        if (currentUser.UserId is not { } userId)
        {
            return new RecallAvailabilityDto(false);
        }

        var key = PeriodKey.Parse(periodKey);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var projectId = await documents.FindProjectIdAsync(documentId, ct).ConfigureAwait(false);

        if (projectId is null
            || !await access.HasSubmitGrantAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false))
        {
            return new RecallAvailabilityDto(false);
        }

        var sheets = await workflow.GetSheetsAsync(documentId, key, ct).ConfigureAwait(false);
        // ⛔ RS: стан САМЕ цієї копії (null — оригінал): без фільтра перший рядок аркуша міг бути станом копії.
        var state = sheets.FirstOrDefault(s => s.SheetDefId == sheetDefId && s.SheetCopyId == sheetCopyId);

        if (state is null || state.SubmittedByUserId != userId)
        {
            return new RecallAvailabilityDto(false);
        }

        var firstStepId = await FirstStepIdAsync(documentId, projectId, key.Value, ct).ConfigureAwait(false);

        return new RecallAvailabilityDto(state.IsRecallable(firstStepId));
    }

    /// <summary>Перший крок маршруту версії ПЕРІОДУ — той самий вибір, що в <c>CurrentApprovalStepAsync</c>.</summary>
    private Task<int?> FirstStepIdAsync(long documentId, int? projectId, int periodKey, CancellationToken ct)
        => FirstStepIdAsync(workflow, documents, documentId, projectId, periodKey, ct);

    /// <summary>
    /// Перший крок маршруту документа за версією ПЕРІОДУ (правило відкликання); ✎ D-6: спільний із підказкою «що можна
    /// відкликати» по місяцях річного аркуша (<see cref="MonthDecisionRights"/>), щоб правило не роздвоїлось.
    /// ✎ B2 L2 (знахідка 7): після переносу «з місяця» старий період живе на старій версії — і маршрут бере її, а не чинну.
    /// </summary>
    /// <param name="workflow">Сховище процесу.</param>
    /// <param name="documents">Сховище документів.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="projectId">Проєкт документа; <c>null</c> — маршруту немає.</param>
    /// <param name="periodKey">Період, версію якого брати.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<int?> FirstStepIdAsync(
        IWorkflowStore workflow, IDocumentStore documents, long documentId, int? projectId, int periodKey,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ArgumentNullException.ThrowIfNull(documents);

        if (projectId is not { } project)
        {
            return null;
        }

        var templateVersionId = await Documents.DocumentPeriodVersion.GetAsync(documents, documentId, periodKey, ct)
            .ConfigureAwait(false);

        return await FirstStepIdOfVersionAsync(workflow, project, templateVersionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Перший крок маршруту проєкту для ВІДОМОЇ версії шаблону — те саме правило, що <see cref="FirstStepIdAsync(IWorkflowStore, IDocumentStore, long, int?, int, CancellationToken)"/>,
    /// коли версію періоду викликач уже знає (✎ B2 L2: <see cref="MonthDecisionRights"/> читає маршрут раз на версію, а не на місяць).
    /// </summary>
    /// <param name="workflow">Сховище процесу.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="templateVersionId">Версія шаблону періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<int?> FirstStepIdOfVersionAsync(
        IWorkflowStore workflow, int projectId, int templateVersionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        var route = await workflow.FindRouteAsync(projectId, templateVersionId, ct).ConfigureAwait(false);
        return route?.FirstStep?.Id;
    }
}

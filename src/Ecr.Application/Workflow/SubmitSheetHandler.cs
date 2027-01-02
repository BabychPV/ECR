using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>
/// Подання аркуша за період — гранулярність `аркуш × період` (D-38).
/// Створює **іммутабельний зріз** вхідних даних (ФВ-5.7, ФВ-9.4).
/// </summary>
public sealed class SubmitSheetHandler(
    ICellStore cellStore,
    IRowStore rowStore,
    IWorkflowStore workflow,
    IDocumentStore documents,
    IMetadataCache metadata,
    IAccessDecisionService access,

    // ⛔ `validation` тут ЧИТАЄТЬСЯ (директива №09 `W8` п.5, `S-28`). Доти
    // параметр був упорснутий і не читаний — навмисно, під точковим
    // придушенням `CS9113`, щоб незакрита вимога `ФВ-5.4` («рівні
    // рядка, таблиці й документа блокують `Submit`») лишалася видимою при
    // кожному складанні, а не зникла разом із прибраним аргументом (`Q-146`).
    // Подання перевіряло лише осиротілі рядки — при тому, що документація
    // методу вже обіцяла `BusinessRuleException` «валідація або осиротілі
    // рядки». Тепер обіцянка виконується, і придушення прибране.
    Validation.ValidationEngine validation,
    IDocumentHeaderStore headers,
    IUnitOfWork uow,
    ICurrentUser currentUser,
    IClock clock,
    ISheetEditGate sheetGate,

    // ⛔ Формули аркуша рахуються ТУТ, під винятковим блокуванням і до
    // валідації та зрізу (`SubmitRecalculationRaceTests`): каскадна задача
    // після правки стоїть у черзі й після подання поданий аркуш пропускає.
    Recalculation.ISubmitRecalculation recalculation,

    // ⛔ Застарілість результатів методологій (F-02/F-05, коміт `c98c90a8`).
    // Доти `IsStale` був ЛИШЕ візуальною позначкою в сітці й експорті:
    // `SubmitSheetHandler`/`ApproveSheetHandler` про неї не знали, і аркуш із
    // застарілим прив'язаним числом методології подавався й погоджувався так
    // само, як і свіжий. Перерахунок формул аркуша (`recalculation` вище) її
    // не закриває — це інший механізм (ФОРМУЛИ ШАБЛОНУ), методологічних
    // прив'язок (`calc.CalculationResult`, `cfg.CalculationBinding`) він не
    // чіпає (`D-69`).
    //
    // ✎ Той самий порт тепер дає й `GetMethodologyIdsBoundToTablesAsync` —
    // звуження перевірки `IsStale` до аркушів, що мають хоч одну методологічну
    // прив'язку (див. коментар над перевіркою нижче).
    IMethodologyStore methodologies,

    // ⛔ Граф залежностей формул версії (`cfg.FormulaDependency`) — той самий,
    // яким живе каскадний перерахунок (`RecalculationService`,
    // `RecalculationReadScope`). Потрібен, щоб перевірка застарілості
    // методологій бачила таблиці ІНШИХ аркушів, які формули цього аркуша
    // читають (див. `FreshnessTablesAsync`).
    ITemplateVersionStore versions,

    // ⛔ D16-04: знімок полів довідника для `REGFIELD` у правилах — той самий,
    // що будує «Перевірити» (`TableValidation.RunAsync`).
    IRegistryStore registries,

    // ФВ-5.19: факт підтвердження попереджень — результатна подія аудиту в тій
    // самій транзакції, що й зріз (`IAuditWriter`, C4).
    IAuditWriter audit,

    // ✎ D-451: лист «Аркуш подано» погоджувачам поточного кроку — ПІСЛЯ коміту, без права валити подання.
    // У проді вприснутий завжди (`DependencyInjection`); `null` — тестові фабрики обробника без пошти.
    SheetWorkflowNotifier? notifier = null,

    // ✎ Rule (h): «the permit covers the months with entered data» blocks Submit. `null` (test factories) — off.
    IPermitRegistryIndex? permitTargets = null,
    IPeriodStore? periods = null,
    IPermitDataMonthsReader? dataMonths = null,

    // ✎ Feature (j) P2: permit history of rows — the rule checks each month against the permits in force; unsplit shared
    // months block Submit (PERMIT-SPLIT). `null` (direct constructor in tests) — no history.
    IPermitHistoryStore? permitHistory = null,

    // ✎ MS (план §13.1, §13.9): таблиці, які ЧИТАЮТЬ скрипти методологій аркуша, і таблиці їхніх джерел результатів
    // входять у замикання застарілості. `null` — як до MS (тести без порту).
    IScriptRuntimeStore? scriptRuntime = null,

    // ✎ B80 (N2b, A3): споживач зв'язки ApprovedOnly не подається, поки місяць джерела не затверджено. `null` (тестові
    // фабрики) — перевірки немає.
    ISourceMonthApprovalGate? sourceMonthGate = null,

    // ✎ F5: місяць споживача, що ще чекає каскаду від зміни джерела (HSE400, D-566), не подається. `null` (тестові
    // фабрики) — перевірки немає.
    ISourceCascadePendingGate? cascadeGate = null,

    // ✎ D-577 (Q6, рішення людини 26.11): порожній обов'язковий вхід методології рівня Block блокує подання. `null`
    // (тестові фабрики) — перевірки немає, як доти.
    Documents.RequiredInputs.RequiredInputsScanner? requiredInputs = null,

    // ✎ B2 (L5, дефект 3): сегменти історії дозволу (чинна версія) → версія періоду для перевірки покриття. `null`
    // (тестові фабрики) — Id як є.
    IColumnPathMapper? columnMapper = null,

    // Q-17: owner month of a column, for the texts of a refusal; `null` - tests.
    IMonthColumnRouter? monthRouter = null,

    // Text of the note about warnings outside the submitter's view; `null` - tests, the text is English.
    IUiStringCatalog? uiStrings = null,

    // Follow-up of opening a month nobody opened (SheetNameRecalculation.OpenMonthAsync); `null` - tests.
    IBackgroundJobScheduler? jobs = null,
    Microsoft.Extensions.Logging.ILogger<SubmitSheetHandler>? logger = null,

    // Whether a registry is being saved while the submission begins; `null` - tests.
    IRegistrySaves? registrySaves = null,

    // F82: the numbers a unit can carry; `null` - tests, not checked.
    IUnitCatalog? units = null,

    // F82: the cells a source fills in, for the text of a finding; `null` - tests.
    ICellSourceCatalog? cellSources = null,

    // F335: the numbers of methodologies, only for rules and comparisons that read them; `null` - tests.
    Calculations.ShownResults? shownResults = null)
{
    /// <summary>
    /// ✎ Огляд H4: стеля повідомлень у тілі відмови подання (як перелік при відкритті, <c>GetRequiredInputsHandler.MaxCells</c>):
    /// не будувати мегабайтних переліків під винятковим замком аркуша.
    /// </summary>
    public const int MaxRequiredInputMessages = 5000;

    /// <summary>✎ C-5: дефолти колонок версії для незаповнених комірок (02b §6.3), як у «Перевірити».</summary>
    private readonly Recalculation.ColumnDefaultValues columnDefaults = new(metadata, registries);

    /// <summary>
    /// Ключ тексту відмови подання з причиною <c>InsufficientGrantLevel</c> (D-285):
    /// називає й право <c>Document.Submit</c>, на відміну від загального <c>deny.InsufficientGrantLevel</c>.
    /// </summary>
    public const string SubmitInsufficientLevelReasonKey = "deny.InsufficientGrantLevel.Submit";

    /// <summary>
    /// Ключ тексту відмови подання з причиною <c>PeriodNotOpenYet</c> (D-441): період у стані
    /// <c>Scheduled</c> подати не можна.
    /// </summary>
    public const string SubmitPeriodNotOpenReasonKey = "deny.PeriodNotOpenYet.Submit";

    /// <summary>
    /// Ключ тексту відмови подання з причиною <c>NoGrant</c> (PM-PASS-A-P3 п.7b): загальний
    /// <c>deny.NoGrant</c> говорить про редагування комірки.
    /// </summary>
    public const string SubmitNoRightReasonKey = "deny.submit.NoRight";

    /// <summary>Ключ каталогу відмови «обов'язкове поле шапки порожнє» (D-PS, <c>ECR-HDR-0422</c>).</summary>
    public const string RequiredHeaderMessageKey = Validation.RequiredHeaderCheck.MessageKey;

    /// <summary>Тип події аудиту: подавач підтвердив попередження валідації (ФВ-5.19).</summary>
    public const string WarningsAcknowledgedEventType = "SheetSubmitWarningsAcknowledged";

    /// <summary>Ключ каталогу відмови «попередження потребують підтвердження» (ФВ-5.19).</summary>
    public const string WarningsNeedConfirmationMessageKey = "err.ECR-SUB-4221.warningsNeedConfirmation";

    /// <summary>Подає аркуш на погодження без підтвердження попереджень.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task HandleAsync(long documentId, int sheetDefId, int periodKey, CancellationToken ct)
        => HandleAsync(documentId, sheetDefId, periodKey, acknowledgeWarnings: false, ct);

    /// <summary>Подає аркуш на погодження.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="acknowledgeWarnings">
    /// Подавач підтвердив попередження (<c>Warning</c>) валідації (ФВ-5.19): без
    /// підтвердження їхня наявність відхиляє подання з переліком.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Аркуша немає в складі документа.</exception>
    /// <exception cref="AccessDeniedException">Немає рівня <c>Submit</c>.</exception>
    /// <exception cref="BusinessRuleException">
    /// Валідація, осиротілі рядки, застарілі результати методологій або
    /// непідтверджені попередження.
    /// </exception>
    public Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, bool acknowledgeWarnings, CancellationToken ct)
        => HandleAsync(documentId, sheetDefId, periodKey, acknowledgeWarnings, sheetCopyId: null, ct);

    /// <summary>Подає аркуш або його КОПІЮ на погодження (RS: власний стан і зріз копії за період).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="acknowledgeWarnings">Подавач підтвердив попередження валідації (ФВ-5.19).</param>
    /// <param name="sheetCopyId">Копія аркуша (<c>doc.DocumentSheet.Id</c>); <c>null</c> — оригінал.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Аркуша (копії) немає в складі документа.</exception>
    public async Task HandleAsync(
        long documentId, int sheetDefId, int periodKey, bool acknowledgeWarnings, long? sheetCopyId, CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot submit sheets.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // B-16 (UX-аудит, четвертий раунд): було `new PeriodKey(periodKey)` —
        // первинний конструктор нічого не перевіряє (він же матеріалізує
        // збережені значення), тож `periodKey=0` чи від'ємний проходив далі,
        // не 422. `Parse` — той самий спільний валідатор зовнішнього ключа
        // періоду, що вже стоїть у `CanRecallAsync` того самого модуля
        // (`RecallSheetHandler`) і в `GetDocumentTablesHandler`/
        // `GetWorkflowHistoryHandler`.
        var key = PeriodKey.Parse(periodKey);

        // ⛔ S2 / B-08: видимість документа — ПЕРШОЮ, до перевірки складу. Інакше
        // невидимий документ відповідав би `403` (рішення про подання) або
        // `404 sheetNotInDocument` — і те, і те каже, що документ існує.
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        await Documents.DocumentVisibility.RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);

        // ⛔ Аркуш мусить входити в СКЛАД документа. Без цієї перевірки
        // `POST …/submit` на довільний `sheetDefId` — навіть той, якого в
        // документі ніколи не було, — проходив кодом `204`:
        // `IWorkflowStore.GetOrCreateAsync` нижче створює новий рядок стану
        // для БУДЬ-ЯКОГО ідентифікатора, а `CanSubmitAsync` перевіряє права,
        // не існування (виміряно живим прогоном, директива №09 §6.4, `S-17`).
        if (!await documents.HasSheetAsync(documentId, sheetDefId, ct).ConfigureAwait(false)
            || (sheetCopyId is { } copy
                && !await documents.HasSheetCopyAsync(documentId, sheetDefId, copy, ct).ConfigureAwait(false)))
        {
            throw Documents.DocumentVisibility.SheetNotInDocument(documentId, sheetDefId);
        }

        // ⛔ Схований від читача аркуш — та сама відмова, що й аркуш поза складом, ДО перевірки
        // стану/гранта (інакше `reason` розповідав би про стан аркуша, якого читач не бачить).
        await Documents.DocumentVisibility
            .RequireSheetVisibleAsync(documents, access, profile, documentId, sheetDefId, key, ct).ConfigureAwait(false);

        // ✎ B75: версія без погодження — подавати нічого (422 workflowDisabled), до гранта й стану.
        await WorkflowModeGuard.EnsureEnabledAsync(documents, documentId, key, "Подання", ct).ConfigureAwait(false);

        // ⛔ Уся перевірка й сам зріз — ПІД винятковим блокуванням аркуша × періоду,
        // однією транзакцією (`ISheetEditGate`, `SubmitEditRaceTests`). Доти
        // транзакція відкривалась лише навколо запису зрізу і не брала жодного
        // блокування до `SaveChanges`: правка того самого аркуша, що приходила,
        // поки подання ще не зафіксоване, бачила під RCSI стан `Draft` і
        // проходила — у зріз не потрапляла, а в живій комірці й журналі лишалась
        // (`docs/build/UX-PASS-2026-09-23.md`).
        //
        // ⚠ Блокування береться ДО перевірки прав і валідації, а не лише навколо
        // зрізу: інакше правка між валідацією і зрізом дала б зріз, якого
        // валідація не бачила. Ціна — правки ЦЬОГО аркуша за ЦЕЙ період чекають
        // секунди подання; правки сусідніх аркушів і інших періодів — ні.
        // fx-submit-unopened-month: without tables of its own the month had nothing to check and nothing to keep.
        await Documents.SheetNameRecalculation
            .OpenMonthAsync(rowStore, metadata, jobs, documentId, key, userId, ct).ConfigureAwait(false);

        // Asked once, before the locks; the refusal comes under them, after the person's rights.
        var outdated = await SourceCascadePendingCheck
            .IsOutdatedAsync(cascadeGate, documentId, periodKey, sheetDefId, sheetCopyId, ct).ConfigureAwait(false);

        // A change that comes while the submission calculates, checks and stores isn't in these numbers: the sheets that read them compare with
        // this moment, not with the later one of the submission (OldNumbersRead). A registry that is being saved now has its moment already and can't be
        // read yet. ⛔ Before the transaction: inside it every save of a registry would wait until the submission ends.
        var readAt = registrySaves is null
            ? clock.UtcNow
            : await registrySaves.FreeAtAsync(ct).ConfigureAwait(false) ?? SubmissionReadAt.BeforeAnyChange;
        Recalculation.OldYearNumbers? oldNumbers = null;
        await OtherMonthBusy.ByRightAsync(documentId, Documents.NamedMonths.For(access, profile, documents), () => uow.WriteDocumentAsync(
            access, profile, documentId,
            async innerCt =>
            {
                // ⛔ L6-02: структура документа — спільно й першою. Подання не йде
                // паралельно з переносом версії: перенос або вже зафіксований (і
                // версію нижче читаємо нову), або чекає на подання.
                var structure = await sheetGate.EnterStructureForPeriodAsync(documentId, exclusive: false, key.Value, innerCt)
                    .ConfigureAwait(false);

                // ⛔ AN-36b (рев'ю AN-36, P2-1): склад документа вище перевірено ДО
                // транзакції. Перенос версії, що зафіксувався між тим і цим блокуванням,
                // перенумерував аркуші — старого `sheetDefId` у новій версії немає, і
                // подання будувало б валідацію без жодної таблиці й стан погодження на
                // неіснуючий аркуш. Аркуш звіряється з версією, прочитаною ПІД
                // блокуванням (знімок метаданих — з кешу, без звернення до бази).
                if (structure is { } version)
                {
                    var current = await metadata.GetAsync(version, innerCt).ConfigureAwait(false);
                    Documents.DocumentStructure.EnsureSheetPresent(
                        current.Sheets.Any(x => x.Id == sheetDefId), documentId, sheetDefId);
                }

                // ⛔ L6-06: шапка — спільно, після структури й до аркуша. Подання
                // валідує шапку й кладе її у зріз; правка шапки (виняткове) або
                // вже зафіксована й подання бачить нову, або чекає на подання й
                // бачить поданий аркуш. Доти у зріз ішла шапка, яку вже правили.
                await sheetGate.EnterHeaderAsync(documentId, exclusive: false, innerCt).ConfigureAwait(false);
                await sheetGate.EnterSubmitOfAsync(documentId, sheetDefId, key, sheetCopyId, innerCt).ConfigureAwait(false);
                oldNumbers = await SubmitUnderLockAsync(
                        documentId, sheetDefId, periodKey, key, userId, profile, acknowledgeWarnings, sheetCopyId, outdated, readAt, innerCt)
                    .ConfigureAwait(false);

                // The queue comes last in the transaction, as in a save.
                if (oldNumbers is not null && jobs is { EnlistsInCallerTransaction: true })
                {
                    await oldNumbers.EnqueueAsync(jobs, documentId, innerCt).ConfigureAwait(false);
                }
            },
            ct), ct).ConfigureAwait(false);

        if (oldNumbers is not null && jobs is { EnlistsInCallerTransaction: false })
        {
            await oldNumbers.EnqueueAfterCommitAsync(jobs, documentId, logger).ConfigureAwait(false);
        }

        // ✎ D-451: подання вже закомічене. Лист — лише за ввімкненим правилом матриці, у чергу; збій листа
        // подання не відкочує й не перетворює `204` на помилку (`SheetWorkflowNotifier` не кидає).
        if (notifier is not null)
        {
            // RS: лист про подання КОПІЇ — разом із контрактом копій (коміт 8); зараз — лише про оригінал.
            if (sheetCopyId is null)
            {
                await notifier.SubmittedAsync(documentId, sheetDefId, key, userId, clock.UtcNow, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Права, осиротілі рядки, валідація і зріз — під блокуванням, яке взяв
    /// <see cref="HandleAsync(long, int, int, bool, CancellationToken)"/>.
    /// </summary>
    private async Task<Recalculation.OldYearNumbers?> SubmitUnderLockAsync(
        long documentId, int sheetDefId, int periodKey, PeriodKey key, int userId, AccessProfile profile,
        bool acknowledgeWarnings, long? sheetCopyId, bool outdated, DateTime readAt, CancellationToken ct)
    {
        var decision = await access.CanSubmitOfAsync(profile, documentId, sheetDefId, key, sheetCopyId, ct)
                                   .ConfigureAwait(false);

        // F328: an archived year has no sheet that waits for approval (the archiving refuses such a one), so the answer must hold until the commit.
        if (decision.IsAllowed && await documents.IsProjectArchivedUnderLockAsync(documentId, ct).ConfigureAwait(false))
        {
            decision = EditDecision.Deny(EditDenyReason.ProjectArchived);
        }

        if (!decision.IsAllowed)
        {
            throw new AccessDeniedException(
                "ECR-ACCS-0403",
                $"Подання аркуша {sheetDefId} відхилено: {decision.Reason}.",
                await Documents.RefusedSheet.NameAsync(
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-ACCS-0403.submitDenied",
                        ["sheetDefId"] = sheetDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["reason"] = decision.Reason.ToString(),
                        // ✎ D-285: «рівень замалий» для ПОДАННЯ має власний текст — він
                        // називає право Document.Submit; загальний `deny.InsufficientGrantLevel`
                        // бачать і при вставці в комірку, і при погодженні.
                        // ✎ D-441: «період ще не відкрито» для ПОДАННЯ теж має власний текст —
                        // загальний `deny.PeriodNotOpenYet` говорить про введення даних.
                        ["reasonKey"] = decision.Reason switch
                        {
                            EditDenyReason.InsufficientGrantLevel => SubmitInsufficientLevelReasonKey,
                            EditDenyReason.PeriodNotOpenYet => SubmitPeriodNotOpenReasonKey,
                            EditDenyReason.NoGrant => SubmitNoRightReasonKey,
                            _ => $"deny.{decision.Reason}",
                        },
                    },
                    documents, documentId, sheetDefId, sheetCopyId, ct).ConfigureAwait(false));
        }

        // ✎ B80 (N2b, R3.1 A3): місяць документа-джерела (HSE400) не затверджено — подання неможливе. Після рішення про
        // права (не розповідати про джерело тому, хто подавати не може), до перерахунку й валідації. За Any, без зв'язки,
        // без документа-джерела року — нічого (один запит зв'язки).
        await SourceMonthApprovalCheck
            .EnsureApprovedAsync(
                sourceMonthGate, documentId, periodKey, "Подання", ct, Documents.SourceDocumentNames.For(access, profile))
            .ConfigureAwait(false);

        // ✎ F5 (рішення людини «Заборонити, поки йде перерахунок»): місяць ще чекає каскаду від зміни джерела — подання
        // закріпило б числа до перерахунку. Один індексований запит черги; без живої задачі каскаду — нічого.
        // The same place refuses numbers calculated from source data that has changed since, when nothing is queued to fix them.
        if (await SourceCascadePendingCheck.FindForSubmissionAsync(
                cascadeGate, documentId, periodKey, outdated, "Подання", ct,
                token => Documents.RecalculateDocumentHandler.MayRecalculateWholeAsync(access, profile, documentId, new(periodKey), token),
                Documents.SourceDocumentNames.For(access, profile), Documents.NamedMonths.For(access, profile, documents),
                new PeriodNames(periods, documentId))
                .ConfigureAwait(false)
            is { } sourceRefusal)
        {
            throw sourceRefusal;
        }

        // ⚠ Рядки з IsOrphaned блокують подання (ФВ-8.13): спільна перевірка з «Перевірити» (SubmitBlockChecks).
        // Перевірка коректна й пропускає, поки прапорець ніхто не ставить.
        var orphanRefusal = await SubmitBlockChecks
            .FindOrphanedRowsAsync(rowStore, access, profile, documentId, key, ct)
            .ConfigureAwait(false);
        if (orphanRefusal is not null)
        {
            throw orphanRefusal;
        }

        // ⛔ Структура АРКУША, який подають, потрібна вже тут — до перевірки
        // застарілості методологій нижче, — щоб звузити ту перевірку до
        // таблиць САМЕ цього аркуша. Раніше цей блок (`templateVersionId` /
        // `snapshot` / `tables`) рахувався лише перед валідацією (див. нижче
        // за текстом); тепер рахується один раз тут і використовується в
        // обох місцях.
        var allInstances = await rowStore.GetTableInstancesAsync(documentId, key, ct).ConfigureAwait(false);
        var templateVersionId = await TemplateVersionOfAsync(documentId, allInstances, key.Value, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);

        var sheet = snapshot.Sheets.FirstOrDefault(s => s.Id == sheetDefId);
        var tables = sheet?.Tables.Where(t => !t.IsDeleted).ToDictionary(t => t.Id)
                     ?? new Dictionary<int, Domain.Entities.Configuration.TableDef>();

        // RS: таблиці ЦЬОГО аркуша — лише тієї копії, яку подають (оригінал — без копій); решта документа — як була.
        var instances = SubmissionPayloadSource.ForSheetCopy(allInstances, sheet, sheetCopyId);

        // ⛔ ЗАСТАРІЛІСТЬ РЕЗУЛЬТАТІВ МЕТОДОЛОГІЙ (F-02/F-05, пряме інженерне
        // рішення). Факт: `IsStale` — стан, що НЕ минає сам. Його дає
        // `GetCalculationFreshnessAsync`: чи є після початку поточного
        // («Current») прогону запис у `aud.CellChange` для цього документа й
        // періоду. Прогін стає «Current» лише через явний запуск розрахунку
        // (`RunCalculationHandler`/`RecalculateDocumentHandler`, право
        // `Calculation.Recalculate`) — жодної фонової задачі, що сама б це
        // зняла, у системі немає. Отже, застаріле число лишається застарілим,
        // доки хтось не перерахує вручну, — точнісінько той клас стану, для
        // якого директива вимагає БЛОКУВАННЯ, а не попередження.
        //
        // ✎ ЗВУЖЕННЯ (мінімальне, наступний крок над початковим фіксом):
        // перевірку `IsStale` пропускаємо ЦІЛКОМ, якщо в АРКУШІ, що подають,
        // немає ЖОДНОЇ таблиці з методологічною прив'язкою
        // (`IMethodologyStore.GetMethodologyIdsBoundToTablesAsync` на всі
        // таблиці аркуша разом).
        // Аркуш, до жодної методології не причетний, більше не блокується
        // застарілістю ЧУЖОГО прив'язаного результату в сусідньому аркуші
        // того самого документа+періоду.
        //
        // ✎ ЗВУЖЕННЯ ДО АРКУША: для аркуша З прив'язкою свіжість питаємо лише
        // по таблицях ЦЬОГО аркуша (`tableDefIds`) — зміна входів у таблиці
        // іншого аркуша того самого документа+періоду його більше не блокує.
        // ⚠ Передаються ВСІ таблиці аркуша, а не лише прив'язані: зміна в
        // неприв'язаній таблиці того самого аркуша може бути входом
        // методології (консервативно — блокувати зайве, ніж подати застаріле).
        // Дисплей (`GetCalculationResultsHandler`) і далі питає по всьому
        // документу (`null`).
        // ⚠ До таблиць аркуша додається замикання міжтабличних (зокрема
        // крос-аркушевих) залежностей їхніх формул — див. `FreshnessTablesAsync`.
        //
        // ⚠ Результат методології НЕ входить у зріз подання (`D-69`,
        // `SnapshotPayloadAsync` нижче копіює лише клітинки), тобто застаріле
        // число лишалося б видимим на поданому й навіть ЗАТВЕРДЖЕНОМУ аркуші
        // назавжди (посилання живе, а не копія) — і це вирішальний аргумент
        // за блокуванням, а не попередженням: попередження на екрані «Подати»
        // ніхто не побачить УДРУГЕ на екрані «Погоджено».
        //
        // ✎ P3: прив'язки — ОДНИМ зверненням на всі таблиці аркуша
        // (`GetMethodologyIdsBoundToTablesAsync`), не циклом по таблицях: цикл
        // робив N походів у базу під винятковим блокуванням подання
        // (`SubmitSheetQueryCountTests`). Семантика та сама — «бодай одна
        // таблиця аркуша прив'язана».
        IReadOnlyList<int> boundMethodologyIds = [];
        if (tables.Count > 0)
        {
            boundMethodologyIds = await methodologies
                .GetMethodologyIdsBoundToTablesAsync(tables.Keys, ct)
                .ConfigureAwait(false) ?? [];

            // Also without a methodology: a formula of the sheet may read an old number of another sheet or month (OldNumbersRead).
            // ⛔ Застарілість результатів методологій — спільна перевірка з «Перевірити» (SubmitBlockChecks).
            var staleRefusal = await SubmitBlockChecks.FindStaleMethodologyResultsAsync(
                methodologies, versions, scriptRuntime, access, profile, snapshot, templateVersionId,
                tables.Keys, boundMethodologyIds, documentId, periodKey, ct,
                new OldNumbersRead(
                    methodologies, versions, snapshot, templateVersionId, documentId, periodKey, periods,
                    yearLayout: await Documents.YearDocumentPeriods.HoldsYearAsync(monthRouter, templateVersionId, documentId, periodKey, ct).ConfigureAwait(false),
                    workflow: workflow,
                    readerCopy: sheetCopyId is { } copyId ? (sheetDefId, copyId) : null),
                names: new PeriodNames(periods, documentId), documents: documents).ConfigureAwait(false);
            if (staleRefusal is not null)
            {
                throw staleRefusal;
            }
        }

        // ⛔ ПЕРЕРАХУНОК ФОРМУЛ АРКУША — до валідації й зрізу. Що було: правка
        // входу комітилась і ставила каскадний перерахунок у ЧЕРГУ; «Подати»
        // одразу після неї фіксувало в зрізі свіжий вхід і ЗАСТАРІЛЕ обчислене
        // число, а задача з черги після подання поданий аркуш уже пропускає
        // (ФВ-9.17) — тобто застаріле число лишалося назавжди, до Reopen.
        //
        // ⚠ Під ВИНЯТКОВИМ блокуванням цього аркуша: правки й інші перерахунки
        // цього аркуша стоять, тож рахується рівно те, що потім подається.
        // Спільного блокування цього аркуша прогін не бере (той самий власник).
        //
        // ⚠ Формула аркуша має право читати ІНШІ аркуші документа — вони
        // читаються в останньому зафіксованому стані БЕЗ блокувань, і цього
        // досить: зріз фіксує аркуш, порахований із того, що було правдою на
        // момент подання, а пізніші зміни сусіда поданого аркуша не змінюють
        // (ФВ-9.17). Блокувати сусідів, тримаючи виняткове, означало б дедлок
        // двох подань, що читають одне одного (X(A)+S(B) проти X(B)+S(A)).
        // ⛔ RS: рахується «вид» ЦІЄЇ копії (її таблиці — зі своїх екземплярів, решта — оригінал), а не оригінал: інакше
        // під блокуванням копії писалися б комірки оригіналу без його блокування.
        // ✎ C-1 (D-475): прогін повертає комірки аркуша з помилкою формули — вони блокують подання нижче, разом із
        // валідацією (як PERMIT-SPLIT). Нуль нових звернень: це результат того самого прогону.
        var formulaErrorCells = await recalculation
            .RecalculateSheetForSubmitAsync(documentId, sheetDefId, key, ct, sheetCopyId)
            .ConfigureAwait(false);

        // ⛔ ВАЛІДАЦІЯ АРКУША, який подають (`ФВ-5.4`, директива №09 `W8` п.5).
        // Це те, чого тут не було зовсім: подання перевіряло лише осиротілі
        // рядки, тобто аркуш із блокувальними помилками подавався кодом `204`
        // і йшов далі по маршруту погодження як придатний.
        //
        // ⚠ Прогін СВІЖИЙ, а не читання збереженого підсумку
        // (`IValidationResultStore.GetLatestAsync`). Підсумок відповідає на
        // питання «що показала перевірка тоді», а подання питає «що з даними
        // ЗАРАЗ»: між натисканням «Перевірити» і «Подати» дані міняються, і
        // саме ця пара кроків — найзвичніший спосіб обійти перевірку, не
        // маючи такого наміру.
        //
        // ⚠ Рахується лише АРКУШ, який подають, а не документ цілком:
        // гранулярність робочого процесу — `аркуш × період` (`D-38`), і
        // блокувати подання одного аркуша помилкою сусіднього означало б
        // зробити багатоаркушевий документ неподаваним по частинах.
        //
        // ⚠ `templateVersionId`/`snapshot`/`tables` уже прочитані вище (для
        // звуження перевірки застарілості) — тут вони лише використовуються.

        // ⛔ Шапка документа читається РЕАЛЬНО — той самий дефект, що й у
        // ValidateDocumentHandler/PatchCellsHandler: подання зобов'язане
        // рахувати РІВНО те саме, що показує кнопка «Перевірити» (R-B3).
        var headerValues = await headers.GetExpressionValuesAsync(documentId, ct).ConfigureAwait(false);

        // ⛔ Ідентифікатор поля → код (ФВ-9.4). Лише зіставлення з версії шаблону
        // (вже прочитаної як snapshot), запиту не додає. Значення шапки читаються
        // ЗАНОВО всередині транзакції (SnapshotPayloadAsync) — той самий принцип
        // свіжості, що й у клітинок: зріз подання має нести те, що правдиве ЗАРАЗ,
        // а не те, що було правдиве на момент валідації вище.
        var headerFieldCodes = snapshot.HeaderFields
            .Where(f => !f.IsDeleted)
            .ToDictionary(f => f.Id, f => f.Code);

        // ⛔ D-PS (DESIGN-permit-header, «Прогалина 1»): обов'язковість шапки
        // (`HeaderFieldDef.IsRequired`) перевірялась ЛИШЕ при PATCH шапки. Поле,
        // якого ніхто не торкався, запису не має, тож порожня обов'язкова шапка
        // спокійно проходила подання. Відмова називає лише КОДИ порожніх полів —
        // жодного значення; видимості поля шапки (на відміну від колонки) немає.
        // ⚠ Значення читаються лише коли в шаблоні є обов'язкове поле: типова
        // версія їх не має, і зайвого запиту під блокуванням подання немає.
        // Правило спільне з «Перевірити» (`RequiredHeaderCheck`, R-B3).
        var requiredHeaderFields = Validation.RequiredHeaderCheck.RequiredFields(snapshot.HeaderFields);
        if (requiredHeaderFields.Count > 0)
        {
            // ✎ B2 L2 (знахідка 15): значення шапки — у Id полів версії ПЕРІОДУ (як `snapshot`), а не чинної версії.
            var rawHeader = await headers.GetValuesForVersionAsync(documentId, templateVersionId, ct).ConfigureAwait(false);
            var emptyFields = Validation.RequiredHeaderCheck.EmptyFields(requiredHeaderFields, rawHeader);
            if (emptyFields.Count > 0)
            {
                throw new BusinessRuleException(
                    ErrorCodes.HeaderValueInvalid,
                    $"Подання неможливе: порожніх обов'язкових полів шапки — {emptyFields.Count}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = RequiredHeaderMessageKey,
                        ["headerFieldCodes"] = Validation.RequiredHeaderCheck.Codes(emptyFields),
                        ["headerFieldNames"] = Validation.RequiredHeaderCheck.Names(emptyFields),
                        ["fields"] = emptyFields.Select(f => f.Code).ToList(),
                    });
            }
        }

        var blocking = new List<Validation.ValidationMessage>();

        // ФВ-5.19: `Warning` не блокує, але потребує підтвердження подавача.
        var warnings = new List<Validation.ValidationMessage>();

        // F82: a number outside the limits of its unit stops the submission in versions made since the limits exist. In an older version it
        // is a warning of «Validate» only, so nothing is read for it here.
        var unitLimits = await Validation.UnitLimitIssues
            .ForAsync(snapshot.EnforcesUnitLimits ? units : null, cellSources, tables.Values, ct).ConfigureAwait(false);

        // ⛔ Обов'язкова колонка (`ColumnDef.IsRequired`), якої НІКОЛИ не
        // торкались редагуванням, не лишає запису в `doc.CellValue`
        // (ФВ-3.8) — і тому не проходить через жодну перевірку на шляху
        // запису: `PatchCellsHandler` перевіряє `IsRequired` лише в
        // момент явного `PATCH` цієї самої клітинки. Рядок із порожнім
        // обов'язковим полем, якого ніхто не торкався, спокійно проходив
        // подання. Перевірка тут читає САМІ РЯДКИ екземпляра
        // (`IRowStore.GetRowIdsBatchAsync`), а не клітинки, — інакше рядок без
        // жодного запису в зрізі був би для неї «не існує взагалі».
        var toValidate = new List<(TableInstanceRef Instance, Domain.Entities.Configuration.TableDef Table,
            List<Domain.Entities.Configuration.ColumnDef> RequiredColumns)>();
        foreach (var instance in instances)
        {
            if (!tables.TryGetValue(instance.TableDefId, out var table))
            {
                continue;
            }

            var requiredColumns = table.Columns.Where(c => !c.IsDeleted && c.IsRequired).ToList();
            if (table.ValidationRules.Count == 0 && requiredColumns.Count == 0 && !unitLimits.Applies(table))
            {
                continue;
            }

            toValidate.Add((instance, table, requiredColumns));
        }

        // ⛔ P3 (перф-аудит): зріз і рядки — ДВОМА пакетними запитами на всі
        // таблиці аркуша, а не парою запитів на КОЖНУ. Тут стояв цикл
        // `ReadSliceAsync` + `GetRowIdsAsync` по екземплярах — і все це під
        // винятковим блокуванням аркуша (`EnterSubmitAsync` вище), тобто
        // правки цього аркуша чекали на кожен похід у базу. Той самий прийом,
        // що вже закрив Q-165/Q-168 у `ValidateDocumentHandler`.
        // Храповик — `SubmitSheetQueryCountTests`.
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cellsByInstance =
            new Dictionary<long, IReadOnlyList<CellRecord>>();
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIdsByInstance =
            new Dictionary<long, IReadOnlyDictionary<string, long>>();
        if (toValidate.Count > 0)
        {
            var validateIds = toValidate.ConvertAll(v => v.Instance.TableInstanceId);
            cellsByInstance = await cellStore.ReadSlicesAsync(validateIds, key, ct).ConfigureAwait(false);
            rowIdsByInstance = await rowStore.GetRowIdsBatchAsync(validateIds, key, ct).ConfigureAwait(false);
        }

        var rowIdsByTable = new Dictionary<int, IReadOnlyDictionary<string, long>>();

        // ✎ C-5 (рішення PO 11.11): правила й «обов'язкове заповнено» бачать дефолт незаповненої комірки — як формули.
        var defaults = toValidate.Count > 0
            ? await columnDefaults.ForVersionAsync(templateVersionId, ct).ConfigureAwait(false)
            : Recalculation.ColumnDefaultSet.Empty;

        // F335: the same numbers as in «Validate»; no rule over a result - nothing is read.
        var resultsInRules = await Validation.ResultsInRules
            .ReadAsync(
                shownResults, validation, documentId, key, toValidate.Select(v => (v.Instance, v.Table, snapshot)), rowIdsByInstance,
                cellsByInstance, ct)
            .ConfigureAwait(false);

        var ofYear = sheetCopyId is null ? monthRouter : null;
        foreach (var (instance, table, requiredColumns) in toValidate)
        {
            var rowIds = rowIdsByInstance.TryGetValue(instance.TableInstanceId, out var ids)
                ? ids
                : new Dictionary<string, long>(StringComparer.Ordinal);
            var cells = defaults.Complete(
                cellsByInstance.TryGetValue(instance.TableInstanceId, out var slice) ? slice : [],
                table.Id, rowIds, key);
            rowIdsByTable[table.Id] = rowIds;

            // F334: a year document shows the whole year in every month, and each month is stopped by its own cells only. A copy of the
            // sheet keeps the values of all its columns itself: no other month finds them.
            var scope = await Validation.UnitLimitScope.ForAsync(ofYear, documentId, key, table, ct).ConfigureAwait(false);

            if (table.ValidationRules.Count > 0)
            {
                var ruleCells = resultsInRules.TryGetValue(instance.TableInstanceId, out var shown)
                    ? defaults.Complete(shown, table.Id, rowIds, key)
                    : cells;
                var tableMessages = await Validation.TableValidation
                    .RunAsync(validation, registries, snapshot, table, ruleCells, rowIds, headerValues, currentUser.Language, ct, scope)
                    .ConfigureAwait(false);
                blocking.AddRange(tableMessages.Where(m => m.Severity == ValidationSeverity.Error));
                warnings.AddRange(tableMessages.Where(m => m.Severity == ValidationSeverity.Warning));
            }

            blocking.AddRange(Validation.TableValidation.MissingRequiredColumnMessages(
                table, requiredColumns, cells, rowIds, currentUser.Language, (column, rowKey) => scope.Includes(snapshot, column, rowKey)));

            if (unitLimits.Applies(table))
            {
                blocking.AddRange(await unitLimits.FindAsync(
                        snapshot, table, cellsByInstance.GetValueOrDefault(instance.TableInstanceId) ?? [], rowIds, scope,
                        currentUser.Language, ct)
                    .ConfigureAwait(false));
            }
        }

        // ⛔ D-230: зв'язки Check аркуша. Block → Error блокує подання, Warn → Warning (з підтвердженням),
        // Info не впливає. Без активних Rollup/Check (`HasActiveRollupOrCheck`, з кешу метаданих) —
        // жодного додаткового запиту. Свіжі комірки: Rollup уже перераховано вище під тим самим блокуванням.
        if (snapshot.HasActiveRollupOrCheck)
        {
            // A comparison with a table of another sheet counts too, or two sheets that contradict each other are submitted without a word.
            // The other side is the original sheet, as in "Validate"; a copy is compared within itself, as "Validate" says nothing about copies.
            var compared = instances
                .Where(i => tables.ContainsKey(i.TableDefId) || (sheetCopyId is null && i.SheetCopyId is null)).ToList();
            var relationMessages = await Validation.RelationCheckRunner
                .RunAsync(versions, cellStore, rowStore, metadata, compared, key, currentUser.Language, ct, columnDefaults, ofYear,
                    shownResults, tables.Keys)
                .ConfigureAwait(false);

            relationMessages = Validation.OtherSheetNote.Add(relationMessages, snapshot, tables.Keys, currentUser.Language);
            blocking.AddRange(relationMessages.Where(m => m.Severity == ValidationSeverity.Error));
            warnings.AddRange(relationMessages.Where(m => m.Severity == ValidationSeverity.Warning));
        }

        // ✎ Rule (h), coordinator 08.11: Submit re-checks «the permit covers the months with entered data» for the rows
        // of this sheet and the document header — the same check and text as «Validate» (PermitCoverageIssues). The
        // permit-type test is in memory (IPermitRegistryIndex): a sheet without a permit column and a header without a
        // permit field add no round-trip (SubmitSheetQueryCountTests).
        if (permitTargets is not null && periods is not null)
        {
            var sheetInstances = instances.Where(i => tables.ContainsKey(i.TableDefId)).ToList();
            var permitMessages = await Validation.PermitCoverageIssues
                .RunAsync(permitTargets, registries, cellStore, rowStore, periods, headers, dataMonths,
                    snapshot, documentId, sheetInstances, key, currentUser.Language, ct, permitHistory, columnMapper, monthRouter: ofYear)
                .ConfigureAwait(false);

            // Only uncovered months with entered/imported data block; the partial-month note and the calculated-months
            // Warning (human 08.11, «Попередження») are for Issues — never a Submit block or a submit confirmation.
            blocking.AddRange(permitMessages.Where(m => m.Severity == ValidationSeverity.Error));
        }

        // ✎ C-1 (рішення PO 11.11 п. 5): помилка формули блокує подання так само, як PERMIT-SPLIT.
        // Таблиці — усього знімка: джерело «не оновлено» може лежати на іншому аркуші (цілі прогін уже звузив до аркуша).
        if (formulaErrorCells.Count > 0)
        {
            blocking.AddRange(Validation.FormulaErrorIssues.Messages(
                formulaErrorCells, snapshot.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id), currentUser.Language));
        }

        // ✎ D-577 (Q6; BUG-9 UX-огляду): обов'язкові входи методологій — по ВСІХ рядках аркуша, з введеним значенням чи
        // наперед заданих (Q4), а не лише по рядках, які правили (ворота PATCH). Блокує рівень Block — заведений методологом
        // і ВИВЕДЕНИЙ з полів, які читає скрипт (D-578; виняток методолога Optional/Warn знімає);
        // попередження входів — у «Перевірити» й переліку при відкритті, не діалог підтвердження подання. Без прив'язаних
        // методологій (той самий пакетний пошук прив'язок, що для свіжості вище) — жодного нового звернення.
        // ✎ Огляд M1/H4: план — ОДИН на аркуш (прив'язки одним зверненням, читання методологій спільні), зрізи таблиць поза
        // перевіркою вище — одним пакетом; повідомлень у тілі 422 — не більше MaxRequiredInputMessages (решта — лічильником).
        var requiredInputsTotal = 0;
        var requiredInputsListed = 0;
        if (requiredInputs is not null && boundMethodologyIds.Count > 0)
        {
            var sheetInstances = instances.Where(i => tables.ContainsKey(i.TableDefId)).ToList();
            var plans = await requiredInputs
                .PlanManyAsync(documentId, key.Value, templateVersionId, [.. sheetInstances.Select(i => (tables[i.TableDefId], i.SheetCopyId))], ct, snapshot)
                .ConfigureAwait(false);
            var planned = sheetInstances.Where(i => plans.ContainsKey((i.TableDefId, i.SheetCopyId))).ToList();
            var unread = planned.Select(i => i.TableInstanceId).Where(id => !cellsByInstance.ContainsKey(id)).ToList();
            IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> extraCells = unread.Count == 0
                ? new Dictionary<long, IReadOnlyList<CellRecord>>()
                : await cellStore.ReadSlicesAsync(unread, key, ct).ConfigureAwait(false);
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> extraRows = unread.Count == 0
                ? new Dictionary<long, IReadOnlyDictionary<string, long>>()
                : await rowStore.GetRowIdsBatchAsync(unread, key, ct).ConfigureAwait(false);

            foreach (var instance in planned)
            {
                var table = tables[instance.TableDefId];
                var id = instance.TableInstanceId;
                var rowIds = rowIdsByInstance.TryGetValue(id, out var known)
                    ? known
                    : extraRows.GetValueOrDefault(id) ?? new Dictionary<string, long>(StringComparer.Ordinal);
                var cells = cellsByInstance.TryGetValue(id, out var read) ? read : extraCells.GetValueOrDefault(id) ?? [];
                rowIdsByTable.TryAdd(table.Id, rowIds);
                var answers = (await Validation.UnitLimitScope.ForAsync(ofYear, documentId, key, table, ct).ConfigureAwait(false)).Answers(snapshot, table);
                var listed = Documents.RequiredInputs.RequiredInputsScanner.Scan(
                    plans[(table.Id, instance.SheetCopyId)], table, snapshot.ColumnsById, cells, rowIds, currentUser.Language,
                    Math.Max(0, MaxRequiredInputMessages - requiredInputsListed),
                    m => m.Severity == ValidationSeverity.Error && answers(m), out var total);
                blocking.AddRange(listed);
                requiredInputsListed += listed.Count;
                requiredInputsTotal += total;
            }
        }

        if (blocking.Count > 0)
        {
            // ⛔ Порядок у тілі 422 — ЯВНИЙ, як на екрані: таблиця аркуша →
            // рядок → колонка. Доти він ішов за порядком рядків із БД без
            // `ORDER BY` (словник рядків) і за `TableInstance.Id` (порядок
            // створення екземплярів, а не таблиць на аркуші) — тобто міг
            // змінитися від плану запиту на тих самих даних.
            blocking = OrderAsOnScreen(blocking, tables, rowIdsByTable);

            // ⛔ S6 (ФВ-6.6): подання рахує аркуш ЦІЛКОМ, але тіло відмови читає
            // той, хто подає, — і таблиці й колонки під його забороною в ньому
            // не називаються. Приховані помилки — одним знеособленим
            // зауваженням без числа й адреси (`HiddenValidationIssues`).
            var anyPeriod = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
            var readable = await Documents.MonthOwnerReadScope
                .InPeriodAsync(monthRouter, metadata, documentId, key, anyPeriod, ct).ConfigureAwait(false);
            var shown = Validation.HiddenValidationIssues.ForViewer(
                blocking, m => Validation.HiddenValidationIssues.CanSee(readable, m));
            var onlyHidden = shown.Count == 1 && Validation.HiddenValidationIssues.IsPlaceholder(shown[0]);

            // F82: the line about the numbers that are not named comes last, whatever the length of the list.
            List<Validation.ValidationMessage> moreUnitLimits =
                !onlyHidden && unitLimits.More(snapshot, currentUser.Language) is { } more
                    && Validation.HiddenValidationIssues.CanSee(readable, more)
                    ? [more]
                    : [];

            // ⚠ Число — лише разом із видимими: `messageCount` рахує рядки
            // переліку (знеособлене — один рядок), а коли видимих немає, число
            // не несе нічого, крім натяку на обсяг прихованого, — його немає.
            var details = new Dictionary<string, object?>
            {
                ["messageKey"] = onlyHidden
                    ? Validation.HiddenValidationIssues.MessageKey
                    : "err.ECR-SUB-4221.validationBlocked",
                ["messages"] = MessageDetails([.. shown.Take(MaxRequiredInputMessages), .. moreUnitLimits]),
            };
            if (!onlyHidden)
            {
                // ✎ Огляд H4: лічильник — усіх (і тих, що не потрапили в перелік через стелю); `truncated` — перелік обрізано.
                // What is not listed is counted over all columns, so a reader with a closed one is told only that there is more.
                var hiddenByCap = requiredInputsTotal - requiredInputsListed + unitLimits.Unlisted;
                var toldAll = !readable.HidesTableOrColumn();
                var count = shown.Count + (toldAll ? hiddenByCap : 0);
                details["messageCount"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (count > Math.Min(shown.Count, MaxRequiredInputMessages) || (!toldAll && hiddenByCap > 0))
                {
                    details["truncated"] = "true";
                }
            }

            throw new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                onlyHidden
                    ? "Подання неможливе: є зауваження поза вашою видимістю."
                    : $"Подання неможливе: блокувальних помилок валідації — {shown.Count}.",
                details);
        }

        // ⛔ ФВ-5.19: «Warning — з підтвердженням». Блокувальних помилок немає, але
        // є попередження, яких подавач ще не підтвердив, — відмова з їхнім
        // переліком (той самий код і форма тіла, що й `validationBlocked`;
        // клієнт розрізняє за `messageKey` і показує діалог підтвердження).
        //
        // ⚠ Лише ВИДИМІ подавачеві: приховане попередження (таблиця/колонка під
        // забороною читання) підтверджувати нема чого — він його не бачить, а
        // нічого не блокуючи, воно не має й тримати подання (`HiddenValidationIssues`).
        var shownWarnings = new List<Validation.ValidationMessage>();
        DocumentReadScope? warnScope = null;
        if (warnings.Count > 0)
        {
            warnScope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
            DocumentReadScope? warnReadable = null;
            shownWarnings = OrderAsOnScreen(
                Validation.HiddenValidationIssues.ForViewer(
                    warnings, m => Validation.HiddenValidationIssues.CanSee(warnReadable ??= warnScope.InPeriod(key), m)),
                tables, rowIdsByTable);
        }

        if (shownWarnings.Count > 0 && !acknowledgeWarnings)
        {
            // Q-17: a warning in a column whose owner month is closed to the submitter asks for the confirmation as before; its text and
            // place stand as one note without them.
            var listable = await Documents.MonthOwnerReadScope
                .InPeriodAsync(monthRouter, metadata, documentId, key, warnScope!, ct).ConfigureAwait(false);
            var listed = shownWarnings.FindAll(m => Validation.HiddenValidationIssues.CanSee(listable, m));
            if (listed.Count < shownWarnings.Count)
            {
                var catalog = uiStrings is null ? null : await uiStrings.GetAsync(currentUser.Language, ct).ConfigureAwait(false);
                listed.Add(Validation.HiddenValidationIssues.HiddenWarning(catalog));
            }

            throw new BusinessRuleException(
                ErrorCodes.SubmitBlocked,
                $"Подання потребує підтвердження: попереджень валідації — {listed.Count}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = WarningsNeedConfirmationMessageKey,
                    ["messages"] = MessageDetails(listed),
                    ["messageCount"] = listed.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⛔ `DAT-06`. Зріз подання і стан аркуша — ОДНИМ
        // комітом. Доти їх було кілька: `WorkflowStore.SaveSnapshotAsync` кличе
        // `SaveChangesAsync` сам (йому потрібен `IDENTITY` зрізу), і аж наприкінці
        // йшов `uow.SaveChangesAsync`. Збій між ними лишав у базі рівно той
        // стан, якого не має бути ніколи: зріз подання є, а аркуш не поданий —
        // або навпаки. Обидві половини — «доказ того, що пішло регуляторові»
        // (`ФВ-9.17`), і нарізно вони не доказ, а розбіжність.
        //
        // ⚠ `SaveSnapshotAsync` усередині транзакції лишається як був: його
        // `SaveChangesAsync` тепер лише матеріалізує `IDENTITY`, не комітячи.
        // `ExecuteInTransactionAsync` приєднується до зовнішньої транзакції
        // (`UnitOfWork.cs:174-178`), тож це обгортка, а не переробка.
        await uow.ExecuteInTransactionAsync(
            innerCt => SubmitCoreAsync(
                documentId, sheetDefId, periodKey, key, userId, profile, templateVersionId, instances, headerFieldCodes,
                shownWarnings, sheetCopyId, readAt, innerCt),
            ct).ConfigureAwait(false);

        // The number of the year is kept in the first month. The job of an edit of this month that failed or was lost leaves it old, and after
        // the submission nobody would edit the month again: so the submission itself asks for it.
        return sheetCopyId is null && jobs is not null
            ? await recalculation.FindOldYearNumbersAsync(documentId, sheetDefId, key, templateVersionId, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>Перелік повідомлень для тіла відмови.</summary>
    private static List<object> MessageDetails(IEnumerable<Validation.ValidationMessage> messages)
        => [.. messages.Select(m => (object)new
        {
            m.RuleCode,
            m.Message,
            m.RowKey,
            m.ColumnCode,
            MessageKey = Validation.HiddenValidationIssues.IsPlaceholder(m)
                ? Validation.HiddenValidationIssues.MessageKey
                : null,
        })];

    /// <summary>Зріз, стан аркуша й проведення в звітність — усе під транзакцією.</summary>
    private async Task SubmitCoreAsync(
        long documentId,
        int sheetDefId,
        int periodKey,
        PeriodKey key,
        int userId,
        AccessProfile profile,
        int templateVersionId,
        IReadOnlyList<TableInstanceRef> instances,
        IReadOnlyDictionary<int, string> headerFieldCodes,
        List<Validation.ValidationMessage> acknowledgedWarnings,
        long? sheetCopyId,
        DateTime readAt,
        CancellationToken ct)
    {
        var state = await workflow.GetOrCreateOfAsync(documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false);

        // ⚠ Іммутабельний зріз створюється ДО зміни стану: якщо зріз не
        // збережеться, аркуш не має стати поданим. Поданий аркуш без зрізу —
        // звіт, який неможливо ні звірити, ні перерахувати «як тоді».
        var payload = await SnapshotPayloadAsync(documentId, instances, key, headerFieldCodes, templateVersionId, ct).ConfigureAwait(false);
        var now = clock.UtcNow;

        // ⛔ `TemplateVersionId` — СПРАВЖНІЙ (директива №09 `W8` п.5).
        // Тут стояв нуль: зріз, створений заради того, щоб через рік можна
        // було сказати «за якою структурою це подавали», не ніс структури
        // взагалі. Нуль при цьому не помітний нізвідки — він виглядає як
        // значення.
        //
        // ⚠ `MethodologyVersionsJson`, `NumericMode` і `CalendarMode`
        // лишаються незаповненими СВІДОМО (`Q-155`, RESOLVED): чинні версії
        // методологій і чинні режими цього документа сюди не проведені —
        // `SubmitSheetHandler` не має порту, який би це дав. Раніше тут
        // писалися підставні `NumericMode.Legacy`/`CalendarMode.Actual`
        // «щоб не порожньо» — саме та помилка, яку зробив `TemplateVersionId:
        // 0` у `W8` до того, як її помітили: підставне значення виглядає як
        // зафіксований вибір, а не як «невідомо». `null` тут видно й
        // перевіряється, тому обидва поля тепер `byte?` аж до домену й
        // стовпця (`SubmissionSnapshot.NumericMode`/`CalendarMode`,
        // `calc.SubmissionSnapshot`).
        await workflow.SaveSnapshotAsync(
            new SubmissionSnapshotRecord(
                documentId, sheetDefId, periodKey,
                templateVersionId,
                MethodologyVersionsJson: null,
                NumericMode: null,
                CalendarMode: null,
                PayloadJson: payload,
                ContentHash: Hash(payload),
                SubmittedAt: now,
                SubmittedByUserId: userId,
                SheetCopyId: sheetCopyId,
                ReadAt: readAt),
            ct).ConfigureAwait(false);

        // ⛔ Подання СТАВИТЬ аркуш на перший крок маршруту (`ФВ-5.17`).
        // Без цього багатоетапність існувала б лише в таблиці: маршрут
        // завели б, а документ ішов би повз нього.
        //
        // ⚠ Маршруту немає — крок `null`, і поведінка та сама, що була.
        var step = await access
            .CurrentApprovalStepOfAsync(documentId, sheetDefId, key, sheetCopyId, ct)
            .ConfigureAwait(false);

        var inPlaceOf = await access.OwnerInWhosePlaceAsync(
            profile, documentId,
            async own => (await access.CanSubmitOfAsync(own, documentId, sheetDefId, key, sheetCopyId, ct).ConfigureAwait(false)).IsAllowed)
            .ConfigureAwait(false);

        var fromStatus = state.Status;
        state.Submit(userId, now, step?.StepId);

        // `BE-11`: перехід лягає в журнал тим самим комітом, що й стан.
        await workflow.AddEventAsync(
            ApprovalEvent.For(state, fromStatus, ApprovalAction.Submit, userId, now).InPlaceOf(inPlaceOf), ct).ConfigureAwait(false);

        // ⛔ Подання СПОВІЩЕННЯ НЕ ПОРОДЖУЄ (`D-119`). Тут раніше стояла
        // постановка події в чергу — прибрано за рішенням замовника: лист про
        // кожне подання це шум, а шум вимикають разом із корисними листами.
        //
        // ✎ D-451 (рішення людини 24.10): лист «Аркуш подано» повернуто — але
        // ВИМКНЕНИЙ за замовчуванням (вмикає правило матриці SheetSubmitted →
        // канал пошти) і поза цією транзакцією: його ставить `HandleAsync` після
        // коміту (`SheetWorkflowNotifier`). Тут, під винятковим блокуванням
        // аркуша, — як і доти, нічого.

        // ✎ P-1124-3 (D-609): замороження зрізу звітності при поданні прибрано разом зі зрізами
        // (звітність — SSRS над сирим шаром). Перехід скидається в БД тут, у тій самій транзакції:
        // конфлікт `RowVersion` стану ловить `UnitOfWork` (409).
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        // ФВ-5.19: подавач підтвердив попередження — слід у журналі, тією самою
        // транзакцією, що й зріз (результатна подія, C4): відкат подання не
        // лишає підтвердження, якого не було.
        if (acknowledgedWarnings.Count > 0)
        {
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now,
                    WarningsAcknowledgedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        documentId,
                        sheetDefId,
                        periodKey,
                        warningCount = acknowledgedWarnings.Count,
                        warnings = acknowledgedWarnings
                            .Select(m => new { m.RuleCode, m.RowKey, m.ColumnCode })
                            .ToList(),
                    }),
                    userId,
                    currentUser.CorrelationId),
                ct).ConfigureAwait(false);
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Блокувальні повідомлення в детермінованому порядку: таблиця аркуша
    /// (<c>TableDef.Ordinal</c>, далі <c>Id</c>) → рядок → колонка
    /// (<c>ColumnDef.Ordinal</c>) → код правила.
    /// </summary>
    /// <remarks>
    /// ⚠ Повідомлення без рядка (правила рівня таблиці й документа) — після
    /// рядкових своєї таблиці; без колонки — після колонкових свого рядка.
    /// Сортування стабільне (<c>OrderBy</c>), тож рівні ключі зберігають
    /// порядок, у якому їх видав двигун правил.
    /// </remarks>
    private static List<Validation.ValidationMessage> OrderAsOnScreen(
        List<Validation.ValidationMessage> messages,
        Dictionary<int, Domain.Entities.Configuration.TableDef> tables,
        Dictionary<int, IReadOnlyDictionary<string, long>> rowIdsByTable)
    {
        int TablePosition(Validation.ValidationMessage m)
            => tables.TryGetValue(m.TableDefId, out var table) ? table.Ordinal : int.MaxValue;

        // ⚠ НАБЛИЖЕННЯ: ключ рядка — `TableRow.Id`, тобто порядок СТВОРЕННЯ
        // рядків. Він розходиться з порядком на екрані (`TableRow.Ordinal`)
        // після вставки рядка посередині чи перестановки; пакетного `Ordinal`
        // у `IRowStore` немає ([debt]).
        long RowPosition(Validation.ValidationMessage m)
            => m.RowKey is { } rowKey
               && rowIdsByTable.TryGetValue(m.TableDefId, out var rowIds)
               && rowIds.TryGetValue(rowKey, out var rowId)
                ? rowId
                : long.MaxValue;

        int ColumnPosition(Validation.ValidationMessage m)
            => m.ColumnCode is { } code
               && tables.TryGetValue(m.TableDefId, out var table)
               && table.Columns.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.Ordinal)) is { } column
                ? column.Ordinal
                : int.MaxValue;

        return
        [
            .. messages
                .OrderBy(TablePosition)
                .ThenBy(m => m.TableDefId)
                .ThenBy(RowPosition)
                .ThenBy(m => m.RowKey is null ? 1 : 0)
                .ThenBy(m => m.RowKey, StringComparer.Ordinal)
                .ThenBy(ColumnPosition)
                .ThenBy(m => m.RuleCode, StringComparer.Ordinal),
        ];
    }

    /// <summary>Версія шаблону, за якою живе документ.</summary>
    /// <remarks>
    /// ⚠ Спершу з уже прочитаних екземплярів таблиць — там вона є
    /// (<see cref="TableInstanceRef.TemplateVersionId"/>), і зайвий запит
    /// нічого не додасть. Запит іде лише тоді, коли екземплярів немає взагалі:
    /// документ за цей період ще не відкривали, а зріз подання однаково має
    /// назвати структуру.
    /// </remarks>
    private async Task<int> TemplateVersionOfAsync(
        long documentId, IReadOnlyList<TableInstanceRef> instances, int periodKey, CancellationToken ct)
        => instances.Count > 0
            ? instances[0].TemplateVersionId
            : await Documents.DocumentPeriodVersion.GetAsync(documents, documentId, periodKey, ct).ConfigureAwait(false);

    /// <summary>Зліпок значень аркуша (і шапки документа) у стабільному порядку.</summary>
    /// <remarks>
    /// Порядок фіксований навмисно: контрольна сума має залежати від ДАНИХ, а
    /// не від того, як їх повернула база цього разу.
    ///
    /// ⛔ Читаються ЕКЗЕМПЛЯРИ ТАБЛИЦЬ, а не «зріз документа». Тут стояло
    /// <c>cellStore.ReadSliceAsync(documentId)</c> — при тому, що перший
    /// аргумент цього порту зветься <c>tableInstanceId</c>. Обидва
    /// <c>long</c>, тож компілятор мовчав, а зріз подання набирався з
    /// екземпляра таблиці, чий ідентифікатор ВИПАДКОВО збігся з номером
    /// документа: майже завжди — з порожнечі, іноді — з чужих даних. Той
    /// самий клас помилки, що вже коштував перевірки осиротілих рядків
    /// (<c>IRowStore.GetOrphanedRowIdsAsync</c>).
    ///
    /// ⛔ Значення шапки (ФВ-9.4) копіюються в payload, а не лишаються
    /// посиланням: за аналізом старої системи-джерела (Excel/VBA, вкладка
    /// "Contract") подання ЗАВЖДИ вбудовує поточну шапку в збережений запис —
    /// знімок на момент подання, потрібний для історичної точності (якщо
    /// шапку пізніше змінять, уже подані звіти мають зберігати те, що було
    /// правдою тоді). Поле без запису в <c>IDocumentHeaderStore.GetValuesAsync</c>
    /// (шапки ніхто не торкався) у payload не потрапляє — той самий підхід,
    /// що вже застосований до клітинок (R-B4: відсутність запису ≠ явна
    /// порожнеча, але сюди різниця не проведена, бо шапка й так необов'язкова
    /// в переважній більшості шаблонів).
    /// </remarks>
    private Task<string> SnapshotPayloadAsync(
        long documentId,
        IReadOnlyList<TableInstanceRef> instances,
        PeriodKey periodKey,
        IReadOnlyDictionary<int, string> headerFieldCodes,
        int templateVersionId,
        CancellationToken ct)
        // ⛔ P3 (перф-аудит): ОДИН пакетний запит на всі екземпляри замість
        // запиту на кожен — під винятковим блокуванням аркуша це ~90
        // послідовних походів у базу на типовому документі. Храповик —
        // `SubmitSheetQueryCountTests`. ✎ D-442: побудова спільна із зрізом
        // затвердження після правки погоджувача (`SubmissionPayloadSource`).
        => SubmissionPayloadSource.ReadAsync(
            cellStore, headers, documentId, instances, periodKey, headerFieldCodes, templateVersionId, ct);

    private static string Hash(string payload) => SubmissionPayloadSource.Hash(payload);
}

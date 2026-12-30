// src/Ecr.Application/Calculations/CalculationTrigger.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>
/// Ставить автоматичний перерахунок документа за період (HSE301 §4.5, V-5 → <c>D-174</c>).
/// </summary>
/// <remarks>
/// ⛔ Без прапорця: нові дані без перерахунку однаково блокують подання
/// (<c>SubmitSheetHandler</c>), тобто прапорець лише відкладав би ту саму дію.
/// Кнопка «Перерахувати» лишається для «застаріло» з інших причин.
/// <para>
/// ⚠ Дедуплікація — НЕ тут. Задача ставиться маркером <see cref="IRecalculationJob"/> зі
/// сталою ціллю на пару «документ × період» (<see cref="AutoTargetOf"/>, <see cref="DependentsTargetOf"/>),
/// і черга сама лишає одну живу задачу на ціль. Друга, власна дедуплікація тут розійшлася б
/// із чергою на першій же зміні її ключа (узгоджено з «Аналізом», власницею черги).
/// ✎ B83: ціль автоперерахунку більше НЕ спільна з кнопкою (<see cref="RecalculateDocumentHandler.TargetOf"/>) —
/// інакше злиття губило б позначку поданих; два прогони серіалізує лок документа.
/// </para>
/// <para>
/// ⚠ Постановка — ОДНИМ викликом у <see cref="EnqueueSubmittedAsync"/>, і це
/// <c>EnqueueCoalescedAsync</c> (без витіснення), а не <c>EnqueueExclusiveAsync</c>:
/// автоперерахунок іде сплесками (три записи в один документ — три виклики), і
/// витіснення переривало б виконуваний перерахунок «гарячого» документа знову й
/// знову. Злиття ставить нову задачу ПІСЛЯ виконуваної (черга в базі) або
/// повертає наявну (Quartz). Лок документа (<c>ecr:recalc:doc:{id}</c>) бере сама
/// задача <see cref="IRecalculationJob"/> — тригер його не чіпає.
/// </para>
/// <para>
/// ⛔ B97 (F13 batch-5): сховища складу документа й копій аркушів — ОБОВ'ЯЗКОВІ. Доти вони були необов'язкові, і
/// без реєстрації склад документа «невідомий»: повністю затверджений документ із копіями аркушів ставився в чергу й
/// відмовлявся вже в задачі. Обов'язковий параметр ламає збірку чи резолюцію контейнера, а не мовчить.
/// </para>
/// </remarks>
public sealed class CalculationTrigger(
    IBackgroundJobScheduler jobs,
    IPeriodStore periods,
    IWorkflowStore workflow,
    IDocumentStore documents,
    IDocumentSheetCopyStore sheetCopies,

    // A first month with every sheet approved still calculates the rows of the open months it keeps; `null` - test factories without year tables.
    IRowMonthAnchors? rowMonths = null) : ICalculationTrigger
{
    /// <inheritdoc />
    public bool EnlistsInCallerTransaction => jobs.EnlistsInCallerTransaction;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ B83 (слово людини 07.11: «тільки погоджені не мають перераховуватися»): автоперерахунок після збору PI і
    /// синхронізації подій — те саме правило, що в залежних (B63): пропускається лише ЗАТВЕРДЖЕНИЙ аркуш, чернетка
    /// поруч із поданим перераховується, поданий — із журналом і позначкою «перераховано після подання»
    /// (<c>RecalculateSubmitted</c>). Доти один поданий чи затверджений аркуш знімав із перерахунку ВЕСЬ документ.
    /// <para>
    /// ⚠ Нічний розклад сюди НЕ ходить (дочірні задачі <c>RecalculationJob.FanOutAsync</c>, ціль <c>TargetOf</c>,
    /// без позначки) і поданих не чіпає: інакше кожна ніч позначала б усі подані аркуші, і позначка нічого б не значила.
    /// </para>
    /// <para>
    /// ⚠ Ціль — своя (<see cref="AutoTargetOf"/>), а не <c>TargetOf</c>: черга зливає постановку з тією, що чекає, і
    /// позначка поданих загубилась би в нічній дочірній задачі чи правці шапки з тією самою ціллю (урок B63). Два
    /// прогони одного документа однаково не йдуть разом — лок документа бере сама задача.
    /// </para>
    /// </remarks>
    public async Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        if (!await WritableAsync(documentId, periodKey, ct).ConfigureAwait(false))
        {
            return null;
        }

        return await EnqueueSubmittedAsync(AutoTargetOf(documentId, periodKey), documentId, periodKey, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Те саме правило, що <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/> (<see cref="WritableAsync"/> над
    /// тими самими даними, B79/B83: пропускається лише документ, де затверджено КОЖЕН аркуш складу), і та сама постановка
    /// (ціль <see cref="AutoTargetOf"/>, payload <see cref="EnqueueSubmittedAsync"/>). Різниця — лише читання: стан періоду
    /// й аркуші — одним зверненням на ПЕРІОД пакета, архів, склад і копії — одним на пакет; вікно проєкту сховище пам'ятає
    /// з рядка стану. Наступне читання — лише для пар, що пройшли попереднє (як поштучно: закритий період далі не читається).
    /// Сторож рівності зі старим поштучним шляхом — <c>CalculationTriggerBatchTests</c>.
    /// </remarks>
    public Task<IReadOnlyDictionary<CalculationTarget, string>> RequestManyAsync(
        IReadOnlyCollection<CalculationTarget> targets, CascadeOrigins origins, CancellationToken ct)
        => RequestManyAsync(targets, [], origins, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<CalculationTarget, string>> RequestManyAsync(
        IReadOnlyCollection<CalculationTarget> targets, IReadOnlyCollection<int> sourceMonths, CascadeOrigins origins, CancellationToken ct)
    {
        var months = CarriedMonths(sourceMonths);
        var queued = new Dictionary<CalculationTarget, string>();
        var pending = await FilterRecalculableAsync(targets, ct).ConfigureAwait(false);

        // ✎ Черга в базі — одним зверненням на пакет (ті самі ціль і payload); Quartz і фейки — поштучно, як доти.
        if (jobs.EnqueuesInBatch && pending.Count > 0)
        {
            var jobIds = await jobs.EnqueueCoalescedManyAsync<IRecalculationJob>(
                    [.. pending.Select(t => (AutoTargetOf(t.DocumentId, t.PeriodKey), SubmittedPayload(t.DocumentId, t.PeriodKey, sourceMonths: months, origins: origins)))],
                    ct, createdByUserId: null)
                .ConfigureAwait(false);
            for (var i = 0; i < pending.Count; i++)
            {
                queued[pending[i]] = jobIds[i];
            }

            return queued;
        }

        foreach (var target in pending)
        {
            queued[target] = await EnqueueSubmittedAsync(
                    AutoTargetOf(target.DocumentId, target.PeriodKey), target.DocumentId, target.PeriodKey, ct, sourceMonths: months, origins: origins)
                .ConfigureAwait(false);
        }

        return queued;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculationTarget>> FilterRecalculableAsync(
        IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var distinct = targets.Distinct().ToList();

        var states = new Dictionary<CalculationTarget, PeriodState?>();
        foreach (var byPeriod in distinct.GroupBy(t => t.PeriodKey))
        {
            var found = await periods
                .FindPeriodStatesOfDocumentsAsync([.. byPeriod.Select(t => t.DocumentId).Distinct()], byPeriod.Key.Value, ct)
                .ConfigureAwait(false);
            foreach (var target in byPeriod)
            {
                states[target] = found.GetValueOrDefault(target.DocumentId);
            }
        }

        var windows = new Dictionary<long, RecalculationWindowState>();
        var open = new List<CalculationTarget>();
        foreach (var target in distinct)
        {
            if (states[target] is not { } state || state == PeriodState.Scheduled)
            {
                continue;
            }

            if (!windows.TryGetValue(target.DocumentId, out var window))
            {
                window = windows[target.DocumentId] = await periods
                    .FindRecalculationWindowAsync(target.DocumentId, ct).ConfigureAwait(false);
            }

            if (RecalculationWritePolicy.Check(window, state, hasSubmittedSheets: false) == RecalculationWriteDenial.None)
            {
                open.Add(target);
            }
        }

        if (open.Count > 0)
        {
            var archived = await periods
                .DocumentsWithArchivedProjectAsync([.. open.Select(t => t.DocumentId).Distinct()], ct).ConfigureAwait(false);
            open.RemoveAll(t => archived.Contains(t.DocumentId));
        }

        if (open.Count == 0)
        {
            return [];
        }

        var documentIds = open.Select(t => t.DocumentId).Distinct().ToList();
        var included = await documents.GetIncludedSheetIdsOfDocumentsAsync(documentIds, ct).ConfigureAwait(false);
        var composed = documentIds.Where(id => included.GetValueOrDefault(id) is { Count: > 0 }).ToList();
        IReadOnlyDictionary<long, IReadOnlyList<SheetCopyGroupInfo>> copies = composed.Count == 0
            ? new Dictionary<long, IReadOnlyList<SheetCopyGroupInfo>>()
            : await sheetCopies.ListGroupsOfDocumentsAsync(composed, ct).ConfigureAwait(false);

        var sheets = new Dictionary<CalculationTarget, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>();
        foreach (var byPeriod in open.GroupBy(t => t.PeriodKey))
        {
            var found = await workflow
                .GetSheetsOfDocumentsAsync([.. byPeriod.Select(t => t.DocumentId).Distinct()], byPeriod.Key, ct)
                .ConfigureAwait(false);
            foreach (var target in byPeriod)
            {
                sheets[target] = found.GetValueOrDefault(target.DocumentId) ?? [];
            }
        }

        var pending = new List<CalculationTarget>();
        var approved = new List<CalculationTarget>();
        foreach (var target in open)
        {
            var composition = included.GetValueOrDefault(target.DocumentId) ?? [];
            IReadOnlyDictionary<int, IReadOnlyList<SheetCopyOrdinal>> copiesBySheet = composition.Count == 0
                ? NoCopies
                : (copies.GetValueOrDefault(target.DocumentId) ?? []).ToDictionary(g => g.SheetDefId, g => g.Copies);
            if (!AllApproved(sheets[target], composition, copiesBySheet))
            {
                pending.Add(target);
            }
            else
            {
                approved.Add(target);
            }
        }

        if (approved.Count > 0 && rowMonths is not null)
        {
            pending.AddRange(await rowMonths.WithOpenRowsAsync(approved, sheetDefId: null, ct).ConfigureAwait(false));
        }

        return pending;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Без шторму (D-577): відкладення <see cref="EditDebounce"/> від ПЕРШОЇ правки (злиття лишає раніший момент
    /// доступності — вікно не подовжується), ціль <see cref="AutoTargetOf"/> спільна зі збором PI і власним перерахунком
    /// документа-джерела (B179 L2b): масова вставка чи імпорт — одна задача на документ і період; правки під час прогону —
    /// ще ОДНА задача позаду нього. Задача системна (без автора) — під стелею важких перерахунків як «стеля − 1» і в черзі
    /// людей не обганяє ручне «Перерахувати» (D-564c). Закритий, не відкритий, архівований, затверджений — не ставиться
    /// (<see cref="WritableAsync"/>), подані перераховуються з позначкою (B83). Quartz (live) — те саме вікно в пам'яті (<c>QuartzJobScheduler.EnqueueCoalescedDelayedAsync</c>) і злиття на ціль.
    /// </remarks>
    public Task<string?> RequestAfterEditAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        => RequestAfterEditAsync(documentId, periodKey, approverSheetDefIds: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ Огляд H2 (b): payload несе <c>SkipIfFresh</c> — задача нічого не рахує, якщо актуальний прогін уже новіший за останню
    /// зміну входів (людина встигла натиснути «Перерахувати», або злитий прогін це покрив). ✎ M5 (рішення людини, D-442):
    /// аркуші, які правив погоджувач поточного кроку (<paramref name="approverSheetDefIds"/>), — без позначки «перераховано після
    /// подання» (<c>ApproverSheets</c>).
    /// </remarks>
    public Task<string?> RequestAfterEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => EnqueueAfterEditAsync(documentId, periodKey, approverSheetDefIds, adminClosed: false, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ P-1201-LIMITS: та сама ціль, вікно й злиття; різниця — закритий стан не відмовляє, а payload називає саме цей період
    /// (<c>AdminClosedPeriods</c>, AC-45). Хто обійшов закриття — подія <c>AdminBypass</c> самої правки; задача системна.
    /// </remarks>
    public Task<string?> RequestAfterClosedEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => EnqueueAfterEditAsync(documentId, periodKey, approverSheetDefIds, adminClosed: true, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (AC-0/AC-3): правку закомічено ⇒ перерахунок дозволено. ✎ recalc-window (рішення людини
    /// 12.12): рішення — <see cref="RecalculationWritePolicy.Check"/> над вікном проєкту й ефективним станом періоду. Місяць
    /// у вікні (відкритий, перевідкритий чи закритий для вводу) — звичайна постановка правки (увесь документ за період).
    /// Закритий ПОЗА вікном — правку в ньому дозволено (вона закомічена), тож перераховуються лише аркуші правки: по задачі на аркуш
    /// (<see cref="AutoSheetTargetOf"/> — злиття двох аркушів в одну задачу загубило б другий аркуш), payload із
    /// <c>SheetDefId</c> і <c>AdminClosedPeriods</c> = цей період. Аркуші невідомі — увесь документ за період (як обхід AC-45 доти).
    /// </remarks>
    public async Task<string?> RequestAfterEditInPeriodAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? editedSheetDefIds,
        IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
    {
        // ⚠ Стан — першим: вікно після нього читається з пам'яті сховища (той самий рядок), без нового запиту.
        var state = await periods.FindPeriodStateAsync(documentId, periodKey.Value, ct).ConfigureAwait(false);
        var window = await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
        if (state is not { } known
            || RecalculationWritePolicy.Check(window, known, hasSubmittedSheets: false) == RecalculationWriteDenial.None)
        {
            return await EnqueueAfterEditAsync(documentId, periodKey, approverSheetDefIds, adminClosed: false, ct).ConfigureAwait(false);
        }

        if (editedSheetDefIds is not { Count: > 0 })
        {
            return await EnqueueAfterEditAsync(documentId, periodKey, approverSheetDefIds, adminClosed: true, ct).ConfigureAwait(false);
        }

        string? last = null;
        foreach (var sheetDefId in editedSheetDefIds.Distinct().Order())
        {
            last = await EnqueueAfterEditAsync(documentId, periodKey, approverSheetDefIds, adminClosed: true, ct, sheetDefId)
                       .ConfigureAwait(false)
                   ?? last;
        }

        return last;
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE: ціль автоперерахунку ОДНОГО аркуша закритого періоду після дозволеної правки — своя на аркуш
    /// (вид <c>auto</c> у чипі: ключ містить <c>-auto</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <returns><c>doc{id}-p{період}-auto-s{аркуш}</c>.</returns>
    public static string AutoSheetTargetOf(long documentId, PeriodKey periodKey, int sheetDefId)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{AutoTargetOf(documentId, periodKey)}-s{sheetDefId}");

    private async Task<string?> EnqueueAfterEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? approverSheetDefIds, bool adminClosed, CancellationToken ct,
        int? sheetDefId = null)
    {
        if (!await WritableAsync(documentId, periodKey, ct, adminClosed: adminClosed).ConfigureAwait(false))
        {
            return null;
        }

        int[]? approver = approverSheetDefIds is { Count: > 0 } ? [.. approverSheetDefIds.Distinct().Order()] : null;
        var payload = new
        {
            DocumentId = documentId,
            PeriodKey = periodKey.Value,
            TriggeredByUserId = (int?)null,
            SheetDefId = sheetDefId,
            RecalculateSubmitted = true,

            // ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-2): задача АРКУША закритого місяця — без «пропустити, якщо свіжо». Свіжість
            // міряється від старту актуального прогону документа, а прогін аркуша A (переносить решту) стає актуальним ПІСЛЯ
            // правки аркуша B — задача B вийшла б «свіжо» й B не перерахувала. Повторні правки аркуша зливає вікно EditDebounce.
            SkipIfFresh = sheetDefId is null,
            ApproverSheets = approver,
            AdminClosedPeriods = adminClosed ? new[] { periodKey.Value } : null,

            // integ-recalc-queue: a cascade this run causes comes from a person's edit.
            PersonEdit = true,
        };

        return await jobs
            .EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                sheetDefId is { } sheet ? AutoSheetTargetOf(documentId, periodKey, sheet) : AutoTargetOf(documentId, periodKey),
                payload, EditDebounce, ct, createdByUserId: null)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ D-577 (Q2): вікно злиття правок людини перед автоперерахунком методологій (черга рахує від першої правки сплеску,
    /// тож старт — щонайбільше через це вікно після першої правки).
    /// </summary>
    /// <remarks>
    /// ⛔ integ-issues-stale-header-2 (тестер b48/b50/b57c, маршрут <c>issues-fresh</c>): доти 20 с. Людина заповнювала
    /// комірку, на яку вказувала проблема, і ~22 с бачила стару проблему (формули правки + 20 с вікна + прогін + опитування
    /// чипа) — клієнт оновлювався за ≤ 1 с після кінця прогону, але прогону ще не було. Нова проблема так само з'являлась
    /// лише через ~21 с. 3 с зливають серію правок, набраних підряд (масова вставка й імпорт — і так одна постановка), а
    /// шторму не дає й без довгого вікна: на ціль живе одна задача, правки під час прогону — ще ОДНА позаду (злиття черги).
    /// ✎ fx-calc-issues-ui-1213 (b67: поява проблеми 7,5 с, ціль ≤ 5 с; рішення людини 13.12): 3 с → 1,5 с разом із щосекундним
    /// опитуванням чипа; злиття серії правок не залежить від довжини вікна (сплеск ставиться одним викликом за мілісекунди).
    /// Сторож — <c>CalculationTriggerTests.Вікно_злиття_лишає_проблемі_зникнути_в_межах_бюджету_тестера</c>.
    /// </remarks>
    public static readonly TimeSpan EditDebounce = TimeSpan.FromSeconds(1.5);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ PERF-06b (<c>D-572</c>): місяці — у payload (<c>SourceMonths</c>) лише коли черга зливає постановки об'єднанням
    /// (<c>DbJobQueue.MergePressFieldsSql</c>: обидві з місяцями — об'єднання, хоч одна без — без місяців, тобто увесь рік). Quartz
    /// лишає payload першої постановки — місяці другої правки загубилися б, тож там без них (увесь рік, як доти).
    /// </remarks>
    public async Task<string?> RequestAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> sourceMonths, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sourceMonths);
        return await RequestSourceAsync(documentId, periodKey, sourceMonths, personEdit: false, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string?> RequestAfterPersonEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? sourceMonths, CancellationToken ct)
        => RequestSourceAsync(documentId, periodKey, sourceMonths ?? [], personEdit: true, ct);

    private async Task<string?> RequestSourceAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int> sourceMonths, bool personEdit, CancellationToken ct)
    {
        if (!await WritableAsync(documentId, periodKey, ct).ConfigureAwait(false))
        {
            return null;
        }

        return await EnqueueSubmittedAsync(
                AutoTargetOf(documentId, periodKey), documentId, periodKey, ct, sourceMonths: CarriedMonths(sourceMonths),
                origins: personEdit ? CascadeOrigins.PersonEdit : CascadeOrigins.System)
            .ConfigureAwait(false);
    }

    /// <summary>The months as the payload has them; <c>null</c> - not known, or the queue does not carry them: the whole year.</summary>
    private int[]? CarriedMonths(IReadOnlyCollection<int> sourceMonths)
        // ✎ PERF-06b (D-572, live Quartz): і Quartz зливає місяці об'єднанням (QuartzSourceMonths) — не лише черга в базі.
        => jobs.MergesSourceMonths && sourceMonths.Count > 0 ? [.. sourceMonths.Distinct().Order()] : null;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ B63 (слово людини 07.11: «тільки погоджені не мають перераховуватися»): залежні від довідника чи
    /// документа-джерела (RT-25, HSE400 3b, FLERT F6) перераховуються ПО АРКУШУ — пропускається лише затверджений;
    /// чернетка, повернутий і поданий перераховуються, поданий — із записом журналу й позначкою
    /// «перераховано після подання» (той самий механізм, що в ручного перерахунку: <c>RecalculationJob</c>
    /// з <c>RecalculateSubmitted</c>). Доти один поданий чи затверджений аркуш знімав із перерахунку ВЕСЬ документ.
    /// <para>
    /// ⚠ «Рахувати нічого» — затверджено КОЖЕН аркуш складу (оригінал і кожна копія, RS), те саме правило, що в
    /// <c>RecalculateDocumentHandler</c>; інакше задача відмовила б 4221 і лишила проваленого перерахунку в журналі.
    /// Склад невідомий — «нічого», лише коли всі наявні стани аркушів затверджені.
    /// </para>
    /// <para>
    /// ⚠ Ціль — своя (<see cref="DependentsTargetOf"/>), а не <c>TargetOf</c>: черга зливає постановку з тією, що
    /// чекає, і payload залежних без позначки поданих загубився б в автоперерахунку збору. Два прогони одного
    /// документа однаково не йдуть разом — лок документа бере сама задача.
    /// </para>
    /// </remarks>
    public Task<string?> RequestDependentsAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        => RequestDependentsAsync(documentId, periodKey, sourceHop: 0, ct);

    /// <inheritdoc />
    /// <remarks>
    /// B179 L2: ланка їде в payload (<c>SourceHop</c>); перерахунок споживача передає її хуку завершення. Ціль та сама
    /// (<see cref="DependentsTargetOf"/>).
    /// <para>
    /// ⚠ Злиття в задачу, що ЧЕКАЄ, лишає payload (і ланку) ПЕРШОЇ постановки: черга в базі не переписує payload задачі без
    /// масиву злиття (<c>DbJobQueue.EnqueueSql</c>, лише <c>AvailableAt</c>). Так само покриття задачею «з затвердженими»
    /// лишає ЇЇ ланку. Ланка важить лише для стелі ланцюжка (<c>RegistryImpactRecalculationRequest.MaxHops</c>).
    /// </para>
    /// </remarks>
    public Task<string?> RequestDependentsAsync(long documentId, PeriodKey periodKey, int sourceHop, CancellationToken ct)
        => RequestDependentsAsync(documentId, periodKey, sourceHop, approvedOverride: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ B80 N5 (D-554): з перекриттям адміністратора — «рахувати нічого, бо всі аркуші затверджені» НЕ відмовляє
    /// (затверджені якраз і перераховуються); стан періоду й архів перевіряються як завжди. Ціль черги — своя
    /// (<see cref="DependentsApprovedTargetOf"/>): задача з перекриттям не зливається з задачею без нього і навпаки.
    /// </remarks>
    public Task<string?> RequestDependentsAsync(
        long documentId, PeriodKey periodKey, int sourceHop, ApprovedRecalculationOverride? approvedOverride, CancellationToken ct)
        => RequestDependentsCoreAsync(documentId, periodKey, sourceHop, approvedOverride, document: null, ct);

    /// <summary>
    /// Тіло <see cref="RequestDependentsAsync(long, PeriodKey, int, ApprovedRecalculationOverride?, CancellationToken)"/>; ✎ PERF-06b
    /// (<c>D-572</c>): <paramref name="document"/> — пакетні читання документа на кілька періодів (каскад на черзі без об'єднання).
    /// </summary>
    private async Task<string?> RequestDependentsCoreAsync(
        long documentId, PeriodKey periodKey, int sourceHop, ApprovedRecalculationOverride? approvedOverride,
        DocumentWritability? document, CancellationToken ct)
    {
        if (!await WritableAsync(documentId, periodKey, ct, ignoreAllApproved: approvedOverride is not null, document: document).ConfigureAwait(false))
        {
            return null;
        }

        // ✎ Перф-аудит 20.11: «залежні з затвердженими» (`-dependents-approved`) — НАДМНОЖИНА «залежних» (`-dependents`) для
        // того самого документа й періоду: ті самі подані й чернетки (`RecalculateSubmitted`), плюс затверджені, які звичайна
        // задача пропускає. Дві цілі не зливаються (payload одного не годиться іншому), а лок документа лише СЕРІАЛІЗУЄ
        // прогони — обидва виконувались би повністю (на Land ≈ 12 хв кожен). Тому: звичайну, що чекає, скасовує постановка з
        // перекриттям; звичайна, що приходить, коли така вже чекає, не ставиться — вона виконає ту саму роботу з надлишком.
        // ⚠ Лише для задачі, що ЧЕКАЄ: виконувана могла прочитати входи до цієї зміни, тож її не скасовуємо й не покладаємось.
        // ⛔ Пошук без локу: у НЕЗАКОМІЧЕНІЙ транзакції викликача планувальник у базі покриття не дає (`FindQueuedAsync`
        // → null), бо знайдена задача могла б стартувати й прочитати входи до коміту зміни. Нині викликач (задача
        // RegistryImpactRecalculationJob) транзакції не відкриває — це запобіжник на майбутнє, а не робочий шлях.
        // ✎ Задача з перекриттям, що вже СТАРТУВАЛА (лок документа взято), сама скасовує звичайну, яка встигла стати в
        // чергу, поки вона чекала лок (`RecalculationJob`): входи вона читає вже після того.
        var approvedTarget = DependentsApprovedTargetOf(documentId, periodKey);
        if (approvedOverride is null
            && (document?.Covered is { } covered
                ? covered.GetValueOrDefault(approvedTarget)
                : await jobs.FindQueuedAsync<IRecalculationJob>(approvedTarget, ct).ConfigureAwait(false))
                is { Length: > 0 } coveringJobId)
        {
            return coveringJobId;
        }

        // ✎ PSS-07 (D-561, рішення людини 20.11): залежні — КАСКАД від зміни іншого документа чи довідника, не пряма
        // правка: ставляться з відкладенням CascadeDebounce, і завершення кількох джерел за це вікно дають ОДИН перерахунок
        // споживача за період (злиття лишає перший момент доступності — вікно не подовжується). «З затвердженими» — явна дія
        // адміністратора: без відкладення.
        var jobId = await EnqueueSubmittedAsync(
                approvedOverride is null ? DependentsTargetOf(documentId, periodKey) : DependentsApprovedTargetOf(documentId, periodKey),
                documentId, periodKey, ct, sourceHop, approvedOverride,
                approvedOverride is null ? CascadeDebounce : TimeSpan.Zero)
            .ConfigureAwait(false);

        if (approvedOverride is not null)
        {
            await jobs.MarkAskedAsync(jobId, approvedOverride.UserId > 0 ? approvedOverride.UserId : null, ct).ConfigureAwait(false);

            // Після постановки, а не до: у жодний момент цілі без задачі, що виконає роботу, немає. Скасована несе JobId
            // покривної (повідомлення в переліку задач). ⚠ Покривна, що провалиться чи буде скасована, повертає звичайну
            // (`ApprovedDependentsFallback`): інакше покрита робота губилася б разом із нею.
            await jobs.CancelQueuedAsync<IRecalculationJob>(DependentsTargetOf(documentId, periodKey), jobId, ct)
                .ConfigureAwait(false);
        }

        return jobId;
    }

    /// <inheritdoc />
    /// <remarks>✎ PERF-06 (<c>D-566</c>): лише коли черга об'єднує періоди каскаду при злитті (черга в базі).</remarks>
    public bool CoalescesCascadePeriods => jobs.MergesCascadePeriods;

    /// <inheritdoc />
    public bool CarriesSourceMonths => jobs.MergesSourceMonths;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// ✎ PERF-06 (<c>D-566</c>): ціль <see cref="SourceCascadeTargetOf"/> (<c>doc{id}-y{рік}-dependents</c>) — системні залежні під
    /// стелею важких перерахунків і межею розкладу (<c>DbJobQueue.CascadeTargetLike</c>), без автора; відкладення — те саме вікно
    /// <see cref="CascadeDebounce"/>, що й поперіодних залежних (PSS-07, межа людини 15 с), від ПЕРШОЇ постановки (не
    /// подовжується). Злиття в задачу, що чекає, — об'єднання <c>cascadePeriods</c>; у ланцюжок, що вже йде (між кроками чи
    /// позаду кроку), — <c>cascadeAppend</c>: наступний крок дописує ці періоди й тоді, коли вони вже зроблені.
    /// </para>
    /// <para>
    /// Періоди, у які писати не можна (закритий, <c>Scheduled</c>, архів, затверджено все), і ті, що вже чекають у задачі «з
    /// затвердженими» (надмножина роботи, B80 N5), відкидаються ТУТ — як у поперіодній постановці. ✎ Огляд F2: другі — не
    /// зовсім: вони йдуть затравками (<c>cascadeSeeds</c>) пізніших читачів, яких задача названого періоду не будить. Черга
    /// без об'єднання (<see cref="CoalescesCascadePeriods"/> = <c>false</c>) — поперіодно, як до D-566.
    /// </para>
    /// <para>
    /// ✎ Огляд F4: ланка джерел <paramref name="sourceHop"/> при злитті в задачу, що чекає чи йде, — МЕНША з двох
    /// (<c>DbJobQueue.MergePressFieldsSql</c>), а не перша.
    /// </para>
    /// </remarks>
    public async Task<SourceCascadeEnqueued> RequestSourceCascadeAsync(
        long documentId, int year, IReadOnlyCollection<int> periodKeys, int sourceHop, CascadeOrigins origins, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (!CoalescesCascadePeriods)
        {
            // ✎ PERF-06b (D-572): і поперіодно (Quartz, live InProcess) — читання документа пакетом на всі його періоди.
            string? last = null;
            var each = new List<int>();
            var perPeriod = periodKeys.Distinct().Order().ToList();
            var prefetched = await PrefetchAsync(documentId, perPeriod, ct).ConfigureAwait(false);
            foreach (var period in perPeriod)
            {
                if (await RequestDependentsCoreAsync(documentId, new PeriodKey(period), sourceHop, null, prefetched, ct).ConfigureAwait(false) is { } id)
                {
                    last = id;
                    each.Add(period);
                }
            }

            return new SourceCascadeEnqueued(last, each);
        }

        var periods = new List<int>();
        var seeds = new List<int>();

        // ✎ PERF-06b (D-572, вимір 200 споживачів): архівність проєкту й склад аркушів документа — один раз на документ, стани
        // періодів і аркушів — одним зверненням кожне на всі періоди (ребро «рік»: 12 періодів на споживача), а не на кожен період.
        var candidates = periodKeys.Where(p => p / 100 == year).Distinct().Order().ToList();
        var document = await PrefetchAsync(documentId, candidates, ct).ConfigureAwait(false);

        foreach (var period in candidates)
        {
            var key = new PeriodKey(period);
            if (!await WritableAsync(documentId, key, ct, document: document).ConfigureAwait(false))
            {
                continue;
            }

            // ✎ Огляд F2: період уже чекає в задачі «з затвердженими» — його рахує вона, але вона (названий період) будить
            // лише РАНІШИХ читачів; пізніші місяці, що читають його обчислені числа ([Period:-1]), будить ця задача —
            // період іде затравкою (cascadeSeeds), а не періодом до розрахунку.
            var approvedTarget = DependentsApprovedTargetOf(documentId, key);
            if (document.Covered is { } covered
                    ? covered.ContainsKey(approvedTarget)
                    : await jobs.FindQueuedAsync<IRecalculationJob>(approvedTarget, ct).ConfigureAwait(false) is { Length: > 0 })
            {
                seeds.Add(period);
                continue;
            }

            periods.Add(period);
        }

        if (periods.Count == 0 && seeds.Count == 0)
        {
            return new SourceCascadeEnqueued(null, []);
        }

        var jobId = await jobs
            .EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                SourceCascadeTargetOf(documentId, year), SourceCascadePayload(documentId, year, periods, seeds, sourceHop, origins),
                CascadeDebounce, ct, createdByUserId: null)
            .ConfigureAwait(false);
        return new SourceCascadeEnqueued(jobId, periods);
    }

    /// <summary>Payload of the cascade job, one definition for one document and for many.</summary>
    private static object SourceCascadePayload(
        long documentId, int year, List<int> periods, List<int> seeds, int sourceHop, CascadeOrigins origins)
        => new
        {
            DocumentId = documentId,
            PeriodKey = (int?)null,
            Year = year,
            TriggeredByUserId = (int?)null,
            SheetDefId = (int?)null,
            RecalculateSubmitted = true,
            SourceHop = sourceHop,
            CascadePeriods = periods.ToArray(),
            CascadeSeeds = seeds.Count > 0 ? seeds.ToArray() : null,
            PersonEdit = origins.HasFlag(CascadeOrigins.PersonEdit),
            SettingsChanged = origins.HasFlag(CascadeOrigins.SettingsChanged),
        };

    /// <inheritdoc />
    public bool RequestsCascadesInBatch => CoalescesCascadePeriods && jobs.EnqueuesInBatch;

    /// <inheritdoc />
    /// <remarks>
    /// The rule is the one of <see cref="RequestSourceCascadeAsync"/>: which months may be written (<see cref="FilterRecalculableAsync"/>,
    /// the same rule over batched reads), and a month that already waits in a job «with approved ones» goes as a seed. Compared with it by
    /// <c>CalculationTriggerBatchTests</c>. The in-memory queue is asked document by document, as before.
    /// </remarks>
    public async Task<IReadOnlyList<SourceCascadeEnqueued>> RequestSourceCascadesAsync(
        IReadOnlyCollection<CalculationTarget> targets, int sourceHop, CascadeOrigins origins, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        List<IGrouping<(long DocumentId, int Year), CalculationTarget>> byYear =
        [
            .. targets.Distinct().GroupBy(t => (t.DocumentId, t.PeriodKey.Year)).OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year),
        ];
        var answers = new List<SourceCascadeEnqueued>(byYear.Count);
        if (!RequestsCascadesInBatch)
        {
            foreach (var months in byYear)
            {
                answers.Add(await RequestSourceCascadeAsync(
                        months.Key.DocumentId, months.Key.Year, [.. months.Select(t => t.PeriodKey.Value)], sourceHop, origins, ct)
                    .ConfigureAwait(false));
            }

            return answers;
        }

        var writable = (await FilterRecalculableAsync(targets, ct).ConfigureAwait(false)).ToHashSet();
        var covered = writable.Count == 0
            ? new Dictionary<string, string>()
            : await jobs
                .FindQueuedManyAsync<IRecalculationJob>([.. writable.Select(t => DependentsApprovedTargetOf(t.DocumentId, t.PeriodKey))], ct)
                .ConfigureAwait(false);

        var items = new List<(string TargetKey, object? Payload)>();
        foreach (var months in byYear)
        {
            var (documentId, year) = months.Key;
            var parts = months.Where(writable.Contains).OrderBy(t => t.PeriodKey.Value)
                .ToLookup(t => covered.ContainsKey(DependentsApprovedTargetOf(documentId, t.PeriodKey)), t => t.PeriodKey.Value);
            List<int> periods = [.. parts[false]];
            List<int> seeds = [.. parts[true]];
            var asked = periods.Count > 0 || seeds.Count > 0;
            answers.Add(new SourceCascadeEnqueued(asked ? string.Empty : null, periods));
            if (asked)
            {
                items.Add((SourceCascadeTargetOf(documentId, year), SourceCascadePayload(documentId, year, periods, seeds, sourceHop, origins)));
            }
        }

        var jobIds = await jobs.EnqueueCoalescedManyAsync<IRecalculationJob>(items, ct, createdByUserId: null, CascadeDebounce).ConfigureAwait(false);
        var next = 0;
        return answers.ConvertAll(a => a.JobId is null ? a : a with { JobId = jobIds[next++] });
    }

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>): ціль каскаду від правки документа-джерела — одна на документ-споживач і рік; закінчення
    /// <c>-dependents</c> — системні залежні під стелею (<c>DbJobQueue.CascadeTargetLike</c>).
    /// </summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="year">Рік.</param>
    /// <returns><c>doc{id}-y{рік}-dependents</c>.</returns>
    public static string SourceCascadeTargetOf(long documentId, int year)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{RecalculateDocumentHandler.YearScopedTargetOf(documentId, year, null)}-dependents");

    /// <summary>
    /// ✎ PSS-07 (<c>D-561</c>): відкладення каскадного перерахунку (залежні від зміни документа-джерела чи довідника) — вікно, за яке постановки
    /// на ту саму ціль зливаються в одну.
    /// </summary>
    /// <remarks>
    /// ⛔ Рішення людини 20.11: не більше <see cref="MaxCascadeDebounce"/> (не 30–60 с аудиту); пряма правка (задача формул
    /// після PATCH), автоперерахунок після збору PI (<c>D-174</c>, <c>-auto</c>) і ручний перерахунок не відкладаються —
    /// <c>ФВ-12.2</c> (&lt; 10 с авто, &lt; 5 с ручний) для них діє як доти. 10 с, а не 15: claim опитує чергу раз на
    /// секунду, тож старт каскаду лишається в межах 15 с з запасом.
    /// </remarks>
    public static readonly TimeSpan CascadeDebounce = TimeSpan.FromSeconds(10);

    /// <summary>Межа відкладення каскаду з рішення людини 20.11 (<c>D-561</c>); сторож — тест <c>CascadeDebounceDbTests</c>.</summary>
    public static readonly TimeSpan MaxCascadeDebounce = TimeSpan.FromSeconds(15);

    /// <summary>Закінчення цілі <see cref="DependentsApprovedTargetOf"/> — дешевий відбір задач «з затвердженими» за ключем цілі.</summary>
    public const string DependentsApprovedSuffix = "-dependents-approved";

    /// <summary>Ціль перерахунку залежних З перекриттям адміністратора (затверджені теж): окрема від <see cref="DependentsTargetOf"/>.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <returns><c>doc{id}-p{період}-dependents-approved</c>.</returns>
    public static string DependentsApprovedTargetOf(long documentId, PeriodKey periodKey)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{RecalculateDocumentHandler.TargetOf(documentId, periodKey)}{DependentsApprovedSuffix}");

    /// <summary>Ціль перерахунку залежних: окрема від автоперерахунку збору й кнопки (див. <see cref="RequestDependentsAsync(long, Ecr.Domain.ValueObjects.PeriodKey, CancellationToken)"/>).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <returns><c>doc{id}-p{період}-dependents</c>.</returns>
    public static string DependentsTargetOf(long documentId, PeriodKey periodKey)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{RecalculateDocumentHandler.TargetOf(documentId, periodKey)}-dependents");

    /// <summary>
    /// B83: ціль автоперерахунку після збору PI і синхронізації подій — окрема від кнопки, правки шапки й нічних
    /// дочірніх задач (<c>TargetOf</c>), щоб злиття не губило позначку поданих (див. <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <returns><c>doc{id}-p{період}-auto</c>.</returns>
    public static string AutoTargetOf(long documentId, PeriodKey periodKey)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{RecalculateDocumentHandler.TargetOf(documentId, periodKey)}-auto");

    /// <summary>
    /// Чи є що перераховувати без людини: період відомий, не <c>Scheduled</c> і не «закритий поза вікном проєкту»
    /// (✎ recalc-window: закритий для вводу місяць у вікні — перераховується), проєкт не архівований і не
    /// архівується, і хоч один аркуш складу (оригінал чи копія) ще не затверджений.
    /// </summary>
    /// <remarks>
    /// ⛔ Тут правило не гейт (гейт — у <c>RecalculationJob</c>), а відмова ставити задачу, яка однаково відмовила б:
    /// інакше кожен пізній збір за закритий період чи в архівованому проєкті лишав би в журналі задач провалений
    /// перерахунок.
    /// <para>
    /// ⛔ B97: архівований (чи той, що архівується) проєкт — та сама перевірка B69, що в кнопки
    /// (<c>RecalculateDocumentHandler</c>) і в задачі: виняток «місяць відкрито для документа», що пережив архівацію,
    /// піднімає закритий місяць до <c>Grace</c>, тож самого стану періоду не досить.
    /// </para>
    /// </remarks>
    private async Task<bool> WritableAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct, bool ignoreAllApproved = false, DocumentWritability? document = null,
        bool adminClosed = false)
    {
        var state = document?.States is { } states && states.TryGetValue(periodKey.Value, out var known)
            ? known
            : await periods.FindPeriodStateAsync(documentId, periodKey.Value, ct).ConfigureAwait(false);
        if (state is not { } periodState || periodState == PeriodState.Scheduled)
        {
            return false;
        }

        // ✎ recalc-window: вікно — після стану (з пам'яті сховища, без нового запиту); раз на документ пакета.
        if (!adminClosed)
        {
            var window = document?.Window
                         ?? await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
            if (document is not null)
            {
                document.Window = window;
            }

            if (RecalculationWritePolicy.Check(window, periodState, hasSubmittedSheets: false) != RecalculationWriteDenial.None)
            {
                return false;
            }
        }

        var archived = document?.Archived
                       ?? await periods.IsDocumentProjectArchivedOrArchivingAsync(documentId, ct).ConfigureAwait(false);
        if (document is not null)
        {
            document.Archived = archived;
        }

        if (archived)
        {
            return false;
        }

        if (ignoreAllApproved)
        {
            return true;
        }

        var sheets = document?.Sheets is { } byPeriod && byPeriod.TryGetValue(periodKey.Value, out var prefetched)
            ? prefetched
            : await workflow.GetSheetsAsync(documentId, periodKey, ct).ConfigureAwait(false);
        return !await AllApprovedAsync(documentId, sheets, ct, document).ConfigureAwait(false)
               || (rowMonths is not null
                   && (await rowMonths
                       .WithOpenRowsAsync([new CalculationTarget(documentId, periodKey)], sheetDefId: null, ct).ConfigureAwait(false)).Count > 0);
    }

    /// <summary>
    /// «Рахувати нічого»: затверджено КОЖЕН аркуш складу (оригінал і кожна копія, RS) — те саме правило, що в
    /// <c>RecalculateDocumentHandler</c>. Склад невідомий — лише коли всі наявні стани аркушів затверджені.
    /// </summary>
    private async Task<bool> AllApprovedAsync(
        long documentId, IReadOnlyList<Domain.Entities.Workflow.ApprovalState> sheets, CancellationToken ct,
        DocumentWritability? document = null)
    {
        var included = document?.Included ?? await documents.GetIncludedSheetIdsAsync(documentId, ct).ConfigureAwait(false);
        if (document is not null)
        {
            document.Included = included;
        }

        if (included.Count == 0)
        {
            return AllApproved(sheets, included, NoCopies);
        }

        var copiesBySheet = document?.CopiesBySheet
                            ?? (await sheetCopies.ListGroupsAsync(documentId, ct).ConfigureAwait(false))
                                .ToDictionary(g => g.SheetDefId, g => g.Copies);
        if (document is not null)
        {
            document.CopiesBySheet = copiesBySheet;
        }

        return AllApproved(sheets, included, copiesBySheet);
    }

    private static readonly IReadOnlyDictionary<int, IReadOnlyList<SheetCopyOrdinal>> NoCopies =
        new Dictionary<int, IReadOnlyList<SheetCopyOrdinal>>();

    /// <summary>
    /// Правило «рахувати нічого» над прочитаними даними — одне для поштучного (<see cref="AllApprovedAsync"/>) і пакетного
    /// (<see cref="RequestManyAsync(IReadOnlyCollection{CalculationTarget}, CascadeOrigins, CancellationToken)"/>) шляху.
    /// </summary>
    private static bool AllApproved(
        IReadOnlyList<Domain.Entities.Workflow.ApprovalState> sheets,
        IReadOnlyList<int> included,
        IReadOnlyDictionary<int, IReadOnlyList<SheetCopyOrdinal>> copiesBySheet)
    {
        bool Approved(int sheetId, long? copyId) => sheets.Any(s =>
            s.SheetDefId == sheetId && s.SheetCopyId == copyId && s.Status == DocumentStatus.Approved);

        if (included.Count == 0)
        {
            return sheets.Count > 0 && sheets.All(s => s.Status == DocumentStatus.Approved);
        }

        return included.All(sheetId => Approved(sheetId, null)
            && (copiesBySheet.GetValueOrDefault(sheetId) ?? []).All(c => Approved(sheetId, c.SheetCopyId)));
    }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): частини перевірки «чи є що перераховувати», що залежать лише від документа (архівність проєкту,
    /// склад аркушів, копії), — один раз на документ у межах однієї постановки каскаду кількох періодів.
    /// </summary>
    private async Task<DocumentWritability> PrefetchAsync(long documentId, List<int> candidates, CancellationToken ct)
    {
        var document = new DocumentWritability();
        if (candidates.Count > 1)
        {
            document.States = await periods.FindPeriodStatesAsync(documentId, candidates, ct).ConfigureAwait(false);
            document.Sheets = await workflow.GetSheetsForPeriodsAsync(documentId, candidates, ct).ConfigureAwait(false);
            document.Covered = await jobs
                .FindQueuedManyAsync<IRecalculationJob>(
                    [.. candidates.Select(p => DependentsApprovedTargetOf(documentId, new PeriodKey(p)))], ct)
                .ConfigureAwait(false);
        }

        return document;
    }

    private sealed class DocumentWritability
    {
        /// <summary>Задачі «з затвердженими», що чекають, за ціллю (огляд F2 — затравки).</summary>
        public IReadOnlyDictionary<string, string>? Covered { get; set; }

        public IReadOnlyDictionary<int, PeriodState?>? States { get; set; }

        public IReadOnlyDictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>? Sheets { get; set; }

        public bool? Archived { get; set; }

        /// <summary>✎ recalc-window: стан вікна проєкту документа — один на пакет.</summary>
        public RecalculationWindowState? Window { get; set; }

        public IReadOnlyList<int>? Included { get; set; }

        public Dictionary<int, IReadOnlyList<SheetCopyOrdinal>>? CopiesBySheet { get; set; }
    }

    /// <summary>Єдина точка постановки системного перерахунку, що пише й подані аркуші.</summary>
    /// <remarks>
    /// ⚠ Payload — форма <c>RecalculationRequest</c>; <c>TriggeredByUserId</c> і автор задачі — <c>null</c>: це
    /// системна задача, людини, що натиснула кнопку, немає (Q-156). <c>RecalculateSubmitted</c> — подані
    /// перераховуються з журналом і позначкою, затверджені пропускає сама задача.
    /// </remarks>
    private Task<string> EnqueueSubmittedAsync(
        string target, long documentId, PeriodKey periodKey, CancellationToken ct, int sourceHop = 0,
        ApprovedRecalculationOverride? approvedOverride = null, TimeSpan delay = default, int[]? sourceMonths = null,
        CascadeOrigins origins = CascadeOrigins.System)
    {
        var payload = SubmittedPayload(documentId, periodKey, sourceHop, approvedOverride, sourceMonths, origins);

        // Без відкладення — та сама постановка, що доти (PSS-07 відкладає лише каскад).
        return delay > TimeSpan.Zero
            ? jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(target, payload, delay, ct, createdByUserId: null)
            : jobs.EnqueueCoalescedAsync<IRecalculationJob>(target, payload, ct, createdByUserId: null);
    }

    /// <summary>Payload системного перерахунку (<see cref="EnqueueSubmittedAsync"/>) — один для поштучної й пакетної постановки.</summary>
    private static object SubmittedPayload(
        long documentId, PeriodKey periodKey, int sourceHop = 0, ApprovedRecalculationOverride? approvedOverride = null,
        int[]? sourceMonths = null, CascadeOrigins origins = CascadeOrigins.System)
        =>
            // integ-recalc-queue: the document's own recalculation with what caused it (with or without the edit months).
            origins != CascadeOrigins.System
                ? (object)new
                {
                    DocumentId = documentId,
                    PeriodKey = periodKey.Value,
                    TriggeredByUserId = (int?)null,
                    SheetDefId = (int?)null,
                    RecalculateSubmitted = true,
                    SourceMonths = sourceMonths,
                    PersonEdit = origins.HasFlag(CascadeOrigins.PersonEdit),
                    SettingsChanged = origins.HasFlag(CascadeOrigins.SettingsChanged),
                }
                :
            // ✎ PERF-06b (D-572): власний перерахунок річного/квартального джерела з місяцями правки.
            sourceMonths is not null
                ? (object)new
                {
                    DocumentId = documentId,
                    PeriodKey = periodKey.Value,
                    TriggeredByUserId = (int?)null,
                    SheetDefId = (int?)null,
                    RecalculateSubmitted = true,
                    SourceMonths = sourceMonths,
                }
                :
            // B80 N5: перекриття адміністратора — затверджені теж (IncludeApproved) з автором і причиною для журналу.
            approvedOverride is not null
                ? (object)new
                {
                    DocumentId = documentId,
                    PeriodKey = periodKey.Value,
                    TriggeredByUserId = (int?)null,
                    SheetDefId = (int?)null,
                    RecalculateSubmitted = true,
                    SourceHop = sourceHop,
                    IncludeApproved = true,
                    OverrideUserId = (int?)approvedOverride.UserId,
                    OverrideReason = approvedOverride.Reason,
                    OverrideConfirmedAt = approvedOverride.ConfirmedAt,
                }
                :
            // B179 L2: ланка — лише коли вона є (форма payload без ланки — та сама, що доти).
            sourceHop > 0
                ? (object)new
                {
                    DocumentId = documentId,
                    PeriodKey = periodKey.Value,
                    TriggeredByUserId = (int?)null,
                    SheetDefId = (int?)null,
                    RecalculateSubmitted = true,
                    SourceHop = sourceHop,
                }
                : new
                {
                    DocumentId = documentId,
                    PeriodKey = periodKey.Value,
                    TriggeredByUserId = (int?)null,
                    SheetDefId = (int?)null,
                    RecalculateSubmitted = true,
                };
}

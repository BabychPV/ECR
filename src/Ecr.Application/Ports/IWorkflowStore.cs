using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до стану робочого процесу і періоду для операцій подання,
/// затвердження і повернення в роботу.
/// </summary>
/// <remarks>
/// ⚠ Окремий порт, а не <see cref="IRepository{T, TId}"/>, з двох причин.
/// Перша: <c>wf.ApprovalState</c> адресується не сурогатним <c>Id</c>, а
/// трійкою «документ × аркуш × період» — саме нею оперують усі use-cases.
/// Друга і важливіша: <see cref="LockPeriodAsync"/> мусить брати рядок періоду
/// з <c>UPDLOCK</c>, бо інакше <c>Reopen</c> і <c>PeriodStateJob</c>
/// перегоняють одне одного (ФВ-1.10a), а «взяти з блокуванням» — не те, що
/// можна виразити узагальненим сховищем.
/// </remarks>
public interface IWorkflowStore
{
    /// <summary>Стан аркуша за період; створює <c>Draft</c>, якщо його ще немає.</summary>
    public Task<ApprovalState> GetOrCreateAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// R4: a sheet that was approved goes back to work - the rows hidden in its month (<c>wf.ApprovedHiddenRow</c>) are shown again with
    /// their keys and values, and their records are removed. A row whose row of the year was deleted meanwhile stays deleted. In the
    /// transaction of the caller; the catch-up of rows cannot do this, it never brings back a deleted key. The columns that were added
    /// after the approval (<c>wf.ApprovedLateColumn</c>) belong to the month again: their records are removed.
    /// </summary>
    /// <param name="state">The state that was approved.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ShowHiddenRowsAsync(ApprovalState state, CancellationToken ct);

    /// <summary>
    /// Стани всіх аркушів документа за період. ✎ B138: версія документа за період без подання й затвердження
    /// (<c>WorkflowMode.None</c>) — порожньо: старі стани (перенос версії) не діють.
    /// </summary>
    public Task<IReadOnlyList<ApprovalState>> GetSheetsAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): те саме, що <see cref="GetSheetsAsync(long, PeriodKey, CancellationToken)"/>, для кількох
    /// періодів документа одним зверненням. Ключ є для кожного запитаного періоду (порожній перелік — станів немає).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Ключі періодів.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стани аркушів за ключем періоду.</returns>
    /// <remarks>Типова реалізація — по одному (тестові заглушки); справжня — <c>WorkflowStore</c>, один запит.</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<ApprovalState>>> GetSheetsForPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var sheets = new Dictionary<int, IReadOnlyList<ApprovalState>>();
        foreach (var key in periodKeys.Distinct())
        {
            sheets[key] = await GetSheetsAsync(documentId, new PeriodKey(key), ct).ConfigureAwait(false);
        }

        return sheets;
    }

    /// <summary>
    /// The last submission of the sheets of a document, by sheet and month; nothing is tracked, so it may be asked before a lock.
    /// A formula of another sheet reads the original, so a copy says nothing about its sheet and is left out; the one exception is the copy that asks.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="readerCopyId">The copy whose numbers are asked about: for its own sheet its submissions count, not those of the original.</param>
    public Task<IReadOnlyDictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>> GetSubmissionMomentsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct, long? readerCopyId = null)
        => Task.FromResult<IReadOnlyDictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>>(
            new Dictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>());

    /// <summary>
    /// ✎ integ-calc-trigger-batch (D-118, пакет): те саме, що <see cref="GetSheetsAsync(long, PeriodKey, CancellationToken)"/>,
    /// для багатьох документів одного періоду одним зверненням. Ключ є для кожного запитаного документа.
    /// </summary>
    /// <param name="documentIds">Документи.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стани аркушів за документом.</returns>
    /// <remarks>Типова реалізація — по одному (тестові заглушки); справжня — <c>WorkflowStore</c>, один запит.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<ApprovalState>>> GetSheetsOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, PeriodKey periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var sheets = new Dictionary<long, IReadOnlyList<ApprovalState>>();
        foreach (var documentId in documentIds.Distinct())
        {
            sheets[documentId] = await GetSheetsAsync(documentId, periodKey, ct).ConfigureAwait(false);
        }

        return sheets;
    }

    /// <summary>
    /// Календар подання аркуша (D-441): усі періоди проєкту документа з ЕФЕКТИВНИМ станом на
    /// <paramref name="utcNow"/> і станом аркуша в кожному; <c>null</c> — документа немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS); <c>null</c> — оригінал.</param>
    /// <remarks>
    /// ⚠ Стан періоду — те саме правило, що й у рішенні про подання (<c>AccessDecisionService.BuildContextAsync</c>,
    /// F-08): <c>PeriodStateCalculator.Effective</c> лише для активного проєкту, інакше збережений. Інакше кнопка
    /// пропонувала б період, який <c>EditRules.CanSubmit</c> відхилить (чи навпаки).
    /// </remarks>
    public Task<SubmissionCalendar?> GetSubmissionCalendarAsync(
        long documentId, int sheetDefId, DateTime utcNow, CancellationToken ct, long? sheetCopyId = null);

    /// <summary>Додає запис у журнал переходів стану (<c>wf.ApprovalEvent</c>).</summary>
    /// <remarks>
    /// ⛔ Лише додає в ту саму одиницю роботи, що й зміна стану, і НЕ зберігає
    /// сам: подія і стан мають лягти одним комітом або не лягти зовсім.
    /// </remarks>
    public Task AddEventAsync(ApprovalEvent approvalEvent, CancellationToken ct);

    /// <summary>
    /// Журнал переходів документа за період: найновіші перші, не більше
    /// <paramref name="limit"/> записів (<c>BE-11b</c>). RS: <paramref name="sheetCopyId"/> <c>null</c> — лише події оригіналів.
    /// </summary>
    /// <remarks>
    /// ⚠ Код аркуша й ім'я виконавця приєднуються ТИМ САМИМ запитом: журнал
    /// читають переліком, і похід у базу на кожен рядок був би N+1.
    /// </remarks>
    public Task<IReadOnlyList<ApprovalEventRecord>> GetHistoryAsync(
        long documentId, PeriodKey periodKey, int limit, CancellationToken ct, long? sheetCopyId = null);

    /// <summary>
    /// Бере період документа **з <c>UPDLOCK</c>** до кінця транзакції.
    /// </summary>
    /// <remarks>
    /// Програвший у гонці побачить актуальний стан, а не застосується до вже
    /// закритого періоду.
    /// </remarks>
    public Task<Period> LockPeriodAsync(long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// ЕФЕКТИВНИЙ стан періоду на <paramref name="utcNow"/> — те саме правило, що й у рішенні про
    /// запис (F-08): <c>PeriodStateCalculator.Effective</c> з річним вікном проєкту, лише для
    /// активного проєкту; інакше — збережений стан.
    /// </summary>
    /// <param name="period">Період, уже взятий <see cref="LockPeriodAsync"/>.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ R5-W1 / W1-04: збережений стан змінює лише годинна <c>PeriodStateJob</c>. Reopen і
    /// Recall аркуша, що звірялися з ним, повертали аркуш у <c>Draft</c> у ФАКТИЧНО закритому
    /// періоді, де його вже не можна ні правити, ні подати (D-67).
    /// </remarks>
    public Task<Domain.Enums.PeriodState> EffectivePeriodStateAsync(
        Period period, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 3): стан періоду за правилом шаблону документа в проєкті поверх
    /// <paramref name="projectState"/>; <c>null</c> — правило періоду не чіпає (як у проєкті, рік для річних даних).
    /// Виняток документа не входить.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="period">Період, уже взятий <see cref="LockPeriodAsync"/>.</param>
    /// <param name="projectState">Ефективний стан періоду проєкту.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>За замовчуванням — <c>null</c>: сховища-підміни в тестах правил шаблонів не мають.</remarks>
    public Task<Domain.Enums.PeriodState?> TemplateRulePeriodStateAsync(
        long documentId, Period period, Domain.Enums.PeriodState projectState, DateTime utcNow, CancellationToken ct)
        => Task.FromResult<Domain.Enums.PeriodState?>(null);

    /// <summary>
    /// Приймальна 08.11 (i): чи діє на <paramref name="utcNow"/> виняток «закритий місяць відкрито лише для цього
    /// документа» (<c>doc.DocumentPeriodReopen</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>За замовчуванням — ні: сховища-підміни в тестах винятків не мають.</remarks>
    public Task<bool> HasDocumentPeriodReopenAsync(
        long documentId, PeriodKey periodKey, DateTime utcNow, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// B69: чи проєкт документа архівований або архівується — тоді жоден виняток (<see cref="HasDocumentPeriodReopenAsync"/>)
    /// не повертає аркуш у роботу.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Без типової реалізації: сторож архіву не має вимикатися мовчки в новому сховищі.</remarks>
    public Task<bool> IsDocumentProjectArchivedOrArchivingAsync(long documentId, CancellationToken ct);

    /// <summary>Зберігає іммутабельний зріз поданих даних (ФВ-5.7).</summary>
    /// <returns>Ідентифікатор зрізу.</returns>
    public Task<long> SaveSnapshotAsync(SubmissionSnapshotRecord snapshot, CancellationToken ct);

    /// <summary>Зрізи аркуша за період, від найновішого.</summary>
    public Task<IReadOnlyList<SubmissionSnapshotRecord>> GetSnapshotsAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Ключ найновішого зрізу аркуша за період БЕЗ payload: ідентифікатор і <c>ContentHash</c> (hex);
    /// зрізу немає — <c>null</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ PERF (затвердження 91 таблиці, 268→493 с): payload зрізу — ~10 МБ, а <see cref="GetSnapshotsAsync"/>
    /// тягне їх УСІ (кожне подання додає зріз), тож час затвердження ріс лінійно з числом подань. Потрібен
    /// лише найновіший, і то лише якщо хеш живих даних від його хеша відрізняється.
    /// </remarks>
    public Task<(long Id, string ContentHash)?> GetLatestSnapshotKeyAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Payload одного зрізу за ідентифікатором; зрізу немає — <c>null</c>.</summary>
    public Task<string?> GetSnapshotPayloadAsync(long snapshotId, CancellationToken ct);

    /// <summary>
    /// Чи має проєкт хоч один поданий аркуш у цьому періоді.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Питання «чи є хоч один», а не перелік: поданий зріз не перераховується
    /// взагалі (ФВ-9.17), і для відмови достатньо одного. Тягнути всі аркуші
    /// заради <c>Count &gt; 0</c> означало б читати таблицю на кожен запуск
    /// перерахунку.
    /// </remarks>
    public Task<bool> HasSubmittedSheetsAsync(int projectId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// UAT-recalc-ux: ЗАТВЕРДЖЕНІ аркуші-оригінали проєкту чи документа — те, що ручний перерахунок пропускає (слово
    /// людини 07.11: «тільки погоджені не мають перераховуватися»; поданий аркуш перераховується й позначається).
    /// </summary>
    /// <param name="projectId">Проєкт; <c>null</c> — за документом.</param>
    /// <param name="documentId">Документ; <c>null</c> — усі документи проєкту.</param>
    /// <param name="periodKey">Період; <c>null</c> — усі.</param>
    /// <param name="take">Скільки рядків узяти (стеля переліку + 1).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>За документом, періодом і порядком аркуша.</returns>
    public Task<IReadOnlyList<Calculations.SkippedSheet>> ListApprovedSheetsAsync(
        int? projectId, long? documentId, int? periodKey, int take, CancellationToken ct);

    /// <summary>
    /// UAT-recalc-ux: чи в проєкті за період НЕМАЄ чого перераховувати — є документи, і в кожного всі аркуші складу
    /// затверджені.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Документ без рядків складу (<c>doc.DocumentSheet</c>) вважається таким, що є що рахувати.</remarks>
    public Task<bool> AllSheetsApprovedAsync(int projectId, int periodKey, CancellationToken ct);

    /// <summary>
    /// Маршрут погодження для проєкту і версії шаблону — найконкретніший із
    /// придатних (<c>ФВ-5.17</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Порядок від конкретного до загального (✎ B155, <c>ApprovalRoute.Specificity</c>):
    /// <list type="number">
    /// <item>проєкт <b>і</b> версія;</item>
    /// <item>версія, проєкт будь-який;</item>
    /// <item>проєкт <b>і</b> шаблон версії (виняток проєкту);</item>
    /// <item>шаблон версії, усі проєкти;</item>
    /// <item>проєкт, шаблон будь-який;</item>
    /// <item>типовий — усі координати порожні;</item>
    /// <item>маршруту немає → затвердження ОДНОЕТАПНЕ, як було.</item>
    /// </list>
    ///
    /// ⚠ Третій рівень директива не називає, але поле
    /// <c>TemplateVersionId</c> існувало в схемі до <c>ProjectId</c>, і
    /// маршрут, налаштований лише на версію, без нього був би тихо мертвим —
    /// рівно той дефект, від якого весь <c>A7</c>.
    ///
    /// ⛔ Пункт 5 — головний. Порожня таблиця маршрутів означає поведінку
    /// **без змін**: seed не створює жодного, і багатоетапність вмикається
    /// тим, що хтось завів маршрут, а не тим, що вийшла нова версія системи.
    /// </remarks>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="templateVersionId">Версія шаблону проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Маршрут із завантаженими кроками або <c>null</c>.</returns>
    public Task<ApprovalRoute?> FindRouteAsync(
        int projectId, int templateVersionId, CancellationToken ct);

    /// <summary>Власний маршрут проєкту (<c>ProjectId = @id</c>, без версії шаблону) або <c>null</c>.</summary>
    /// <remarks>
    /// ⚠ Саме ВЛАСНИЙ, а не той, що діє. Екран налаштування має показувати,
    /// що налаштовано тут, а не те, що успадковано: інакше «прибрати
    /// маршрут» виглядало б як «нічого не змінилося».
    /// </remarks>
    public Task<ApprovalRoute?> FindProjectRouteAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// ✎ B155: власний маршрут ОБЛАСТІ налаштування (проєкт?, шаблон?) без версії — для редагування (відстежується);
    /// <c>null</c> — немає.
    /// </summary>
    /// <param name="projectId">Проєкт; <c>null</c> — усі.</param>
    /// <param name="templateId">Шаблон; <c>null</c> — усі.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ApprovalRoute?> FindScopedRouteAsync(int? projectId, int? templateId, CancellationToken ct)
        => throw new NotSupportedException("Маршрути областей (B155) не реалізовано цим сховищем.");

    /// <summary>✎ B155: усі чинні маршрути з кроками (без відстеження) — для показу успадкування й перезапуску.</summary>
    public Task<IReadOnlyList<ApprovalRoute>> ListActiveRoutesAsync(CancellationToken ct)
        => throw new NotSupportedException("Маршрути областей (B155) не реалізовано цим сховищем.");

    /// <summary>
    /// ✎ B155: вбудована загальна роль <c>Approver</c> (<c>IsBuiltIn</c>); <c>null</c> — її немає. Крок маршруту
    /// ШАБЛОНУ задовольняє вона АБО роль кроку (слово людини 16.11).
    /// </summary>
    /// <remarks>⚠ Типова реалізація (тестові підміни) — <c>null</c>: без маршрутів шаблону альтернативи немає.</remarks>
    public Task<int?> GeneralApproverRoleIdAsync(CancellationToken ct) => Task.FromResult<int?>(null);

    /// <summary>
    /// ✎ B155: подані (<c>Submitted</c>) аркуші й копії — кандидати на перезапуск погодження при зміні маршруту;
    /// версії без погодження (B138) не входять.
    /// </summary>
    /// <param name="projectId">Лише цей проєкт; <c>null</c> — усі.</param>
    /// <param name="templateId">Лише документи цього шаблону; <c>null</c> — усі.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<InFlightSheet>> ListInFlightSheetsAsync(int? projectId, int? templateId, CancellationToken ct)
        => throw new NotSupportedException("Маршрути областей (B155) не реалізовано цим сховищем.");

    /// <summary>
    /// ✎ B155 (назви в переліку перезапуску): проєкт, документ, аркуш і копія поданих аркушів — за ключем стану.
    /// </summary>
    /// <remarks>
    /// ⛔ Фіксована кількість запитів на весь перелік (не запит на аркуш). Кличеться ЛИШЕ для вже видимих викликачу
    /// аркушів. Аркуша, якого вже немає, у відповіді немає — показ відступає до кодів/ідентифікаторів.
    /// </remarks>
    /// <param name="sheets">Аркуші переліку (≤ <c>ApprovalRouteImpact.MaxListed</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<long, InFlightSheetNames>> ListInFlightSheetNamesAsync(
        IReadOnlyCollection<InFlightSheet> sheets, CancellationToken ct)
        => throw new NotSupportedException("Маршрути областей (B155) не реалізовано цим сховищем.");

    /// <summary>✎ B155: стани за ключами — для перезапуску (відстежуються).</summary>
    public Task<IReadOnlyList<ApprovalState>> GetStatesAsync(IReadOnlyCollection<long> stateIds, CancellationToken ct)
        => throw new NotSupportedException("Маршрути областей (B155) не реалізовано цим сховищем.");

    /// <summary>✎ B155: шаблон для маршруту; <c>null</c> — шаблону немає.</summary>
    public Task<ApprovalTemplateRef?> FindTemplateAsync(int templateId, CancellationToken ct)
        => throw new NotSupportedException("Маршрути областей (B155) не реалізовано цим сховищем.");

    /// <summary>✎ B155 (C-5): шаблони проєкту — основний і приєднані (<c>doc.ProjectTemplate</c>, B74).</summary>
    public Task<IReadOnlyList<ApprovalTemplateRef>> ListProjectTemplatesAsync(int projectId, CancellationToken ct)
        => throw new NotSupportedException("Маршрути областей (B155) не реалізовано цим сховищем.");

    /// <summary>Додає маршрут.</summary>
    public Task AddRouteAsync(ApprovalRoute route, CancellationToken ct);

    /// <summary>Прибирає маршрут разом із кроками.</summary>
    public Task RemoveRouteAsync(ApprovalRoute route, CancellationToken ct);

    /// <summary>Прибирає всі кроки маршруту, лишаючи сам маршрут.</summary>
    /// <remarks>
    /// ⛔ Окремий метод, бо «очистити список у пам'яті» недостатньо: EF
    /// відмовляється зберігати відв'язані обов'язкові звʼязки і валить
    /// операцію цілком. Кроки мають бути позначені видаленими ЯВНО.
    /// </remarks>
    public Task RemoveStepsAsync(ApprovalRoute route, CancellationToken ct);

    /// <summary>Перший (у порядку <paramref name="roleIds"/>) ідентифікатор, якого немає серед ролей; <c>null</c> — усі існують.</summary>
    /// <remarks>
    /// ⚠ Крок маршруту посилається на роль числом. Неіснуюча роль дала б
    /// маршрут, який неможливо пройти: документ подали б і не затвердили
    /// ніколи, а причина була б видима лише в базі.
    ///
    /// ⛔ A1-06: ОДНИМ запитом на весь набір, а не по запиту на крок (<c>RoleExistsAsync</c> у циклі): довжину маршруту
    /// обмежує обробник, але й у межах цієї довжини запит на крок — зайві звернення до бази під <c>Project.Manage</c>.
    /// </remarks>
    /// <param name="roleIds">Ролі кроків.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> FirstMissingRoleAsync(IReadOnlyCollection<int> roleIds, CancellationToken ct);

    /// <summary>
    /// <see cref="GetOrCreateAsync"/> для КОПІЇ аркуша (RS): власний стан копії за період, <c>Draft</c>, якщо рядка
    /// ще немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша (<c>doc.DocumentSheet.Id</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Типова реалізація (тестові підміни) копій не знає; справжня — <c>WorkflowStore</c>.</remarks>
    public Task<ApprovalState> GetOrCreateCopyAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Стан копії аркуша не реалізовано цим сховищем.");

    /// <summary><see cref="GetLatestSnapshotKeyAsync"/> для КОПІЇ аркуша (RS): зрізи копії окремі.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<(long Id, string ContentHash)?> GetLatestCopySnapshotKeyAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Зрізи копії аркуша не реалізовано цим сховищем.");

    /// <summary>
    /// V-3 (аудит 2026-11): найновіший зріз аркуша з тим самим КОДОМ (оригінал чи копія) за період — зокрема знятий на
    /// іншій версії шаблону до переносу проєкту (перенос стан перемаплює, а зріз — ні); <c>null</c> — немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Типова реалізація (тестові підміни) зрізів не знає — <c>null</c>; справжня — <c>WorkflowStore</c>.</remarks>
    public Task<(long Id, int TemplateVersionId)?> FindLatestSnapshotOfSheetCodeAsync(
        long documentId, string sheetCode, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
        => Task.FromResult<(long Id, int TemplateVersionId)?>(null);

    /// <summary><see cref="GetSnapshotsAsync"/> для КОПІЇ аркуша (RS).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<SubmissionSnapshotRecord>> GetCopySnapshotsAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Зрізи копії аркуша не реалізовано цим сховищем.");
}

/// <summary>
/// RS: виклики <see cref="IWorkflowStore"/> з <c>long? sheetCopyId</c> — оригінал (<c>null</c>) іде ТИМ САМИМ членом,
/// що й до копій (підміни в тестах лишаються чинними), копія — своїм.
/// </summary>
public static class WorkflowStoreCopies
{
    /// <summary>Стан аркуша або копії за період.</summary>
    public static Task<ApprovalState> GetOrCreateOfAsync(
        this IWorkflowStore workflow, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return sheetCopyId is { } copy
            ? workflow.GetOrCreateCopyAsync(documentId, sheetDefId, periodKey, copy, ct)
            : workflow.GetOrCreateAsync(documentId, sheetDefId, periodKey, ct);
    }

    /// <summary>Ключ найновішого зрізу аркуша або копії.</summary>
    public static Task<(long Id, string ContentHash)?> GetLatestSnapshotKeyOfAsync(
        this IWorkflowStore workflow, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return sheetCopyId is { } copy
            ? workflow.GetLatestCopySnapshotKeyAsync(documentId, sheetDefId, periodKey, copy, ct)
            : workflow.GetLatestSnapshotKeyAsync(documentId, sheetDefId, periodKey, ct);
    }

    /// <summary>Зрізи аркуша або копії, від найновішого.</summary>
    public static Task<IReadOnlyList<SubmissionSnapshotRecord>> GetSnapshotsOfAsync(
        this IWorkflowStore workflow, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return sheetCopyId is { } copy
            ? workflow.GetCopySnapshotsAsync(documentId, sheetDefId, periodKey, copy, ct)
            : workflow.GetSnapshotsAsync(documentId, sheetDefId, periodKey, ct);
    }
}

/// <summary>
/// Іммутабельний зріз поданих даних.
/// </summary>
/// <remarks>
/// ⚠ Зріз фіксує не лише значення, а й ВЕРСІЇ, за якими їх рахували: шаблон,
/// методології, режими чисел і календаря. Без них «перерахувати як тоді»
/// неможливо, і поданий звіт стає незвіряним (ФВ-9.4).
/// </remarks>
/// <param name="DocumentId">Документ.</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="TemplateVersionId">Версія шаблону на момент подання.</param>
/// <param name="MethodologyVersionsJson">Версії методологій.</param>
/// <param name="NumericMode">
/// Режим чисел (ФВ-9.9); <c>null</c>, якщо на момент подання чинний режим
/// не проведено в обробник (Q-155) — навмисна порожнеча, не втрачене
/// значення.
/// </param>
/// <param name="CalendarMode">
/// Календарна конвенція (D-78); <c>null</c> з тієї самої причини, що й
/// <paramref name="NumericMode"/> (Q-155).
/// </param>
/// <param name="PayloadJson">Значення комірок.</param>
/// <param name="ContentHash">Контрольна сума вмісту.</param>
/// <param name="SubmittedAt">Момент подання.</param>
/// <param name="SubmittedByUserId">Хто подав.</param>
/// <param name="SheetCopyId">Копія аркуша (RS); <c>null</c> — оригінал.</param>
/// <param name="ReadAt">Moment before the submission calculated the sheet (<see cref="SubmissionReadAt"/>); written only, not read back here.</param>
public sealed record SubmissionSnapshotRecord(
    long DocumentId,
    int SheetDefId,
    int PeriodKey,
    int TemplateVersionId,
    string? MethodologyVersionsJson,
    byte? NumericMode,
    byte? CalendarMode,
    string PayloadJson,
    string ContentHash,
    DateTime SubmittedAt,
    int SubmittedByUserId,
    long? SheetCopyId = null,
    DateTime? ReadAt = null);

/// <summary>Рядок журналу переходів разом із кодом аркуша й іменем виконавця.</summary>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="FromStatus">Стан до дії.</param>
/// <param name="ToStatus">Стан після дії.</param>
/// <param name="Action">Дія.</param>
/// <param name="ByUserId">Хто виконав; <c>null</c> — система.</param>
/// <param name="ByDisplayName">Відображуване ім'я; <c>null</c> — система або користувача вже немає.</param>
/// <param name="At">Момент дії, UTC.</param>
/// <param name="Reason">Причина відхилення або повернення в роботу.</param>
/// <param name="StepOrdinal">Крок маршруту, якщо маршрут є.</param>
/// <param name="ApprovedBySubmitter">
/// Погодження (<c>Approve</c>/<c>ApproveStep</c>), яке виконав той самий користувач, що й останнє
/// подання (<c>Submit</c>) цього аркуша за період перед ним (<c>D-440</c>); для інших дій — <c>false</c>.
/// </param>
/// <param name="Id">Ідентифікатор події (порядок вставки; другий складник курсора журналу аркуша).</param>
/// <param name="SheetCopyId">Копія аркуша (RS); <c>null</c> — оригінал.</param>
/// <param name="StoodInForUserId">The owner in whose place it was done; <c>null</c> - by an own right.</param>
/// <param name="StoodInForDisplayName">Name of that owner; <c>null</c> - nobody, or the account is gone.</param>
public sealed record ApprovalEventRecord(
    string SheetCode,
    Ecr.Domain.Enums.DocumentStatus FromStatus,
    Ecr.Domain.Enums.DocumentStatus ToStatus,
    ApprovalAction Action,
    int? ByUserId,
    string? ByDisplayName,
    DateTime At,
    string? Reason,
    int? StepOrdinal,
    bool ApprovedBySubmitter = false,
    long Id = 0,
    long? SheetCopyId = null,
    int? StoodInForUserId = null,
    string? StoodInForDisplayName = null);

/// <summary>✎ B155: поданий аркуш (копія) з областю вибору маршруту.</summary>
/// <param name="StateId">Ключ стану.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="SheetCopyId">Копія (RS); <c>null</c> — оригінал.</param>
/// <param name="ProjectId">Проєкт документа.</param>
/// <param name="TemplateId">Шаблон документа (власний, B74, або основний проєкту).</param>
/// <param name="TemplateVersionId">Версія шаблону документа за період.</param>
/// <param name="CurrentStepId">Поточний крок.</param>
public sealed record InFlightSheet(
    long StateId,
    long DocumentId,
    int SheetDefId,
    int PeriodKey,
    long? SheetCopyId,
    int ProjectId,
    int? TemplateId,
    int TemplateVersionId,
    int? CurrentStepId);

/// <summary>✎ B155: назви поданого аркуша для переліку перезапуску.</summary>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="ProjectName">Назва проєкту.</param>
/// <param name="DocumentCode">Код документа (<c>BusinessKey</c>).</param>
/// <param name="DocumentName">Назва документа; <c>null</c> — немає.</param>
/// <param name="SheetCode">Код аркуша шаблону.</param>
/// <param name="SheetName">Назва аркуша шаблону.</param>
/// <param name="CopyOrdinal">Номер у групі: 1 — оригінал, 2… — копії.</param>
/// <param name="SheetDisplayName">Показувана назва в документі — «&lt;Назва&gt; N» (<c>SheetCopyNaming</c>).</param>
public sealed record InFlightSheetNames(
    string ProjectCode,
    LocalizedText ProjectName,
    string DocumentCode,
    LocalizedText? DocumentName,
    string SheetCode,
    LocalizedText SheetName,
    short CopyOrdinal,
    LocalizedText SheetDisplayName);

/// <summary>✎ B155: шаблон для маршруту погодження.</summary>
/// <param name="Id">Шаблон.</param>
/// <param name="Code">Код.</param>
/// <param name="NameL10n">Назва.</param>
/// <param name="WorkflowNone">Найновіша версія шаблону — без подання й затвердження (B75).</param>
public sealed record ApprovalTemplateRef(int Id, string Code, LocalizedText NameL10n, bool WorkflowNone);

/// <summary>Календар подання аркуша (D-441): проєкт документа і стани періодів × аркуша.</summary>
/// <param name="ProjectStatus">Стан проєкту.</param>
/// <param name="IsArchiving">Чи триває архівація проєкту.</param>
/// <param name="PeriodKind">Вид календаря проєкту.</param>
/// <param name="Periods">Усі періоди проєкту за зростанням ключа.</param>
public sealed record SubmissionCalendar(
    Ecr.Domain.Enums.ProjectStatus ProjectStatus,
    bool IsArchiving,
    Ecr.Domain.Enums.PeriodKind PeriodKind,
    IReadOnlyList<SubmissionCalendarPeriod> Periods)
{
    /// <summary>Project of the document, read with the calendar; <c>null</c> - not known (test factories), it is asked for separately.</summary>
    public int? ProjectId { get; init; }

    /// <summary>Template of the document; <c>null</c> with a known <see cref="ProjectId"/> - the main template of the project.</summary>
    public int? TemplateId { get; init; }
}

/// <summary>Період календаря подання.</summary>
/// <param name="PeriodKey">Ключ періоду.</param>
/// <param name="State">Ефективний стан періоду.</param>
/// <param name="SheetStatus">Стан аркуша за цей період; рядка стану немає — <c>Draft</c>.</param>
/// <param name="SubmittedByUserId">✎ D-6: хто подав аркуш за цей період; <c>null</c> — не подано чи рядка стану немає.</param>
/// <param name="CurrentStepId">✎ D-6: поточний крок маршруту аркуша за цей період (правило відкликання).</param>
/// <param name="NeverCalculated">A methodology writes to the sheet and nobody has calculated it for this month: a submission is refused.</param>
public sealed record SubmissionCalendarPeriod(
    int PeriodKey,
    Ecr.Domain.Enums.PeriodState State,
    Ecr.Domain.Enums.DocumentStatus SheetStatus,
    int? SubmittedByUserId = null,
    int? CurrentStepId = null,
    bool NeverCalculated = false);

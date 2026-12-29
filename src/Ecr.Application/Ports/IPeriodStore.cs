using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до проєктів і їхніх періодів для календаря і адміністративних
/// операцій над періодами.
/// </summary>
/// <remarks>
/// ⚠ Окремий порт із тієї самої причини, що й <see cref="IWorkflowStore"/>:
/// <see cref="LockAsync"/> мусить брати рядок періоду з <c>UPDLOCK</c>, бо
/// інакше адміністративне відкриття і <c>PeriodStateJob</c> перегоняють одне
/// одного (ФВ-1.10a). «Взяти з блокуванням» узагальненим сховищем не
/// виражається.
/// </remarks>
public interface IPeriodStore
{
    /// <summary>Проєкт із завантаженими періодами; <c>null</c> — не існує.</summary>
    public Task<Project?> FindProjectAsync(int projectId, CancellationToken ct);

    /// <summary>Політика періодів проєкту.</summary>
    public Task<PeriodPolicy> GetPolicyAsync(int periodPolicyId, CancellationToken ct);

    /// <summary>
    /// Усі політики періодів — для вибору при створенні проєкту.
    /// </summary>
    /// <remarks>
    /// ⚠ Без переліку поле «політика» у формі не має з чого вибирати, а
    /// обробник відхиляє створення без неї (<c>ECR-PRD-0422</c>) — і форма
    /// перетворюється на кнопку, яка ніколи не спрацьовує (<c>A7-56</c>).
    /// Межі сторінки немає: політик одиниці, це конфігурація майданчика.
    /// </remarks>
    public Task<IReadOnlyList<PeriodPolicy>> ListPoliciesAsync(CancellationToken ct);

    /// <summary>Додає нову політику періодів (T6/#37).</summary>
    public void AddPolicy(PeriodPolicy policy);

    /// <summary>
    /// Проєкти, що використовують політику періодів (S19): зміна її зсувів
    /// зсуває межі періодів УСІХ цих проєктів.
    /// </summary>
    /// <param name="periodPolicyId">Політика.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Без межі навмисно: перелік — підстава для перевірки прав, і
    /// обрізаний перелік пропустив би проєкт без гранта.
    /// </remarks>
    public Task<IReadOnlyList<int>> ListProjectIdsUsingPolicyAsync(int periodPolicyId, CancellationToken ct);

    /// <summary>Період із <c>UPDLOCK</c> до кінця транзакції.</summary>
    public Task<Period?> LockAsync(int periodId, CancellationToken ct);

    /// <summary>
    /// ⛔ B158 (b10): блок рядка проєкту (<c>UPDLOCK, HOLDLOCK</c>) до кінця транзакції — перед добудовою календаря.
    /// </summary>
    /// <remarks>
    /// Календар детермінований (ключі періодів — з дат проєкту), тож два одночасні <c>GET …/periods</c> (або
    /// активація поруч) без блоку обидва бачили «періодів немає» і другий падав на <c>UQ_Period</c> — 500 на
    /// ЧИТАННІ. Під блоком другий чекає, перечитує проєкт (<see cref="FindProjectAsync"/> ПІСЛЯ блоку) і бачить
    /// періоди першого. Викликається лише в транзакції. Типова реалізація — без блоку: для підмін у тестах без бази.
    /// </remarks>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task LockProjectCalendarAsync(int projectId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>F328: the row of the project for its archiving: waits for every write that has asked "is it archived" and has not ended.</summary>
    /// <remarks>
    /// Those writes keep a shared lock (<c>IDocumentStore.IsProjectArchivedUnderLockAsync</c>), which the lock of
    /// <see cref="LockProjectCalendarAsync"/> lets pass. What the archiving judges is read after this call. Without a default on purpose:
    /// a store that doesn't lock would archive a year with a sheet nobody approved.
    /// </remarks>
    /// <param name="projectId">The project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task LockProjectForArchivingAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// The project with its periods and its policy as they are committed now: it waits for nobody, and nothing of it is saved.
    /// </summary>
    /// <remarks>To see whether the calendar needs any work before the row of the project is locked. The default is for stubs without a database.</remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> - no such project or policy: the caller goes the locked way, which names what is missing.</returns>
    public Task<ProjectCalendarCopy?> ReadCalendarCopyAsync(int projectId, CancellationToken ct) => Task.FromResult<ProjectCalendarCopy?>(null);

    /// <summary>Додає нові періоди календаря.</summary>
    public void AddRange(IEnumerable<Period> periods);

    /// <summary>Додає проєкт; ідентифікатор з'являється після збереження.</summary>
    public Task AddProjectAsync(Project project, CancellationToken ct);

    /// <summary>
    /// Стани періодів проєкту: <c>periodKey</c> → стан.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Конкретний період; <c>null</c> — усі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Окремо від <see cref="FindProjectAsync"/> навмисно: перевірка «чи не
    /// закритий період» не потребує ні документів, ні політики, ні поясу — а
    /// агрегат тягне їх усі. На запуску перерахунку повного року це різниця
    /// між одним запитом і завантаженням проєкту цілком.
    /// </remarks>
    public Task<IReadOnlyList<PeriodStateRef>> GetPeriodStatesAsync(
        int projectId, int? periodKey, CancellationToken ct);

    /// <summary>
    /// Межі періоду документа; <c>null</c> — такого періоду немає.
    /// </summary>
    /// <param name="documentId">Документ — через нього знаходиться проєкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Через ДОКУМЕНТ, а не просто за ключем: <c>PeriodKey</c> не унікальний
    /// глобально, і <c>202601</c> у місячному проєкті — січень, а в
    /// квартальному — перший квартал. Межі залежать від проєкту.
    /// </remarks>
    public Task<PeriodBounds?> FindPeriodBoundsAsync(
        long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: межі кількох періодів документа ОДНИМ запитом; періоду немає — його немає й у відповіді (як
    /// <c>null</c> у <see cref="FindPeriodBoundsAsync"/>).
    /// </summary>
    /// <remarks>Реалізація за замовчуванням — по запиту на період (тестові двійники).</remarks>
    public async Task<IReadOnlyDictionary<int, PeriodBounds>> FindPeriodBoundsOfPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var result = new Dictionary<int, PeriodBounds>();
        foreach (var periodKey in periodKeys.Distinct())
        {
            if (await FindPeriodBoundsAsync(documentId, periodKey, ct).ConfigureAwait(false) is { } bounds)
            {
                result[periodKey] = bounds;
            }
        }

        return result;
    }

    /// <summary>
    /// ЕФЕКТИВНИЙ стан періоду документа на поточну мить — той самий, що бачить
    /// рішення про запис (F-08); <c>null</c> — такого періоду немає.
    /// </summary>
    /// <param name="documentId">Документ — через нього знаходиться проєкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Заведений заради <c>IsLateEdit</c> (<c>D-70</c>), який до цього
    /// стояв літералом <c>false</c> у ВСІХ трьох місцях, де пишеться зміна
    /// комірки: <c>Period.IsLateEditWindow</c> існував і не мав жодного
    /// читача (директива №09 `W8` п.6). Наслідок — журнал, у якому пізніх
    /// правок не буває ніколи: правку в <c>Grace</c> і після <c>Reopen</c> не
    /// відрізнити від правки в строк, при тому що саме ця відмінність
    /// цікавить того, хто звіряє звітність.
    ///
    /// ⛔ X6-01: ефективний, а не збережений. Збережений просуває лише годинна
    /// задача станів; від межі <c>Grace</c> до її прогону доступ уже пускав
    /// правку як пізню, а позначка лягала <c>0</c>. Ефективний стан лише
    /// ВПЕРЕД від збереженого (<c>PeriodStateCalculator.Effective</c>), тож
    /// закритий період він не відкриває ніколи.
    ///
    /// ⚠ Окремо від <see cref="FindProjectAsync"/> з тієї самої причини, що й
    /// <see cref="GetPeriodStatesAsync"/>: на шляху запису комірок бюджет —
    /// 300 мс на 100 комірок, і завантаження агрегата проєкту з усіма
    /// періодами заради одного значення в нього не вкладається.
    /// </remarks>
    public Task<Ecr.Domain.Enums.PeriodState?> FindPeriodStateAsync(
        long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): те саме, що <see cref="FindPeriodStateAsync"/>, для кількох періодів документа одним зверненням
    /// (каскад споживача за ребром «рік» — 12 періодів). Ключ є для кожного запитаного періоду; <c>null</c> — періоду немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Ключі періодів.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Стан за ключем періоду.</returns>
    /// <remarks>Типова реалізація — по одному (тестові заглушки); справжня — <c>PeriodStore</c>, один запит.</remarks>
    public async Task<IReadOnlyDictionary<int, Ecr.Domain.Enums.PeriodState?>> FindPeriodStatesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var states = new Dictionary<int, Ecr.Domain.Enums.PeriodState?>();
        foreach (var key in periodKeys.Distinct())
        {
            states[key] = await FindPeriodStateAsync(documentId, key, ct).ConfigureAwait(false);
        }

        return states;
    }

    /// <summary>
    /// Чи є серед аркушів такий, що після <c>Reopen</c> ще не затверджений
    /// знову (ФВ-5.20a, <c>D-70</c> б): <c>ReopenedAt</c> заповнено й немає
    /// <c>Approved</c> пізнішого за нього.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefIds">Аркуші, у які пишуться комірки.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Окремо від <see cref="FindPeriodStateAsync"/>: <c>Reopen</c> АРКУША не
    /// змінює стану ПЕРІОДУ (період лишається <c>Open</c>), тож правка після
    /// нього не відрізнялася від правки в строк.
    /// </remarks>
    public Task<bool> HasReopenedSheetAsync(
        long documentId, IReadOnlyCollection<int> sheetDefIds, int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ D-603/D-118 (пакетний запис): <see cref="FindPeriodStateAsync"/> для багатьох документів одного періоду. Ключ є
    /// для кожного запитаного документа; <c>null</c> — періоду (чи документа) немає, як і поштучно.
    /// </summary>
    /// <param name="documentIds">Документи.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Типова реалізація — по одному (тестові заглушки); справжня — <c>PeriodStore</c>, один запит.</remarks>
    public async Task<IReadOnlyDictionary<long, Ecr.Domain.Enums.PeriodState?>> FindPeriodStatesOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var states = new Dictionary<long, Ecr.Domain.Enums.PeriodState?>();
        foreach (var documentId in documentIds.Distinct())
        {
            states[documentId] = await FindPeriodStateAsync(documentId, periodKey, ct).ConfigureAwait(false);
        }

        return states;
    }

    /// <summary>
    /// The months each document may not be typed into, by the rule of its template and with the months opened for one document alone; a month the project
    /// does not have counts as closed. The real store asks for all of them in one command.
    /// </summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyCollection<CalculationTarget>> FindClosedMonthsAsync(
        IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var closed = new List<CalculationTarget>();
        foreach (var period in periodKeys)
        {
            var states = await FindPeriodStatesOfDocumentsAsync(documentIds, period, ct).ConfigureAwait(false);
            closed.AddRange(states.Where(s => s.Value is null or Ecr.Domain.Enums.PeriodState.Closed)
                .Select(s => new CalculationTarget(s.Key, new Ecr.Domain.ValueObjects.PeriodKey(period))));
        }

        return closed;
    }

    /// <summary>
    /// ✎ D-603/D-118 (пакетний запис): <see cref="HasReopenedSheetAsync"/> для багатьох документів одного періоду —
    /// документи, у яких відповідь «так».
    /// </summary>
    /// <param name="sheetsOfDocuments">Документ → аркуші, у які пишуться комірки.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Типова реалізація — по одному; справжня — <c>PeriodStore</c>, один запит.</remarks>
    public async Task<IReadOnlySet<long>> DocumentsWithReopenedSheetAsync(
        IReadOnlyDictionary<long, IReadOnlyCollection<int>> sheetsOfDocuments, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheetsOfDocuments);
        var reopened = new HashSet<long>();
        foreach (var (documentId, sheetDefIds) in sheetsOfDocuments)
        {
            if (await HasReopenedSheetAsync(documentId, sheetDefIds, periodKey, ct).ConfigureAwait(false))
            {
                reopened.Add(documentId);
            }
        }

        return reopened;
    }

    /// <summary>
    /// <see cref="HasReopenedSheetAsync"/> для КОПІЇ аркуша (RS): стан саме цієї копії, не оригіналу.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefIds">Аркуші, у які пишуться комірки.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Типова реалізація (підміни у тестах) — «ні»; справжня — <c>PeriodStore</c>.</remarks>
    public Task<bool> HasReopenedSheetCopyAsync(
        long documentId, IReadOnlyCollection<int> sheetDefIds, int periodKey, long sheetCopyId, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// B69: чи проєкт архівований або архівується (<c>Status = Archived</c> чи <c>IsArchiving</c>); проєкту немає — ні.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Без типової реалізації навмисно: сторож архіву, який «за замовчуванням ні», мовчки вимикався б у кожному
    /// новому сховищі-декораторі.
    /// </remarks>
    public Task<bool> IsProjectArchivedOrArchivingAsync(int projectId, CancellationToken ct);

    /// <summary>A move of the project to another version of a template has begun and has not ended (the mark in <c>doc.Project</c>).</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> IsVersionMoveUnfinishedAsync(int projectId, CancellationToken ct);

    /// <summary>B69: те саме, що <see cref="IsProjectArchivedOrArchivingAsync"/>, для проєкту документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> IsDocumentProjectArchivedOrArchivingAsync(long documentId, CancellationToken ct);

    /// <summary>What the periods of the document's project are; <c>null</c> - there is no such document, or the store does not say (test doubles).</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<Ecr.Domain.Enums.PeriodKind?> FindPeriodKindAsync(long documentId, CancellationToken ct)
        => Task.FromResult<Ecr.Domain.Enums.PeriodKind?>(null);

    /// <summary>The same for many documents, in one command; a document that is gone is not in the answer.</summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<long, Ecr.Domain.Enums.PeriodKind>> FindPeriodKindsAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<long, Ecr.Domain.Enums.PeriodKind>>(new Dictionary<long, Ecr.Domain.Enums.PeriodKind>());

    /// <summary>
    /// ✎ integ-calc-trigger-batch (D-118, пакет): <see cref="IsDocumentProjectArchivedOrArchivingAsync"/> для багатьох
    /// документів — ті, чий проєкт архівований або архівується.
    /// </summary>
    /// <param name="documentIds">Документи.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Документи з відповіддю «так».</returns>
    /// <remarks>Типова реалізація — поштучне правило (не «ні»: сторож архіву не вимикається мовчки); справжня — <c>PeriodStore</c>, один запит.</remarks>
    public async Task<IReadOnlySet<long>> DocumentsWithArchivedProjectAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var archived = new HashSet<long>();
        foreach (var documentId in documentIds.Distinct())
        {
            if (await IsDocumentProjectArchivedOrArchivingAsync(documentId, ct).ConfigureAwait(false))
            {
                archived.Add(documentId);
            }
        }

        return archived;
    }

    /// <summary>
    /// ✎ recalc-window (план 12.12, §6 п. 2): ЧИННИЙ стан вікна проєкту документа для перерахунку — те саме правило
    /// (<c>RecalculationWritePolicy.WindowOf</c> над вікном із <see cref="IProjectWindowResolver"/>), яким гейтить задача.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Документа немає — <c>Open</c> (відмовляти нічим; «не знайдено» скаже свій шлях).</returns>
    /// <remarks>
    /// ⚠ Продуктивність: справжнє сховище запам'ятовує стан вікна на час життя свого екземпляра (запит чи прогін) із
    /// того самого рядка, яким читає стан періоду (<see cref="FindPeriodStateAsync"/>, <see cref="FindEvaluationStateAsync"/>,
    /// <see cref="FindPeriodStatesAsync"/>), тож виклик ПІСЛЯ будь-якого з них нового запиту не робить (шлях правки комірки).
    /// </remarks>
    public Task<Calculations.RecalculationWindowState> FindRecalculationWindowAsync(long documentId, CancellationToken ct);

    /// <summary>✎ recalc-window: те саме для проєкту (кнопка «Перерахувати проєкт»). Проєкту немає — <c>Open</c>.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Calculations.RecalculationWindowState> FindProjectRecalculationWindowAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// fx-cascade-skips-closed-months: the projects whose recalculation window is open, by the rule of
    /// <see cref="FindProjectRecalculationWindowAsync"/>: for selecting many documents in one query.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Project ids; the default (test doubles) - none.</returns>
    public Task<IReadOnlyList<int>> ListProjectsInRecalculationWindowAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>
    /// ✎ D-575: ефективний стан періоду документа (як <see cref="FindPeriodStateAsync"/>) разом з ознакою «період ще не
    /// відкрито» — формули такого періоду не обчислюються (<c>RecalculationService</c>).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>null</c> — періоду немає в календарі проєкту.</returns>
    /// <remarks>
    /// ⚠ Один запит — той самий, що <see cref="FindPeriodStateAsync"/>: перерахунок бере звідси і стан для
    /// <c>IsLateEdit</c>, тож кількість звернень прогону не зростає. ⚠ «Не відкрито» — лише в АКТИВНОМУ проєкті:
    /// у чернетці всі періоди <c>Scheduled</c> за побудовою (життєвий цикл періодів ще не йде), і формули там
    /// рахуються, як і доти.
    /// </remarks>
    public Task<PeriodEvaluationState?> FindEvaluationStateAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// May a recalculation write into this month NOW - read inside the write transaction with a shared lock on the period's row and
    /// on the document's own "month is open" exception, held to its end: closing either waits for the commit, other writers of
    /// the month do not. With <paramref name="allowClosed"/> - a plain read, nothing is held.
    /// The rule is the one the recalculation job starts with: refused for a closed month outside the project window and for an
    /// archived (archiving) project. One command.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="allowClosed">
    /// A closed month may be written: administrator bypass (AC-45), a user's own edit, the submit lock. An archive never may.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see cref="Calculations.RecalculationWriteDenial.None"/> - write; no such period - write, as at the start, unless archived.</returns>
    /// <remarks>Lock order: the document structure, the sheets, then the period row - closing takes no sheet, so no cycle.</remarks>
    public Task<Calculations.RecalculationWriteDenial> HoldForRecalculationAsync(
        long documentId, int periodKey, bool allowClosed, CancellationToken ct);
}

/// <summary>✎ D-575: стан періоду для перерахунку формул.</summary>
/// <param name="State">Ефективний стан (з винятком документа), як <see cref="IPeriodStore.FindPeriodStateAsync"/>.</param>
/// <param name="AwaitingOpen">Період активного проєкту ще не відкрито (<c>Scheduled</c>): формули не обчислюються.</param>
/// <param name="HasApprovedSheet">Some sheet of the document is approved in the period: only then the recalculation asks which.</param>
public sealed record PeriodEvaluationState(Ecr.Domain.Enums.PeriodState State, bool AwaitingOpen, bool HasApprovedSheet = false);

/// <summary>Стан одного періоду.</summary>
/// <param name="PeriodKey">Ключ періоду (R-A6).</param>
/// <param name="State">Стан; <c>Closed</c> блокує перерахунок (ФВ-9.7).</param>
public sealed record PeriodStateRef(int PeriodKey, Ecr.Domain.Enums.PeriodState State);

/// <summary>Межі періоду — те, з чого рахується його тривалість.</summary>
/// <param name="PeriodStart">Перший день.</param>
/// <param name="PeriodEnd">Останній день.</param>
/// <remarks>
/// ⚠ Саме межі, а не <c>PeriodKey</c>. Вивести тривалість із ключа неможливо:
/// <c>PeriodKey = Year*100 + Sequence</c> (R-A6), і для квартального проєкту
/// <c>202602</c> — це другий КВАРТАЛ, а не лютий. Тлумачити <c>Sequence</c> як
/// місяць означало б поділити на 28 днів замість 91 — усі <c>г/с</c> у звіті
/// стали б утричі більшими (ФВ-16.11a, D-112).
/// </remarks>
public sealed record PeriodBounds(DateOnly PeriodStart, DateOnly PeriodEnd)
{
    /// <summary>
    /// The calendar month of a period of one month; <c>null</c> - it is longer. The number of a period is not its month: 2 is also the second quarter.
    /// </summary>
    public int? SingleMonth
        => PeriodStart.Year == PeriodEnd.Year && PeriodStart.Month == PeriodEnd.Month ? PeriodStart.Month : null;
}

/// <summary>A project with its periods and its policy that belongs to no unit of work: changing it saves nothing.</summary>
/// <param name="Project">Project, periods loaded.</param>
/// <param name="Policy">Its policy.</param>
public sealed record ProjectCalendarCopy(Project Project, PeriodPolicy Policy);

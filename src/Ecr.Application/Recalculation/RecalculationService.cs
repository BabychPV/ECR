using Ecr.Domain.Abstractions;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Інкрементний перерахунок формул шаблону.
/// </summary>
/// <remarks>
/// Результати **формул шаблону** матеріалізуються в <c>doc.CellValue</c> з
/// <c>IsCalculated = 1</c>. Результати **методологій** сюди не потрапляють —
/// вони живуть у <c>calc.CalculationResult</c> (D-69). Плутати ці два шляхи
/// не можна.
/// </remarks>
public sealed partial class RecalculationService(
    ICellStore cellStore,
    IRowStore rowStore,
    IPeriodStore periods,
    IMetadataCache metadata,
    ITemplateVersionStore versions,
    IFormulaEngine formulaEngine,
    IUnitCatalog unitCatalog,
    IRegistryStore registryStore,
    IDocumentHeaderStore headers,
    IAuditWriter audit,
    IClock clock,
    IUnitOfWork uow,

    // ⛔ Спільне блокування кожного аркуша, у який пише прогін, першою дією
    // транзакції запису, і стан аркуша, прочитаний ПІД ним
    // (`SubmitRecalculationRaceTests`) — той самий механізм, що в
    // `PatchCellsHandler`. Без нього перерахунок, що перетинався з поданням,
    // переписував обчислені числа вже поданого аркуша повз зріз подання.
    ISheetEditGate sheetGate,

    // D-230: хук зв'язків Rollup. Необов'язковий: прямі `new RecalculationService(...)` у тестах його не
    // передають, DI підставляє `RelationRecalculator`.
    Calculations.IRelationRecalculator? relationRecalculator = null,

    // ФВ-0.2: куди писати попередження про діапазон, розкритий за поточним порядком попри збережений
    // граф (`SliceEvaluationContext`). Необов'язковий: без нього лишається лічильник
    // `ecr.recalc.range_fallback`; DI підставляє `ILogger<RecalculationService>`.
    Microsoft.Extensions.Logging.ILogger<RecalculationService>? logger = null,

    // LP-40: знімок довідників для форм REG* у формулах шаблону (REGFIND/REGONE/агрегати). Необов'язковий:
    // прямі `new RecalculationService(...)` у тестах його не передають (REG* тоді #REF, як і раніше);
    // DI підставляє `RegistrySnapshotLoader`.
    IRegistrySnapshotLoader? registrySnapshots = null,

    // Q-17: власність введених комірок таблиць «місяці в колонках». Необов'язковий: прямі `new RecalculationService(...)`
    // у тестах його не передають; DI підставляє роутер, а вимкнений прапор (за замовчуванням) означає «не застосовується».
    IMonthColumnRouter? monthRouter = null,

    // ✎ D-461: позначки «ручне значення замість формули». Необов'язковий: прямі `new RecalculationService(...)` у тестах
    // його не передають (ручних значень тоді немає); DI підставляє сховище.
    IFormulaOverrideStore? formulaOverrides = null,

    // RPT-STABLE Part B: збережена мапа перейменування колонок (псевдонім на межі версій). Необов'язковий: без нього
    // колонка зі зміненим кодом на межі версій не знаходиться (NULL), як і колонка, якої немає.
    IColumnRenameMap? columnRenames = null,

    // SHEETNAME(): назви груп і копії аркушів документа — читаються лише коли формула версії згадує SHEETNAME
    // (`SheetDisplayNames.MayUse`). Необов'язковий: без нього SHEETNAME() дає назву аркуша шаблону.
    IDocumentSheetCopyStore? sheetCopies = null,

    // ✎ C-1 (D-475): стан помилок формул. Необов'язковий: прямі `new RecalculationService(...)` у тестах його не
    // передають (тоді стан не читається й не пишеться, але залежні від помилки однаково не перераховуються).
    IFormulaErrorStore? formulaErrors = null,

    // ✎ hse400-direct-ref P1: значення документа-джерела ПРОЄКТУ документа прогону для DOCVALUE. Необов'язковий: без
    // нього DOCVALUE дає «немає даних» (null, причина «немає проєкту»); DI підставляє SourceDocumentReader.
    ISourceDocumentValues? sourceDocuments = null,

    // Old manual marks that could not be moved at the start: nothing is recalculated over them. Optional in direct tests.
    IManualMarkProtection? manualMarks = null,

    // fx-month-rows-two-numbers: states of the sheets in the months of a year table that holds its months in rows. Optional in direct tests.
    IWorkflowStore? workflow = null,

    // fx-shared-number-of-approved-months: what changed since an approval. Optional in direct tests: then everything counts as changed.
    ISharedReadChanges? sharedReadChanges = null) : ISubmitRecalculation
{
    /// <summary>
    /// LP-40: джерела знімків довідників цього екземпляра сервісу (скоуп = один прогін задачі чи запит):
    /// читання БД — раз на набір довідників, знімок на дату — у пам'яті раз на (набір, бізнес-дата).
    /// </summary>
    private readonly TemplateRegistrySnapshots _templateSnapshots = new();

    /// <summary>✎ C-5: дефолти колонок версії як значення незаповнених комірок (02b §6.3).</summary>
    private readonly ColumnDefaultValues _columnDefaults = new(metadata, registryStore);

    /// <summary>Автор обчислених значень: їх ставить система, а не людина.</summary>
    /// <remarks>
    /// ⚠ Нуль тут не «невідомо хто», а «не людина». Підставити сюди того, хто
    /// правив комірку, означало б записати в аудит, що він власноруч ввів
    /// число, якого не вводив.
    /// </remarks>
    private const int SystemUserId = 0;

    /// <summary>Скільки чекати перед крос-аркушним rollup.</summary>
    /// <remarks>
    /// ⚠ Rollup через аркуш НЕ рахується синхронно: зміна однієї комірки
    /// тягне ланцюг по всьому документу, і користувач чекав би на кожному
    /// натисканні Tab. Відкладення на ~300 мс склеює серію правок в один
    /// перерахунок — саме так, як їх і робить людина.
    /// </remarks>
    public TimeSpan RollupDebounce { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Формули, які треба перерахувати відкладено.</summary>
    /// <remarks>Наповнюється під час прогону; спорожняється планувальником.</remarks>
    public IReadOnlyCollection<int> DeferredRollups => _deferred;

    private readonly HashSet<int> _deferred = [];

    /// <summary>
    /// Забирає відкладені rollup-формули **у порядку обчислення** і спорожняє
    /// набір.
    /// </summary>
    /// <param name="plan">План перерахунку, зафіксований при публікації.</param>
    /// <remarks>
    /// ⛔ Сортування тут — не косметика (аудит 2026-09-16, §1.2). До цього
    /// відкладені rollup брались прямо з <c>HashSet&lt;int&gt;</c> і
    /// конкатенувались до вже відсортованого <c>affected</c> БЕЗ сортування.
    /// <c>Evaluate()</c> пише результат кожної формули у СПІЛЬНИЙ словник
    /// <c>values</c>, який читають наступні формули, тож порядок задає, які
    /// числа вони прочитають. Дві взаємозалежні крос-аркушні rollup-формули в
    /// одному проході (аркуш підсумків, що згортає два проміжні rollup-аркуші):
    /// якщо порядок перебору hash-set поставить «нижню» першою, вона прочитає
    /// ЗАСТАРІЛЕ значення «верхньої» — неправильне число, яке саме не
    /// виправиться до наступної незв'язаної правки.
    /// <para>
    /// Порядок береться з ПУБЛІКАЦІЇ (<c>plan.EvaluationOrder</c>), той самий,
    /// що й у <see cref="Plan"/> (крок 4): будувати топологічний порядок на
    /// кожен запит бюджет не передбачає (ФВ-9.4).
    /// </para>
    /// </remarks>
    public IReadOnlyList<int> TakeDeferredRollups(RecalculationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var rollups = _deferred.ToList();
        rollups.Sort((a, b) => plan.EvaluationOrder(a).CompareTo(plan.EvaluationOrder(b)));
        _deferred.Clear();

        return rollups;
    }

    /// <summary>Визначає, ЩО і в якому порядку перераховувати.</summary>
    /// <param name="dirty">Змінені комірки.</param>
    /// <param name="plan">План перерахунку, зафіксований при публікації.</param>
    /// <returns>Формули в порядку обчислення — ті, що рахуються зараз.</returns>
    public IReadOnlyList<int> Plan(DirtySet dirty, RecalculationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(dirty);
        ArgumentNullException.ThrowIfNull(plan);

        if (dirty.IsEmpty)
        {
            return [];
        }

        // 1. Зворотний індекс: які формули залежать від змінених комірок.
        var affected = new HashSet<int>();
        foreach (var seed in dirty.Seeds)
        {
            foreach (var formulaId in plan.DependentsOf(seed))
            {
                affected.Add(formulaId);
            }
        }

        // 2. Транзитивне розкриття, поки набір не перестане рости: формула,
        //    яка читає результат іншої формули, теж стає брудною.
        var growing = true;
        while (growing)
        {
            growing = false;
            foreach (var formulaId in affected.ToList())
            {
                foreach (var dependent in plan.DependentsOfFormula(formulaId))
                {
                    if (affected.Add(dependent))
                    {
                        growing = true;
                    }
                }
            }
        }

        // 3. Крос-аркушні rollup відкладаються, решта рахується зараз.
        //    Формули IsSnapshot не перераховуються каскадом НІКОЛИ: знімок на
        //    те й знімок, що зафіксував стан на момент подання.
        var now = new List<int>();
        foreach (var formulaId in affected)
        {
            if (plan.IsSnapshot(formulaId))
            {
                continue;
            }

            if (plan.IsCrossSheet(formulaId))
            {
                _deferred.Add(formulaId);
                continue;
            }

            now.Add(formulaId);
        }

        // 4. Порядок БЕРЕТЬСЯ з публікації, а не будується щоразу: сортувати
        //    граф на кожен запит — витрата, якої бюджет не передбачає (ФВ-9.4).
        now.Sort((a, b) => plan.EvaluationOrder(a).CompareTo(plan.EvaluationOrder(b)));
        return now;
    }

    /// <summary>L2: нове сховище спільних читань для одного проходу перерахунку документа.</summary>
    public RecalculationSharedLoad NewSharedLoad() => new(rowStore, versions, cellStore as IOwnerReadSession);

    /// <summary>
    /// PR3 review: an owner-read session for a multi-period pass (a chain step over its periods) — the owner year is prefetched
    /// once; <c>null</c> when the store does not cache owners.
    /// </summary>
    /// <returns>Session end token, or <c>null</c>.</returns>
    public IDisposable? BeginMultiPeriodOwnerSession()
        => (cellStore as IOwnerReadSession)?.BeginOwnerReadSession(prefetchYear: true);

    /// <summary>C05: what the open session has read of the owners is read again; see <see cref="IOwnerReadSession.ForgetOwnerReads"/>.</summary>
    public void ForgetOwnerReads() => (cellStore as IOwnerReadSession)?.ForgetOwnerReads();

    /// <summary>
    /// Перераховує залежне піддерево і записує результати.
    /// </summary>
    /// <param name="tableInstanceId">Екземпляр таблиці, у якому сталася правка.</param>
    /// <param name="dirty">Змінені комірки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="changedColumns">
    /// WW-03: куди скласти колонки (таблиця, колонка), змінені цим прогоном — насіння й похідні, —
    /// щоб поставити перерахунок у періоди-читачі; <c>null</c> — не збирати.
    /// </param>
    /// <returns>Скільки комірок перераховано.</returns>
    /// <remarks>
    /// ⛔ Метод був заглушкою — <c>return Task.CompletedTask</c>. Це і є
    /// <c>A7-63</c> у своїй найтихішій формі: правка комірки не міняла
    /// жодного похідного числа, і жодна помилка про це не повідомляла.
    ///
    /// ⚠ Формула, результат якої НЕ можна обчислити чесно, не рахується
    /// зовсім: краще старе число з відомою причиною, ніж нове й неправильне.
    /// Таких випадків два, і обидва названі: знімок (<c>IsSnapshot</c>) і
    /// крос-аркушний rollup (<c>IsCrossSheet</c>, відкладається, а не
    /// пропускається). Предикат динамічного діапазону був третім до директиви
    /// №11 (T12, `#26`) — <see cref="SliceEvaluationContext.Read"/> тепер уміє
    /// його обчислити, і виключення нижче зняте.
    /// </remarks>
    /// <param name="approverEditSheets">
    /// ✎ D-442: подані аркуші, у яких насіння прогону — правка погоджувача поточного кроку (перевірена під
    /// блокуванням у <c>PatchCellsHandler</c>). Лише ці аркуші прогін пише попри <c>Submitted</c> (див.
    /// <see cref="EnterSheetsAsync"/>); <c>null</c>/порожньо — подані пропускаються всі, як і доти.
    /// </param>
    /// <param name="inputColumns">
    /// Q-17: куди скласти колонки НАСІННЯ (введені комірки, не похідні) — з них постановник визначає, чи є серед них
    /// стовпці з чужим власником, чиї читачі в інших екземплярах року треба перерахувати; <c>null</c> — не збирати.
    /// </param>
    /// <param name="shared">L2: спільні читання проходу (екземпляри, залежності); <c>null</c> — читати напряму.</param>
    /// <param name="submittedWritten">
    /// ✎ B79 (правило людини 07.11: «пропускати лише погоджені; подані — з позначкою»): каскад пише й ПОДАНІ аркуші,
    /// затверджені — ніколи (<see cref="EnterSheetsAsync"/>). Сюди складаються подані аркуші (аркуш × копія), у які
    /// прогін справді записав (крім правки погоджувача, D-442), — їм викликач ставить позначку «перераховано після
    /// подання»; <c>null</c> — не збирати.
    /// </param>
    /// <param name="submittedYearWritten">
    /// ✎ B79: річна розкладка — ПОДАНІ місяці року (ключ періоду × аркуш), коли прогін записав НЕ-МІСЯЧНУ комірку аркуша
    /// (вона живе в якорі, а пишеться за агрегатом року, B60): число, яке бачить погоджувач кожного поданого місяця,
    /// змінилось — позначка йому, а не лише періоду прогону; <c>null</c> — не збирати.
    /// </param>
    public async Task<int> RecalculateAsync(
        long tableInstanceId, DirtySet dirty, CancellationToken ct,
        HashSet<(int TableDefId, int ColumnDefId)>? changedColumns = null,
        IReadOnlySet<int>? approverEditSheets = null,
        HashSet<(int TableDefId, int ColumnDefId)>? inputColumns = null,
        RecalculationSharedLoad? shared = null,
        HashSet<(int SheetDefId, long? CopyId)>? submittedWritten = null,
        HashSet<(int PeriodKey, int SheetDefId)>? submittedYearWritten = null)
    {
        ArgumentNullException.ThrowIfNull(dirty);

        // ⛔ Порожнє насіння — це «нема чого рахувати», а НЕ «перерахувати
        // все». На шляху правки комірки зворотне прочитання перетворило б
        // кожне натискання Tab на прогін по всьому документу. Повний
        // перерахунок має власний вхід — <see cref="RecalculateAllAsync"/>.
        if (dirty.IsEmpty)
        {
            return 0;
        }

        var instance = await rowStore.ResolveTableInstanceAsync(tableInstanceId, ct).ConfigureAwait(false);

        // allowClosed: the user's own edit was allowed when it was written, so its formulas follow even if the month closes in
        // between (AC-3) - refused, the closed month would keep the new input next to the old formula for good. Only cells of
        // THIS month that depend on the edit; readers in other months go through RecalculateFromOtherPeriodsAsync and are
        // refused in a closed month. Do not "fix" this to false. An archive and an approved sheet are refused here too.
        // RS: правка комірки копії — «вид» цієї копії (instance.SheetCopyId), правка оригіналу — оригінал.
        return await RunAsync(
                instance, dirty, ct, changedColumns: changedColumns, approverEditSheets: approverEditSheets,
                inputColumns: inputColumns, shared: shared, writeSubmitted: true,
                submittedWritten: submittedWritten, submittedYearWritten: submittedYearWritten, allowClosed: true)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// WW-03: перераховує формули періоду, які читають ІНШИЙ період документа
    /// (<c>[Period:-N]</c>, <c>[Period:#k]</c>), після того як там змінилися наведені колонки.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період-читач, який перераховується.</param>
    /// <param name="sources">Що змінилося: період-джерело (номер у році), таблиця, колонка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="changedColumns">Куди скласти колонки, змінені цим прогоном (для наступного fan-out).</param>
    /// <param name="shared">L2: спільні читання проходу; <c>null</c> — читати напряму.</param>
    /// <param name="submittedWritten">
    /// ✎ B79 (правило людини 07.11): період-читач пише й ПОДАНІ аркуші, затверджені — ніколи; сюди — подані аркуші, у які
    /// прогін записав (для позначки «перераховано після подання»); <c>null</c> — не збирати.
    /// </param>
    /// <param name="submittedYearWritten">✎ B79: подані місяці року при записі не-місячної комірки (див. <see cref="RecalculateAsync"/>).</param>
    /// <returns>Скільки комірок перераховано.</returns>
    /// <remarks>
    /// ⛔ Це G2 із дизайну WW-03: залежність із ненульовим зсувом не входить у зворотний індекс
    /// плану (правка періоду k не «брудна» для формул періоду m у ТІЄЇ Ж таблиці комірок). Міст —
    /// цей вхід: цілі = формули з міжперіодним ребром на змінену колонку плюс їхні залежні в
    /// межах періоду. Закриті періоди тут НЕ перевіряються — це робить постановник (fan-out) і
    /// задача перед стартом; затверджений аркуш не пишеться, як у всіх входах (<see cref="EnterSheetsAsync"/>).
    /// </remarks>
    public async Task<int> RecalculateFromOtherPeriodsAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<CrossPeriodSource> sources, CancellationToken ct,
        HashSet<(int TableDefId, int ColumnDefId)>? changedColumns = null,
        RecalculationSharedLoad? shared = null,
        HashSet<(int SheetDefId, long? CopyId)>? submittedWritten = null,
        HashSet<(int PeriodKey, int SheetDefId)>? submittedYearWritten = null)
    {
        ArgumentNullException.ThrowIfNull(sources);

        if (sources.Count == 0)
        {
            return 0;
        }

        var instances = shared is null
            ? await rowStore.GetTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false)
            : await shared.InstancesAsync(documentId, periodKey, ct).ConfigureAwait(false);

        var written = 0;
        foreach (var (representative, _) in ScopeRepresentatives(instances, ScopeFilter.All))
        {
            written += await RunAsync(
                    representative, dirty: null, ct, sheetDefId: null, heldSheet: null, instances,
                    changedColumns, sources, shared: shared, writeSubmitted: true,
                    submittedWritten: submittedWritten, submittedYearWritten: submittedYearWritten, allowClosed: false)
                .ConfigureAwait(false);
        }

        return written;
    }

    /// <summary>
    /// fx-copy-reads-edited-sheet: an edit of a sheet has changed columns of originals, and formulas of COPIES of other sheets read them in the
    /// same month. A pass of the original writes no copy, so each copy that reads one of the columns gets a pass of its own.
    /// </summary>
    /// <remarks>
    /// Only formulas that read a table outside their own sheet: inside it a copy reads itself, and that did not change. Without copies, or when
    /// no formula of a copied sheet reads a changed column, nothing is asked of the database.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the edit.</param>
    /// <param name="changed">Columns of originals that the pass of the original has changed.</param>
    /// <param name="shared">Reads of the job.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="changedColumns">Gets the columns changed in the copies: other months may read them.</param>
    /// <param name="submittedWritten">Gets the submitted copies that were written.</param>
    /// <param name="eachCopy">Runs the pass of one copy: the job decides there whether a busy copy holds up the others; <c>null</c> - it does.</param>
    /// <returns>Number of cells written.</returns>
    public async Task<int> RecalculateCopiesReadingAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed, RecalculationSharedLoad shared,
        CancellationToken ct, HashSet<(int TableDefId, int ColumnDefId)>? changedColumns = null,
        HashSet<(int SheetDefId, long? CopyId)>? submittedWritten = null, Func<Func<Task<int>>, Task<int>>? eachCopy = null)
    {
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(shared);
        if (changed.Count == 0)
        {
            return 0;
        }

        var instances = await shared.InstancesAsync(documentId, periodKey, ct).ConfigureAwait(false);
        var written = 0;
        foreach (var ofVersion in instances.Where(i => i.SheetCopyId is not null).GroupBy(i => i.TemplateVersionId).OrderBy(g => g.Key))
        {
            var snapshot = await metadata.GetAsync(ofVersion.Key, ct).ConfigureAwait(false);
            var index = RecalculationPlanBuilder.SnapshotIndex.For(snapshot);
            var rollups = snapshot.HasActiveRollupOrCheck
                ? SheetCopyReaders.RollupsOf(await shared.RelationsAsync(ofVersion.Key, ct).ConfigureAwait(false), snapshot)
                : [];
            var readers = SheetCopyReaders.Of(await shared.DependenciesAsync(ofVersion.Key, ct).ConfigureAwait(false), changed, index, rollups);
            if (readers.Count == 0)
            {
                continue;
            }

            var sheets = readers.Select(id => index.Formulas[id].Table.SheetDefId).ToHashSet();
            var copies = ofVersion.Where(i => index.Tables.TryGetValue(i.TableDefId, out var table) && sheets.Contains(table.SheetDefId))
                .GroupBy(i => i.SheetCopyId).OrderBy(g => g.Key).ToList();
            var pass = new CopyPass(readers, copies.Select(g => g.Key!.Value).ToHashSet(), shared, rowStore, cellStore);
            foreach (var copy in copies)
            {
                // Added only once the copy is written: one that is put off has changed nothing.
                var ofCopy = new HashSet<(int TableDefId, int ColumnDefId)>();
                var submittedCopy = new HashSet<(int SheetDefId, long? CopyId)>();
                var inCopy = eachCopy is null ? await PassAsync().ConfigureAwait(false) : await eachCopy(PassAsync).ConfigureAwait(false);
                if (inCopy > 0)
                {
                    written += inCopy;
                    changedColumns?.UnionWith(ofCopy);
                    submittedWritten?.UnionWith(submittedCopy);
                }

                Task<int> PassAsync() => RunAsync(
                    copy.First(), dirty: null, ct, sheetDefId: null, heldSheet: null, instances, ofCopy,
                    shared: shared, writeSubmitted: true, submittedWritten: submittedCopy, allowClosed: true, copyPass: pass);
            }
        }

        return written;
    }

    /// <summary>
    /// RS: по одному представнику на (версія шаблону × «вид»): оригінал і кожна копія документа рахуються окремо,
    /// бо кожна має власні екземпляри таблиць свого аркуша.
    /// </summary>
    private static IEnumerable<(TableInstanceRef Representative, long? CopyId)> ScopeRepresentatives(
        IReadOnlyList<TableInstanceRef> instances, ScopeFilter filter)
    {
        foreach (var group in instances.GroupBy(i => i.TemplateVersionId).OrderBy(g => g.Key))
        {
            foreach (var byCopy in group.GroupBy(i => i.SheetCopyId).OrderBy(g => g.Key ?? 0))
            {
                if (filter.Includes(byCopy.Key))
                {
                    yield return (byCopy.First(), byCopy.Key);
                }
            }
        }
    }

    /// <summary>
    /// Перераховує ВСІ формули шаблону документа за період, а не лише
    /// залежні від щойно змінених комірок.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetDefId">
    /// Аркуш; <c>null</c> — увесь документ. Звужує лише ЦІЛІ запису (формули,
    /// чия таблиця належить цьому аркушу) — читання лишається на весь документ,
    /// бо формула аркуша має право читати сусідній (Q-331, `RecalculationJob`).
    /// </param>
    /// <param name="changedColumns">WW-03: куди скласти змінені колонки; <c>null</c> — не збирати.</param>
    /// <param name="writeSubmitted">✎ UAT-recalc-ux: писати й ПОДАНІ аркуші (✎ B79: кожен прогін <c>RecalculationJob</c> і каскад); затверджені — ніколи.</param>
    /// <returns>Скільки комірок перераховано.</returns>
    /// <remarks>
    /// ⛔ Окремий метод, а НЕ прапорець на <see cref="RecalculateAsync"/>.
    /// Прапорець довелося б поєднати з порожнім <see cref="DirtySet"/>, тобто
    /// зробити «порожньо» значущим значенням — рівно та двозначність
    /// «немає / порожньо», яку в цьому дереві вже виправляли одного разу
    /// (<c>D2-332</c>, `SaveMethodologyFormulaRequest.ArgumentsCsv`). Тут вона
    /// коштувала б дорожче: помилка означала б повний перерахунок документа
    /// на кожну правку комірки.
    ///
    /// ⛔ Існує, бо формула шаблону перераховується ЛИШЕ від запису в комірку
    /// (<c>PatchCellsHandler</c>). Формула, додана або змінена в шаблоні ПІСЛЯ
    /// того, як дані вже введені, не перераховувалася б ніколи — і методологія
    /// порахувала б свій результат зі застарілих входів
    /// (<c>CalculationInputBuilder</c> читає той самий <c>doc.CellValue</c>),
    /// видавши новий прогін із новою контрольною сумою від старих чисел.
    ///
    /// ⚠ Знімки (<c>IsSnapshot</c>) не перераховуються і тут: знімок на те й
    /// знімок, що зафіксував стан на момент подання. Крос-аркушні rollup,
    /// навпаки, рахуються ОДРАЗУ — цей прогін уже фоновий, і відкласти
    /// означало б не порахувати ніколи.
    /// </remarks>
    /// <param name="submittedWritten">
    /// ✎ B79: куди скласти ПОДАНІ аркуші (аркуш × копія), у які прогін справді записав хоч одну комірку (незмінене
    /// значення не пишеться, <see cref="Evaluate"/>); <c>null</c> — не збирати. З цього набору викликач ставить позначку
    /// «перераховано після подання» (<see cref="SubmittedSheetChanges"/>).
    /// </param>
    /// <param name="submittedYearWritten">✎ B79: подані місяці року при записі не-місячної комірки (див. <see cref="RecalculateAsync"/>).</param>
    /// <param name="writeApproved">✎ B80 N5 (D-554): писати й ЗАТВЕРДЖЕНІ аркуші — лише явне перекриття адміністратора (<c>Calculation.RecalculateApprovedDependents</c>); інакше затверджені не пишуться ніколи.</param>
    /// <param name="allowClosed">The run may write a closed month outside the project window (administrator bypass, AC-45).</param>
    public Task<int> RecalculateAllAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct, int? sheetDefId = null,
        HashSet<(int TableDefId, int ColumnDefId)>? changedColumns = null, bool writeSubmitted = false,
        HashSet<(int SheetDefId, long? CopyId)>? submittedWritten = null,
        HashSet<(int PeriodKey, int SheetDefId)>? submittedYearWritten = null,
        bool writeApproved = false, bool allowClosed = false)
        => RecalculateDocumentAsync(
            documentId, periodKey, sheetDefId, heldSheet: null, ScopeFilter.All, ct, changedColumns, writeSubmitted,
            submittedWritten: submittedWritten, submittedYearWritten: submittedYearWritten,
            writeApproved: writeApproved, allowClosed: allowClosed);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий повний прогін, звужений до аркуша (<c>Q-331</c>), з однією
    /// різницею: спільного блокування ЦЬОГО аркуша прогін не бере — викликач
    /// (<c>SubmitSheetHandler</c>) уже тримає виняткове в тій самій транзакції
    /// (<see cref="EnterSheetsAsync"/>). Стан аркуша теж не перевіряється:
    /// подання саме переводить аркуш у <c>Submitted</c> і відмовить, якщо стан
    /// не той (<c>ApprovalState.Submit</c>), — тоді відкотиться й цей запис.
    /// </remarks>
    public Task<int> RecalculateSheetUnderSubmitLockAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct, long? sheetCopyId = null)
        => RecalculateDocumentAsync(
            documentId, periodKey, sheetDefId, heldSheet: (sheetDefId, sheetCopyId), ScopeFilter.Of(sheetCopyId), ct,
            allowClosed: true); // see RecalculateSheetForSubmitAsync

    /// <inheritdoc />
    public async Task<IReadOnlyList<FormulaErrorCell>> RecalculateSheetForSubmitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct, long? sheetCopyId = null)
    {
        // allowClosed: submit and approval decide themselves, by the access rules, whether the month takes the action, and hold the
        // sheet exclusively here. A period check would let the action pass and leave its numbers out. Do not "fix" this to false;
        // an archive is refused here too.
        var errors = new List<FormulaErrorCell>();
        var otherMonths = new HashSet<(int PeriodKey, int SheetDefId)>();
        await RecalculateDocumentAsync(
                documentId, periodKey, sheetDefId, heldSheet: (sheetDefId, sheetCopyId), ScopeFilter.Of(sheetCopyId), ct,
                errorSink: errors, submittedYearWritten: otherMonths, allowClosed: true)
            .ConfigureAwait(false);
        if (otherMonths.Count > 0)
        {
            await MarkSubmittedMonthsAsync(documentId, periodKey, otherMonths, ct).ConfigureAwait(false);
        }

        return errors;
    }

    /// <summary>
    /// A new number of the year is shown by the other submitted months too: their approvers are told, as after a job. The job of the edit
    /// finds the number already there and would tell nobody. In the transaction of the caller, with the number itself.
    /// </summary>
    private async Task MarkSubmittedMonthsAsync(
        long documentId, PeriodKey ofRun, HashSet<(int PeriodKey, int SheetDefId)> months, CancellationToken ct)
    {
        // The sheets are those of the run, so its version knows them all.
        var version = (await rowStore.GetTableInstancesAsync(documentId, ofRun, ct).ConfigureAwait(false))[0].TemplateVersionId;
        var codes = (await metadata.GetAsync(version, ct).ConfigureAwait(false)).Sheets.ToDictionary(s => s.Id, s => s.Code);
        var now = clock.UtcNow;
        await audit.WriteStructureChangesAsync(
                [
                    .. months.Order().Select(m => Calculations.RecalculatedAfterSubmissionEntry.Of(
                        now, version, m.SheetDefId, codes[m.SheetDefId], sheetCopyId: null, documentId, m.PeriodKey, changedByUserId: 0,
                        source: "submission")),
                ],
                ct)
            .ConfigureAwait(false);
    }

    private static readonly IReadOnlySet<long> NoLateRows = new HashSet<long>();

    /// <summary>Спільне тіло повного прогону документа (або одного аркуша).</summary>
    private async Task<int> RecalculateDocumentAsync(
        long documentId, PeriodKey periodKey, int? sheetDefId, (int SheetDefId, long? CopyId)? heldSheet,
        ScopeFilter scopes, CancellationToken ct,
        HashSet<(int TableDefId, int ColumnDefId)>? changedColumns = null, bool writeSubmitted = false,
        List<FormulaErrorCell>? errorSink = null,
        HashSet<(int SheetDefId, long? CopyId)>? submittedWritten = null,
        HashSet<(int PeriodKey, int SheetDefId)>? submittedYearWritten = null,
        bool writeApproved = false, bool allowClosed = false)
    {
        var instances = await rowStore
            .GetTableInstancesAsync(documentId, periodKey, ct)
            .ConfigureAwait(false);

        if (instances.Count == 0)
        {
            return 0;
        }

        // ⚠ Один прогін на ВЕРСІЮ ШАБЛОНУ, а не на екземпляр таблиці: тіло
        // нижче однаково читає всі таблиці документа за період і будує план
        // на весь знімок структури. Прогін на кожен екземпляр перерахував би
        // ті самі формули стільки разів, скільки в документі таблиць.
        var written = 0;
        foreach (var (representative, _) in ScopeRepresentatives(instances, scopes))
        {
            written += await RunAsync(
                    representative, dirty: null, ct, sheetDefId, heldSheet, instances, changedColumns, writeSubmitted: writeSubmitted,
                    errorSink: errorSink,
                    submittedWritten: submittedWritten,
                    submittedYearWritten: submittedYearWritten,
                    writeApproved: writeApproved, allowClosed: allowClosed)
                .ConfigureAwait(false);
        }

        return written;
    }

    /// <summary>Спільне тіло обох входів: <c>dirty is null</c> — повний прогін.</summary>
    /// <param name="instance">Один із екземплярів таблиць документа за період — джерело його версії шаблону.</param>
    /// <param name="dirty">Змінені комірки; <c>null</c> — повний прогін.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetDefId">
    /// Q-331: звужує повний прогін (<paramref name="dirty"/> = <c>null</c>) до
    /// формул, чия таблиця належить цьому аркушу; <c>null</c> — увесь документ.
    /// Інкрементний прогін (<paramref name="dirty"/> не <c>null</c>) його НЕ
    /// приймає — той шлях завжди йде від правки конкретної комірки, і звужувати
    /// каскад за аркушем означало б не порахувати залежну формулу сусіднього
    /// аркуша, на яку саме каскад і розрахований.
    /// </param>
    /// <param name="heldSheet">
    /// Аркуш (і його копія; <c>null</c> — оригінал), виняткове блокування якого ВЖЕ тримає викликач у цій самій
    /// транзакції (подання); <c>null</c> — таких немає.
    /// </param>
    /// <param name="knownInstances">
    /// Екземпляри документа за період, уже прочитані викликачем (O2: повний
    /// прогін читав той самий перелік тричі — тут, у викликачі й у
    /// <see cref="LoadPeriodAsync"/>); <c>null</c> — прочитати.
    /// </param>
    /// <param name="changedColumns">WW-03: куди скласти змінені колонки; <c>null</c> — не збирати.</param>
    /// <param name="crossPeriodSources">
    /// WW-03: прогін по зміні ІНШОГО періоду — цілі лише формули з міжперіодним ребром на ці колонки
    /// (<see cref="CrossPeriodReaders.Targets"/>); <c>null</c> — звичайний вхід.
    /// </param>
    /// <param name="approverEditSheets">D-442: подані аркуші правки погоджувача (лише інкрементний вхід).</param>
    /// <param name="inputColumns">Q-17: куди скласти колонки насіння (введені, не похідні); <c>null</c> — не збирати.</param>
    /// <param name="shared">L2: спільні читання проходу (екземпляри, залежності); <c>null</c> — читати напряму.</param>
    /// <param name="writeSubmitted">✎ UAT-recalc-ux: писати й ПОДАНІ аркуші (✎ B79: кожен прогін <c>RecalculationJob</c> і каскад); затверджені — ніколи.</param>
    /// <param name="errorSink">✎ C-1: куди скласти комірки аркуша (<paramref name="sheetDefId"/>) з помилкою формули; <c>null</c> — не збирати.</param>
    /// <param name="submittedWritten">
    /// ✎ B79: куди скласти ПОДАНІ аркуші (аркуш × копія), у які прогін записав завдяки <paramref name="writeSubmitted"/>
    /// (не правка погоджувача); <c>null</c> — не збирати. Наповнюється після коміту транзакції запису.
    /// </param>
    /// <param name="submittedYearWritten">
    /// ✎ B79: річна розкладка — подані місяці року (ключ періоду × аркуш), коли прогін записав НЕ-МІСЯЧНУ комірку аркуша
    /// за агрегатом року (якір річної розкладки, B60); <c>null</c> — не збирати. Після коміту.
    /// </param>
    /// <param name="writeApproved">✎ B80 N5 (D-554): писати й ЗАТВЕРДЖЕНІ аркуші — лише явне перекриття адміністратора; інакше затверджені не пишуться ніколи.</param>
    /// <param name="allowClosed">A closed month may be written (<see cref="IPeriodStore.HoldForRecalculationAsync"/>); an archived one never.</param>
    /// <param name="copyPass">A pass over the copies that read what changed in other sheets (<see cref="RecalculateCopiesReadingAsync"/>); <c>null</c> - another pass.</param>
    /// <returns>Number of cells written (after commit).</returns>
    /// <remarks>
    /// integ-recalc-atomic-visibility (DESIGN step 1): computation (<see cref="ComputeAsync"/>) and write
    /// (<see cref="ApplyAsync"/>) are split; here they run back to back, as before.
    /// </remarks>
    private async Task<int> RunAsync(
        TableInstanceRef instance, DirtySet? dirty, CancellationToken ct, int? sheetDefId = null,
        (int SheetDefId, long? CopyId)? heldSheet = null, IReadOnlyList<TableInstanceRef>? knownInstances = null,
        HashSet<(int TableDefId, int ColumnDefId)>? changedColumns = null,
        IReadOnlyCollection<CrossPeriodSource>? crossPeriodSources = null,
        IReadOnlySet<int>? approverEditSheets = null,
        HashSet<(int TableDefId, int ColumnDefId)>? inputColumns = null,
        RecalculationSharedLoad? shared = null, bool writeSubmitted = false,
        List<FormulaErrorCell>? errorSink = null,
        HashSet<(int SheetDefId, long? CopyId)>? submittedWritten = null,
        HashSet<(int PeriodKey, int SheetDefId)>? submittedYearWritten = null,
        bool writeApproved = false, bool allowClosed = false, CopyPass? copyPass = null)
    {
        Task<PendingFormulaWrite?> WorkOutAsync() => ComputeAsync(
            instance, dirty, ct, sheetDefId, heldSheet, knownInstances, changedColumns, crossPeriodSources,
            approverEditSheets, inputColumns, shared, writeSubmitted, errorSink, submittedWritten,
            submittedYearWritten, writeApproved, allowClosed, copyPass);

        var errorsBefore = errorSink?.Count ?? 0;
        var pending = await WorkOutAsync().ConfigureAwait(false);

        // A submission that writes a number of the year: an input of another month may have changed while its lock was waited for, and the job
        // of that edit found the number right and wrote nothing. So the number is worked out once more, now that nobody can change it.
        if (pending is not null && OtherMonthsToHold(pending) is { Count: > 0 } others)
        {
            await sheetGate.EnterOtherMonthsAsync(instance.DocumentId, others, ct).ConfigureAwait(false);
            errorSink?.RemoveRange(errorsBefore, errorSink.Count - errorsBefore);
            pending = await WorkOutAsync().ConfigureAwait(false);
        }

        if (pending is null)
        {
            return 0;
        }

        // integ-recalc-atomic-visibility: inside a recalculation step the write waits for the period switch; the step's
        // own later reads (methodologies, later formulas) see the values through the overlay.
        if (FormulaWriteDeferral.Current is { } deferral)
        {
            deferral.Add(pending);
            return pending.ByInstance.Values.Sum(cells => cells.Count);
        }

        return await ApplyAsync(pending, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// integ-recalc-atomic-visibility (DESIGN 1, 5): until the returned scope is disposed, formula passes of this execution
    /// context are computed but not written; the caller writes each period with <see cref="ApplyDeferredAsync"/> inside the
    /// transaction that switches the period's methodology run. Disposing without applying discards them (cancel, failure).
    /// </summary>
    /// <param name="maxCells">Unwritten cell limit of the step (<see cref="FormulaWriteDeferral.MaxCellsKey"/>, DESIGN 2).</param>
    /// <returns>The deferral scope.</returns>
    public FormulaWriteDeferral BeginDeferredWrites(int maxCells = FormulaWriteDeferral.DefaultMaxCells)
        => FormulaWriteDeferral.Begin(maxCells);

    /// <summary>
    /// integ-recalc-atomic-visibility: writes the deferred formula passes of one period (values, audit, error state) in the
    /// ambient transaction of the caller (the period switch); the output sets are filled only from what was written.
    /// </summary>
    /// <param name="deferral">The deferral scope.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="outputs">Where to collect changed columns and written submitted sheets (per attempt).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="holdMonth">
    /// Given - written in the switch of the period's methodology run, which reads and holds the month itself, once for its
    /// formulas and results: called after the sheets of a pass and before its first cell (again for a further pass - the
    /// switch does it once). <c>null</c> - outside a switch: every pass re-checks the month in its own transaction, by the rule
    /// it was computed with. In the switch (review MED-3) a sheet approved since its values were computed, whose values the
    /// methodologies read through the overlay, refuses the switch (<c>ECR-CALC-0409</c> recalcStateChanged) instead of being
    /// skipped - skipped, its old values would stay next to results computed from the new ones.
    /// </param>
    /// <param name="sheetsHeld">
    /// The caller already holds sheet locks in this transaction (review MED-2, X6-02): no sheet lock is waited for here. In the
    /// switch this also goes for every pass after the first (a sheet copy): the first one's sheets and the month are held.
    /// </param>
    /// <returns>Number of cells written.</returns>
    public async Task<int> ApplyDeferredAsync(
        FormulaWriteDeferral deferral, int periodKey, FormulaWriteOutputs outputs, CancellationToken ct,
        Func<CancellationToken, Task>? holdMonth = null, bool sheetsHeld = false)
    {
        ArgumentNullException.ThrowIfNull(deferral);
        ArgumentNullException.ThrowIfNull(outputs);

        var written = 0;
        var passes = deferral.Pending(periodKey);
        SwitchMarks? marks = null;
        if (passes.Count > 1)
        {
            // One transaction (the switch), several writes: the override marks of every pass, then the rows of every pass, then the
            // first cell of the first one. The rows alone would close a cycle: an edit that sets a manual value in a table of a
            // later pass holds its mark and asks for the row, the switch holds the row and asks for the mark.
            cellStore.PlanRows(passes.SelectMany(RowsOfNewCells), forEdit: false);
            if (formulaOverrides is not null && passes.Any(p => p.OverridesActive))
            {
                marks = new SwitchMarks(
                    formulaOverrides,
                    [
                        .. passes.Where(p => p.OverridesActive).SelectMany(p => p.ByInstance.Values.SelectMany(cells => cells.Keys)).Distinct()
                            .OrderBy(a => a.PeriodKey.Value).ThenBy(a => a.TableRowId).ThenBy(a => a.ColumnDefId),
                    ]);
            }
        }

        foreach (var pending in passes)
        {
            outputs.KeptYearNumbers |= pending.Marks is { Rows.OfYear.Count: > 0, Touched: true };
            written += await ApplyAsync(
                    pending with
                    {
                        ChangedColumns = outputs.ChangedColumns,
                        SubmittedWritten = outputs.SubmittedWritten,
                        SubmittedYearWritten = outputs.SubmittedYearWritten,
                        StartedAt = outputs.StartedAt,
                    },
                    ct,
                    sheetsHeld,
                    holdMonth is not null ? sheet => deferral.Overlaid(periodKey, sheet) : null,
                    holdMonth,
                    marks)
                .ConfigureAwait(false);
            sheetsHeld |= holdMonth is not null;
        }

        return written;
    }

    /// <summary>
    /// The manual-value marks of all passes of a switch, locked by ONE command in front of the first write (after the sheets and the
    /// month, as in a single pass) and kept for the later passes. One object per attempt of the transaction.
    /// </summary>
    private sealed class SwitchMarks(IFormulaOverrideStore store, IReadOnlyCollection<CellAddress> addresses)
    {
        private IReadOnlySet<CellAddress>? _locked;

        public async Task<IReadOnlySet<CellAddress>> LockAsync(CancellationToken ct)
            => _locked ??= await store.LockKeysAsync(addresses, ct).ConfigureAwait(false);
    }

    /// <summary>Rows of the computed cells that had no stored cell when the pass was computed.</summary>
    private static IEnumerable<(int Period, long RowId)> RowsOfNewCells(PendingFormulaWrite pending)
        => pending.ByInstance.SelectMany(item => item.Value.Values
            .Where(cell => !pending.RowKeyByRowIdByInstance.TryGetValue(item.Key, out var keys)
                || !keys.TryGetValue(cell.Address.TableRowId, out var rowKey)
                || !pending.Stored.ContainsKey(new CellKey(0, cell.TableDefId, rowKey, cell.Address.ColumnDefId)))
            .Select(cell => (cell.Address.PeriodKey.Value, cell.Address.TableRowId)));

    /// <summary>
    /// integ-recalc-atomic-visibility: computes the formulas of the pass without writing anything. Parameters as in
    /// <see cref="RunAsync"/>; <paramref name="inputColumns"/> and <paramref name="errorSink"/> are filled here (they do not
    /// depend on the write), the other output sets in <see cref="ApplyAsync"/> after commit.
    /// </summary>
    /// <returns>What to write; <c>null</c> - nothing to write (neither values nor error state).</returns>
    private async Task<PendingFormulaWrite?> ComputeAsync(
        TableInstanceRef instance, DirtySet? dirty, CancellationToken ct, int? sheetDefId = null,
        (int SheetDefId, long? CopyId)? heldSheet = null, IReadOnlyList<TableInstanceRef>? knownInstances = null,
        HashSet<(int TableDefId, int ColumnDefId)>? changedColumns = null,
        IReadOnlyCollection<CrossPeriodSource>? crossPeriodSources = null,
        IReadOnlySet<int>? approverEditSheets = null,
        HashSet<(int TableDefId, int ColumnDefId)>? inputColumns = null,
        RecalculationSharedLoad? shared = null, bool writeSubmitted = false,
        List<FormulaErrorCell>? errorSink = null,
        HashSet<(int SheetDefId, long? CopyId)>? submittedWritten = null,
        HashSet<(int PeriodKey, int SheetDefId)>? submittedYearWritten = null,
        bool writeApproved = false, bool allowClosed = false, CopyPass? copyPass = null)
    {
        if (manualMarks is not null)
        {
            await manualMarks.EnsureAsync(ct).ConfigureAwait(false);
        }

        var periodKey = new PeriodKey(instance.PeriodKey);

        // Q-17.4: власники введених комірок читаються один раз на ЦЮ задачу (≤ 13 партицій), а не на кожен період
        // читання (поточний + зсуви). Перерахунок введених комірок власників не пише — інвалідація не потрібна.
        // Прапор вимкнено — сховище звідси нічого не кешує (роутер не ходить до бази).
        using var ownerSession = (cellStore as IOwnerReadSession)?.BeginOwnerReadSession();

        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var dependencies = shared is null
            ? await versions.ListFormulaDependenciesAsync(instance.TemplateVersionId, ct).ConfigureAwait(false)
            : await shared.DependenciesAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);

        // ⛔ Читаються ВСІ таблиці документа за період, а не лише та, де
        // сталася правка. Формула сусідньої таблиці, яка читає цю, живе в
        // СВОЄМУ екземплярі: з одним переліком рядків вона не отримала б ані
        // ребра графа, ані місця для запису — і мовчки не перераховувалася б.
        var allInstances = knownInstances
            ?? (shared is null
                ? await rowStore.GetTableInstancesAsync(instance.DocumentId, periodKey, ct).ConfigureAwait(false)
                : await shared.InstancesAsync(instance.DocumentId, periodKey, ct).ConfigureAwait(false));
        monthRouter?.RememberUnrouted(allInstances);

        // ⛔ RS: «вид» прогону. Оригінал бачить лише оригінали; копія — свої таблиці зі своїх екземплярів, решту з
        // оригіналів. Далі за текстом `instances` — уже вид, тож ключування за TableDefId однозначне.
        var snapshotIndex = RecalculationPlanBuilder.SnapshotIndex.For(snapshot);
        var tables = snapshotIndex.Tables;
        var formulas = snapshotIndex.Formulas;

        CopyScope? copyScope = null;
        if (instance.SheetCopyId is { } copyId && tables.TryGetValue(instance.TableDefId, out var copyTable))
        {
            copyScope = new CopyScope(
                copyId, copyTable.SheetDefId,
                tables.Values.Where(t => t.SheetDefId == copyTable.SheetDefId).Select(t => t.Id).ToHashSet());

            // Повний прогін, звужений до іншого аркуша, копію цього аркуша не чіпає.
            if (sheetDefId is { } narrowed && narrowed != copyScope.SheetDefId)
            {
                return null;
            }
        }

        var instances = CopyScope.Apply(allInstances, copyScope);

        // Формула копії пише лише в таблиці СВОГО аркуша: решта виду — оригінали, їх рахує прогін оригіналу.
        bool InScope(int formulaId)
            => copyScope is null
               || (formulas.TryGetValue(formulaId, out var scoped) && scoped.Table.SheetDefId == copyScope.SheetDefId);

        // ⛔ Q-166 (аудит фази 2, продуктивність): ОДИН пакетний запит на
        // рядки ВСІХ таблиць документа замість запиту на кожну — цей прогін
        // виконується на КОЖНЕ редагування комірки (через
        // `FormulaRecalculationJob`), а не лише на повний перерахунок, тож
        // N+1 тут коштує найдорожче серед усіх знахідок цього виміру.
        var rowIdsBatch = copyPass is null
            ? await rowStore
                .GetRowIdsBatchAsync([.. instances.Select(t => t.TableInstanceId)], periodKey, ct)
                .ConfigureAwait(false)
            : await copyPass.RowIdsAsync(instances.Select(t => t.TableInstanceId), allInstances, tableDefIds: null, periodKey, ct).ConfigureAwait(false);

        var rowIdsByTable = new Dictionary<int, IReadOnlyDictionary<string, long>>();
        var instanceByTable = new Dictionary<int, long>();

        foreach (var table in instances)
        {
            instanceByTable[table.TableDefId] = table.TableInstanceId;
            rowIdsByTable[table.TableDefId] = rowIdsBatch.TryGetValue(table.TableInstanceId, out var found)
                ? found
                : new Dictionary<string, long>(StringComparer.Ordinal);
        }

        // WW-03: насіння каскаду теж «змінене» для читачів інших періодів — навіть якщо жодна похідна
        // комірка цього періоду не змінилась (читач у сусідньому періоді може читати саме правлену).
        if ((changedColumns is not null || inputColumns is not null) && dirty is not null)
        {
            var tableOfRow = new Dictionary<long, int>();
            foreach (var (tableDefId, byKey) in rowIdsByTable)
            {
                foreach (var rowId in byKey.Values)
                {
                    tableOfRow[rowId] = tableDefId;
                }
            }

            foreach (var seed in dirty.Seeds)
            {
                if (tableOfRow.TryGetValue(seed.TableRowId, out var seedTable))
                {
                    changedColumns?.Add((seedTable, seed.ColumnDefId));
                    inputColumns?.Add((seedTable, seed.ColumnDefId));
                }
                else if (snapshot.ColumnsById.TryGetValue(seed.ColumnDefId, out var seedColumn))
                {
                    // ✎ C-11 (крок 5): насіння ВИДАЛЕНОГО рядка (DeleteRowHandler сіє всі колонки рядка) — рядка вже немає
                    // серед живих, але читачі інших періодів (предикат зі зсувом) мають перерахуватися.
                    // ✎ B124: і `inputColumns` теж — у дзеркальному режимі Q-17 (D-457 п.3) рядок зник з УСІХ екземплярів
                    // року разом із введеними значеннями власників, тож читачі зі зсувом 0 в інших екземплярах мусять
                    // перерахуватися, як після правки (п.6). Немаршрутизовані таблиці й обчислювані колонки відсіює
                    // `CrossPeriodFanOut.RoutedInputsAsync` — поза Q-17 поведінка не змінюється.
                    changedColumns?.Add((seedColumn.TableDefId, seed.ColumnDefId));
                    inputColumns?.Add((seedColumn.TableDefId, seed.ColumnDefId));
                }
            }
        }

        // ⛔ Q-2xx (аудит фази 3, звітність): аудит записується за КЛЮЧЕМ
        // рядка (`RowKey`), а не лише за його ідентифікатором — той самий
        // намір, що вже закрив `PatchCellsHandler` (директива №09 `W8` п.4).
        // Зворотна мапа будується ТУТ, з уже прочитаних `rowIdsByTable`: другий
        // похід у базу заради того самого рядка нічого не додав би.
        var rowKeyByRowIdByInstance = instances.ToDictionary(
            t => t.TableInstanceId,
            t => rowIdsByTable.TryGetValue(t.TableDefId, out var byKey)
                ? byKey.ToDictionary(pair => pair.Value, pair => pair.Key)
                : new Dictionary<long, string>());

        var plan = RecalculationPlanBuilder.Build(snapshot, dependencies, rowIdsByTable, periodKey);

        // ⚠ Q-331: перенесено ВИЩЕ вибору цілей (`targets` нижче) — фільтр
        // повного прогону за аркушем потребує знати, якій таблиці належить
        // кожна формула, ДО того, як список цілей уже сформований.
        // L2b: словники таблиць і живих формул — з індексу знімка (будується раз на знімок, не на кожен прогін).
        // (індекс знімка `tables`/`formulas` побудовано вище — разом із видом копії)

        // ⛔ Q-17.3: колонки з ЧУЖИМ власником для екземплярів цього прогону. Введену комірку такої колонки пише лише
        // власник (прогін його екземпляра рахує її формули сам); цей прогін її не перезаписує — див. `Evaluate`.
        // Прапор вимкнено / проєкт не Monthly / таблиця поза маршрутизацією — порожньо, поведінка попередня.
        // RS: копії Q-17 не підтримують (їхні введені значення лежать у власних екземплярах, а не в «власника» року).
        // ✎ LAND-YEAR L1: `ownedElsewhere` — ОБЧИСЛЮВАНІ колонки з чужим власником (лише версія YearWithMonthColumns,
        // `IMonthColumnRouter.RoutesComputedVersion`): прогін періоду m пише лише те, чим володіє (C_Mm — період m,
        // не-місячне — якір); решту рахує й пише прогін власника, а цей читає її значення з власника (зріз сховища).
        var (foreignByTable, ownedElsewhere) = copyScope is not null
            ? (null, null)
            : await ForeignColumnsByTableAsync(instance.DocumentId, instances, tables, periodKey, ct)
                .ConfigureAwait(false);

        // ✎ LAND-YEAR B60: прогін ВІДКРИТОГО якоря річної розкладки — не-місячні цілі пишуться під АГРЕГАТНИМ станом
        // аркуша за місяцями року (як PATCH не-місячної колонки), а місячні C_M01 — під станом аркуша самого січня.
        // Роутер і календар уже в кеші scope (ForeignColumnsByTableAsync вище) — нових запитів тут немає.
        // ⛔ For every table of the year, also when no month column is calculated: otherwise an approved first month would lock the
        // numbers of the year, and a row added afterwards would have none.
        var openAnchorYear = copyScope is null
                             && instances.Any(i => tables.TryGetValue(i.TableDefId, out var held) && monthRouter?.AppliesToTable(held) == true)
            ? await OpenAnchorYearAsync(instance, periodKey, ct).ConfigureAwait(false)
            : null;

        // The states of the sheets in all months of the year: one command for the rows of months and for the shared numbers, and only when asked.
        IReadOnlyDictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>? yearStates = null;
        async Task<IReadOnlyDictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>> YearStatesOfSheetsAsync()
            => yearStates ??= workflow is null
                ? new Dictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>()
                : await workflow.GetSheetsForPeriodsAsync(instance.DocumentId, openAnchorYear!, ct).ConfigureAwait(false);

        // fx-month-rows-two-numbers: which rows of the year this pass may not write, and what the rows after them have to read.
        var rowMonths = openAnchorYear is null
            ? null
            : await RowMonthLocks.ReadAsync(
                    snapshot, instances.Select(i => tables.GetValueOrDefault(i.TableDefId)).OfType<Domain.Entities.Configuration.TableDef>()
                        .Where(HoldsMonthsInRows),
                    openAnchorYear, instance.DocumentId, YearStatesOfSheetsAsync, periods,
                    (status, sheet) => SheetWriteRule.Writes(status, sheet, writeSubmitted, writeApproved, approverEditSheets),
                    heldSheet is { CopyId: null } submitting ? (submitting.SheetDefId, periodKey.Value) : null, ct)
                .ConfigureAwait(false);

        List<int> targets;

        if (crossPeriodSources is not null)
        {
            // ⛔ WW-03: прогін ПО ЗМІНІ ІНШОГО періоду. Цілі — формули цього періоду з міжперіодним
            // ребром на змінену колонку, плюс усе, що в межах періоду читає їхній результат.
            // Знімки (`IsSnapshot`) не чіпаються, як і в `Plan`; повний прогін документа тут не
            // потрібен — це і є ціль coalescing/fan-out (шторм перерахунків).
            targets = [.. CrossPeriodReaders.Targets(
                dependencies, crossPeriodSources, periodKey.Sequence, plan, formulas.Keys).Where(InScope)];
        }
        else if (copyPass is not null)
        {
            targets = [.. CrossPeriodReaders.WithDependents([.. copyPass.Readers.Where(InScope)], plan).Where(InScope)];
        }
        else if (dirty is null)
        {
            // ⛔ Повний прогін бере формули з ПЛАНУ, а не з насіння: формула,
            // додана в шаблон після введення даних, не має жодної брудної
            // комірки — і саме тому в інкрементний набір не потрапляє ніколи.
            //
            // ⚠ Q-331: коли `sheetDefId` заданий, ЦІЛІ звужуються до формул,
            // чия таблиця належить цьому аркушу — компроміс, а не половинчастий
            // фікс (`RecalculationJob` docs): методологія й формула шаблону
            // ПИШУТЬ у таблицю свого аркуша, а ЧИТАЄ контекст (`values` нижче)
            // усе одно ввесь документ, тож формула сусіднього аркуша, яка читає
            // цю таблицю, отримає вже перераховане значення так само, як і
            // раніше.
            targets = [.. plan.AllFormulas()
                .Where(id => !plan.IsSnapshot(id)
                             && InScope(id)
                             && (sheetDefId is null
                                 || (formulas.TryGetValue(id, out var owned)
                                     && owned.Table.SheetDefId == sheetDefId)))];
        }
        else
        {
            var affected = WithSeedWriters(Plan(dirty, plan), dirty, plan, snapshot, formulas, rowIdsByTable);

            // ⛔ Крос-аркушні rollup рахуються ТУТ САМО, а не «колись».
            // Відкладення має сенс на інтерактивному шляху, де людина чекає на
            // кожному Tab; цей прогін уже фоновий, і відкласти означало б не
            // порахувати ніколи — саме те, чим був увесь `A7-63`.
            var rollups = TakeDeferredRollups(plan);

            // RS: каскад від копії лишається всередині копії (формули інших аркушів читали б її як «оригінал»).
            targets = [.. affected.Where(InScope), .. rollups.Where(InScope)];
        }

        // ✎ LAND-YEAR L1: формули колонки/комірки, чия колонка має ЧУЖОГО власника, тут не цілі — інакше 11 періодів-читачів
        // кожної правки читали б увесь зріз заради формул, які нічого не запишуть. Рядкові формули (кілька колонок)
        // лишаються: їхні чужі комірки пропускає `Evaluate`. Поза річною розкладкою `ownedElsewhere` = null.
        if (ownedElsewhere is not null)
        {
            targets = [.. targets.Where(id => !formulas.TryGetValue(id, out var target)
                                              || target.Formula.Scope == Domain.Enums.FormulaScope.Row
                                              || target.Formula.ColumnDefId is not { } targetColumn
                                              || !ownedElsewhere.TryGetValue(target.Table.Id, out var elsewhere)
                                              || !elsewhere.Contains(targetColumn))];
        }

        // D-230: версія з активним Rollup/Check не виходить тут, навіть коли формул немає: джерело Rollup
        // могло змінитися без жодної залежної формули. Прапор — з наявного знімка (0 нових запитів).
        var relationsActive = relationRecalculator is not null && snapshot.HasActiveRollupOrCheck;

        // P61: only a full pass of a month empties what no formula gives any more. A submission holds its sheet and leaves the numbers as they are.
        var unfilled = dirty is null && crossPeriodSources is null && copyPass is null && heldSheet is null
            ? (await ColumnsWithoutFormulaAsync(instance.DocumentId, snapshot, ct).ConfigureAwait(false))
                .Where(c => tables.GetValueOrDefault(snapshot.ColumnsById[c.TargetColumnDefId].TableDefId) is { } table
                            && table.SheetDefId == (sheetDefId ?? copyScope?.SheetDefId ?? table.SheetDefId)
                            && ownedElsewhere?.GetValueOrDefault(table.Id)?.Contains(c.TargetColumnDefId) != true)
                .ToList()
            : [];

        if (targets.Count == 0 && !relationsActive && unfilled.Count == 0)
        {
            return null;
        }

        // ⛔ D-575 (рішення людини 23.11, варіант B): формули НЕ ВІДКРИТОГО періоду (Scheduled активного проєкту) не
        // обчислюються — комірки лишаються як є (порожні, без помилки), доки місяць не відкриється; далі діє D-506. Одна
        // точка для всіх шляхів формул: задача формул після правки, читачі інших періодів (каскад, ланцюжок періодів),
        // кнопка «Перерахувати»/F9, рік, нічний розклад, перерахунок після міграції версії, подання. Збережені значення
        // (введені й похідні) не чіпаються. Збережені помилки формул такого періоду — застарілі (D-575 їх не допускає):
        // знімаються тут же, без подій журналу (помилки не було в місяці, який існує для людини).
        // Стан читається ОДИН раз — він же нижче йде в `IsLateEdit` (кількість звернень прогону не зростає).
        var evaluationState = await OnceAsync(
                copyPass, "evaluationState", () => periods.FindEvaluationStateAsync(instance.DocumentId, periodKey.Value, ct))
            .ConfigureAwait(false);
        if (evaluationState is { AwaitingOpen: true })
        {
            await DropAwaitingOpenErrorsAsync(allInstances, periodKey, ct).ConfigureAwait(false);
            return null;
        }

        var withoutFormula = unfilled.Count == 0
            ? []
            : await NumbersWithoutFormulaAsync(instance.DocumentId, periodKey, evaluationState?.State, !snapshot.WorkflowNone, unfilled, ct).ConfigureAwait(false);
        if (targets.Count == 0 && !relationsActive && withoutFormula.Count == 0)
        {
            return null;
        }

        // fx-shared-number-of-approved-months: which numbers of the year an approved month keeps. Without a formula of such a number nothing is
        // read; "approved too" writes everything, and a version without approval has nothing approved.
        SharedNumberLocks? sharedLocks = null;
        if (openAnchorYear is not null && !writeApproved && !snapshot.WorkflowNone && workflow is not null)
        {
            var kinds = SharedNumberKinds.Of(snapshot, dependencies);
            var sharedTargets = (relationsActive ? formulas.Keys : (IEnumerable<int>)targets)
                .Where(id => formulas.TryGetValue(id, out var owner)
                             && instanceByTable.ContainsKey(owner.Table.Id)
                             && Security.AnnualPeriodRule.IsKeptOnce(owner.Table.LayoutKind)
                             && kinds.Kind(id) is SharedNumberKind.OfMonths or SharedNumberKind.Shared)
                .Select(id => (formulas[id].Table.SheetDefId, id))
                .ToList();
            if (sharedTargets.Count > 0 || relationsActive)
            {
                sharedLocks = await SharedNumberLocks
                    .ReadAsync(
                        kinds, await YearStatesOfSheetsAsync().ConfigureAwait(false), sharedTargets, instance.DocumentId, periodKey.Value,
                        sharedReadChanges, (months, token) => rowStore.GetLateColumnsOfMonthsAsync(instance.DocumentId, months, token), ct)
                    .ConfigureAwait(false);
            }
        }

        // F216: a pass over several sheets works out approved ones too, for the mark; what is written reads their approved numbers. A submission is of
        // one sheet, but with a relation it works out the relations of the whole document and what reads them.
        var readsApprovals = evaluationState is not null && !writeApproved && !snapshot.WorkflowNone && workflow is not null && copyScope is null
                             && (relationsActive
                                 || targets.Where(formulas.ContainsKey).Select(id => formulas[id].Table.SheetDefId).Distinct().Skip(1).Any());
        var approvedKept = readsApprovals && evaluationState!.HasApprovedSheet
            ? await ApprovedColumnsAsync(
                    instance.DocumentId, periodKey, snapshot, openAnchorYear,
                    openAnchorYear is null ? null : await YearStatesOfSheetsAsync().ConfigureAwait(false),
                    writeSubmitted, approverEditSheets, heldSheet?.SheetDefId, ct)
                .ConfigureAwait(false)
            : null;

        // ✎ D-461: комірки з ручним значенням замість формули — ОДИН запит на прогін (індекс за періодом × екземпляром),
        // далі O(1) на комірку в `Evaluate`. Прогін їх не перезаписує НІКОЛИ (і після вимкнення прапорця формули), а
        // залежні формули читають ручне значення (воно вже в `values` зі сховища).
        // ⚠ Продуктивність (храповик `FormulaJobFixedCostTests`): версія, де жодна формула не дозволяє ручне значення
        // і позначок немає, не платить НІЧОГО — ні читання позначок, ні блокування перед записом. «Позначки є» —
        // похідне від версії (один EXISTS на ревізію знімка, `GetDerivedAsync`): позначка з'являється лише за
        // увімкненого прапорця, а перемикач піднімає ревізію, тож після вимкнення EXISTS перечитується.
        // P61: a relation asks as well, its target may hold a typed number and no formula.
        var overridesActive = (targets.Count > 0 || relationsActive)
            && await OverridesActiveAsync(snapshot, formulas.Values.Select(f => f.Formula), ct).ConfigureAwait(false);
        IReadOnlySet<CellAddress>? overridden = !overridesActive
            ? null
            : await formulaOverrides!
                .ReadKeysAsync([.. instances.Select(i => i.TableInstanceId)], periodKey, ct)
                .ConfigureAwait(false);

        // ⛔ Директива №14 частина 3, `CAL-03`. Розбір винесено СЮДИ з
        // `Evaluate` не заради економії: класифікатор рядкової локальності
        // працює з AST, і робити другий `Parse` заради одного прапорця означало
        // б розбирати кожну формулу двічі на кожен прогін.
        var parsed = new Dictionary<int, Ecr.Expressions.Parsing.ParsedExpression>();
        var unreadable = new HashSet<int>();
        var rowLocal = new HashSet<int>();
        var tablesWithNonLocalTarget = new HashSet<int>();

        // ⚠ `CAL-02`: цілі, які читають комірки, але про які граф залежностей
        // мовчить. Для них звужувати читання нема за чим — див.
        // `RecalculationReadScope.Compute`.
        var knownReads = RecalculationReadScope.FormulasWithStoredCellEdges(dependencies);
        var unknownReads = new List<int>();

        foreach (var formulaId in targets)
        {
            if (!formulas.TryGetValue(formulaId, out var owner))
            {
                continue;
            }

            var result = formulaEngine.Parse(owner.Formula.Expression, owner.Formula.Dialect);
            if (result.Expression is null)
            {
                // An unusable text doesn't pass the publication, but the rules of reading may have become stricter since. F132: left out without a
                // word, the old number stood as if it were right and other formulas calculated with it. Every row: an error is of the column.
                unreadable.Add(formulaId);
                tablesWithNonLocalTarget.Add(owner.Table.Id);
                continue;
            }

            parsed[formulaId] = result.Expression;

            if (!knownReads.Contains(formulaId)
                && RecalculationReadScope.MentionsCells(result.Expression.Root))
            {
                unknownReads.Add(formulaId);
            }

            if (RowLocalFormulaClassifier.IsRowLocal(owner.Formula, result.Expression.Root))
            {
                rowLocal.Add(formulaId);
            }
            else
            {
                tablesWithNonLocalTarget.Add(owner.Table.Id);
            }
        }

        // F13: a row added after the approval of its sheet is not in the month, so no sum takes it, also in a pass that writes approved months;
        // the return to work brings it in. The row itself still gets its own numbers. A copy reads the originals of the other sheets, so it asks as
        // well. One command, only where a month is approved and something goes over the rows of a table.
        var lateRows = evaluationState is { HasApprovedSheet: true } && (relationsActive || tablesWithNonLocalTarget.Count > 0)
            ? await LateRowsOfAsync(allInstances, periodKey, copyPass, ct).ConfigureAwait(false)
            : NoLateRows;
        var countedRows = lateRows.Count == 0
            ? rowIdsByTable
            : rowIdsByTable.ToDictionary(
                table => table.Key,
                table => table.Value.Values.Any(lateRows.Contains) ? Security.LateRows.Without(table.Value, lateRows) : table.Value);

        // ⛔ `CAL-02`: читається ЗАМИКАННЯ, а не документ. Скоуп рахується після
        // вибору цілей — саме цілі й визначають, що потрібно прочитати.
        var scope = RecalculationReadScope.Compute(
            dependencies,
            targets,
            formulas.ToDictionary(pair => pair.Key, pair => pair.Value.Table.Id),
            unknownReads);

        // ⛔ `CAL-03`: брудні рядки інкрементного прогону. Повний прогін
        // (`dirty is null`) не звужується — там цілі беруться з плану, а не з
        // насіння, і «брудних рядків» не існує за побудовою.
        var dirtyRows = dirty is null
            ? null
            : new HashSet<long>(dirty.Seeds.Select(seed => seed.TableRowId));

        // WW-03: які інші періоди читають вирази цілей (відносні зсуви й `[Period:#k]`).
        var periodReads = RecalculationReadScope.PeriodReferences(parsed.Values.Select(p => p.Root));

        // ✎ C-1 (D-475): стан помилок формул. Прапорець — із запиту екземплярів (`TableInstanceRef.HasFormulaErrors`,
        // EXISTS у тій самій команді); без помилок — нуль звернень (храповик FormulaJobFixedCostTests).
        var errors = new FormulaErrorTracker();
        var flagged = instances.Where(i => i.HasFormulaErrors).Select(i => i.TableInstanceId).ToList();
        IReadOnlyList<FormulaErrorRow> persisted = formulaErrors is not null && flagged.Count > 0
            ? await formulaErrors.ReadInstancesAsync(flagged, periodKey, ct).ConfigureAwait(false)
            : [];
        errors.Seed(persisted, offset: 0);
        var approvedSheets = approvedKept is { } keptColumns
            ? new ApprovedSheetsToday(errors.Outcomes, keptColumns.Sheets, keptColumns.Keeps)
            : null;
        var loadExtras = new PeriodLoadExtras
        {
            // ✎ C-5 (рішення PO 11.11): дефолти колонок версії — для комірок, яких немає (02b §6.3).
            Defaults = await _columnDefaults.ForVersionAsync(instance.TemplateVersionId, ct).ConfigureAwait(false),
        };

        var (values, stored) = await LoadValuesAsync(
            instance, scope, (instances, rowIdsBatch), periodReads, ct, copyScope, loadExtras, copyPass).ConfigureAwait(false);
        await SeedNeighbourErrorsAsync(errors, loadExtras, periodKey, ct).ConfigureAwait(false);

        // ⛔ Знімок довідника одиниць передається В КОНТЕКСТ, а не читається
        // ним самим: `IEvaluationContext.Convert` — синхронний метод діалекту
        // виразів, а `IUnitCatalog.GetAsync` — ні. До цього тут не було ЖОДНОГО
        // джерела одиниць, і `CONVERT` у формулі шаблону відмовляв БЕЗУМОВНО,
        // незалежно від того, чи існує сама конверсія (директива №09 §6.5, `S-22`).
        var catalogue = await unitCatalog.GetAsync(ct).ConfigureAwait(false);

        // ⚠ Той самий принцип для REGFIELD: знімок полів довідника читається
        // ТУТ, звужений до Registry-залежностей ЦІЛЕЙ цього прогону (`CAL-02`
        // для довідника). Джерело — саме `dependencies` (`cfg.FormulaDependency`,
        // `DependsOnKind = KindRegistry`): якщо видобувач цю залежність не
        // заповнив, знімок лишиться порожнім, і REGFIELD віддасть `#REF`
        // навіть коли Lookup-комірка заповнена, — це і є той міст, який
        // з'єднує `DependencyExtractor` з фактичним перерахунком.
        // ✎ P1 06.11 (HSE401, 6428 рядків): поля довідника — лише для рядків, які прогін справді рахує. Колонкова
        // REGFIELD у рядково-локальній цілі першого проходу рахується лише в брудних рядках (`rowFilter` нижче, CAL-03),
        // а знімок брався для КОЖНОГО рядка таблиці: задача правки одного рядка тривала 12–26 с проти 1.9 с числової.
        // Умова звуження — та сама, що в `EvaluateTargets(narrowRows: true)`.
        bool NarrowsRows(int formulaId)
            => dirtyRows is not null
               && rowLocal.Contains(formulaId)
               && formulas.TryGetValue(formulaId, out var narrowOwner)
               && !tablesWithNonLocalTarget.Contains(narrowOwner.Table.Id);

        var registryFields = await LoadRegistryFieldsAsync(
            dependencies, targets, tables, rowIdsByTable, values, catalogue, ct, NarrowsRows, dirtyRows).ConfigureAwait(false);
        var registryFieldsNarrowed = dirtyRows is not null && targets.Any(NarrowsRows);

        // ⛔ Шапка документа читається РЕАЛЬНО (раніше — EmptyHeaders,
        // статичний порожній словник, і HDR.X завжди давав Null незалежно
        // від того, що записано в doc.DocumentHeaderValue). Один запит на
        // документ, а не на таблицю: шапка спільна для всіх таблиць
        // документа, і повторювати запит на кожен виклик RunAsync було б
        // зайвим походом у базу там, де достатньо одного.
        var headerValues = await OnceAsync(
                copyPass, "headerValues", () => headers.GetExpressionValuesAsync(instance.DocumentId, ct))
            .ConfigureAwait(false);

        var periodContext = await OnceAsync(copyPass, "periodContext", () => PeriodOf(instance.DocumentId, periodKey, ct))
            .ConfigureAwait(false);

        // ⛔ LP-40: знімок довідників для REG*-форм формул-ЦІЛЕЙ. Коди — з літералів розібраних цілей
        // (як `GenericCalculationModule.RegistryCodes`); нуль REG*-форм — нуль звернень до БД.
        var templateRegistries = await _templateSnapshots
            .GetAsync(
                parsed.Values.Select(p => p.Root), periodContext.End,
                registrySnapshots, registryStore, ct)
            .ConfigureAwait(false);

        // ✎ hse400-direct-ref P1: DOCVALUE — документ-джерело ПРОЄКТУ цього документа за рік періоду (явний документ прогону,
        // AC-5/AC-10); шаблони — з літералів розібраних цілей, нуль DOCVALUE — нуль звернень.
        var sourceValues = await SourceDocumentLookups.ForDocumentAsync(
                sourceDocuments, instance.DocumentId,
                SourceDocumentLookups.TemplateCodes(parsed.Values.Select(p => p.Root)), periodContext.Year, ct)
            .ConfigureAwait(false);

        // SHEETNAME(): назви аркушів «виду» прогону («<Назва> N» для копії). Один запит — лише коли хоч одна формула версії
        // згадує SHEETNAME (за текстом, без розбору; разом із каскадними цілями нижче); інакше — нуль звернень.
        var sheetNames = sheetCopies is not null
                         && SheetDisplayNames.MayUse(formulas.Values.Select(f => f.Formula.Expression))
            ? SheetDisplayNames.For(
                snapshot,
                await OnceAsync(copyPass, "sheetGroups", () => sheetCopies.ListGroupsAsync(instance.DocumentId, ct))
                    .ConfigureAwait(false),
                copyScope?.CopyId)
            : null;

        SliceEvaluationContext NewContext(
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue>>? fields)
            => new(
                snapshot, values, headerValues,
                periodContext,
                catalogue, countedRows, fields,
                formulaDependencies: dependencies,
                logger: logger,
                registries: templateRegistries,
                sheetNames: sheetNames)
            {
                // ✎ C-1: недовірені комірки прогону — читання такої комірки не дає цілі перерахуватися.
                Blocked = errors.Blocked,
                ApprovedSheets = approvedSheets,

                // ✎ C-11: рядки сусідніх періодів для предиката зі зсувом.
                OtherPeriodRows = loadExtras.OtherPeriodRows,

                // ✎ hse400-direct-ref P1: значення документа-джерела свого проєкту.
                SourceDocuments = sourceValues,
            };

        var context = NewContext(registryFields);

        // Результати групуються за екземпляром: кожна таблиця пишеться
        // своїм набором змін, бо `CellChangeSet` адресує один екземпляр.
        //
        // ⛔ V-03: усередині екземпляра — СЛОВНИК за адресою, а не список.
        // Рядкова й колонкова формули можуть цілити в одну комірку (публікація
        // це тепер відхиляє, але вже опубліковані версії лишаються), і список
        // давав два записи з однією адресою: `NormalizedCellStore.ApplyAsync`
        // падав на `PRIMARY KEY … dbo.@cells`, подання — 500, фонова задача
        // ретраїла хвилинами. Правило пріоритету детерміноване: пише ОСТАННЯ
        // в порядку обчислення — саме її значення вже лежить у контексті й
        // його читають залежні формули, тож база й каскад не розходяться.
        var byInstance = new Dictionary<long, Dictionary<CellAddress, CellRecord>>();
        var emptied = Empty(withoutFormula, snapshot, periodKey, instanceByTable, rowIdsByTable, values, byInstance);
        var approvedRows = formulaErrors is not null && (rowMonths is { Approved.Count: > 0 } || sharedLocks is { HasAny: true })
            ? new ApprovedRows(rowMonths?.Approved ?? new HashSet<(int TableDefId, string RowKey)>())
            : null;
        var markedOfYear = sharedLocks is null
            ? []
            : persisted
                // The other mark is there when the whole year was approved and the number was not kept for its own sake.
                .Where(p => p.ErrorCode is Domain.Entities.Calculations.FormulaError.YearApprovedCode or Domain.Entities.Calculations.FormulaError.ApprovedCode)
                .Select(p => p.Address).ToHashSet();

        // Whether this pass itself writes another value into a shared cell that a number of months reads.
        bool WrittenNow(SharedRead read)
            => instanceByTable.TryGetValue(read.TableDefId, out var readInstance)
               && byInstance.TryGetValue(readInstance, out var writtenCells)
               && (read.RowKey is not { } readRow
                   ? writtenCells.Keys.Any(a => a.ColumnDefId == read.ColumnDefId)
                   : rowIdsByTable[read.TableDefId].TryGetValue(readRow, out var readRowId)
                     && writtenCells.ContainsKey(new CellAddress(periodKey, readRowId, read.ColumnDefId)));

        // F13: an approved total from the time when late rows still counted has such a row in it, so it would change now with no month changed.
        // "Today another number" is said beside it, and only "approved too" or the return to work writes it. Its number doesn't tell: the rows or a
        // month may have been edited since. Its last record does: a calculation that leaves the late rows out says so there.
        // Asked is since the first late row of the tables a total reads: one of another table says nothing about it.
        var firstLateRows = lateRows.Count == 0
            ? new Dictionary<int, long>()
            : rowIdsByTable.Where(t => t.Value.Values.Any(lateRows.Contains)).ToDictionary(t => t.Key, t => t.Value.Values.Where(lateRows.Contains).Min());
        var readsLateRows = new Dictionary<int, int>(); // By formula: the table it reads whose first late row is the oldest.
        if (firstLateRows.Count > 0)
        {
            foreach (var dependency in dependencies.Where(d => d.RowKey is null && d.PeriodOffset is null or 0))
            {
                if (dependency is { FormulaDefId: { } reader, TableDefId: { } read } && firstLateRows.TryGetValue(read, out var rowOfRead)
                    && (!readsLateRows.TryGetValue(reader, out var before) || rowOfRead < firstLateRows[before]))
                {
                    readsLateRows[reader] = read;
                }
            }

            MayReadAnyLateRow(unknownReads);
        }

        var leavesLateRowsOut = new HashSet<CellAddress>();
        var heldTotals = new HashSet<CellAddress>();

        void MayReadAnyLateRow(List<int> formulaIds)
        {
            if (firstLateRows.Count > 0)
            {
                var oldest = firstLateRows.MinBy(t => t.Value).Key;
                formulaIds.ForEach(id => readsLateRows[id] = oldest);
            }
        }

        bool IsShownByApproved(CellAddress address, int tableDefId, string rowKey)
            => sharedLocks is { HasAny: true }
               && sharedLocks.Shows(
                   tables.GetValueOrDefault(tableDefId), address, rowKey, row => rowMonths?.PeriodOfRow.ContainsKey((tableDefId, row)) == true,
                   row => snapshot.RowsByKey.ContainsKey((tableDefId, row)));

        // Without the journal nobody can tell, and the number stays.
        async Task HoldTotalsAsync(List<TotalOverLateRows> totals)
        {
            if (totals.Count > 0)
            {
                heldTotals.UnionWith(sharedReadChanges is null
                    ? totals.Select(t => t.Total)
                    : await sharedReadChanges.CountedWithLateRowsAsync(instance.DocumentId, periodKey, totals, ct).ConfigureAwait(false));
            }
        }

        async Task HoldTotalsOfAsync(IEnumerable<int> ids)
        {
            var totals = new List<TotalOverLateRows>();
            foreach (var formulaId in ids.Where(id => !rowLocal.Contains(id)))
            {
                if (!readsLateRows.TryGetValue(formulaId, out var read) || !formulas.TryGetValue(formulaId, out var owner) || !rowIdsByTable.TryGetValue(owner.Table.Id, out var rows))
                {
                    continue;
                }

                foreach (var (rowKey, columnDefId) in Targets(owner.Table, owner.Formula, context.RowKeys.Of(owner.Table, owner.Formula), rows, rowFilter: null))
                {
                    if (!rows.TryGetValue(rowKey, out var rowId))
                    {
                        continue;
                    }

                    var address = new CellAddress(periodKey, rowId, columnDefId);
                    leavesLateRowsOut.Add(address);
                    if (stored.GetValueOrDefault(new CellKey(0, owner.Table.Id, rowKey, columnDefId)) is { IsCalculated: true, IsEmpty: false }
                        && IsShownByApproved(address, owner.Table.Id, rowKey))
                    {
                        totals.Add(new TotalOverLateRows(address, read, firstLateRows[read]));
                    }
                }
            }

            await HoldTotalsAsync(totals).ConfigureAwait(false);
        }

        void EvaluateTargets(IEnumerable<int> ids, bool narrowRows)
        {
            foreach (var formulaId in ids)
            {
                // ⛔ Аудит L2-03 (AN-38): процесорна фаза — між формулами — перевіряє
                // токен. Без цього межа `MaxDuration` і запит скасування лише
                // «просили» зупинитися: задача рахувала далі, тримала оренду й писала
                // результат скасованого перерахунку.
                ct.ThrowIfCancellationRequested();

                if (!formulas.TryGetValue(formulaId, out var owner))
                {
                    continue;
                }

                if (!instanceByTable.TryGetValue(owner.Table.Id, out var target)
                    || !rowIdsByTable.TryGetValue(owner.Table.Id, out var rows))
                {
                    // Таблиці формули немає в цьому документі за цей період —
                    // рахувати нема куди. Це нормально: шаблон описує таблиці,
                    // яких конкретний документ може не містити (`ФВ-3.2`).
                    continue;
                }

                if (!parsed.TryGetValue(formulaId, out var expression) && !unreadable.Contains(formulaId))
                {
                    continue;
                }

                if (!byInstance.TryGetValue(target, out var sink))
                {
                    byInstance[target] = sink = [];
                }

                // ⛔ `CAL-03`, і саме тут проходить межа безпеки. Рядкове звуження
                // застосовується лише тоді, коли в цю таблицю в ЦЬОМУ прогоні
                // не пише жодна НЕлокальна ціль. Тоді й тільки тоді твердження
                // «усе, що може змінитися в таблиці, лежить у брудних рядках»
                // доводиться індукцією: базу дає насіння (брудні комірки), крок —
                // рядково-локальна формула, яка читає лише свій рядок і пише лише
                // в нього. Варіант із накопиченням «рядків, куди вже записали»
                // виглядав би розумнішим, але спирався б на порядок обчислення
                // цілей, а він тут не єдиний: відкладені rollup дописуються в
                // кінець списку ОКРЕМО відсортованою пачкою (`targets` вище).
                var rowFilter = narrowRows
                                && dirtyRows is not null
                                && rowLocal.Contains(formulaId)
                                && !tablesWithNonLocalTarget.Contains(owner.Table.Id)
                    ? dirtyRows
                    : null;

                Evaluate(
                    owner.Table, owner.Formula, expression, rows, rowFilter,
                    periodKey, context, values, stored, sink, errors, tables,
                    foreignByTable?.GetValueOrDefault(owner.Table.Id), overridden,
                    ownedElsewhere?.GetValueOrDefault(owner.Table.Id), rowMonths?.Kept, approvedRows, approvedRows?.CellsOf(target),
                    SharedNumberGuard.For(
                        sharedLocks, owner.Table, formulaId, row => rowMonths?.PeriodOfRow.ContainsKey((owner.Table.Id, row)) == true,
                        markedOfYear, WrittenNow),
                    sharedLocks,
                    row => snapshot.RowsByKey.ContainsKey((owner.Table.Id, row)),
                    approvedSheets,
                    heldTotals);
            }
        }

        await HoldTotalsOfAsync(targets).ConfigureAwait(false);
        EvaluateTargets(targets, narrowRows: true);

        // D-230: Rollup — ПІСЛЯ формул документа (значення джерела вже перераховані) і тим самим шляхом
        // запису: записи йдуть у `byInstance`, далі той самий `WriteBatchAsync`/аудит/гейти аркушів.
        // Уся логіка — в `IRelationRecalculator`; без активного Rollup/Check тут нічого не читається.
        var sums = relationsActive && formulaErrors is not null ? new RelationSums() : null;
        if (relationsActive)
        {
            // The marked numbers this pass did not work out: a relation finds the approved ones there, not those of today.
            var allWorkedOut = dirty is null && crossPeriodSources is null && copyPass is null && copyScope is null && sheetDefId is null;
            var notWorkedOut = persisted
                .Where(p => Domain.Entities.Calculations.FormulaError.IsMark(p.ErrorCode)
                            && (errors.Outcomes.GetValueOrDefault(p.Address) ?? approvedRows?.WorkedOut.Outcomes.GetValueOrDefault(p.Address)) is var outcome
                            && (outcome is null ? !allWorkedOut : outcome.Kind is not null))
                .Select(p => (p.TableDefId, p.ColumnDefId))
                .ToHashSet();
            bool SourceIsKnown(Calculations.RollupRelation? rollup)
                => notWorkedOut.Count == 0
                   || (rollup is not null
                       && tables.GetValueOrDefault(rollup.SourceTableDefId)?.Columns
                           .FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, rollup.Rollup.SourceColumn, StringComparison.Ordinal)) is { } source
                       && !notWorkedOut.Contains((rollup.SourceTableDefId, source.Id)));

            // An approved row or number of the year is worked out apart, like the cells of formulas (ApprovedRows).
            void KeepToday(Calculations.RelationCellWrite write)
            {
                if (approvedRows?.CellsOf(write.TargetInstanceId) is not { } today)
                {
                    return;
                }

                if (write.Unchanged)
                {
                    today.Remove(write.Record.Address);
                }
                else
                {
                    today[write.Record.Address] = write.Record;
                }
            }

            var rollupSeeds = new DirtySet();
            var pending = byInstance.Values
                .SelectMany(cells => cells.Values)
                .ToLookup(record => approvedSheets?.Keeps(record.TableDefId, record.Address.ColumnDefId) == true);

            var relationInput = new Calculations.RelationRunInput(
                snapshot, instance.TemplateVersionId, periodKey, instances, rowIdsBatch, pending[false].ToDictionary(r => r.Address))
            {
                PendingApproved = pending[true].ToDictionary(r => r.Address),
                Keeps = approvedSheets is null ? null : approvedSheets.Keeps,
                LateRows = lateRows,
            };
            var relationWrites = await relationRecalculator!.ComputeForDocumentAsync(relationInput, ct).ConfigureAwait(false);

            // F13: the same for the totals of relations. Whether such a total has a number says the write: without a formula that reads the cell it
            // is not among the stored ones here.
            if (firstLateRows.Count > 0)
            {
                var totals = new List<TotalOverLateRows>();
                foreach (var write in relationWrites)
                {
                    var read = write.Rollup?.SourceTableDefId ?? firstLateRows.MinBy(t => t.Value).Key;
                    if (!firstLateRows.TryGetValue(read, out var firstLateRow))
                    {
                        continue;
                    }

                    var address = write.Record.Address;
                    leavesLateRowsOut.Add(address);
                    if (write is { Unchanged: false, HadNumber: true }
                        && rowKeyByRowIdByInstance.GetValueOrDefault(write.TargetInstanceId)?.GetValueOrDefault(address.TableRowId) is { } row
                        && IsShownByApproved(address, write.Record.TableDefId, row))
                    {
                        totals.Add(new TotalOverLateRows(address, read, firstLateRow));
                    }
                }

                await HoldTotalsAsync(totals).ConfigureAwait(false);
            }

            foreach (var relationWrite in relationWrites)
            {
                // RS: прогін копії пише лише в екземпляри цієї копії (rollup/check в оригінали рахує прогін оригіналу).
                if (copyScope is not null
                    && !instances.Any(i => i.TableInstanceId == relationWrite.TargetInstanceId
                                           && i.SheetCopyId == copyScope.CopyId))
                {
                    continue;
                }

                // As with a formula: a column of another month is written by the calculation of that month only, and read from there.
                if (ownedElsewhere?.GetValueOrDefault(relationWrite.Record.TableDefId)?.Contains(relationWrite.Record.Address.ColumnDefId) == true)
                {
                    continue;
                }

                // P61: a typed number stays, as with a formula, and what reads the cell goes by it and not by the total.
                if (overridden?.Contains(relationWrite.Record.Address) == true)
                {
                    continue;
                }

                var keyOfTarget = rowKeyByRowIdByInstance.GetValueOrDefault(relationWrite.TargetInstanceId)
                    ?.GetValueOrDefault(relationWrite.Record.Address.TableRowId);
                if (keyOfTarget is not null)
                {
                    sums?.Add(relationWrite, keyOfTarget, SourceIsKnown(relationWrite.Rollup));
                }

                if (rowMonths is not null && keyOfTarget is not null
                    && rowMonths.Kept.Contains((relationWrite.Record.TableDefId, keyOfTarget)))
                {
                    if (approvedRows?.Keys.Contains((relationWrite.Record.TableDefId, keyOfTarget)) == true)
                    {
                        KeepToday(relationWrite);
                    }

                    continue;
                }

                // A rollup into a number of the year goes by the same rule as a formula: made of months alone it follows them.
                if (heldTotals.Contains(relationWrite.Record.Address) || sharedLocks?.KeepsRelation(
                        relationWrite.Rollup, tables.GetValueOrDefault(relationWrite.Record.TableDefId), relationWrite.Record.Address,
                        rowKeyByRowIdByInstance.GetValueOrDefault(relationWrite.TargetInstanceId)?.GetValueOrDefault(relationWrite.Record.Address.TableRowId),
                        row => rowMonths?.PeriodOfRow.ContainsKey((relationWrite.Record.TableDefId, row)) == true,
                        row => snapshot.RowsByKey.ContainsKey((relationWrite.Record.TableDefId, row))) == true)
                {
                    KeepShared(
                        relationWrite.Record.Address, relationWrite.Record.TableDefId,
                        rowKeyByRowIdByInstance[relationWrite.TargetInstanceId][relationWrite.Record.Address.TableRowId],
                        byInstance.GetValueOrDefault(relationWrite.TargetInstanceId), values, stored, sharedLocks!, approvedRows);
                    KeepToday(relationWrite);
                    rollupSeeds.Add(relationWrite.Record.Address);
                    continue;
                }

                // The cell may have a formula too, and that one was kept: the rollup writes over it.
                if (sharedLocks?.Kept.Remove(relationWrite.Record.Address) == true)
                {
                    sharedLocks.WithoutError.Remove(relationWrite.Record.Address);
                    approvedRows?.Release(relationWrite.TargetInstanceId, relationWrite.Record.Address);
                }

                if (!byInstance.TryGetValue(relationWrite.TargetInstanceId, out var relationSink))
                {
                    byInstance[relationWrite.TargetInstanceId] = relationSink = [];
                }

                if (relationWrite.Unchanged)
                {
                    relationSink.Remove(relationWrite.Record.Address);
                }
                else
                {
                    relationSink[relationWrite.Record.Address] = relationWrite.Record;
                }

                // P2-B / D-5: ціль Rollup — нове ДЖЕРЕЛО для формул, що її читають. Значення Rollup лягає в
                // контекст (формули нижче читають його, а не збережене у базі), а комірка — в насіння каскаду.
                // R15b-1: і для Unchanged теж. Власний вираз цілі (валідатор вимагає Formula-колонку) у цьому
                // самому прогоні міг покласти в контекст своє значення (`[X] * 0` → 0), яке Rollup (= збереженому)
                // не записує, але формули над ціллю вже порахували від нього; без каскаду вони лишались нульовими.
                if (rowKeyByRowIdByInstance.TryGetValue(relationWrite.TargetInstanceId, out var rowKeys)
                    && rowKeys.TryGetValue(relationWrite.Record.Address.TableRowId, out var targetRowKey))
                {
                    var numbers = approvedSheets?.Keeps(relationWrite.Record.TableDefId, relationWrite.Record.Address.ColumnDefId) == true
                        ? approvedSheets.Numbers
                        : values;
                    numbers[new CellKey(0, relationWrite.Record.TableDefId, targetRowKey, relationWrite.Record.Address.ColumnDefId)]
                        = Ecr.Expressions.Evaluation.CellValueMapping.ToExpressionValue(
                            relationWrite.Record.Value, Ecr.Expressions.Evaluation.ExpressionValue.Null);
                }

                rollupSeeds.Add(relationWrite.Record.Address);
            }

            // Каскад: формули над ціллю (і ті, що читають їхні результати) рахуються ПІСЛЯ запису Rollup. Без
            // цього вони читали б стару/порожню ціль: Rollup іде після циклу формул, а ціль не є насінням
            // правки. Ланцюжки Rollup → формула → Rollup, як і раніше, не підтримуються (один прохід).
            if (!rollupSeeds.IsEmpty)
            {
                var cascade = Plan(rollupSeeds, plan);
                var deferredCascade = TakeDeferredRollups(plan);
                var cascadeIds = cascade.Concat(deferredCascade).Where(InScope).Distinct().ToList();
                cascadeIds.Sort((a, b) => plan.EvaluationOrder(a).CompareTo(plan.EvaluationOrder(b)));

                var cascadeUnknown = new List<int>();
                var cascadeTargets = new List<int>();
                foreach (var formulaId in cascadeIds)
                {
                    if (!formulas.TryGetValue(formulaId, out var owner))
                    {
                        continue;
                    }

                    if (!parsed.TryGetValue(formulaId, out var expression))
                    {
                        var result = formulaEngine.Parse(owner.Formula.Expression, owner.Formula.Dialect);
                        if (result.Expression is null)
                        {
                            unreadable.Add(formulaId);
                            cascadeTargets.Add(formulaId);
                            continue;
                        }

                        parsed[formulaId] = expression = result.Expression;
                    }

                    if (!knownReads.Contains(formulaId) && RecalculationReadScope.MentionsCells(expression.Root))
                    {
                        cascadeUnknown.Add(formulaId);
                    }

                    cascadeTargets.Add(formulaId);
                }

                if (cascadeTargets.Count > 0)
                {
                    // Входи каскадних формул могли не потрапити в замикання читання першого проходу (воно
                    // будувалось від цілей, а не від цілі Rollup): докладаємо відсутнє, не чіпаючи вже порахованого.
                    var extraScope = RecalculationReadScope.Compute(
                        dependencies,
                        cascadeTargets,
                        formulas.ToDictionary(pair => pair.Key, pair => pair.Value.Table.Id),
                        cascadeUnknown);
                    var (extraValues, extraStored) = await LoadValuesAsync(
                        instance, extraScope, (instances, rowIdsBatch),
                        RecalculationReadScope.PeriodReferences(
                            cascadeTargets.Where(parsed.ContainsKey).Select(id => parsed[id].Root)),
                        ct, copyScope, loadExtras).ConfigureAwait(false);
                    await SeedNeighbourErrorsAsync(errors, loadExtras, periodKey, ct).ConfigureAwait(false);
                    foreach (var (key, value) in extraValues)
                    {
                        values.TryAdd(key, value);
                    }

                    foreach (var (key, value) in extraStored)
                    {
                        stored.TryAdd(key, value);
                    }

                    // ✎ P1 06.11: каскад рахує ВСІ рядки — знімок полів довідника, звужений для першого проходу,
                    // тут перечитується повним (для цілей обох проходів), інакше REGFIELD поза брудними рядками дав би #REF.
                    if (registryFieldsNarrowed)
                    {
                        var full = await LoadRegistryFieldsAsync(
                                dependencies, [.. targets, .. cascadeTargets], tables, rowIdsByTable, values, catalogue, ct)
                            .ConfigureAwait(false);
                        context = NewContext(full);
                        registryFieldsNarrowed = false;
                    }

                    MayReadAnyLateRow(cascadeUnknown);
                    await HoldTotalsOfAsync(cascadeTargets).ConfigureAwait(false);

                    // Рядкове звуження вимкнено: брудні рядки першого проходу не описують рядки цілі Rollup.
                    EvaluateTargets(cascadeTargets, narrowRows: false);
                }
            }
        }

        var written = byInstance.Values.Sum(cells => cells.Count);

        // ✎ C-1: комірки аркуша з помилкою — викликачу подання (RecalculateSheetForSubmitAsync), навіть коли нічого
        // не пишеться (та сама помилка, що вже збережена).
        errorSink?.AddRange(errors.Outcomes.Values
            .Where(o => o.Kind is not null
                        && (sheetDefId is null || (tables.TryGetValue(o.TableDefId, out var errorTable) && errorTable.SheetDefId == sheetDefId)))
            .Select(o => new FormulaErrorCell(
                o.TableDefId, instances.FirstOrDefault(i => i.TableDefId == o.TableDefId)?.SheetCopyId, o.RowKey,
                o.Address.ColumnDefId, o.Kind!, o.ErrorCode!, o.Source?.PeriodKey, o.Source?.TableDefId,
                o.Source?.RowKey, o.Source?.ColumnDefId)));

        var fullRun = dirty is null && crossPeriodSources is null && copyPass is null;
        var targetFormulas = targets.ToHashSet();
        var liveFormulas = formulas.Keys.ToHashSet();
        var errorDelta = formulaErrors is null
            ? FormulaErrorDelta.Empty
            : FormulaErrorDelta.Build(
                errors, persisted, instance.DocumentId, instanceByTable, instances,
                fullRun, targetFormulas, liveFormulas, now: clock.UtcNow, stays: sharedLocks is null ? null : sharedLocks.KeepsError);

        // The source is named only if one value of one other month started the pass.
        var changedIn = crossPeriodSources?.Select(s => (s.SourceSequence, s.TableDefId, s.ColumnDefId)).Distinct().ToList() is [var one]
            ? ((periodKey.Year * 100) + one.SourceSequence, one.TableDefId, one.ColumnDefId)
            : ((int, int, int)?)null;
        var marks = formulaErrors is null
            ? null
            : new ApprovedMonthMarks(
                [.. persisted.Where(p => Domain.Entities.Calculations.FormulaError.IsMark(p.ErrorCode))], errors.Outcomes, changedIn,
                IsGone: formula => fullRun && (targetFormulas.Contains(formula) || !liveFormulas.Contains(formula)),
                HasNumber: o => stored.TryGetValue(new CellKey(0, o.TableDefId, o.RowKey, o.Address.ColumnDefId), out var kept) && !kept.IsEmpty,
                approvedRows,
                HasError: approvedRows is null
                    ? null
                    : persisted.Where(p => !Domain.Entities.Calculations.FormulaError.IsMark(p.ErrorCode)).Select(p => p.Address).ToHashSet().Contains,
                Sums: sums);

        if (written == 0 && errorDelta.IsEmpty && marks?.Touched != true)
        {
            return null;
        }

        return new PendingFormulaWrite(
            instance, periodKey, instances, tables, byInstance, errorDelta, stored, rowKeyByRowIdByInstance,
            evaluationState, openAnchorYear, IsCrossPeriodPass: crossPeriodSources is not null, overridesActive,
            heldSheet, approverEditSheets, writeSubmitted, writeApproved, allowClosed, changedColumns, submittedWritten,
            submittedYearWritten, rowMonths, marks, sharedLocks)
        {
            ApprovedSheets = approvedSheets?.Sheets ?? (readsApprovals ? new HashSet<int>() : null),
            LeavesLateRowsOut = leavesLateRowsOut,
            WithoutFormula = emptied.Count == 0 ? null : (unfilled, !snapshot.WorkflowNone, emptied),
        };
    }

    /// <summary>
    /// The sheets of the document approved in the period, and which of their columns the pass does not write: all, but what the year keeps once is
    /// written as long as some month is open (<see cref="SheetWriteRule.WritesYear"/>). One command, none if the states of the year are read.
    /// </summary>
    private async Task<(IReadOnlySet<int> Sheets, Func<int, int, bool> Keeps)?> ApprovedColumnsAsync(
        long documentId, PeriodKey periodKey, Domain.Entities.Configuration.TemplateVersionSnapshot snapshot, IReadOnlyList<int>? year,
        IReadOnlyDictionary<int, IReadOnlyList<Domain.Entities.Workflow.ApprovalState>>? yearStates, bool writeSubmitted,
        IReadOnlySet<int>? approverEditSheets, int? heldSheet, CancellationToken ct)
    {
        var states = yearStates is not null && yearStates.TryGetValue(periodKey.Value, out var known)
            ? known
            : await workflow!.GetSheetsAsync(documentId, periodKey, ct).ConfigureAwait(false);

        // The sheet the caller holds is written whatever its state is: the caller refuses in its own words if that state does not allow the step.
        var approved = states.Where(s => s.SheetCopyId is null && s.Status == Domain.Enums.DocumentStatus.Approved && s.SheetDefId != heldSheet)
            .Select(s => s.SheetDefId).ToHashSet();
        if (approved.Count == 0)
        {
            return null;
        }

        Domain.Enums.DocumentStatus StatusOf(int sheet, int month)
            => yearStates?.GetValueOrDefault(month)?.FirstOrDefault(s => s.SheetDefId == sheet && s.SheetCopyId is null)?.Status
               ?? Domain.Enums.DocumentStatus.Draft;

        var writesYear = year is null
            ? []
            : approved.Where(sheet => SheetWriteRule.WritesYear(
                    year.Select(month => StatusOf(sheet, month)), sheet, writeSubmitted, writeApproved: false, approverEditSheets))
                .ToHashSet();
        var kept = new Dictionary<int, bool>();
        foreach (var sheet in snapshot.Sheets.Where(s => approved.Contains(s.Id)))
        {
            foreach (var table in sheet.Tables)
            {
                kept[table.Id] = writesYear.Contains(sheet.Id) && monthRouter is { Enabled: true } && monthRouter.AppliesToTable(table);
            }
        }

        return (approved, (table, column) => kept.TryGetValue(table, out var ofYear)
                                             && (!ofYear || !snapshot.ColumnsById.TryGetValue(column, out var def) || def.IsMonthColumn));
    }

    /// <summary>
    /// integ-recalc-atomic-visibility: writes what <see cref="ComputeAsync"/> computed in one transaction - values,
    /// audit and error state; the caller's output sets (changed columns, submitted sheets) only from what was written.
    /// </summary>
    /// <param name="pending">The computed pass.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetsHeld">The caller holds sheet locks already: no sheet lock is waited for (X6-02).</param>
    /// <param name="refuseIfApproved">Sheets whose approval refuses the write instead of skipping it (review MED-3).</param>
    /// <param name="holdMonth">The switch's own check and hold of the month; <c>null</c> - this write checks and holds it.</param>
    /// <param name="switchMarks">The marks of all passes of the switch; <c>null</c> - the only pass, it locks its own.</param>
    /// <returns>Number of cells written.</returns>
    private async Task<int> ApplyAsync(
        PendingFormulaWrite pending, CancellationToken ct, bool sheetsHeld = false, Func<(int SheetDefId, long? CopyId), bool>? refuseIfApproved = null,
        Func<CancellationToken, Task>? holdMonth = null, SwitchMarks? switchMarks = null)
    {
        var (instance, periodKey, instances, tables, byInstance, errorDelta, stored, rowKeyByRowIdByInstance,
            evaluationState, openAnchorYear, crossPeriodPass, overridesActive, heldSheet, approverEditSheets,
            writeSubmitted, writeApproved, allowClosed, changedColumns, submittedWritten, submittedYearWritten, rowMonths, marks, sharedLocks) = pending;

        // ⛔ `IsLateEdit` ОБЧИСЛЮЄТЬСЯ і тут (`D-70`, директива №09 `W8` п.6).
        // Похідне число, пораховане в `Grace`, — така сама пізня зміна, як і
        // введене руками: у звіт воно піде тим самим шляхом, і відрізняти їх
        // за походженням означало б залишити половину пізніх значень
        // непоміченими. «Хто змінив» тут і далі система (`SystemUserId`) —
        // це різні питання: КОЛИ і ХТО.
        // ✎ D-575: стан уже прочитано (FindEvaluationStateAsync вище); окремий запит — лише без нього (заглушки тестів).
        var periodState = evaluationState is { } known
            ? known.State
            : await periods
                .FindPeriodStateAsync(instance.DocumentId, periodKey.Value, ct)
                .ConfigureAwait(false);
        // WW-03 (рішення людини 13.10, п. 6): похідна зміна від правки ІНШОГО місяця — не «пізня».
        // ✎ recalc-window (рішення людини 12.12–13.12): число, перераховане в місяці, закритому для вводу (у вікні проєкту),
        // «пізнім» НЕ є — обчислене значення не правка людини; слід зміни — запис «перераховано після закриття вводу».
        var isLateEdit = !crossPeriodPass && periodState == Domain.Enums.PeriodState.Grace;

        // ✎ B104: прогін ВІДКРИТОГО якоря в Grace пише не-місячні цілі року — вони «пізні» за річним правилом
        // (AnnualPeriodRule.IsLate: є Grace і немає Open), як PATCH не-місячної колонки; місячні цілі (C_M01, таблиці
        // поза маршрутизацією) — за станом самого якоря. Стани року читаються лише коли якір у Grace (один запит).
        var annualLateEdit = isLateEdit && openAnchorYear is not null
            ? Security.AnnualPeriodRule.IsLate(
                await YearStatesAsync(instance.DocumentId, openAnchorYear, ct).ConfigureAwait(false))
            : isLateEdit;
        var nonMonthOf = new Dictionary<long, HashSet<int>>();

        // The month of the row a cell stands in; null - the table has none, or the row is shared by the year.
        int? RowPeriodOf(long target, int tableDefId, long rowId)
            => rowMonths is not null
               && rowKeyByRowIdByInstance.TryGetValue(target, out var keys)
               && keys.TryGetValue(rowId, out var rowKey)
               && rowMonths.PeriodOfRow.TryGetValue((tableDefId, rowKey), out var month)
                ? month
                : null;

        bool RecordIsLate(long target, CellRecord record)
        {
            if (RowPeriodOf(target, record.TableDefId, record.Address.TableRowId) is { } ofRow)
            {
                return !crossPeriodPass && rowMonths!.LatePeriods.Contains(ofRow);
            }

            if (annualLateEdit == isLateEdit)
            {
                return isLateEdit;
            }

            if (!nonMonthOf.TryGetValue(target, out var nonMonth))
            {
                nonMonthOf[target] = nonMonth = NonMonthRoutedColumns(target, instances, tables);
            }

            return nonMonth.Contains(record.Address.ColumnDefId) ? annualLateEdit : isLateEdit;
        }

        // ⛔ Q-2xx (аудит фази 3, звітність). До цього рядка формули шаблону
        // писалися в `doc.CellValue` ЧЕРЕЗ `cellStore.ApplyAsync` без жодного
        // запису в `aud.CellChange` — `RecalculationService` не мав
        // `IAuditWriter` серед залежностей узагалі. Похідне число, змінене
        // перерахунком (правка шаблону, пізній перерахунок після виправлення
        // формули, каскад від ручної правки), не лишало жодного сліду в
        // журналі, хоча коментар до `SystemUserId` — двома абзацами вище —
        // уже описував саме такий запис («означало б записати в аудит, що він
        // власноруч ввів число, якого не вводив»): аудит малося на увазі
        // писати, лише ніхто цього не зробив. `Origin = "Recalculation"` уже
        // описаний у контракті `CellChangeRecord` (`UserEdit | Import |
        // Recalculation | Migration`) — досі жоден код його не використовував.
        var now = clock.UtcNow;

        // Аркуш кожного екземпляра, у який цей прогін пише: ключ блокування
        // «документ × аркуш × період» (`ISheetEditGate`).
        var sheetOfInstance = instances
            .Where(t => (byInstance.ContainsKey(t.TableInstanceId) || errorDelta.Instances.Contains(t.TableInstanceId))
                        && tables.ContainsKey(t.TableDefId))
            .ToDictionary(t => t.TableInstanceId, t => (tables[t.TableDefId].SheetDefId, t.SheetCopyId));

        // ⚠ Рахується ВСЕРЕДИНІ транзакції: аркуш, поданий, поки прогін рахував,
        // не пишеться, і повернути «записано N» за нього означало б збрехати.
        var applied = 0;

        // ✎ B79: подані аркуші, у які прогін записав завдяки `writeSubmitted`; у набір викликача — лише після коміту.
        var submittedNow = submittedWritten is null ? null : new HashSet<(int SheetDefId, long? CopyId)>();

        // ✎ B79: подані місяці року, чиє не-місячне число цей прогін записав (річна розкладка); так само — після коміту.
        var yearNow = submittedYearWritten is null ? null : new HashSet<(int PeriodKey, int SheetDefId)>();

        // Told after the commit as well: a pass that is rolled back has changed nothing.
        var changedNow = changedColumns is null ? null : new HashSet<(int TableDefId, int ColumnDefId)>();

        // ⚠ Один запис на екземпляр: перерахунок торкається десятків комірок,
        // і окрема транзакція на кожну перетворила б фонову задачу на джерело
        // блокувань саме тоді, коли документ активно правлять.
        //
        // ⛔ Директива №14 частина 3, `DAT-02` п. 4 (він же `S-04`). До цього
        // тіло циклу давало ТРИ незалежні коміти на кожен екземпляр:
        // `ApplyAsync` комітив власною короткою транзакцією (ambient не було —
        // `NormalizedCellStore.ApplyAsync:257`), `WriteCellChangesAsync` писав
        // аудит поза нею, а `SaveChanges` закривав усе наприкінці. Збій між
        // ними лишав змінені числа БЕЗ рядка аудиту — тобто похідне значення,
        // яке ніхто не пояснить, і це рівно той стан, через який аудит сюди
        // взагалі заводили. Тепер `ApplyAsync` бачить ambient-транзакцію і
        // приєднується до неї (`NormalizedCellStore.ApplyAsync:243-252`):
        // значення й аудит лягають ОДНИМ комітом або не лягають зовсім.
        await uow.ExecuteInTransactionAsync(async token =>
        {
            // ⚠ Лічильник обнуляється на КОЖНУ спробу: стратегія повторів EF
            // може виконати це замикання вдруге.
            applied = 0;

            // ⛔ L6-02: перерахунок — теж писар комірок. Структура документа —
            // першою (подання, що кличе перерахунок, уже тримає її тим самим
            // власником): формули, пораховані за старою версією, після переносу
            // не пишуться під старими `ColumnDefId`.
            Documents.DocumentStructure.EnsureUnchanged(
                await sheetGate.EnterStructureForPeriodAsync(instance.DocumentId, exclusive: false, instance.PeriodKey, token).ConfigureAwait(false),
                instance.TemplateVersionId,
                instance.DocumentId);

            // ✎ LAND-YEAR B60: аркуші відкритого якоря, у які прогін пише не-місячне, — ще й агрегатний стан (окремий набір).
            // ✎ B103: і аркуші, де змінюється лише стан помилки формули НЕ-місячної комірки (значення не пишеться).
            var annualSheets = openAnchorYear is null
                ? null
                : AnnualTargetSheets(byInstance, sheetOfInstance, instances, tables, errorDelta.Cells());
            var annualWritable = annualSheets is { Count: > 0 } ? new HashSet<(int SheetDefId, long? CopyId)>() : null;

            // ✎ B79: аркуші, які прогін пише ЛИШЕ завдяки `writeSubmitted` (подані, не правка погоджувача) — щоб викликач
            // поставив позначку «перераховано після подання» рівно тим, у які справді щось записано. Набір обнуляється на
            // кожну спробу транзакції, як і лічильник.
            var submittedSheets = submittedWritten is null ? null : new HashSet<(int SheetDefId, long? CopyId)>();
            submittedNow?.Clear();

            // ✎ B79: аркуш річної розкладки → його ПОДАНІ місяці (стани читає `EnterSheetsAsync` під тими самими
            // блокуваннями, якими рахує агрегат). Не-місячна комірка пишеться за агрегатом року, тож її зміну мають
            // побачити погоджувачі всіх поданих місяців, а не лише періоду прогону.
            var submittedMonths = yearNow is null ? null : new Dictionary<(int SheetDefId, long? CopyId), List<int>>();
            yearNow?.Clear();

            void NoteAnnualWrite((int SheetDefId, long? CopyId) sheet)
            {
                if (submittedMonths is not null && submittedMonths.TryGetValue(sheet, out var months))
                {
                    foreach (var month in months)
                    {
                        yearNow!.Add((month, sheet.SheetDefId));
                    }
                }
            }

            var approved = marks is null && pending.ApprovedSheets is null ? null : new HashSet<(int SheetDefId, long? CopyId)>();
            var monthStates = rowMonths is null && sharedLocks is null
                ? null
                : new Dictionary<(int SheetDefId, int PeriodKey), Domain.Enums.DocumentStatus>();
            var writable = await EnterSheetsAsync(
                    instance.DocumentId, periodKey, sheetOfInstance.Values, heldSheet, token, approverEditSheets, writeSubmitted,
                    writeApproved,
                    annualWritable is null ? null : (openAnchorYear!, annualSheets!, annualWritable),
                    submittedSheets,
                    submittedMonths,
                    sheetsHeld,
                    refuseIfApproved,
                    approved,
                    monthStates)
                .ConfigureAwait(false);

            // A job starts again by itself. A submission or an approval (it holds its sheet) doesn't: the person is told to repeat it.
            Errors.ConcurrencyConflictException ChangedMeanwhile(int month, int sheet)
            {
                if (heldSheet is null)
                {
                    return StateChanged(instance.DocumentId, month, sheet);
                }

                if (logger is not null)
                {
                    LogSheetsChangedMeanwhile(logger, instance.DocumentId, sheet, month);
                }

                return SheetsChangedMeanwhile(instance.DocumentId);
            }

            // A sheet returned to work since: what reads it was calculated with the number it had. The job starts again.
            if (pending.ApprovedSheets is { } wereApproved
                && byInstance.Any(i => i.Value.Count > 0 && sheetOfInstance.TryGetValue(i.Key, out var key)
                                       && key.SheetCopyId is null && wereApproved.Contains(key.SheetDefId) && writable.Contains(key)))
            {
                throw ChangedMeanwhile(periodKey.Value, wereApproved.First(sheet => writable.Contains((sheet, null))));
            }

            // The other way round: a sheet approved since is not written, and what reads it was calculated with the number it does not get.
            foreach (var approvedNow in pending.ApprovedSheets is { } knownApproved
                         ? approved!.Where(sheet => sheet.CopyId is null && !knownApproved.Contains(sheet.SheetDefId))
                         : [])
            {
                if (byInstance.Any(i => i.Value.Count > 0 && sheetOfInstance.TryGetValue(i.Key, out var key) && key == approvedNow))
                {
                    throw ChangedMeanwhile(periodKey.Value, approvedNow.SheetDefId);
                }
            }

            // A month approved after the states were read shows a number of the year that was calculated without knowing it: the job starts again.
            if (sharedLocks is not null)
            {
                foreach (var ((sheet, month), _) in monthStates!.Where(s => s.Value == Domain.Enums.DocumentStatus.Approved))
                {
                    if (sharedLocks.IsNewApproval(sheet, month) && WritesGuarded(sheet))
                    {
                        throw ChangedMeanwhile(month, sheet);
                    }
                }
            }

            bool WritesGuarded(int sheet)
                => byInstance.Any(i => sheetOfInstance.TryGetValue(i.Key, out var key) && key == (sheet, null)
                    && i.Value.Keys.Any(a => sharedLocks!.Kinds.KindOfColumn(a.ColumnDefId) is SharedNumberKind.OfMonths or SharedNumberKind.Shared));

            // A cell of a row with a month: that month decides. A month that was approved after its state was read refuses the whole
            // pass, because the rows after it were calculated with the number it does not get; the job starts again.
            bool RowWritable((int SheetDefId, long? SheetCopyId) sheet, int month)
            {
                if (heldSheet is { } held && held == sheet)
                {
                    return month == periodKey.Value;
                }

                var state = monthStates!.GetValueOrDefault((sheet.SheetDefId, month));
                return SheetWriteRule.Writes(state, sheet.SheetDefId, writeSubmitted, writeApproved, approverEditSheets)
                    ? true
                    : throw ChangedMeanwhile(month, sheet.SheetDefId);
            }

            // The period may have been closed, or the project archived, since the run read its state: it is read again here and
            // the period's row is held to the commit, so a number of a closed month never changes - not even for a moment.
            // After the sheets (closing takes no sheet lock - no cycle); one command per write transaction. In the switch the
            // job does it (its results fall under the same check).
            if (holdMonth is not null)
            {
                await holdMonth(token).ConfigureAwait(false);
            }
            else
            {
                var denial = await periods
                    .HoldForRecalculationAsync(instance.DocumentId, periodKey.Value, allowClosed, token)
                    .ConfigureAwait(false);
                if (denial != Calculations.RecalculationWriteDenial.None)
                {
                    throw Calculations.RecalculationWritePolicy.ChangedMidRun(denial, instance.DocumentId, periodKey.Value);
                }
            }

            await EnsureStillWithoutFormulaAsync(pending, token).ConfigureAwait(false);

            void NoteSubmitted(long target, IReadOnlyList<CellRecord> records)
            {
                var sheetKey = sheetOfInstance[target];
                if (annualWritable is null || !annualSheets!.Contains(sheetKey))
                {
                    if (submittedSheets?.Contains(sheetKey) == true)
                    {
                        submittedNow!.Add(sheetKey);
                    }

                    return;
                }

                // ✎ B79: зміна поданого числа тут теж мусить дати позначку. Не-місячна комірка — усім поданим
                // місяцям року; місячна (C_M01, таблиця поза маршрутизацією) — поданому періоду прогону.
                var annualColumns = NonMonthRoutedColumns(target, instances, tables);
                if (records.Any(c => annualColumns.Contains(c.Address.ColumnDefId)
                                     && RowPeriodOf(target, c.TableDefId, c.Address.TableRowId) is null))
                {
                    NoteAnnualWrite(sheetKey);
                }

                if (yearNow is not null && rowMonths is not null)
                {
                    yearNow.UnionWith(records
                        .Select(c => RowPeriodOf(target, c.TableDefId, c.Address.TableRowId)).OfType<int>().Distinct()
                        .Where(m => monthStates!.GetValueOrDefault((sheetKey.SheetDefId, m)) == Domain.Enums.DocumentStatus.Submitted)
                        .Select(m => (m, sheetKey.SheetDefId)));
                }

                if (submittedSheets?.Contains(sheetKey) == true
                    && records.Any(c => !annualColumns.Contains(c.Address.ColumnDefId)))
                {
                    submittedNow!.Add(sheetKey);
                }
            }

            // ⛔ O2 (ФВ-9.8, замір I2). Доти тіло нижче виконувалося НА КОЖЕН
            // екземпляр: `ReadCellsAsync` → `MERGE doc.CellValue` →
            // `INSERT aud.CellChange`, тобто 3 × N_таблиць звернень на
            // документо-період (90 таблиць × 12 періодів = 1 080 `MERGE` на
            // документ-рік, ~11 мс ЦП SQL кожен — 66 % ЦП SQL річного
            // перерахунку). Тепер — по одному на документо-період: той самий
            // `MERGE` з табличним параметром (`ApplyBatchAsync`, P8), лише з
            // усіма екземплярами разом. Порядок і вміст записів ті самі:
            // екземпляри в порядку `byInstance`, комірки — в порядку `cells`.
            var batch = new List<(long Target, IReadOnlyList<CellRecord> Records)>();
            foreach (var (target, cells) in byInstance.Where(pair => pair.Value.Count > 0))
            {
                // ⛔ Аркуш поданий або затверджений — його обчислені числа вже в
                // зрізі подання й не змінюються (ФВ-9.17, `RecalculationWritePolicy`):
                // шлях змінити подане — Reopen. Екземпляр без відомого аркуша не
                // пишеться з тієї самої причини — перевірити його нема чим.
                if (!sheetOfInstance.TryGetValue(target, out var sheetKey))
                {
                    continue;
                }

                // ✎ LAND-YEAR B60: аркуш відкритого якоря з не-місячними цілями — кожна комірка під своїм станом:
                // не-місячна маршрутизованої таблиці — агрегат року, решта (C_M01, таблиці поза маршрутизацією) — січень.
                if (annualWritable is not null && annualSheets!.Contains(sheetKey))
                {
                    var annualColumns = NonMonthRoutedColumns(target, instances, tables);
                    var allowed = cells.Values
                        .Where(c => !annualColumns.Contains(c.Address.ColumnDefId) ? writable.Contains(sheetKey)
                            : RowPeriodOf(target, c.TableDefId, c.Address.TableRowId) is { } ofRow ? RowWritable(sheetKey, ofRow)
                            : annualWritable.Contains(sheetKey))
                        .ToList();
                    if (allowed.Count > 0)
                    {
                        batch.Add((target, allowed));
                    }

                    continue;
                }

                if (!writable.Contains(sheetKey))
                {
                    continue;
                }

                batch.Add((target, [.. cells.Values]));
            }

            // What this pass found changed, also when somebody has written the same number since: the readers in other months are
            // found from it, and a submission does not follow them.
            if (changedNow is not null)
            {
                changedNow.Clear();
                var tableOfInstance = instances.ToDictionary(t => t.TableInstanceId, t => t.TableDefId);
                foreach (var (target, records) in batch)
                {
                    if (!tableOfInstance.TryGetValue(target, out var changedTable))
                    {
                        continue;
                    }

                    foreach (var record in records)
                    {
                        changedNow.Add((changedTable, record.Address.ColumnDefId));
                    }
                }
            }

            if (batch.Count > 0)
            {
                var written = await WriteBatchAsync(
                    instance.DocumentId, batch, rowKeyByRowIdByInstance, RecordIsLate, now, token, overridesActive,
                    SubmitCorrelationOf(heldSheet)
                        ?? (pending.StartedAt is { } startedAt ? Calculations.CalculationMark.Of(periodKey.Value, startedAt) : null),
                    switchMarks, pending.LeavesLateRowsOut, pending.WithoutFormula?.Cells)
                    .ConfigureAwait(false);

                // Counted and marked "recalculated after submission" is only what was really written: a submission that calculated
                // the same number while this pass waited for its sheet has left nothing to change.
                applied = written.Sum(item => item.Records.Count);
                foreach (var (target, records) in written)
                {
                    NoteSubmitted(target, records);
                }
            }

            if (pending.WithoutFormula is { } gone)
            {
                await formulaOverrides!.ForgetPermitPartsAsync(periodKey, gone.Cells, token).ConfigureAwait(false);
            }

            if (marks is not null && (marks.Touched || approved!.Count > 0))
            {
                // A row with a month of its own that is in the pass is written: those of approved months are apart (ApprovedRows).
                bool Kept(long target, CellRecord cell)
                    => RowPeriodOf(target, cell.TableDefId, cell.Address.TableRowId) is null
                       && sheetOfInstance.TryGetValue(target, out var sheetKey) && approved!.Contains(sheetKey)
                       && !(annualWritable is not null && annualSheets!.Contains(sheetKey) && annualWritable.Contains(sheetKey)
                            && NonMonthRoutedColumns(target, instances, tables).Contains(cell.Address.ColumnDefId));

                // A column added after the approval has no approved number that could be "another one today": the cell is empty there, and the
                // head of the column says why. One command, only when some number of an approved month differs.
                var late = byInstance.Any(i => i.Value.Values.Any(c => Kept(i.Key, c)))
                           || marks.Rows?.Different.Values.Any(cells => cells.Count > 0) == true
                    ? (await rowStore
                        .GetLateColumnsAsync([.. instances.Select(i => i.TableInstanceId)], periodKey, Security.LateRowsOf.Page, token)
                        .ConfigureAwait(false))
                    .SelectMany(c => c.Months.Select(m => (c.TableInstanceId, c.ColumnDefId, Month: m)))
                    .ToHashSet()
                    : [];
                bool KeptAndCovered(long target, CellRecord cell)
                    => Kept(target, cell) && !late.Contains((target, cell.Address.ColumnDefId, periodKey.Value));

                if (late.Count > 0)
                {
                    marks.Rows?.LeaveOut((target, cell) => late.Contains((
                        target, cell.Address.ColumnDefId, RowPeriodOf(target, cell.TableDefId, cell.Address.TableRowId) ?? periodKey.Value)));
                }

                var (marked, unmarked) = marks.Change(instance.DocumentId, byInstance, KeptAndCovered, instances, now);
                if (marked.Count + unmarked.Count > 0)
                {
                    await formulaErrors!.ApplyAsync(marked, unmarked, token).ConfigureAwait(false);
                }
            }

            // ✎ C-1 (D-475): стан помилок і події журналу — лише для аркушів, у які прогін пише (поданий/затверджений
            // аркуш не чіпається, як і його значення), тим самим комітом, що й значення.
            // ✎ B103: стан помилки — за тим самим вибором стану аркуша на комірку, що й значення (B60(а)): не-місячна
            // колонка маршрутизованої таблиці на аркуші відкритого якоря — агрегат року, решта — період прогону.
            if (!errorDelta.IsEmpty)
            {
                bool ErrorWritable(FormulaErrorRow row)
                {
                    if (!sheetOfInstance.TryGetValue(row.TableInstanceId, out var sheetKey))
                    {
                        return false;
                    }

                    if (rowMonths is not null && rowMonths.PeriodOfRow.TryGetValue((row.TableDefId, row.RowKey), out var ofRow))
                    {
                        return !rowMonths.Kept.Contains((row.TableDefId, row.RowKey))
                               && annualSheets?.Contains(sheetKey) == true && RowWritable(sheetKey, ofRow);
                    }

                    return annualWritable is not null
                           && annualSheets!.Contains(sheetKey)
                           && NonMonthRoutedColumns(row.TableInstanceId, instances, tables).Contains(row.ColumnDefId)
                        ? annualWritable.Contains(sheetKey)
                        : writable.Contains(sheetKey);
                }

                await ApplyFormulaErrorsAsync(
                        errorDelta, instance.DocumentId, stored, ErrorWritable, now, token, SubmitCorrelationOf(heldSheet))
                    .ConfigureAwait(false);
            }

            await uow.SaveChangesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ✎ B79: лише після коміту — подані аркуші, у які цей прогін справді записав.
        if (submittedNow is { Count: > 0 })
        {
            submittedWritten!.UnionWith(submittedNow);
        }

        if (changedNow is { Count: > 0 })
        {
            changedColumns!.UnionWith(changedNow);
        }

        if (yearNow is { Count: > 0 })
        {
            submittedYearWritten!.UnionWith(yearNow);
        }

        return applied;
    }

    /// <summary>
    /// integ-recalc-atomic-visibility (DESIGN 1): a computed, not yet written formula pass of one view of a document
    /// period - values by instance, the error-state delta and everything the write takes from the computation. Lives one step.
    /// </summary>
    internal sealed record PendingFormulaWrite(
        TableInstanceRef Instance,
        PeriodKey PeriodKey,
        IReadOnlyList<TableInstanceRef> Instances,
        Dictionary<int, Domain.Entities.Configuration.TableDef> Tables,
        Dictionary<long, Dictionary<CellAddress, CellRecord>> ByInstance,
        FormulaErrorDelta ErrorDelta,
        Dictionary<CellKey, CellValueData> Stored,
        Dictionary<long, Dictionary<long, string>> RowKeyByRowIdByInstance,
        PeriodEvaluationState? EvaluationState,
        IReadOnlyList<int>? OpenAnchorYear,
        bool IsCrossPeriodPass,
        bool OverridesActive,
        (int SheetDefId, long? CopyId)? HeldSheet,
        IReadOnlySet<int>? ApproverEditSheets,
        bool WriteSubmitted,
        bool WriteApproved,
        bool AllowClosed,
        HashSet<(int TableDefId, int ColumnDefId)>? ChangedColumns,
        HashSet<(int SheetDefId, long? CopyId)>? SubmittedWritten,
        HashSet<(int PeriodKey, int SheetDefId)>? SubmittedYearWritten,
        RowMonthLocks? RowMonths,
        ApprovedMonthMarks? Marks = null,
        SharedNumberLocks? SharedLocks = null)
    {
        /// <summary>As <see cref="FormulaWriteOutputs.StartedAt"/>.</summary>
        public DateTime? StartedAt { get; init; }

        /// <summary>Sheets that were approved when the pass was worked out; <c>null</c> - the pass is of one sheet, or approvals don't matter to it.</summary>
        public IReadOnlySet<int>? ApprovedSheets { get; init; }

        /// <summary>Totals over rows of which some were added after the approval: the record of their number says that those are left out.</summary>
        public IReadOnlySet<CellAddress>? LeavesLateRowsOut { get; init; }

        /// <summary>P61: columns that nothing fills, and the cells of them that are emptied; <c>null</c> - none.</summary>
        public (IReadOnlyList<Documents.VersionMigration.ColumnWithoutFormula> Columns, bool Approvals, IReadOnlySet<CellAddress> Cells)? WithoutFormula { get; init; }
    }

    /// <summary>✎ C-1 (далі C-5, C-11): що завантажувач періодів бере й віддає понад значення комірок.</summary>
    private sealed class PeriodLoadExtras
    {
        /// <summary>C-1: екземпляри ІНШИХ періодів (зсув ≠ 0) з тієї самої версії, що мають стан помилок формул.</summary>
        public List<(int Offset, long TableInstanceId)> ErrorInstances { get; } = [];

        /// <summary>✎ C-5: дефолти колонок версії прогону — значення комірок, яких немає (поточний і сусідні періоди).</summary>
        public ColumnDefaultSet Defaults { get; init; } = ColumnDefaultSet.Empty;

        /// <summary>
        /// ✎ C-11: рядки сусідніх періодів (зсув, таблиця версії прогону) — джерело рядків предиката зі зсувом.
        /// Посилання на вже прочитані словники, без копій; каскад Rollup доповнює той самий об'єкт.
        /// </summary>
        public Dictionary<(int PeriodOffset, int TableDefId), IReadOnlyDictionary<string, long>> OtherPeriodRows { get; } = [];

        /// <summary>F13: all tables of the other periods that were read, by offset; only where a sheet may be approved.</summary>
        public SortedDictionary<int, IReadOnlyList<TableInstanceRef>> ApprovedPeriods { get; } = [];

        /// <summary>F13: the late rows of the first of them, so that the cascade does not ask again.</summary>
        public (int Offset, IReadOnlySet<long> Rows)? LateRows { get; set; }
    }

    /// <summary>
    /// ✎ D-575: знімає збережені помилки формул періоду, який ще не відкрито (їх дав прогін до D-575 або чернетка
    /// проєкту) — лише рядки <c>calc.FormulaError</c>; значення комірок не чіпаються.
    /// </summary>
    private async Task DropAwaitingOpenErrorsAsync(
        IReadOnlyList<TableInstanceRef> instances, PeriodKey periodKey, CancellationToken ct)
    {
        // ✎ D-575: прапорець — із того самого запиту екземплярів (EXISTS), тож без помилок — нуль звернень.
        var flagged = instances.Where(i => i.HasFormulaErrors).Select(i => i.TableInstanceId).Distinct().ToList();
        if (formulaErrors is null || flagged.Count == 0)
        {
            return;
        }

        var stale = await formulaErrors.ReadInstancesAsync(flagged, periodKey, ct).ConfigureAwait(false);
        if (stale.Count > 0)
        {
            await formulaErrors.ApplyAsync([], [.. stale.Select(e => e.Address)], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ✎ C-1: засіває стан помилок сусідніх періодів, які прочитав завантажувач (їхні комірки з помилкою — «недовірені»
    /// для читачів цього прогону). Один запит на зсув і лише коли такі екземпляри є.
    /// </summary>
    private async Task SeedNeighbourErrorsAsync(
        FormulaErrorTracker errors, PeriodLoadExtras extras, PeriodKey periodKey, CancellationToken ct)
    {
        if (formulaErrors is not null)
        {
            foreach (var group in extras.ErrorInstances.GroupBy(e => e.Offset))
            {
                var neighbour = await formulaErrors.ReadInstancesAsync(
                        [.. group.Select(e => e.TableInstanceId).Distinct()], new PeriodKey(periodKey.Value + group.Key), ct)
                    .ConfigureAwait(false);
                errors.Seed(neighbour, group.Key);
            }
        }

        extras.ErrorInstances.Clear();
    }

    /// <summary>
    /// ✎ C-1 (D-475): пише різницю стану помилок формул і події журналу <c>CalcError</c>/<c>CalcErrorResolved</c> —
    /// лише для екземплярів аркушів, у які прогін пише. Значення комірки подія не змінює (<c>OldValue = NewValue</c>).
    /// </summary>
    /// <summary>
    /// ✎ PERF-01 (<c>D-564a</c>, повторний огляд L-a): прогін подання (тримає лок аркуша × періоду, НЕ лок документа) позначає
    /// свої записи журналу <see cref="Documents.CellChangeOrigins.SubmitRecalculationCorrelation"/>: незакомічений запис такого
    /// прогону може отримати <c>Id</c> не більший за межу журналу кроку перерахунку іншого місяця, що саме завершився, —
    /// планувальник кнопки року ловить такі записи ще й за часом (запас 60 хв), а не лише за <c>Id</c>.
    /// </summary>
    private static string? SubmitCorrelationOf((int SheetDefId, long? CopyId)? heldSheet)
        => heldSheet is null ? null : Documents.CellChangeOrigins.SubmitRecalculationCorrelation;

    private async Task ApplyFormulaErrorsAsync(
        FormulaErrorDelta delta, long documentId, Dictionary<CellKey, CellValueData> stored,
        Func<FormulaErrorRow, bool> writable, DateTime now, CancellationToken ct, string? correlationId = null)
    {
        await formulaErrors!.ApplyAsync(
                [.. delta.Upserts.Where(writable)],
                [.. delta.Deletes.Where(writable).Select(d => d.Address)],
                ct)
            .ConfigureAwait(false);

        var events = delta.Events.Where(e => writable(e.Row)).ToList();
        if (events.Count == 0)
        {
            return;
        }

        await audit.WriteCellChangesAsync(
                [.. events.Select(e =>
                {
                    var current = stored.TryGetValue(new CellKey(0, e.Row.TableDefId, e.Row.RowKey, e.Row.ColumnDefId), out var cell)
                        ? Describe(cell)
                        : null;
                    return new CellChangeRecord(
                        now, e.Row.Address, documentId, e.Row.RowKey,
                        OldValue: current, NewValue: current, SystemUserId,
                        Origin: e.Resolved ? Documents.CellChangeOrigins.CalcErrorResolved : Documents.CellChangeOrigins.CalcError,
                        IsLateEdit: false, CorrelationId: correlationId,
                        Reason: FormulaErrorAuditReason.Of(e.Row, e.Resolved));
                })],
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Пише обчислені комірки ВСІХ екземплярів документо-періоду одним пакетом:
    /// одне читання старих значень, один <c>MERGE</c>, один запис аудиту.
    /// </summary>
    /// <param name="documentId">Документ прогону.</param>
    /// <param name="batch">Екземпляри, у які писати можна, з їхніми комірками — у порядку запису.</param>
    /// <param name="rowKeyByRowIdByInstance">Ключ рядка за його ідентифікатором — для аудиту.</param>
    /// <param name="isLateEdit">
    /// Зміна в <c>Grace</c> (<c>D-70</c>) — на ЗАПИС (екземпляр, комірка): ✎ B104 не-місячна ціль відкритого якоря
    /// бере річне правило, місячна — стан свого періоду.
    /// </param>
    /// <param name="now">Мить зміни для аудиту.</param>
    /// <param name="lockOverrides">✎ D-461: блокувати й перечитати позначки ручних значень перед записом (лише коли вони можливі).</param>
    /// <param name="correlationId">✎ PERF-01 (L-a): позначка записів перерахунку подання (<see cref="SubmitCorrelationOf"/>); <c>null</c> — інший прогін.</param>
    /// <param name="marks">Marks of the manual values of all batches of the switch, taken in one order; <c>null</c> - every batch takes its own.</param>
    /// <param name="leavesLateRowsOut">Cells calculated without the rows added after the approval; the journal says so. <c>null</c> - none.</param>
    /// <param name="withoutFormula">Cells emptied because nothing fills them any more; the journal says so. <c>null</c> - none.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Виконується ВСЕРЕДИНІ транзакції запису, під спільними блокуваннями
    /// аркушів (<see cref="EnterSheetsAsync"/>): сховище й аудит приєднуються
    /// до ambient-транзакції (Q-243), тож значення й аудит, як і доти, лягають
    /// одним комітом або не лягають зовсім.
    ///
    /// ⚠ Пакет рівносильний поштучному запису за побудовою: адреси різних
    /// екземплярів не перетинаються (рядок належить рівно одному екземпляру),
    /// тож запис одного не змінює «старих» значень іншого, і прочитати їх усі
    /// до запису — те саме, що читати перед кожним
    /// (<c>RecalculationBatchWriteTests</c>, побайтне порівняння з поштучним).
    /// </remarks>
    private async Task<List<(long Target, IReadOnlyList<CellRecord> Records)>> WriteBatchAsync(
        long documentId,
        List<(long Target, IReadOnlyList<CellRecord> Records)> batch,
        Dictionary<long, Dictionary<long, string>> rowKeyByRowIdByInstance,
        Func<long, CellRecord, bool> isLateEdit,
        DateTime now,
        CancellationToken ct,
        bool lockOverrides = false,
        string? correlationId = null,
        SwitchMarks? marks = null,
        IReadOnlySet<CellAddress>? leavesLateRowsOut = null,
        IReadOnlySet<CellAddress>? withoutFormula = null)
    {
        // ⚠ Старі значення читаються ДО запису — після `ApplyBatchAsync` їх уже
        // немає ніде, а саме вони й становлять половину запису аудиту
        // (той самий порядок, що в `PatchCellsHandler.ReadPreviousValuesAsync`).
        // ✎ D-461: ручне значення, поставлене ПАРАЛЕЛЬНО з цим прогоном (після читання позначок на старті), не
        // перезаписується: позначки адрес запису блокуються до коміту й перечитуються — та, що вже є, знімає адресу з
        // пакета; правка, що ставить нову, чекає на цей коміт і пише ручне значення після. Одна команда на пакет.
        if (marks is not null || (lockOverrides && formulaOverrides is not null))
        {
            var locked = marks is not null
                ? await marks.LockAsync(ct).ConfigureAwait(false)
                : await formulaOverrides!
                    .LockKeysAsync([.. batch.SelectMany(item => item.Records.Select(r => r.Address))], ct)
                    .ConfigureAwait(false);
            if (locked.Count > 0)
            {
                var unlocked = batch
                    .Select(item => (item.Target, Records: (IReadOnlyList<CellRecord>)[.. item.Records.Where(r => !locked.Contains(r.Address))]))
                    .Where(item => item.Records.Count > 0)
                    .ToList();
                if (unlocked.Count == 0)
                {
                    return [];
                }

                batch = unlocked;
            }
        }

        var previous = await cellStore
            .ReadCellsAsync([.. batch.SelectMany(item => item.Records.Select(r => r.Address))], ct)
            .ConfigureAwait(false);

        // Compared once more, with the values as they are under the sheet's lock: the pass compared with what it had read before it
        // waited, and a submission may have written the same numbers since. The whole value is compared, not only the number:
        // typed or calculated, the unit, empty or missing. The state of formula errors is written apart, whatever is left here.
        batch = [.. batch
            .Select(item => (item.Target, Records: (IReadOnlyList<CellRecord>)
                [.. item.Records.Where(r => !CellValueComparison.AreEqual(previous.GetValueOrDefault(r.Address), r.Value))]))
            .Where(item => item.Records.Count > 0)];
        if (batch.Count == 0)
        {
            return batch;
        }

        // The journal goes first: it needs only the old values, already read, and locks nothing an edit asks for. The rows and the
        // cells are held from the write below to the commit, so an edit of them no longer waits for the journal too. One transaction:
        // the values and the journal are committed or rolled back together, whatever their order.
        await cellStore.LimitLockWaitAsync(ct).ConfigureAwait(false);

        // ⛔ `DAT-02` п. 2: аудит пишеться рівно по `Records`, тобто по тому,
        // що ПІШЛО в `upserts`. Фільтр незміненого стоїть в `Evaluate` і вище (під
        // блокуванням) — до того, як комірка потрапить у цей список, — щоб журнал і
        // сховище не могли розійтися: другого переліку, який довелося б
        // тримати в тому самому стані, тут немає.
        await audit.WriteCellChangesAsync(
            [.. batch.SelectMany(item =>
            {
                var rowKeyByRowId = rowKeyByRowIdByInstance.TryGetValue(item.Target, out var found)
                    ? found
                    : new Dictionary<long, string>();

                return item.Records.Select(r => new CellChangeRecord(
                    now, r.Address, documentId,
                    RowKey: rowKeyByRowId.GetValueOrDefault(r.Address.TableRowId, string.Empty),
                    OldValue: Was(previous, r.Address),
                    NewValue: Describe(r.Value),
                    SystemUserId,
                    Origin: "Recalculation",
                    isLateEdit(item.Target, r),
                    CorrelationId: correlationId,
                    Reason: leavesLateRowsOut?.Contains(r.Address) == true ? Security.LateRows.LeftOutReason
                        : withoutFormula?.Contains(r.Address) == true ? Documents.VersionMigration.ColumnsWithoutFormula.Reason : null));
            })],
            ct).ConfigureAwait(false);

        await cellStore.ApplyBatchAsync(
            [.. batch.Select(item => new CellChangeSet(
                        item.Target,
                        item.Records,
                        Deletes: [],

                        // ⛔ `D14-07` (директива №14 частина 3, `DAT-02` п. 3).
                        // Доти сюди йшли ВСІ рядки батчу, і `TouchRowsAsync`
                        // піднімав `RowVersion` кожному — включно з рядками,
                        // де перерахунок нічого не змінив. Наслідок бачив не
                        // перерахунок, а людина: її сітка тримала версії,
                        // видані попереднім `PATCH`, фонова задача підміняла
                        // їх усі, і наступне автозбереження діставало
                        // `ECR-CELL-0409` на порожньому місці.
                        //
                        // ⚠ `RowVersion` стереже ВВЕДЕНЕ: два оператори за
                        // одну комірку. Обчислена колонка має тип `Formula`,
                        // писати в неї руками сервер відмовляє
                        // (`ECR-CELL-4221`), тож конкурувати за неї нема кому,
                        // і версія рядка про неї нічого не каже. Перевірено
                        // перед зміною: `RowVersion` не входить у жоден
                        // `ETag` (у зрізу таблиці `ETag` немає взагалі), а
                        // єдиний його споживач — `baseVersion` оптимістичного
                        // блокування (`PatchCellsHandler`, `useCellPatch.ts`).
                        // Гонку двох перерахунків одного документа закриває
                        // `MI-02` (черга з виключністю на ціль), а не версія
                        // рядка: вона її й не закривала — обидва прогони
                        // однаково пишуть без `ExpectedRowVersions`.
                        TouchedRowIds: [],
                        ChangedByUserId: SystemUserId,

                        // Сховище прапорця набору не читає (лише аудит нижче); «пізній», якщо пізній хоч один запис.
                        item.Records.Any(r => isLateEdit(item.Target, r)))
                    {
                        // The rows keep their versions (above), so the documents that read this one learn about the new numbers
                        // from the version of the instance. Only changed numbers get here.
                        TouchesInstance = true,

                        // The insert of a new cell needs its row; known from the old values, no read of its own.
                        RowsOfNewCells =
                        [
                            .. item.Records.Where(r => !previous.ContainsKey(r.Address)).Select(r => r.Address.TableRowId).Distinct(),
                        ],
                    })],
            ct).ConfigureAwait(false);
        return batch;
    }

    /// <summary>
    /// Спільні блокування аркушів, у які пише прогін, — у СТАБІЛЬНОМУ порядку;
    /// повертає аркуші, у які писати можна.
    /// </summary>
    /// <param name="documentId">Документ прогону.</param>
    /// <param name="periodKey">Період прогону.</param>
    /// <param name="sheets">Аркуші екземплярів (з копією; <c>null</c> — оригінал), у які прогін пише (з повторами).</param>
    /// <param name="heldSheet">
    /// Аркуш (з копією), виняткове блокування якого вже тримає викликач (подання): не
    /// блокується вдруге і вважається придатним до запису.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Що було. Перерахунок читав дані й писав <c>doc.CellValue</c> без
    /// жодного блокування і без перевірки стану аркуша. Подання, що
    /// перетиналося з ним, фіксувало у <c>calc.SubmissionSnapshot</c> старе
    /// обчислене число, а перерахунок одразу після того писав нове в живу комірку
    /// вже ПОДАНОГО аркуша — подана форма й дані розходились мовчки
    /// (<c>SubmitRecalculationRaceTests</c>, обидва порядки). Той самий дефект і
    /// без гонки: каскадна задача після правки (<c>FormulaRecalculationJob</c>)
    /// стану аркуша не перевіряла зовсім, тож правка → «Подати» → задача з черги
    /// переписувала подане число.
    ///
    /// ⚠ Порядок блокувань — за ключем «документ × аркуш × період», тобто
    /// всередині одного прогону (документ і період сталі) — за
    /// <c>SheetDefId</c> за зростанням. Прогін бере кілька СПІЛЬНИХ блокувань в
    /// одній транзакції; спільні між собою сумісні, але черга SQL Server FIFO:
    /// спільний запит стає за винятковим (подання), що вже чекає. Два
    /// багатоаркушеві власники спільних блокувань у різному порядку плюс два
    /// подання в черзі дають цикл; однаковий порядок його виключає. Подання
    /// тримає ОДИН ключ і на перерахунок не чекає ні на що інше, правка — теж
    /// один ключ.
    ///
    /// ⚠ Не взято вчасно — <c>ECR-DOC-4091</c> з порту: задача падає з причиною,
    /// а не пише повз блокування.
    ///
    /// ⛔ X6-02: чекати (до 30 с) дозволено лише ПЕРШИЙ аркуш, поки прогін ще не
    /// тримає жодного. Наступні — без черги (<see cref="ISheetEditGate.EnterEditNoWaitAsync"/>):
    /// черга FIFO, і прогін, що чекав аркуш N, тримаючи S на аркушах 1…N-1, ставив
    /// за собою подання тих аркушів, а за ними — автозбереження всіх, хто їх правив
    /// (аж до 409 «аркуш подається»). Відмова відкочує транзакцію запису й звільняє
    /// все взяте; фонова задача повторює прогін пізніше (<c>FormulaRecalculationJob</c>
    /// відкладає себе, <c>RecalculationJob</c> — теж відкладає себе, Y1-02).
    /// </remarks>
    /// <param name="approverEditSheets">
    /// ✎ D-442 (борг AN-129): аркуші, у яких правку зробив погоджувач поточного кроку. Такий аркуш пишеться,
    /// якщо під спільним блокуванням він і досі <c>Submitted</c>: формули оновлюються одразу, як у чернетці,
    /// а не лише на затвердженні. Хто погоджувач, перевірено під блокуванням у момент правки
    /// (<c>PatchCellsHandler.EnsureSheetStillEditableAsync</c>); прогін лише виводить обчислені числа з уже
    /// записаних входів. <c>Approved</c> не пишеться ніколи (затвердження бере ВИНЯТКОВЕ блокування й
    /// перераховує аркуш саме, <c>ApprovalSnapshotRefresh</c>); інші подані аркуші — так само пропускаються.
    /// </param>
    /// <param name="writeSubmitted">✎ UAT-recalc-ux: писати й ПОДАНІ аркуші (✎ B79: кожен прогін <c>RecalculationJob</c> і каскад); затверджені — ніколи.</param>
    /// <param name="openAnchor">
    /// ✎ LAND-YEAR B60: прогін ВІДКРИТОГО якоря річної розкладки — місяці року, аркуші з не-місячними цілями і куди
    /// скласти ті з них, що пишуться за АГРЕГАТОМ (<see cref="Security.AnnualPeriodRule.AggregateStatus"/>, як PATCH);
    /// повернений набір для цих аркушів — за станом самого періоду прогону (місячні цілі). <c>null</c> — як доти.
    /// </param>
    /// <param name="submittedByFlag">
    /// ✎ B79: куди скласти ПОДАНІ аркуші, які прогін пише саме через <paramref name="writeSubmitted"/> (не правка
    /// погоджувача); <c>null</c> — не збирати. Подані місяці аркуша річної розкладки — у <paramref name="submittedMonths"/>.
    /// </param>
    /// <param name="submittedMonths">
    /// ✎ B79: аркуш річної розкладки (гілка <paramref name="openAnchor"/>) → місяці
    /// року, де він ПОДАНИЙ (прочитано під блокуваннями цього ж входу; правка погоджувача D-442 — без місяців);
    /// <c>null</c> — не збирати.
    /// </param>
    /// <param name="writeApproved">✎ B80 N5 (D-554): писати й ЗАТВЕРДЖЕНІ аркуші — лише явне перекриття адміністратора (<c>Calculation.RecalculateApprovedDependents</c>); інакше затверджені не пишуться ніколи.</param>
    /// <param name="sheetsHeld">The caller holds sheet locks already (the methodology switch): no wait at all (X6-02).</param>
    /// <param name="refuseIfApproved">Review MED-3: approved sheets that refuse instead of being skipped.</param>
    /// <param name="approvedKept">Gets the sheets whose month is approved and is not written.</param>
    /// <param name="monthStates">Gets the state of every month a sheet was locked for (rows of months); <c>null</c> - not collected.</param>
    private async Task<IReadOnlySet<(int SheetDefId, long? CopyId)>> EnterSheetsAsync(
        long documentId, PeriodKey periodKey, IEnumerable<(int SheetDefId, long? CopyId)> sheets,
        (int SheetDefId, long? CopyId)? heldSheet, CancellationToken ct,
        IReadOnlySet<int>? approverEditSheets = null, bool writeSubmitted = false, bool writeApproved = false,
        (IReadOnlyList<int> Months, IReadOnlySet<(int SheetDefId, long? CopyId)> Sheets,
            HashSet<(int SheetDefId, long? CopyId)> Writable)? openAnchor = null,
        HashSet<(int SheetDefId, long? CopyId)>? submittedByFlag = null,
        Dictionary<(int SheetDefId, long? CopyId), List<int>>? submittedMonths = null,
        bool sheetsHeld = false,
        Func<(int SheetDefId, long? CopyId), bool>? refuseIfApproved = null,
        HashSet<(int SheetDefId, long? CopyId)>? approvedKept = null,
        Dictionary<(int SheetDefId, int PeriodKey), Domain.Enums.DocumentStatus>? monthStates = null)
    {
        var writable = new HashSet<(int SheetDefId, long? CopyId)>();

        // ⛔ X6-02 (review MED-2): the switch of a methodology run enters here holding its guard sheets - no wait at all then.
        var holdsAny = sheetsHeld;

        // ✎ B79: подані місяці аркуша річної розкладки — для позначки при записі не-місячної комірки.
        // ✎ Квіз 16.11 (дефект): правка погоджувача (D-442) знімає позначку лише своєму аркушу × МІСЯЦЮ — періоду прогону,
        // де він правив; інші подані місяці того ж аркуша позначку отримують (доти її губив увесь рік аркуша).
        void NoteSubmittedMonth((int SheetDefId, long? CopyId) sheet, int month, Domain.Enums.DocumentStatus monthStatus)
        {
            if (submittedMonths is null
                || monthStatus != Domain.Enums.DocumentStatus.Submitted
                || (month == periodKey.Value && approverEditSheets?.Contains(sheet.SheetDefId) == true))
            {
                return;
            }

            if (!submittedMonths.TryGetValue(sheet, out var months))
            {
                submittedMonths[sheet] = months = [];
            }

            months.Add(month);
        }

        // ✎ B80 N5 (D-554): `writeApproved` — ЯВНИЙ перерахунок затверджених залежних адміністратором з правом
        // `Calculation.RecalculateApprovedDependents` (рішення людини 19.11); без нього затверджений не пишеться ніколи.
        bool Writable(Domain.Enums.DocumentStatus status, int sheetDefId)
            => SheetWriteRule.Writes(status, sheetDefId, writeSubmitted, writeApproved, approverEditSheets);

        // RS: ключ блокування — (аркуш, копія); копії йдуть після оригіналу свого аркуша за зростанням Id.
        foreach (var sheet in sheets.Distinct().OrderBy(s => s.SheetDefId).ThenBy(s => s.CopyId ?? 0))
        {
            var (sheetDefId, copyId) = sheet;

            // ⛔ Аркуш, чиє ВИНЯТКОВЕ блокування вже тримає викликач (подання),
            // повторно не блокується: це той самий власник, і стан аркуша під
            // цим блокуванням змінює сам викликач.
            if (heldSheet is { } held && held == sheet)
            {
                writable.Add(sheet);

                // The number of the year goes with the sheet, as the snapshot shows both. The other months show it too: they are locked, so
                // none is submitted meanwhile with the old number.
                if (openAnchor is { } year && copyId is null && year.Sheets.Contains(sheet))
                {
                    year.Writable.Add(sheet);
                    var others = MonthsOf(sheetDefId, year.Months.Where(m => m != periodKey.Value));
                    foreach (var (month, monthStatus) in WithStates(
                                 others, await sheetGate.EnterOtherMonthsAsync(documentId, others, ct).ConfigureAwait(false)))
                    {
                        if (monthStates is not null)
                        {
                            monthStates[(sheetDefId, month)] = monthStatus;
                        }

                        NoteSubmittedMonth(sheet, month, monthStatus);
                    }

                    holdsAny = true;
                }

                continue;
            }

            Domain.Enums.DocumentStatus status;

            if (openAnchor is { } anchorYear && copyId is null && anchorYear.Sheets.Contains(sheet))
            {
                // ✎ LAND-YEAR B60: відкритий якір — блокування всіх місяців аркуша за зростанням (як PATCH не-місячної
                // колонки); стан для місячних цілей — сам період прогону, для не-місячних — агрегат.
                // All months in one command: the price does not grow with them.
                var statuses = new List<Domain.Enums.DocumentStatus>(anchorYear.Months.Count);
                status = Domain.Enums.DocumentStatus.Draft;
                var months = MonthsOf(sheetDefId, anchorYear.Months.Append(periodKey.Value));
                foreach (var (month, monthStatus) in WithStates(
                             months, await sheetGate.EnterSheetsWaitingForFirstAsync(documentId, months, holdsAny, ct).ConfigureAwait(false)))
                {
                    statuses.Add(monthStatus);
                    if (monthStates is not null)
                    {
                        monthStates[(sheetDefId, month)] = monthStatus;
                    }

                    NoteSubmittedMonth(sheet, month, monthStatus);
                    if (month == periodKey.Value)
                    {
                        status = monthStatus;
                    }
                }

                if (SheetWriteRule.WritesYear(statuses, sheetDefId, writeSubmitted, writeApproved, approverEditSheets))
                {
                    anchorYear.Writable.Add(sheet);
                }
            }
            else
            {
                status = (holdsAny, copyId) switch
                {
                    (true, null) => await sheetGate.EnterEditNoWaitAsync(documentId, sheetDefId, periodKey, ct).ConfigureAwait(false),
                    (false, null) => await sheetGate.EnterEditAsync(documentId, sheetDefId, periodKey, ct).ConfigureAwait(false),
                    (true, { } c) => await sheetGate.EnterCopyEditNoWaitAsync(documentId, sheetDefId, periodKey, c, ct).ConfigureAwait(false),
                    (false, { } c) => await sheetGate.EnterCopyEditAsync(documentId, sheetDefId, periodKey, c, ct).ConfigureAwait(false),
                };
            }

            holdsAny = true;

            // ⛔ Review MED-3 (data integrity): approved after the step computed it, its new values already went into the
            // methodology results of this switch through the overlay - skipping it would commit results next to the old values.
            if (status == Domain.Enums.DocumentStatus.Approved
                && !writeApproved
                && refuseIfApproved?.Invoke(sheet) == true)
            {
                throw StateChanged(documentId, periodKey.Value, sheetDefId);
            }

            // ✎ UAT-recalc-ux (слово людини 07.11: «тільки погоджені не мають перераховуватися»): ЯВНИЙ повний
            // перерахунок (`RecalculationJob`, `writeSubmitted`) пише й поданий аркуш; затверджений — ніколи.
            if (status == Domain.Enums.DocumentStatus.Approved && !Writable(status, sheetDefId))
            {
                approvedKept?.Add(sheet);
            }

            if (Writable(status, sheetDefId))
            {
                writable.Add(sheet);

                // ✎ B79: поданий аркуш, який пишеться САМЕ через `writeSubmitted` (не правка погоджувача, D-442).
                // Агрегат року «поданий» — не стан періоду прогону: позначку отримують подані місяці (`submittedMonths`).
                if (status == Domain.Enums.DocumentStatus.Submitted
                    && approverEditSheets?.Contains(sheetDefId) != true)
                {
                    submittedByFlag?.Add(sheet);
                }
            }
        }

        return writable;
    }

    /// <summary>The original of a sheet in several months, in the order of locking.</summary>
    private static List<SheetPeriod> MonthsOf(int sheetDefId, IEnumerable<int> months)
        => [.. months.Distinct().Order().Select(m => new SheetPeriod(sheetDefId, null, m))];

    private static IEnumerable<(int Month, Domain.Enums.DocumentStatus Status)> WithStates(
        List<SheetPeriod> sheets, IReadOnlyList<Domain.Enums.DocumentStatus> states)
        => sheets.Zip(states, (sheet, state) => (sheet.PeriodKey, state));

    /// <summary>Whether the table is kept once for the year and holds its months in rows.</summary>
    private bool HoldsMonthsInRows(Domain.Entities.Configuration.TableDef table)
        => Domain.Entities.Configuration.RowMonths.Has(table) && monthRouter?.AppliesToTable(table) == true;

    private static Errors.ConcurrencyConflictException StateChanged(long documentId, int periodKey, int sheetDefId)
        => new(
            "ECR-CALC-0409",
            $"Sheet {sheetDefId.ToString(System.Globalization.CultureInfo.InvariantCulture)} of document "
            + $"{documentId.ToString(System.Globalization.CultureInfo.InvariantCulture)} was approved during the recalculation: "
            + "the results were not applied.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0409.recalcStateChanged",
                // Text: the stored reason of a job keeps only strings (JobFailureText.ForStored).
                ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["periodKey"] = periodKey.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sheetDefId"] = sheetDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>
    /// The same for a submission or an approval: another sheet or another month changed its state while the numbers were calculated. The transaction of
    /// the action is rolled back, and nobody repeats it but the person. Which sheet and month it was stands in the log of the server.
    /// </summary>
    private static Errors.ConcurrencyConflictException SheetsChangedMeanwhile(long documentId)
        => new(
            "ECR-CALC-0409",
            $"Another sheet or month of document {documentId.ToString(System.Globalization.CultureInfo.InvariantCulture)} changed its state "
            + "during a submission or an approval: nothing was saved.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0409.sheetsChangedMeanwhile",
                ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "A submission or an approval in document {DocumentId} was refused: sheet {SheetDefId} changed its state in month {PeriodKey} meanwhile.")]
    private static partial void LogSheetsChangedMeanwhile(Microsoft.Extensions.Logging.ILogger logger, long documentId, int sheetDefId, int periodKey);

    /// <summary>Обчислює одну формулу в усіх її цільових комірках.</summary>
    /// <remarks>
    /// ⚠ Результат ОДРАЗУ лягає у значення контексту: наступна формула в
    /// порядку обчислення читає вже нове число. Без цього каскад дав би
    /// правильний перший рівень і застарілий другий — те саме, що й
    /// відсутність каскаду, але з виглядом працездатності.
    /// </remarks>
    private void Evaluate(
        Domain.Entities.Configuration.TableDef table,
        Domain.Entities.Configuration.FormulaDef formula,
        Ecr.Expressions.Parsing.ParsedExpression? parsed,
        IReadOnlyDictionary<string, long> rowIds,
        IReadOnlySet<long>? rowFilter,
        PeriodKey periodKey,
        SliceEvaluationContext context,
        Dictionary<CellKey, Ecr.Expressions.Evaluation.ExpressionValue> values,
        Dictionary<CellKey, CellValueData> stored,
        Dictionary<CellAddress, CellRecord> upserts,
        FormulaErrorTracker errors,
        IReadOnlyDictionary<int, Domain.Entities.Configuration.TableDef> tablesForInputs,
        HashSet<int>? foreignColumns = null,
        IReadOnlySet<CellAddress>? overridden = null,
        HashSet<int>? ownedElsewhere = null,
        IReadOnlySet<(int TableDefId, string RowKey)>? keptRows = null,
        ApprovedRows? approvedRows = null,
        Dictionary<CellAddress, CellRecord>? approvedCells = null,
        SharedNumberGuard? sharedGuard = null,
        SharedNumberLocks? sharedLocks = null,
        Func<string, bool>? isTemplateRow = null,
        ApprovedSheetsToday? approvedSheets = null,
        HashSet<CellAddress>? heldTotals = null)
    {
        var (writtenCells, passErrors) = (upserts, errors);

        // ФВ-0.2: діапазони цієї формули — за ключами, зафіксованими при публікації.
        if (parsed is not null)
        {
            context.UseFormula(formula, parsed.Root);
        }

        foreach (var (rowKey, columnDefId) in Targets(table, formula, context.RowKeys.Of(table, formula), rowIds, rowFilter))
        {
            // ✎ LAND-YEAR L1: обчислювана колонка з чужим власником (лише YearWithMonthColumns) — її пише прогін
            // власника; тут ні обчислення, ні запису (контекст тримає значення власника зі зрізу).
            if (ownedElsewhere is not null && ownedElsewhere.Contains(columnDefId))
            {
                continue;
            }

            // The row of a month this pass may not write: its stored number stays in the context, and the rows after it read that one.
            // That of an approved month is worked out apart, for the mark "today this would be another number".
            var isKept = keptRows is not null && keptRows.Contains((table.Id, rowKey));
            if (isKept && approvedRows?.Keys.Contains((table.Id, rowKey)) != true)
            {
                continue;
            }

            if (!rowIds.TryGetValue(rowKey, out var rowId))
            {
                continue;
            }

            // The same for a number of the year that an approved month shows.
            if (!isKept && sharedGuard?.Keeps(new CellAddress(periodKey, rowId, columnDefId), rowKey, isTemplateRow!(rowKey)) == true)
            {
                KeepShared(
                    new CellAddress(periodKey, rowId, columnDefId), table.Id, rowKey, writtenCells, values, stored, sharedLocks!, approvedRows);
                var keptKey = new CellKey(0, table.Id, rowKey, columnDefId);
                if (stored.GetValueOrDefault(keptKey) is { IsEmpty: false })
                {
                    sharedLocks!.WithoutError.Add(new CellAddress(periodKey, rowId, columnDefId));
                    passErrors.Blocked.Remove(keptKey);
                    passErrors.Ok(keptKey, new CellAddress(periodKey, rowId, columnDefId), table.Id, rowKey, formula.Id);
                }

                if (approvedRows is null)
                {
                    continue;
                }

                isKept = true;
            }

            // A cell of an approved sheet is worked out for the mark as well: its number of today stays out of what the written cells read.
            var today = !isKept && approvedSheets?.Keeps(table.Id, columnDefId) == true ? approvedSheets : null;
            context.ReadsToday = isKept || today is not null;
            (upserts, errors) = isKept ? (approvedCells!, approvedRows!.WorkedOut) : (writtenCells, today?.Errors ?? passErrors);

            // ⛔ Q-17.3: у колонці з чужим власником ВВЕДЕНУ комірку власника (зріз перегляду віддає її як
            // `IsCalculated = false`) перерахунок не перезаписує — інакше два екземпляри писали б одне й те саме
            // значення двома шляхами. Обчислена комірка тієї ж колонки (формула рівня комірки в рядку підсумків)
            // лишається справою екземпляра перегляду: власник бачить лише ВВЕДЕНІ комірки, тож пропуск лишив би
            // дірку у формулах, що читають весь рядок.
            // ✎ D-461: ОДНЕ правило «введене людиною в ціль формули не перезаписується» на два випадки — Q-17.3
            // (введена комірка власника в колонці з чужим власником) і ручне значення замість формули
            // (`doc.CellFormulaOverride`). Перевірка — O(1) за вже прочитаними наборами, без запитів на комірку.
            var targetKey = new CellKey(0, table.Id, rowKey, columnDefId);
            var targetAddress = new CellAddress(periodKey, rowId, columnDefId);
            today?.Begin(targetKey);

            if (IsManualTarget(table.Id, rowKey, rowId, columnDefId, periodKey, stored, foreignColumns, overridden))
            {
                // ✎ C-1: ручне значення — не результат формули; стан помилки цієї комірки (якщо був) знімається.
                errors.Blocked.Remove(targetKey);
                errors.Ok(targetKey, targetAddress, table.Id, rowKey, formula.Id);
                continue;
            }

            context.CurrentTableDefId = table.Id;
            context.CurrentRowKey = rowKey;
            context.CurrentColumnDefId = columnDefId;

            // ✎ C-1: ціль рахується заново — її попередній стан (помилка чи «не оновлено») більше не діє. Порядок
            // обчислення топологічний, тож джерела цієї цілі вже переоцінені в цьому прогоні.
            errors.Blocked.Remove(targetKey);
            if (parsed is null)
            {
                upserts.Remove(targetAddress);
                errors.Fail(targetKey, targetAddress, table.Id, rowKey, formula.Id, Ecr.Expressions.ExpressionErrors.Unreadable, null);
                continue;
            }

            context.BeginCell();

            var result = formulaEngine.Evaluate(parsed, context);

            // ✎ C-1 (рішення PO 11.11, D-475): формула прочитала комірку з помилкою (чи «не оновлену через помилку») —
            // ціль НЕ перераховується від неї: лишається останнє збережене значення, як після транзакції, що не відбулася.
            if (context.BlockedRead is { } source)
            {
                upserts.Remove(targetAddress);
                errors.Block(targetKey, targetAddress, table.Id, rowKey, formula.Id, source);
                continue;
            }

            // ⛔ Помилка обчислення НЕ записується як значення. `#REF` у
            // комірці — це не число, і покласти його в `ValueNumeric`
            // означало б або нуль, або текст у числовій колонці.
            // ✎ C-1: і старе число НЕ стирається — «нічого не оновлено»; помилка йде в стан прогону, залежні формули
            // бачать її через `Blocked`. Входи — повторним обчисленням зі збором читань (лише на помилці).
            if (result.Value.IsError)
            {
                upserts.Remove(targetAddress);
                context.BeginTrace();
                _ = formulaEngine.Evaluate(parsed, context);
                errors.Fail(
                    targetKey, targetAddress, table.Id, rowKey, formula.Id,
                    result.Value.ErrorCode ?? Ecr.Expressions.ExpressionErrors.BadValue,
                    FormulaErrorInputs.Format(
                        context.EndTrace(), tablesForInputs,
                        // A value of another document is not among the inputs, so nobody could tell who may see what was looked for.
                        result.Value.Miss is { } miss && SourceDocumentLookups.TemplateCodes([parsed.Root]).Count == 0 ? miss : null));
                continue;
            }

            // ✎ C-1: формула порахувалася — стан помилки комірки (якщо був) знімається, хоч би що далі (Null, тип).
            errors.Ok(targetKey, targetAddress, table.Id, rowKey, formula.Id);

            // F13: from here on as any other kept number of the year.
            if (!isKept && heldTotals?.Contains(targetAddress) == true)
            {
                KeepShared(targetAddress, table.Id, rowKey, writtenCells, values, stored, sharedLocks!, approvedRows);
                sharedLocks!.WithoutError.Add(targetAddress);
                if (approvedRows is null)
                {
                    continue;
                }

                isKept = true;
                (upserts, errors) = (approvedCells!, approvedRows.WorkedOut);
                errors.Ok(targetKey, targetAddress, table.Id, rowKey, formula.Id);
            }

            // ⛔ ПРИЙМАЛЬНА RC14 P2-D: `Null` (вхід стерто: `NULL * x = Null`) раніше
            // теж пропускався — і обчислене значення, що лежало в комірці,
            // лишалося жити (EMIS 75 після очищення FUEL). Тепер раніше
            // ОБЧИСЛЕНА (`IsCalculated`) комірка очищається явною порожнечею;
            // уведене людиною (`IsCalculated = false`) не чіпається, а вже
            // порожня обчислена не пишеться повторно (DAT-02).
            if (result.Value.IsNull)
            {
                var nullKey = new CellKey(0, table.Id, rowKey, columnDefId);
                if (stored.GetValueOrDefault(nullKey) is { IsCalculated: true, IsEmpty: false })
                {
                    if (!isKept)
                    {
                        (today?.Numbers ?? values)[nullKey] = result.Value;
                    }

                    upserts[new CellAddress(periodKey, rowId, columnDefId)] = new CellRecord(
                        new CellAddress(periodKey, rowId, columnDefId),
                        table.Id,
                        new CellValueData { IsEmpty = true, IsCalculated = true });
                }

                continue;
            }

            // ⛔ C1-02 (аудит 2026-10-09c). Число формули — до масштабу СХОВИЩА
            // (`decimal(34,16)`) ДО порівняння, запису й контексту. Ділення дає
            // 28 знаків, а збережене читається з 16: `x / 3` інакше «змінювалось»
            // на кожному прогоні (MERGE, аудит `старе = нове`, піднятий
            // `RowVersion`), а залежна формула цього прогону бачила б інше число,
            // ніж побачить наступного разу з бази.
            var value = AsStored(result.Value);
            var data = ToCellValue(value);
            if (data is null)
            {
                continue;
            }

            // ⛔ V-04: формула рядка без явної колонки розкривається на ВСІ
            // колонки рядка — і до цього писала число в String/Date/Bool/
            // Lookup/Unit (`ValueNumeric = 15` у колонці дати). Колонка, тип
            // якої результату не приймає, пропускається ДО контексту: інакше
            // залежна формула прочитала б із неї число, якого в базі немає.
            if (formula.Scope == Domain.Enums.FormulaScope.Row
                && formula.ColumnDefId is null
                && !FormulaTargetTypes.Accepts(
                    table.Columns.FirstOrDefault(c => c.Id == columnDefId)?.DataType, result.Value.Type))
            {
                continue;
            }

            var key = new CellKey(0, table.Id, rowKey, columnDefId);

            // ⚠ Значення контексту оновлюється ЗАВЖДИ, навіть коли запису не
            // буде: наступна формула читає його зі спільного словника, і
            // «нічого не змінилось» для сховища не означає «нічого не класти»
            // для каскаду. Різниця тут нульова за побудовою (значення те
            // саме), але залежність порядку — ні, і покласти цей рядок після
            // `continue` означало б завести її наново.
            if (!isKept)
            {
                (today?.Numbers ?? values)[key] = value;
            }

            // ⛔ Директива №14 частина 3, `DAT-02` п. 1. Незмінене не
            // пишеться. Колонкова формула віддає ціль у КОЖНОМУ рядку
            // (`Targets` нижче), тож без цієї перевірки правка однієї комірки
            // давала до 500 рядків `MERGE`, стільки ж рядків аудиту, де
            // `старе = нове`, і — до п. 3 — стільки ж піднятих `RowVersion`.
            // Порівняння винесене в `CellValueComparison.AreEqual` і
            // перевірене окремо: саме воно вирішує, що таке «те саме».
            var address = new CellAddress(periodKey, rowId, columnDefId);

            // ⚠ V-03: «те саме, що в базі» від ПІЗНІШОЇ формули знімає й запис
            // ранішої в ту саму комірку — інакше в базу пішло б значення, яке
            // в контексті вже перекрите.
            if (CellValueComparison.AreEqual(stored.GetValueOrDefault(key), data))
            {
                upserts.Remove(address);
                continue;
            }

            upserts[address] = new CellRecord(address, table.Id, data);
        }
    }

    /// <summary>
    /// A number of the year stays: a value this pass already had for the cell goes, and what is calculated after it reads the stored one.
    /// </summary>
    private static void KeepShared(
        CellAddress address, int tableDefId, string rowKey, Dictionary<CellAddress, CellRecord>? written,
        Dictionary<CellKey, Ecr.Expressions.Evaluation.ExpressionValue> values, Dictionary<CellKey, CellValueData> stored,
        SharedNumberLocks locks, ApprovedRows? approvedRows)
    {
        locks.Kept.Add(address);
        approvedRows?.OfYear.Add(address);
        if (written?.Remove(address) == true)
        {
            var key = new CellKey(0, tableDefId, rowKey, address.ColumnDefId);
            values[key] = Ecr.Expressions.Evaluation.CellValueMapping.ToExpressionValue(
                stored.GetValueOrDefault(key) ?? CellValueData.Empty, Ecr.Expressions.Evaluation.ExpressionValue.Null);
        }
    }

    /// <summary>Похідне від версії: «у документах версії є позначки ручних значень».</summary>
    private sealed record OverrideMarksPresence(bool Any);

    /// <summary>
    /// ✎ D-461: чи доводиться прогону дивитися на ручні значення: формула версії дозволяє ручне значення (зі знімка,
    /// без запиту) АБО в документах версії є позначки (EXISTS раз на ревізію знімка — кеш похідних версії).
    /// </summary>
    private async Task<bool> OverridesActiveAsync(
        Domain.Entities.Configuration.TemplateVersionSnapshot snapshot,
        IEnumerable<Domain.Entities.Configuration.FormulaDef> formulas,
        CancellationToken ct)
    {
        if (formulaOverrides is null)
        {
            return false;
        }

        if (formulas.Any(f => f.AllowManualOverride))
        {
            return true;
        }

        var presence = await metadata
            .GetDerivedAsync(
                snapshot.TemplateVersionId,
                "d461-override-marks",
                async token => new OverrideMarksPresence(
                    await formulaOverrides.AnyForVersionAsync(snapshot.TemplateVersionId, token).ConfigureAwait(false)),
                ct,

                // ✎ Аудит 31.10 (F3): «позначок немає» — не довше за вікно ревізії й на опублікованій версії: перша
                // позначка ревізії не піднімає (гонка з вимкненням прапорця), і кешована на години відповідь «немає»
                // ховала б її від перерахунку. Застаріле «є» коштує лише зайвого читання позначок.
                shortLived: p => !p.Any)
            .ConfigureAwait(false);

        return presence.Any;
    }

    /// <summary>
    /// ✎ D-461: ціль формули, яку прогін НЕ перезаписує: ручне значення замість формули (позначка) або (Q-17.3)
    /// введена комірка власника в колонці з чужим власником.
    /// </summary>
    private static bool IsManualTarget(
        int tableDefId,
        string rowKey,
        long rowId,
        int columnDefId,
        PeriodKey periodKey,
        Dictionary<CellKey, CellValueData> stored,
        HashSet<int>? foreignColumns,
        IReadOnlySet<CellAddress>? overridden)
        => (overridden is { Count: > 0 } && overridden.Contains(new CellAddress(periodKey, rowId, columnDefId)))
           || (foreignColumns is not null
               && foreignColumns.Contains(columnDefId)
               && stored.TryGetValue(new CellKey(0, tableDefId, rowKey, columnDefId), out var ownerInput)
               && !ownerInput.IsCalculated);

    /// <summary>
    /// ✎ D-461: до формул, що ЧИТАЮТЬ насіння, додає формули, що його ПИШУТЬ (колонки — на обчислюваній колонці,
    /// комірки), і все, що читає їхній результат. Інакше повернення формули (видалення ручного значення) лишило б
    /// комірку порожньою до наступної правки входу.
    /// </summary>
    /// <remarks>
    /// ⚠ Звичайна правка вводу формулу-«автора» не має (у комірку формули без ручного значення писати не можна), тож
    /// для неї набір не змінюється. Для ручного значення автор рахується, але сама ручна комірка пропускається в
    /// <see cref="Evaluate"/> — дешево й однаково. Рядкова локальність (`CAL-03`) звужує автора до рядків насіння.
    /// Колонка → таблиця — за знімком (O(1)); ключ рядка — лише для комірочних формул тієї колонки.
    /// </remarks>
    private static IReadOnlyList<int> WithSeedWriters(
        IReadOnlyList<int> affected,
        DirtySet dirty,
        RecalculationPlan plan,
        Domain.Entities.Configuration.TemplateVersionSnapshot snapshot,
        Dictionary<int, (Domain.Entities.Configuration.TableDef Table, Domain.Entities.Configuration.FormulaDef Formula)> formulas,
        Dictionary<int, IReadOnlyDictionary<string, long>> rowIdsByTable)
    {
        HashSet<int>? writers = null;
        Dictionary<int, List<(int Id, Domain.Entities.Configuration.FormulaDef Formula, Domain.Entities.Configuration.TableDef Table)>>? byColumn = null;
        Dictionary<int, Dictionary<long, string>>? keyByRowId = null;

        foreach (var seed in dirty.Seeds)
        {
            if (!snapshot.ColumnsById.TryGetValue(seed.ColumnDefId, out var column))
            {
                continue;
            }

            byColumn ??= formulas
                .Where(p => p.Value.Formula.ColumnDefId is not null
                            && p.Value.Formula.Scope is Domain.Enums.FormulaScope.Column or Domain.Enums.FormulaScope.Cell)
                .GroupBy(p => p.Value.Formula.ColumnDefId!.Value)
                .ToDictionary(g => g.Key, g => g.Select(p => (p.Key, p.Value.Formula, p.Value.Table)).ToList());

            if (!byColumn.TryGetValue(column.Id, out var candidates))
            {
                continue;
            }

            foreach (var (id, formula, table) in candidates)
            {
                if (plan.IsSnapshot(id))
                {
                    continue;
                }

                if (formula.Scope == Domain.Enums.FormulaScope.Column)
                {
                    if (column.IsComputed)
                    {
                        (writers ??= []).Add(id);
                    }

                    continue;
                }

                // Комірочна: лише якщо рядок насіння — рядок формули.
                keyByRowId ??= [];
                if (!keyByRowId.TryGetValue(table.Id, out var keys))
                {
                    keys = rowIdsByTable.TryGetValue(table.Id, out var byKey)
                        ? byKey.ToDictionary(p => p.Value, p => p.Key)
                        : [];
                    keyByRowId[table.Id] = keys;
                }

                if (keys.TryGetValue(seed.TableRowId, out var seedKey)
                    && formula.RowDefId is { } rowDefId
                    && table.Rows.FirstOrDefault(r => r.Id == rowDefId)?.RowKeyValue == seedKey)
                {
                    (writers ??= []).Add(id);
                }
            }
        }

        if (writers is null)
        {
            return affected;
        }

        var all = new HashSet<int>(affected);
        var queue = new Queue<int>(writers.Where(all.Add));
        while (queue.Count > 0)
        {
            foreach (var dependent in plan.DependentsOfFormula(queue.Dequeue()))
            {
                if (!plan.IsSnapshot(dependent) && !plan.IsCrossSheet(dependent) && all.Add(dependent))
                {
                    queue.Enqueue(dependent);
                }
            }
        }

        var ordered = all.ToList();
        ordered.Sort((a, b) => plan.EvaluationOrder(a).CompareTo(plan.EvaluationOrder(b)));
        return ordered;
    }

    /// <summary>
    /// Q-17.3: колонки таблиць прогону, чиї введені комірки належать екземпляру ІНШОГО періоду. <c>null</c> — немає
    /// жодної (прапор вимкнено, проєкт не місячний, таблиці поза маршрутизацією, період поза календарем).
    /// </summary>
    /// <returns>
    /// Усі колонки з чужим власником і (✎ LAND-YEAR L1) їхня підмножина ОБЧИСЛЮВАНИХ — лише у версії YearWithMonthColumns;
    /// для решти версій друга мапа <c>null</c>.
    /// </returns>
    private async Task<(Dictionary<int, HashSet<int>>? Foreign, Dictionary<int, HashSet<int>>? OwnedElsewhere)>
        ForeignColumnsByTableAsync(
            long documentId,
            IReadOnlyList<TableInstanceRef> instances,
            Dictionary<int, Domain.Entities.Configuration.TableDef> tables,
            PeriodKey periodKey,
            CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true }
            || await monthRouter.GetDocumentAsync(documentId, periodKey, ct).ConfigureAwait(false) is not { } routed)
        {
            return (null, null);
        }

        Dictionary<int, HashSet<int>>? result = null;
        Dictionary<int, HashSet<int>>? computed = null;
        foreach (var instance in instances)
        {
            if (!tables.TryGetValue(instance.TableDefId, out var table) || !monthRouter.AppliesToTable(table))
            {
                continue;
            }

            var foreign = await monthRouter.ForeignColumnsAsync(routed, table, periodKey, ct).ConfigureAwait(false);
            if (foreign.Count > 0)
            {
                (result ??= [])[table.Id] = [.. foreign.Select(f => f.Column.Id)];
            }

            if (foreign.Any(f => f.OwnerComputes))
            {
                (computed ??= [])[table.Id] = [.. foreign.Where(f => f.OwnerComputes).Select(f => f.Column.Id)];
            }
        }

        return (result, computed);
    }

    /// <summary>
    /// ✎ LAND-YEAR B60: місяці року, якщо період прогону — ЯКІР року документа річної розкладки
    /// (<see cref="IMonthColumnRouter.RoutesComputedVersion"/>); інакше <c>null</c>.
    /// </summary>
    /// <param name="instance">Представник прогону (версія шаблону, документ).</param>
    /// <param name="periodKey">Період прогону.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Документ і календар року — з кешу роутера (їх уже прочитав <see cref="ForeignColumnsByTableAsync"/>).</remarks>
    private async Task<IReadOnlyList<int>?> OpenAnchorYearAsync(
        TableInstanceRef instance, PeriodKey periodKey, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true }
            || !monthRouter.RoutesComputedVersion(instance.TemplateVersionId)
            || await monthRouter.GetDocumentAsync(instance.DocumentId, periodKey, ct).ConfigureAwait(false) is not { } routed
            || await monthRouter.AnchorOfAsync(routed.ProjectId, periodKey.Year, ct).ConfigureAwait(false) != periodKey)
        {
            return null;
        }

        var months = await monthRouter.YearPeriodKeysAsync(routed.ProjectId, periodKey.Year, ct).ConfigureAwait(false);
        return months.Count > 1 ? months : null;
    }

    /// <summary>✎ LAND-YEAR B60: ефективні стани місяців року (з винятком документа) — вхід річного правила «пізньої» правки.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="months">Ключі місяців року.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Лише прогін якоря річної розкладки в Grace (B104): один запит на прогін, не гарячий шлях правки.</remarks>
    private async Task<List<Domain.Enums.PeriodState>> YearStatesAsync(
        long documentId, IReadOnlyList<int> months, CancellationToken ct)
    {
        var states = await periods.FindPeriodStatesAsync(documentId, months, ct).ConfigureAwait(false);
        return [.. months.Distinct().Order().Select(m => states.GetValueOrDefault(m)).OfType<Domain.Enums.PeriodState>()];
    }

    /// <summary>
    /// ✎ LAND-YEAR B60: аркуші (оригінали) прогону відкритого якоря, у які він пише хоч одну НЕ-місячну колонку
    /// маршрутизованої таблиці — їм потрібен ще й агрегатний стан.
    /// </summary>
    /// <param name="byInstance">Що пише прогін: екземпляр → комірки.</param>
    /// <param name="sheetOfInstance">Аркуш кожного екземпляра запису.</param>
    /// <param name="instances">Екземпляри виду прогону.</param>
    /// <param name="tables">Таблиці знімка.</param>
    /// <param name="errorCells">✎ B103: комірки зі зміною стану помилки формули (<see cref="FormulaErrorDelta.Cells"/>).</param>
    private HashSet<(int SheetDefId, long? CopyId)> AnnualTargetSheets(
        Dictionary<long, Dictionary<CellAddress, CellRecord>> byInstance,
        Dictionary<long, (int SheetDefId, long? SheetCopyId)> sheetOfInstance,
        IReadOnlyList<TableInstanceRef> instances,
        Dictionary<int, Domain.Entities.Configuration.TableDef> tables,
        IEnumerable<(long TableInstanceId, int ColumnDefId)>? errorCells = null)
    {
        var result = new HashSet<(int SheetDefId, long? CopyId)>();
        var written = byInstance
            .Where(pair => pair.Value.Count > 0)
            .SelectMany(pair => pair.Value.Keys.Select(a => (pair.Key, a.ColumnDefId)));

        // ✎ B103: комірки, у яких змінюється лише стан помилки формули, — так само (значення там не пишеться).
        foreach (var group in written.Concat(errorCells ?? []).GroupBy(c => c.Item1))
        {
            if (!sheetOfInstance.TryGetValue(group.Key, out var sheet) || sheet.SheetCopyId is not null)
            {
                continue;
            }

            var annual = NonMonthRoutedColumns(group.Key, instances, tables);
            if (annual.Count > 0 && group.Any(c => annual.Contains(c.Item2)))
            {
                result.Add(sheet);
            }
        }

        return result;
    }

    /// <summary>✎ LAND-YEAR B60: не-місячні колонки таблиці екземпляра, якщо вона маршрутизована; інакше порожньо.</summary>
    /// <param name="tableInstanceId">Екземпляр.</param>
    /// <param name="instances">Екземпляри виду прогону.</param>
    /// <param name="tables">Таблиці знімка.</param>
    private HashSet<int> NonMonthRoutedColumns(
        long tableInstanceId,
        IReadOnlyList<TableInstanceRef> instances,
        Dictionary<int, Domain.Entities.Configuration.TableDef> tables)
    {
        var tableDefId = instances.FirstOrDefault(i => i.TableInstanceId == tableInstanceId)?.TableDefId;
        return tableDefId is { } id
               && tables.TryGetValue(id, out var table)
               && monthRouter is { Enabled: true }
               && monthRouter.AppliesToTable(table)
            ? [.. table.Columns.Where(c => !c.IsDeleted && !c.IsMonthColumn).Select(c => c.Id)]
            : [];
    }

    /// <summary>Комірки, які обчислює формула.</summary>
    /// <remarks>
    /// ⚠ Область формули визначає ціль однозначно (<c>CK_Formula_Scope</c>):
    /// колонкова рахує свою колонку в кожному рядку, рядкова — свій рядок у
    /// кожній колонці, комірочна — рівно одну комірку.
    ///
    /// ⛔ <paramref name="rowFilter"/> — директива №14 частина 3, <c>CAL-03</c>.
    /// Звужується ЛИШЕ колонкова область: саме вона віддавала кожен
    /// <c>rowIds.Keys</c>, тобто рівно стільки обчислень, скільки рядків у
    /// таблиці. Рядкова й комірочна області й так дають по одному рядку, і
    /// фільтрувати їх означало б додати шлях, яким формула може НЕ порахуватися,
    /// нічого не вигравши.
    /// </remarks>
    /// <param name="table">Таблиця формули.</param>
    /// <param name="formula">Формула.</param>
    /// <param name="rowKey">The row the formula stands in; <c>null</c> - it has none.</param>
    /// <param name="rowIds">Ключ рядка → ідентифікатор рядка в екземплярі.</param>
    /// <param name="rowFilter">
    /// Рядки, які треба порахувати; <c>null</c> — усі (повний прогін або
    /// формула, яку класифікатор не визнав рядково-локальною).
    /// </param>
    private static IEnumerable<(string RowKey, int ColumnDefId)> Targets(
        Domain.Entities.Configuration.TableDef table,
        Domain.Entities.Configuration.FormulaDef formula,
        string? rowKey,
        IReadOnlyDictionary<string, long> rowIds,
        IReadOnlySet<long>? rowFilter)
    {
        switch (formula.Scope)
        {
            case Domain.Enums.FormulaScope.Column when formula.ColumnDefId is { } columnId:
                foreach (var (key, rowId) in rowIds)
                {
                    if (rowFilter is not null && !rowFilter.Contains(rowId))
                    {
                        continue;
                    }

                    yield return (key, columnId);
                }

                break;

            case Domain.Enums.FormulaScope.Row when rowKey is not null:
                if (formula.ColumnDefId is { } single)
                {
                    yield return (rowKey, single);
                    break;
                }

                foreach (var column in table.Columns.Where(c => !c.IsDeleted))
                {
                    yield return (rowKey, column.Id);
                }

                break;

            case Domain.Enums.FormulaScope.Cell
                when rowKey is not null && formula.ColumnDefId is { } cellColumn:
                yield return (rowKey, cellColumn);
                break;

            default:
                break;
        }
    }

    /// <summary>Значення таблиць із замикання читання за поточний і суміжні періоди.</summary>
    /// <remarks>
    /// ⛔ Директива №14 частина 3, <c>CAL-02</c>. Доти читалися ВСІ таблиці
    /// документа (у великому шаблоні ~90) × усі рядки × усі комірки, і
    /// попередній період — завжди, коли <c>Sequence &gt; 1</c>. Формула цього
    /// аркуша справді має право читати сусідню таблицю — але ті таблиці, які
    /// вона читає, перелічені в <c>cfg.FormulaDependency</c> поіменно, і
    /// читати решту документа «щоб напевно» означало платити за весь документ
    /// на кожне автозбереження.
    /// </remarks>
    /// <param name="instance">Екземпляр таблиці — джерело документа й періоду.</param>
    /// <param name="scope">Замикання читання: що саме потрібно цьому прогону.</param>
    /// <param name="periodReads">
    /// WW-03: які ІНШІ періоди читають вирази цілей (відносні зсуви й абсолютні <c>[Period:#k]</c>);
    /// <c>null</c> — невідомо, лишається старе читання попереднього періоду.
    /// </param>
    /// <param name="current">
    /// Екземпляри й рядки ПОТОЧНОГО періоду, уже прочитані <see cref="RunAsync"/>
    /// (O2): читати їх тут удруге означало б два зайві звернення на кожен
    /// документо-період.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="copyScope">RS: вид копії для ІНШИХ періодів (та сама копія); <c>null</c> — оригінали.</param>
    /// <param name="extras">✎ C-1: куди скласти екземпляри сусідніх періодів зі станом помилок; <c>null</c> — не збирати.</param>
    /// <param name="copyPass">The pass over copies that this read is part of; <c>null</c> - a pass of one view.</param>
    private async Task<(
        Dictionary<CellKey, Ecr.Expressions.Evaluation.ExpressionValue> Values,
        Dictionary<CellKey, CellValueData> Stored)> LoadValuesAsync(
        TableInstanceRef instance,
        RecalculationReadScope scope,
        (IReadOnlyList<TableInstanceRef> Instances,
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> RowIds) current,
        (HashSet<int> Offsets, HashSet<int> Absolutes)? periodReads,
        CancellationToken ct,
        CopyScope? copyScope = null,
        PeriodLoadExtras? extras = null,
        CopyPass? copyPass = null)
    {
        var values = new Dictionary<CellKey, Ecr.Expressions.Evaluation.ExpressionValue>();

        // ⛔ Директива №14 частина 3, `DAT-02` п. 1: щоб не писати незмінене,
        // потрібне саме ЗБЕРЕЖЕНЕ значення комірки, а не його подання як
        // значення виразу. `FromCellValue` втрачає рівно те, за чим тут
        // доведеться відрізняти: явну порожнечу (`IsEmpty`) від відсутньої
        // комірки і обчислене число від уведеного людиною (`IsCalculated`).
        // Другого походу в базу це не коштує — обидві мапи наповнює той самий
        // прохід по вже прочитаному зрізу.
        //
        // ⚠ Лише ПОТОЧНИЙ період (`offset: 0`): писати перерахунок може тільки
        // в нього, і порівнювати з чимось із минулого місяця не було б із чим.
        var stored = new Dictionary<CellKey, CellValueData>();
        var periodKey = new PeriodKey(instance.PeriodKey);

        await LoadPeriodAsync(
                values, stored, instance.DocumentId, periodKey, offset: 0, scope.TableDefIds, ct, current,
                copyScope: copyScope, extras: extras, copyPass: copyPass)
            .ConfigureAwait(false);

        // ⛔ Попередній період завантажується, коли він існує. `[Period:-1]` у
        // січні — це `null` за визначенням (`02b` §3.2), а не помилка: січень
        // не має попереднього місяця. Але в лютому це реальні числа, і
        // прочитати їх як порожнечу означало б тихо занизити результат.
        //
        // ⛔ `CAL-02`: і лише тоді, коли серед цілей є формула з посиланням на
        // інший період. Ознака не вигадана — вона вже в моделі залежності:
        // `DependencyExtractor` пише крос-періодному посиланню
        // `DependsOnKind = 3` і ненульовий `PeriodOffset`
        // (`DependencyExtractor.cs:124-125`). Доти другий прохід читання
        // виконувався БЕЗУМОВНО з лютого й далі — тобто одинадцять місяців
        // на рік документ читався двічі заради значень, яких жодна формула не
        // запитувала.
        // ⛔ WW-03 (G1): раніше читався ЛИШЕ зсув −1; `[Period:-2]`, `[Period:+1]` мовчки давали
        // `null`. Тепер читається рівно та множина періодів, яку названо в виразах цілей:
        // відносні зсуви й абсолютні `[Period:#k]` (k − номер поточного = зсув). Вихід за межі
        // року (номер < 1 чи > 99) — `null` за визначенням (02b §3.2), період без даних — теж.
        var wanted = new SortedSet<int>();
        if (periodReads is not null)
        {
            foreach (var offset in periodReads.Value.Offsets)
            {
                wanted.Add(offset);
            }

            foreach (var absolute in periodReads.Value.Absolutes)
            {
                wanted.Add(absolute - periodKey.Sequence);
            }
        }

        // Запасний шлях старої поведінки: граф каже «читає інший період», а вираз цілі не розібрано.
        if (wanted.Count == 0 && scope.ReadsOtherPeriod)
        {
            wanted.Add(-1);
        }

        foreach (var offset in wanted)
        {
            var sequence = periodKey.Sequence + offset;
            if (offset == 0 || sequence is < 1 or > 99)
            {
                continue;
            }

            await LoadPeriodAsync(
                    values, stored: null, instance.DocumentId, new PeriodKey(periodKey.Value + offset), offset,
                    scope.TableDefIds, ct, known: null, currentVersionId: instance.TemplateVersionId,
                    copyScope: copyScope, extras: extras, copyPass: copyPass)
                .ConfigureAwait(false);
        }

        if (extras is not null)
        {
            await LeaveOutLateRowsAsync(instance, extras, copyPass, ct).ConfigureAwait(false);
        }

        return (values, stored);
    }

    /// <summary>
    /// F13: a formula that goes over the rows of another period does not count those added after the approval of their sheet there, as the sums of
    /// that period itself. Only the first month of a year has such rows, so there is one question at most, however many periods are read.
    /// </summary>
    private async Task LeaveOutLateRowsAsync(TableInstanceRef instance, PeriodLoadExtras extras, CopyPass? copyPass, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true } || extras.ApprovedPeriods.Count == 0)
        {
            return;
        }

        var (offset, tables) = extras.ApprovedPeriods.First();
        if (extras.LateRows is not { } known || known.Offset != offset)
        {
            var period = new PeriodKey(instance.PeriodKey + offset);
            var mayHave = instance.ProjectId is not { } projectId
                          || await monthRouter.AnchorOfAsync(projectId, period.Year, ct).ConfigureAwait(false) == period;
            known = (offset, mayHave ? await LateRowsOfAsync(tables, period, copyPass, ct).ConfigureAwait(false) : NoLateRows);
            extras.LateRows = known;
        }

        foreach (var key in extras.OtherPeriodRows.Keys.Where(k => k.PeriodOffset == offset && known.Rows.Count > 0).ToList())
        {
            extras.OtherPeriodRows[key] = Security.LateRows.Without(extras.OtherPeriodRows[key], known.Rows);
        }
    }

    /// <summary>The late rows of a month (<see cref="Security.LateRowRule"/>): of all its tables, so that the copies of one pass ask once.</summary>
    private async Task<IReadOnlySet<long>> LateRowsOfAsync(
        IReadOnlyList<TableInstanceRef> ofMonth, PeriodKey periodKey, CopyPass? copyPass, CancellationToken ct)
    {
        List<long> originals = [.. ofMonth.Where(i => i.SheetCopyId is null && i.HasApprovedSheet != false).Select(i => i.TableInstanceId)];
        return originals.Count == 0
            ? NoLateRows
            : await OnceAsync(
                    copyPass, "lateRows:" + periodKey,
                    () => rowStore.GetLateRowIdsAsync(originals, periodKey, Security.LateRowsOf.Month, ct))
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Таблиці/колонки екземплярів ІНШОЇ версії → відповідники у версії <paramref name="currentVersion"/> (за кодами аркуша,
    /// таблиці й колонки; код, що змінився, - через збережену мапу перейменувань). Екземпляр без таблиці-відповідника
    /// у результат не потрапляє.
    /// </summary>
    private async Task<Dictionary<long, VersionCounterpart>> TranslateForeignInstancesAsync(
        IReadOnlyList<TableInstanceRef> all, int currentVersion, long documentId, CancellationToken ct)
    {
        var result = new Dictionary<long, VersionCounterpart>();
        var current = await metadata.GetAsync(currentVersion, ct).ConfigureAwait(false);
        var renames = await VersionCounterpart.RenamesAsync(columnRenames, documentId, ct).ConfigureAwait(false);
        foreach (var foreign in all.Where(t => t.TemplateVersionId != currentVersion))
        {
            var other = await metadata.GetAsync(foreign.TemplateVersionId, ct).ConfigureAwait(false);
            if (VersionCounterpart.Of(other, foreign.TableDefId, current, renames) is { } counterpart)
            {
                result[foreign.TableInstanceId] = counterpart;
            }
        }

        return result;
    }

    /// <summary>Значення всіх таблиць документа за один період.</summary>
    /// <param name="values">Значення як входи виразів.</param>
    /// <param name="stored">
    /// Ті самі комірки в тому вигляді, у якому вони лежать у базі; <c>null</c>
    /// — не збирати (суміжний період, у який перерахунок не пише).
    /// </param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="offset">Зсув періоду відносно поточного.</param>
    /// <param name="tableDefIds">
    /// Замикання читання (<c>CAL-02</c>): екземпляри решти таблиць документа в
    /// пакетні запити не потрапляють. <c>null</c> — читати весь документ.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="known">
    /// Екземпляри й рядки ВСІХ таблиць цього періоду, уже прочитані викликачем;
    /// <c>null</c> — прочитати (суміжний період). Рядки екземпляра від
    /// переліку інших не залежать, тож підмножина надмножини — те саме, що
    /// окремий запит на підмножину.
    /// </param>
    /// <param name="currentVersionId">
    /// Версія періоду, що рахується (RPT-STABLE Part B): екземпляри суміжного періоду на іншій версії розвʼязуються
    /// за кодами в її таблиці/колонки; <c>null</c> - без розвʼязання (поточний період).
    /// </param>
    /// <param name="copyScope">RS: вид копії (її таблиці — зі своїх екземплярів); <c>null</c> — лише оригінали.</param>
    /// <param name="extras">✎ C-1: куди скласти екземпляри сусідніх періодів зі станом помилок; <c>null</c> — не збирати.</param>
    /// <param name="copyPass">The pass over copies that this read is part of; <c>null</c> - a pass of one view.</param>
    private async Task LoadPeriodAsync(
        Dictionary<CellKey, Ecr.Expressions.Evaluation.ExpressionValue> values,
        Dictionary<CellKey, CellValueData>? stored,
        long documentId,
        PeriodKey periodKey,
        int offset,
        IReadOnlySet<int>? tableDefIds,
        CancellationToken ct,
        (IReadOnlyList<TableInstanceRef> Instances,
            IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> RowIds)? known = null,
        int? currentVersionId = null,
        CopyScope? copyScope = null,
        PeriodLoadExtras? extras = null,
        CopyPass? copyPass = null)
    {
        var all = known?.Instances
                  ?? (copyPass is null
                      ? await rowStore.GetTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false)
                      : await copyPass.Shared.InstancesAsync(documentId, periodKey, ct).ConfigureAwait(false));
        monthRouter?.RememberUnrouted(all);

        // ✎ RPT-STABLE Part B: суміжний період на ІНШІЙ версії шаблону (шкала версій проєкту) - таблиця й колонки
        // розвʼязуються за КОДОМ у версію періоду, що рахується (+ збережена мапа перейменувань як псевдонім); колонка,
        // якої в тій версії немає, дає NULL (не 0 і не помилку) - ключа в `values` просто немає.
        Dictionary<long, VersionCounterpart>? translations = null;
        if (currentVersionId is { } currentVersion && all.Any(t => t.TemplateVersionId != currentVersion))
        {
            translations = await TranslateForeignInstancesAsync(all, currentVersion, documentId, ct).ConfigureAwait(false);
            all =
            [
                .. all.Where(t => t.TemplateVersionId == currentVersion || translations.ContainsKey(t.TableInstanceId))
                    .Select(t => translations.TryGetValue(t.TableInstanceId, out var tr)
                        ? t with { TableDefId = tr.TableDefId, TemplateVersionId = currentVersion }
                        : t),
            ];
        }

        // ⛔ RS: вид копії для ІНШОГО періоду — та сама копія (її Id наскрізний для документа), решта — оригінали.
        // Після перекладу версій: TableDefId уже у версії прогону, на якій побудовано `copyScope.TableDefIds`.
        // The first copy of a pass reads for all of them, so it needs the tables of the month, not only its own.
        var ofAllCopies = copyPass is null
            ? all
            : await copyPass.Shared.InstancesAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (offset != 0 && extras is not null && ofAllCopies.Any(i => i.SheetCopyId is null && i.HasApprovedSheet != false))
        {
            extras.ApprovedPeriods[offset] = ofAllCopies;
        }

        all = CopyScope.Apply(all, copyScope);

        // ⛔ `CAL-02`. Фільтр стоїть ДО обох пакетних запитів, а не після них:
        // сенс рядка саме в тому, скільки комірок віддає база, а не скільки з
        // відданих потім знадобилось.
        IReadOnlyList<TableInstanceRef> instances = tableDefIds is null
            ? all
            : [.. all.Where(t => tableDefIds.Contains(t.TableDefId))];

        // ✎ C-1: сусідній період — його комірки з помилкою теж «недовірені» для читачів цього прогону. Екземпляр ІНШОЇ
        // версії (перекладений RPT-STABLE) не засівається: коди його колонок інші (рідкісний випадок, «Ризики» C-1).
        if (offset != 0 && extras is not null)
        {
            extras.ErrorInstances.AddRange(instances
                .Where(t => t.HasFormulaErrors && (translations is null || !translations.ContainsKey(t.TableInstanceId)))
                .Select(t => (offset, t.TableInstanceId)));
        }

        if (instances.Count == 0)
        {
            return;
        }

        var instanceIds = instances.Select(t => t.TableInstanceId).ToList();

        // ⛔ Q-166 (аудит фази 2, продуктивність): той самий випадок, що й у
        // `RunAsync` вище — ОДИН пакетний запит на рядки і на комірки ВСІХ
        // таблиць документа за період замість запиту на кожну; викликається
        // на кожне редагування комірки (`LoadValuesAsync` читає ДВА періоди).
        var rowIdsBatch = known?.RowIds
                          ?? (copyPass is null
                              ? await rowStore.GetRowIdsBatchAsync(instanceIds, periodKey, ct).ConfigureAwait(false)
                              : await copyPass.RowIdsAsync(instanceIds, ofAllCopies, tableDefIds, periodKey, ct).ConfigureAwait(false));
        // ⚠ O3b: усі екземпляри — цього періоду, тож ключ партиції відомий
        // (EcrPerfI2, 90 екземплярів: 1 984 → 181 читання doc.TableInstance).
        var cellsBatch = copyPass is null
            ? await cellStore.ReadSlicesAsync(instanceIds, periodKey, ct).ConfigureAwait(false)
            : await copyPass.CellsAsync(instanceIds, ofAllCopies, tableDefIds, periodKey, ct).ConfigureAwait(false);

        foreach (var table in instances)
        {
            var keys = rowIdsBatch.TryGetValue(table.TableInstanceId, out var foundKeys)
                ? foundKeys
                : new Dictionary<string, long>(StringComparer.Ordinal);
            var byId = keys.ToDictionary(pair => pair.Value, pair => pair.Key);

            // ✎ C-11 (рішення PO 11.11): рядки ЗСУНУТОГО періоду — джерело рядків предиката `[Period:-n].[T].[WHERE …]`
            // (умова й значення — на рядках того періоду). Нуль нових звернень: ключі вже прочитано вище для значень.
            if (offset != 0 && extras is not null)
            {
                extras.OtherPeriodRows[(offset, table.TableDefId)] = keys;
            }

            var cells = cellsBatch.TryGetValue(table.TableInstanceId, out var foundCells)
                ? foundCells
                : [];

            foreach (var cell in cells)
            {
                if (!byId.TryGetValue(cell.Address.TableRowId, out var rowKey))
                {
                    continue;
                }

                var columnId = cell.Address.ColumnDefId;
                if (translations is not null
                    && translations.TryGetValue(table.TableInstanceId, out var translated)
                    && !translated.Columns.TryGetValue(columnId, out columnId))
                {
                    continue;   // колонки немає у версії періоду, що рахується
                }

                var key = new CellKey(offset, table.TableDefId, rowKey, columnId);
                values[key] = FromCellValue(cell.Value);

                if (stored is not null)
                {
                    stored[key] = cell.Value;
                }
            }

            // ✎ C-5 (рішення PO 11.11, 02b §6.3): рядок є, запису комірки немає → дефолт колонки (версії, що рахується:
            // `table.TableDefId` уже перекладено на неї для сусіднього періоду іншої версії). Наявна комірка, зокрема
            // явна порожнеча `IsEmpty = 1`, уже лежить у `values` як `Null` і дефолту не отримує. У `stored` не йде:
            // дефолт не пишеться (D-283), а дефолтні колонки — входи, перерахунок їх не пише.
            if (extras is not null)
            {
                // ✎ B175: дефолти рядка перекривають дефолти колонки (OfRow); рядок без власних — ті самі значення.
                foreach (var rowKey in keys.Keys)
                {
                    foreach (var (columnId, value) in extras.Defaults.OfRow(table.TableDefId, rowKey))
                    {
                        values.TryAdd(new CellKey(offset, table.TableDefId, rowKey, columnId), FromCellValue(value));
                    }
                }
            }
        }
    }

    /// <summary>Календарний контекст періоду.</summary>
    /// <remarks>
    /// ⚠ Межі беруться з реальних меж періоду документа
    /// (<see cref="IPeriodStore.FindPeriodBoundsAsync"/>), а НЕ виводяться
    /// арифметикою з <see cref="PeriodKey"/>: попередня версія цього методу
    /// читала <c>Sequence</c> як номер МІСЯЦЯ (`Math.Clamp(..., 1, 12)`) для
    /// будь-якого <see cref="Domain.Enums.PeriodKind"/> — для квартального чи
    /// річного проєкту це підставляло чужі межі (28 днів замість 91/365) у
    /// <c>[Period].Days/.Hours/.Seconds</c>, якими шаблонні формули діляться
    /// напряму (D-78, D-112 — той самий клас дефекту, якого
    /// <c>Ecr.Calculations.GenericCalculationModule.PeriodAsync</c> у
    /// сусідньому проєкті явно уникає тим самим способом).
    ///
    /// «Сьогодні» тут так само не підставляється: формули шаблону, які
    /// читають межі періоду, належать до крос-періодних і в каскад не
    /// потрапляють, і результат не повинен залежати від моменту перерахунку
    /// (<c>ФВ-1.12</c>).
    /// </remarks>
    private async Task<Ecr.Expressions.PeriodContext> PeriodOf(
        long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        var bounds = await periods
            .FindPeriodBoundsAsync(documentId, periodKey.Value, ct)
            .ConfigureAwait(false)
            ?? throw new Domain.Abstractions.DomainException(
                "ECR-PRD-0404",
                $"Періоду {periodKey.Value} для документа {documentId} не існує: "
                + "календарний контекст обчислити нема з чого.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0404.periodForDocument",
                    ["periodKey"] = periodKey.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        return new Ecr.Expressions.PeriodContext(
            bounds.PeriodStart,
            bounds.PeriodEnd,
            Domain.Enums.CalendarMode.Actual,
            periodKey.Year,
            (byte)periodKey.Sequence);
    }

    /// <summary>What is the same for every copy of a pass is read by the first of them.</summary>
    private static Task<T> OnceAsync<T>(CopyPass? copyPass, string what, Func<Task<T>> read)
        => copyPass is null ? read() : copyPass.OnceAsync(what, read);

    /// <summary>Значення комірки як значення виразу.</summary>
    private static Ecr.Expressions.Evaluation.ExpressionValue FromCellValue(CellValueData value)
    {
        if (value.ValueNumeric is { } number)
        {
            return Ecr.Expressions.Evaluation.ExpressionValue.Number(number);
        }

        if (value.ValueBool is { } flag)
        {
            return Ecr.Expressions.Evaluation.ExpressionValue.Boolean(flag);
        }

        if (value.ValueDate is { } date)
        {
            return Ecr.Expressions.Evaluation.ExpressionValue.Date(date);
        }

        if (value.ValueString is { } text)
        {
            return Ecr.Expressions.Evaluation.ExpressionValue.Text(text);
        }

        // ⚠ Той самий вибір, що й у `CellValueMapping.ToExpressionValue`
        // (`Ecr.Expressions`): id запису довідника — ЧИСЛО, а не окремий тип
        // значення. Це навмисно те саме число, яке приймає перший аргумент
        // REGFIELD, — «той самий механізм отримання значення комірки», яким
        // комірки взагалі передаються у формулах.
        if (value.ValueRegistryEntryId is { } entryId)
        {
            return Ecr.Expressions.Evaluation.ExpressionValue.Number(entryId);
        }

        return Ecr.Expressions.Evaluation.ExpressionValue.Null;
    }

    /// <summary>
    /// Знімок полів довідника для <c>REGFIELD</c>: id запису → (код поля →
    /// значення), звужений до Registry-залежностей ФОРМУЛ-ЦІЛЕЙ цього прогону.
    /// </summary>
    /// <remarks>
    /// ⛔ Це і є міст між <c>DependencyExtractor</c> і фактичним перерахунком
    /// (`CAL-02` для довідника, за тим самим принципом, що
    /// <see cref="RecalculationReadScope"/> звужує читання таблиць документа).
    /// Без Registry-запису в <c>dependencies</c> — байдуже, зламаний видобувач
    /// чи формула щойно додана, — цикл нижче просто не знайде, що завантажити,
    /// і <c>REGFIELD</c> поверне <c>#REF</c>, хоча Lookup-комірка заповнена.
    ///
    /// ⚠ Без пакетної оптимізації по всіх записях одразу (на відміну від
    /// `Q-166` для комірок): запит на РЕЄСТР (раз на унікальний
    /// <c>RegistryDefId</c>) і запит на ЗАПИС (раз на унікальний
    /// <c>EntryId</c>). Формул із REGFIELD у корпусі одиниці, а не сотні —
    /// той самий бюджет тут не спрацьовує, і пакетувати нема що вимірювати.
    /// </remarks>
    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue>>?>
        LoadRegistryFieldsAsync(
            IReadOnlyList<Domain.Entities.Configuration.FormulaDependency> dependencies,
            IReadOnlyList<int> targets,
            Dictionary<int, Domain.Entities.Configuration.TableDef> tables,
            Dictionary<int, IReadOnlyDictionary<string, long>> rowIdsByTable,
            Dictionary<CellKey, Ecr.Expressions.Evaluation.ExpressionValue> values,
            UnitCatalogSnapshot units,
            CancellationToken ct,
            Func<int, bool>? narrowsRows = null,
            HashSet<long>? dirtyRows = null)
    {
        var targetIds = new HashSet<int>(targets);

        // 1. Які (таблиця, рядок?, колонка, код поля) читає REGFIELD серед
        //    формул-ЦІЛЕЙ. `RowKey == null` — колонкова формула: залежність
        //    стосується КОЖНОГО рядка таблиці (той самий випадок, що
        //    `RecalculationPlanBuilder.AddCellEdge` уже обробляє для Cell);
        //    ✎ P1 06.11: крім рядково-локальної цілі, що рахується лише в брудних рядках (`narrowsRows`).
        var needed = new List<(int TableDefId, string? RowKey, int ColumnDefId, string FieldCode, bool Narrow)>();

        foreach (var dependency in dependencies)
        {
            if (dependency.DependsOnKind != Ecr.Expressions.Binding.DependencyExtractor.KindRegistry
                || dependency.FormulaDefId is not { } formulaId
                || !targetIds.Contains(formulaId)
                || dependency.TableDefId is not { } tableDefId
                || dependency.ColumnDefId is not { } columnDefId
                || dependency.FilterJson is not { } fieldCode)
            {
                continue;
            }

            needed.Add((tableDefId, dependency.RowKey, columnDefId, fieldCode,
                dirtyRows is not null && narrowsRows is not null && narrowsRows(formulaId)));
        }

        if (needed.Count == 0)
        {
            return null;
        }

        // 2. entryId ← уже завантажені `values` (Lookup-комірка читається тим
        //    самим шляхом, що й будь-яка інша), + який довідник (з колонки).
        var requests = new List<Registries.RegistryFieldRequest>();

        foreach (var (tableDefId, rowKey, columnDefId, fieldCode, narrow) in needed)
        {
            if (!tables.TryGetValue(tableDefId, out var table))
            {
                continue;
            }

            var column = table.Columns.FirstOrDefault(c => c.Id == columnDefId && !c.IsDeleted);
            if (column?.LookupRegistryDefId is not { } registryDefId)
            {
                continue;
            }

            IEnumerable<string> rowKeys = rowKey is not null
                ? [rowKey]
                : !rowIdsByTable.TryGetValue(tableDefId, out var rows) ? []
                : narrow ? rows.Where(pair => dirtyRows!.Contains(pair.Value)).Select(pair => pair.Key)
                : rows.Keys;

            foreach (var key in rowKeys)
            {
                if (!values.TryGetValue(new CellKey(0, tableDefId, key, columnDefId), out var cell)
                    || cell.AsNumber() is not { } entryIdRaw)
                {
                    continue;
                }

                requests.Add(new Registries.RegistryFieldRequest((long)entryIdRaw, registryDefId, fieldCode));
            }
        }

        // 3–4. Визначення полів і значення — СПІЛЬНИЙ завантажувач (D16-04):
        //      той самий, яким знімок будують правила валідації.
        return await Registries.RegistryFieldSnapshotLoader
            .LoadAsync(registryStore, requests, ct, units).ConfigureAwait(false);
    }

    /// <summary>Число виразу, приведене до масштабу сховища комірки.</summary>
    /// <remarks>
    /// ⛔ C1-02. Правило — те, яким значення реально лягає в <c>doc.CellValue</c>:
    /// TVP <c>decimal(34,16)</c> округлює на шляху запису «від нуля»
    /// (<see cref="MidpointRounding.AwayFromZero"/>; виміряно на SQL Server:
    /// <c>0.00000000000000025 → 0.0000000000000003</c>,
    /// <c>0.99999999999999999999 → 1.0000000000000000</c>). Те саме правило
    /// вже тримають <c>RegistryValue</c> і <c>CellValueReader</c>. Інші типи
    /// (і <c>double</c> діалекту <c>Legacy</c>) не чіпаються.
    /// </remarks>
    private static Ecr.Expressions.Evaluation.ExpressionValue AsStored(Ecr.Expressions.Evaluation.ExpressionValue value)
        => value.Type == Ecr.Expressions.Ast.ExpressionValueType.Number && value.Value is decimal number
            ? Ecr.Expressions.Evaluation.ExpressionValue.Number(
                decimal.Round(number, Documents.CellValueReader.StorageScale, MidpointRounding.AwayFromZero))
            : value;

    /// <summary>Число виразу до масштабу сховища - для <see cref="RowLocalPreview"/> (те саме правило, що в прогоні).</summary>
    internal static Ecr.Expressions.Evaluation.ExpressionValue AsStoredScale(Ecr.Expressions.Evaluation.ExpressionValue value)
        => AsStored(value);

    /// <summary>Значення виразу як значення комірки - для <see cref="RowLocalPreview"/>.</summary>
    internal static CellValueData? ToStoredCell(Ecr.Expressions.Evaluation.ExpressionValue value) => ToCellValue(value);

    /// <summary>Значення виразу як значення комірки; <c>null</c> — записувати нічого.</summary>
    private static CellValueData? ToCellValue(Ecr.Expressions.Evaluation.ExpressionValue value)
        => value.Type switch
        {
            Ecr.Expressions.Ast.ExpressionValueType.Number =>
                new CellValueData { ValueNumeric = (decimal)value.Value!, IsCalculated = true },
            Ecr.Expressions.Ast.ExpressionValueType.Boolean =>
                new CellValueData { ValueBool = (bool)value.Value!, IsCalculated = true },
            Ecr.Expressions.Ast.ExpressionValueType.Date =>
                new CellValueData { ValueDate = (DateTime)value.Value!, IsCalculated = true },
            Ecr.Expressions.Ast.ExpressionValueType.Text =>
                new CellValueData { ValueString = (string)value.Value!, IsCalculated = true },
            _ => null,
        };

    /// <summary>Значення комірки ДО перерахунку; <c>null</c> — комірки не було.</summary>
    /// <remarks>
    /// Той самий контракт, що <c>PatchCellsHandler.Was</c>: «комірки не було»
    /// і «комірка була порожня» — різні стани (R-B4), і перший лишається
    /// <c>null</c>, а не вигаданим порожнім рядком.
    /// </remarks>
    private static string? Was(
        IReadOnlyDictionary<CellAddress, CellValueData> previous, CellAddress address)
        => previous.TryGetValue(address, out var value) ? Describe(value) : null;

    /// <summary>Текстове подання значення комірки для журналу аудиту.</summary>
    private static string? Describe(CellValueData v)
        => v.IsEmpty ? string.Empty
         : v.ValueNumeric?.ToString(System.Globalization.CultureInfo.InvariantCulture)
           ?? v.ValueString
           ?? v.ValueBool?.ToString()
           ?? v.ValueDate?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
           ?? v.ValueRegistryEntryId?.ToString(System.Globalization.CultureInfo.InvariantCulture)
           ?? v.ValueUnitId?.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// План перерахунку, зафіксований при публікації.
/// </summary>
/// <remarks>
/// Проєкція <c>cfg.FormulaDependency</c> і <c>cfg.FormulaDef.EvaluationOrder</c>.
/// Окремий тип, а не запити до бази: план читається на кожну правку комірки, і
/// кожне звернення до БД тут — це затримка в інтерактивному сценарії.
/// </remarks>
public sealed class RecalculationPlan
{
    private readonly Dictionary<CellAddress, List<int>> _byCell = [];
    private readonly Dictionary<int, List<int>> _byColumn = [];
    private readonly Dictionary<int, List<int>> _byFormula = [];
    private readonly Dictionary<int, int> _order = [];
    private readonly HashSet<int> _crossSheet = [];
    private readonly HashSet<int> _snapshot = [];

    /// <summary>Оголошує формулу з її порядком обчислення.</summary>
    /// <param name="formulaDefId">Формула.</param>
    /// <param name="evaluationOrder">Порядок, обчислений при публікації.</param>
    /// <param name="isCrossSheet">Чи читає вона інший аркуш.</param>
    /// <param name="isSnapshot">Чи є вона знімком.</param>
    public void Declare(int formulaDefId, int evaluationOrder, bool isCrossSheet = false, bool isSnapshot = false)
    {
        _order[formulaDefId] = evaluationOrder;
        if (isCrossSheet)
        {
            _crossSheet.Add(formulaDefId);
        }

        if (isSnapshot)
        {
            _snapshot.Add(formulaDefId);
        }
    }

    /// <summary>Формула залежить від комірки.</summary>
    public void DependsOnCell(int formulaDefId, CellAddress address)
    {
        if (!_byCell.TryGetValue(address, out var list))
        {
            _byCell[address] = list = [];
        }

        list.Add(formulaDefId);
    }

    /// <summary>Кількість ребер «комірка → формула» (діагностика розміру плану; тест P-2).</summary>
    internal int CellEdgeCount => _byCell.Values.Sum(list => list.Count);

    /// <summary>Формула залежить від результату іншої формули.</summary>
    public void DependsOnFormula(int formulaDefId, int dependsOnFormulaDefId)
    {
        if (!_byFormula.TryGetValue(dependsOnFormulaDefId, out var list))
        {
            _byFormula[dependsOnFormulaDefId] = list = [];
        }

        list.Add(formulaDefId);
    }

    /// <summary>Формула залежить від УСІХ рядків колонки (предикат динамічної таблиці), а не від окремих комірок.</summary>
    /// <remarks>
    /// ⛔ D3: ребра <see cref="DependsOnCell"/> такої залежності адресують лише ЖИВІ рядки на момент побудови
    /// плану. Видалений (чи ще не існуючий) рядок адреси в плані не має, і видалення в ньому не знаходило б
    /// жодної залежної формули — підсумок лишався б із видаленим рядком. Колонковий індекс відповідає на
    /// «що залежить від колонки X будь-якого рядка» і для таких адрес.
    /// </remarks>
    public void DependsOnColumn(int formulaDefId, int columnDefId)
    {
        if (!_byColumn.TryGetValue(columnDefId, out var list))
        {
            _byColumn[columnDefId] = list = [];
        }

        if (!list.Contains(formulaDefId))
        {
            list.Add(formulaDefId);
        }
    }

    /// <summary>Формули, залежні від комірки (і від усіх рядків її колонки, див. <see cref="DependsOnColumn"/>).</summary>
    public IReadOnlyList<int> DependentsOf(CellAddress address)
    {
        var exact = _byCell.TryGetValue(address, out var list) ? list : null;
        if (!_byColumn.TryGetValue(address.ColumnDefId, out var wholeColumn))
        {
            return exact ?? [];
        }

        return exact is null ? wholeColumn : [.. exact.Union(wholeColumn)];
    }

    /// <summary>Формули, залежні від результату формули.</summary>
    public IReadOnlyList<int> DependentsOfFormula(int formulaDefId)
        => _byFormula.TryGetValue(formulaDefId, out var list) ? list : [];

    /// <summary>Порядок обчислення формули.</summary>
    public int EvaluationOrder(int formulaDefId) => _order.GetValueOrDefault(formulaDefId, int.MaxValue);

    /// <summary>Усі оголошені формули плану в порядку обчислення.</summary>
    /// <remarks>
    /// ⚠ Єдиний шлях дістати формулу, від якої НІЩО не брудне.
    /// <see cref="DependentsOf"/> і <see cref="DependentsOfFormula"/> обидва
    /// починаються з насіння, тож формула, додана в шаблон після введення
    /// даних, не з'явилася б у жодному наборі — і не перерахувалася б ніколи.
    ///
    /// ⚠ Другий ключ сортування — сам ідентифікатор: порядок обчислення не
    /// унікальний, а обхід словника не має гарантованого порядку. Без нього
    /// два прогони на тих самих даних могли б дати різну послідовність запису
    /// (<c>ФВ-9.5</c>).
    /// </remarks>
    public IReadOnlyList<int> AllFormulas()
        => [.. _order.OrderBy(pair => pair.Value).ThenBy(pair => pair.Key).Select(pair => pair.Key)];

    /// <summary>Чи читає формула інший аркуш.</summary>
    public bool IsCrossSheet(int formulaDefId) => _crossSheet.Contains(formulaDefId);

    /// <summary>Чи є формула знімком.</summary>
    public bool IsSnapshot(int formulaDefId) => _snapshot.Contains(formulaDefId);
}

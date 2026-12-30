using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Каскадний перерахунок ФОРМУЛ ШАБЛОНУ після правки комірок.
/// </summary>
/// <remarks>
/// ⛔ Задача нова, і поява її — це виправлення `A7-63`. До цього
/// <c>PatchCellsHandler</c> ставив у чергу <c>IRecalculationJob</c> — задачу
/// МЕТОДОЛОГІЙ — із тілом <c>{TableInstanceId, PeriodKey}</c>, якого та не
/// розуміє: її запит має поля <c>ProjectId</c>, <c>DocumentId</c>,
/// <c>PeriodKey</c>, <c>TriggeredByUserId</c>. Розбір давав нулі, тобто після
/// кожної правки комірки в чергу лягала задача, яка не могла зробити нічого.
///
/// ⚠ Дві задачі з іменем «перерахунок» — не дублювання. Результати формул
/// шаблону лежать у <c>doc.CellValue</c> з <c>IsCalculated = 1</c>, результати
/// методологій — у <c>calc.CalculationResult</c> (<c>D-69</c>). Плутати ці два
/// шляхи не можна, і саме плутанина й сталася.
/// </remarks>
public sealed partial class FormulaRecalculationJob(
    RecalculationService recalculation,
    EcrDbContext db,
    // WW-03: необовʼязкові лише для тестів, що збирають задачу вручну; DI підставляє обидва.
    CrossPeriodFanOut? fanOut = null,
    IPeriodStore? periods = null,
    ILogger<FormulaRecalculationJob>? logger = null,
    // ✎ B79: журнал і годинник — для позначки «перераховано після подання»; без них (ручна збірка в тестах) позначки немає.
    IAuditWriter? audit = null,
    Ecr.Domain.Abstractions.IClock? clock = null,
    // B179 L2: зміна документа-джерела (правка комірки дає лише цю задачу) — перерахунок залежних.
    IRecalculationCompletionHook? completionHook = null,
    // ✎ D-577 (Q2): автоперерахунок методологій після правки; без нього (ручна збірка в тестах) — як доти.
    EditAutoRecalculation? editRecalculation = null,
    // fx-common-column-freshness: the months that read what the edit changed; without it they are not marked.
    ReaderMonthMarks? readerMonths = null) : IFormulaRecalculationJob
{
    /// <summary>Ключ каталогу відмови спільного блокування аркуша (<c>SheetEditGate.Busy</c>).</summary>
    private const string SheetBeingSubmittedKey = "err.ECR-DOC-4091.sheetBeingSubmitted";

    /// <summary>Налаштування розбору завдання; спільні на всі виклики.</summary>
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = Parse(payload);

        // L2: задача одна на ДОКУМЕНТ — перелік зачеплених періодів. Кожен елемент `cells` несе свій період
        // (`PeriodKey`), а без позначки — період тіла (старий формат у черзі й прямі виклики).
        var work = new SortedDictionary<int, PeriodWork>();

        // ✎ P-1201-LIMITS: закриті періоди, які правив адміністратор (`ClosedPeriodEditSeeds`) — елемент без адреси комірки.
        var adminClosedPeriods = new HashSet<int>();
        // ✎ огляд 7b: правка людини — на (період, екземпляр таблиці); колонки насіння — лише з таких екземплярів.
        var humanEdits = new HashSet<(int Period, long Instance)>();
        var seedCells = new List<(int Period, long Instance, int Column, long Row)>();
        foreach (var cell in request.Cells)
        {
            var cellPeriod = cell.PeriodKey ?? request.PeriodKey;
            if (cell.AdminClosed == true)
            {
                adminClosedPeriods.Add(cellPeriod);
                continue;
            }

            // ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-1): позначка правки людини — не комірка.
            if (cell.HumanEdit == true)
            {
                humanEdits.Add((cellPeriod, cell.TableInstanceId ?? (cellPeriod == request.PeriodKey ? request.TableInstanceId : 0)));
                continue;
            }

            if (!work.TryGetValue(cellPeriod, out var item))
            {
                work[cellPeriod] = item = new PeriodWork();
            }

            // WW-03: елемент `cells` із `TableDefId` — не адреса комірки, а «у іншому періоді змінилась
            // колонка» (постановка `CrossPeriodFanOut`); такі несуть номер періоду-джерела.
            if (cell.TableDefId is { } sourceTable && cell.SourcePeriod is { } sourcePeriod)
            {
                item.AddSource(new CrossPeriodSource(sourcePeriod, sourceTable, cell.ColumnDefId, cell.OwnerInput == true));
                item.Hops = Math.Max(item.Hops, cell.Hops ?? 0);
                item.ReaderPasses = ReaderPassHistory.Union(item.ReaderPasses, cell.ReaderPasses);
                continue;
            }

            var seedInstance = cell.TableInstanceId ?? (cellPeriod == request.PeriodKey ? request.TableInstanceId : 0);
            var seed = new CellAddress(new PeriodKey(cellPeriod), cell.RowId, cell.ColumnDefId);
            item.Dirty.Add(seed);
            item.AddDirty(seedInstance, seed);
            seedCells.Add((cellPeriod, seedInstance, cell.ColumnDefId, cell.RowId));
            item.InstanceId = item.InstanceId != 0 ? item.InstanceId : seedInstance;

            // ✎ D-442: подані аркуші, правлені погоджувачем поточного кроку (позначка з насіння PATCH): каскад пише їх
            // БЕЗ позначки «перераховано після подання» (це правка самого погоджувача). ✎ B79: решту поданих каскад
            // теж пише, але з позначкою; затверджені пропускає.
            if (cell.ApproverSheetDefId is { } approverSheet)
            {
                item.ApproverSheets.Add(approverSheet);
            }
        }

        // ⛔ Порожній набір змінених комірок — це не «перерахувати все», а
        // «нема чого рахувати». Повний перерахунок від порожнього списку
        // перетворив би кожну правку на прогін по всьому документу.
        work = new SortedDictionary<int, PeriodWork>(
            work.Where(p => !p.Value.IsEmpty).ToDictionary(p => p.Key, p => p.Value));

        // B179 L2: періоди правки (насіння) — вони змінились, навіть коли похідних формул немає (written = 0).
        var seedPeriods = work.Where(p => !p.Value.Dirty.IsEmpty).Select(p => p.Key).ToList();
        // ✎ M5 (D-442): аркуші правки погоджувача за періодом — знімок до проходу (цикл проходу вибирає `work`).
        var approverSheetsByPeriod = work.Where(p => p.Value.ApproverSheets.Count > 0)
            .ToDictionary(p => p.Key, p => (IReadOnlySet<int>)p.Value.ApproverSheets.ToHashSet());

        // ✎ P-1204-ISSUES-ONE-SOURCE (AC-3): колонки НАСІННЯ (те, що людина справді записала) за періодом — з них автоперерахунок
        // виводить аркуші правки; правка закомічена ⇒ її дозволено ⇒ перерахунок цих аркушів за цей період теж (і в закритому).
        var seedColumnsByPeriod = seedCells
            .Where(c => humanEdits.Contains((c.Period, c.Instance)))
            .GroupBy(c => c.Period)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<int>)g.Select(c => c.Column).ToHashSet());
        if (work.Count == 0)
        {
            await progress.ReportKeyAsync(100, FormulaRecalcOutcome.NoneKey, ct).ConfigureAwait(false);

            return;
        }

        // ⛔ Лок документа — той самий, що в повного перерахунку
        // (`RecalculationDocumentLock`). Повний читає входи поза транзакцією запису;
        // без лока він, прочитавши вхід ДО цього PATCH, записував своє старіше
        // похідне число ПІСЛЯ нашого свіжого (`FormulaRecalculationDocumentLockTests`).
        // Під локом порядок один: хто б не був першим, останнім пише той, хто
        // читав останній вхід. Лок береться тут, у задачі, а не в транзакції
        // PATCH: там лише постановка в чергу.
        //
        // ⛔ O1 (I2 ФВ-9.8): не чекаємо довгого власника лока, тримаючи слот
        // виконавця. Зайнято довше за `BusyWait` — `JobDeferredException`, і
        // виконавець повертає задачу в чергу через `DeferDelay`, не рахуючи спроби.
        // The months that wait since an earlier lost job come with the document, in one command (fx-missed-month-looks-current).
        var ofEdit = seedPeriods.Count > 0 || request.Cells.Any(c => c.OfEdit == true);
        var (documentId, lostMonths) = request.TableInstanceId != 0 || ofEdit
            ? await ReaderMonthMarks
                .LostFormulasOfEditAsync(
                    db, request.TableInstanceId, request.PeriodKey, request.DocumentId,
                    (work.Keys.Min() / 100 * 100) + 1, (work.Keys.Max() / 100 * 100) + 99, ct)
                .ConfigureAwait(false)
            : (request.DocumentId, new HashSet<int>());

        var busyWait = RecalculationDocumentLock.BusyWait;
        await using var documentLock =
            await RecalculationDocumentLock.AcquireAsync(db, documentId, busyWait, ct, [.. work.Keys]).ConfigureAwait(false);

        var readerPasses = new SortedDictionary<int, int[]?>(); // Months to calculate again, with the passes that led there.
        IReadOnlyList<int> monthsInCircle = [];
        int written = 0;
        var writtenPeriods = new SortedSet<int>();
        var passedPeriods = new SortedSet<int>(); // Worked out by this job, whether or not a number changed.
        var changedColumnsByPeriod = new Dictionary<int, HashSet<int>>();
        JobDeferredException? deferral = null;

        // ⛔ D-8: відкладені періоди проходу. Повтор задачі виконує ПОЧАТКОВИЙ payload (лише насіння), а читачі, знайдені
        // в цьому прогоні, жили тільки в `work`: на повторі насіннєвий період уже записаний, похідні не змінюються, і
        // читач похідної колонки більше не знаходився — значення лишалось застарілим без жодної помилки.
        var postponed = new List<(int Slot, PeriodWork Item)>();

        // L2: спільні читання проходу — екземпляри/залежності не перечитуються на кожен період і ланку.
        using var shared = recalculation.NewSharedLoad();
        // The months that are calculated from the edit and were put off come back as a job of their own, without its cells.
        using var followed = ofEdit
            ? readerMonths?.FollowFormulas(seedPeriods, () => shared.TemplateVersionsOf(documentId, seedPeriods))
            : readerMonths?.FollowFormulasOfRun(jobId: null, calculated: []);

        // ⛔ Прохід за зростанням періоду: беремо НАЙМЕНШИЙ зачеплений. Читач РАНІШЕ за джерело (абсолютне
        // `[Period:#k]`, k пізніше) дописується в перелік і береться наступним — як і раніше, коли це була окрема
        // задача. Період, що вже оброблений, може потрапити в перелік знову (його знов зачепила чужа зміна) —
        // тоді він рахується ще раз, а дубль роботи в МЕЖАХ одного набору злиття неможливий (слоти по періоду).
        // Завершення: кожна ланка ланцюжка несе `hops` на 1 більше за ту, що її породила, і `FindReadersAsync`
        // зупиняється за `CrossPeriodFanOut.MaxHops` (розбіжний цикл `x = [Period:#2].x + 1`); `MaxPasses` — запас.
        var passes = 0;
        (int Slot, PeriodWork Item)? current = null;

        // The months to work out from other months that came with the job.
        var given = work.SelectMany(p => p.Value.Sources.Select(source => (p.Key, source))).ToHashSet();

        // What the current month may have committed and nobody has heard of yet, and the token it is told with: the job's own, until that is cancelled.
        Func<Task>? untold = null;
        var telling = ct;
        try
        {
            while (work.Count > 0 && passes < MaxPasses)
            {
                var (slot, item) = work.First();
                work.Remove(slot);
                current = (slot, item);
                passes++;

                var periodKey = new PeriodKey(slot);
                var changed = new HashSet<(int TableDefId, int ColumnDefId)>();

                // Q-17: колонки ВВЕДЕНИХ комірок (насіння правки) — не похідні: лише вони можуть бути стовпцями з чужим
                // власником, чиї читачі в інших екземплярах року не бачили б зміни.
                var inputColumns = new HashSet<(int TableDefId, int ColumnDefId)>();
                var periodWritten = 0;

                // What changed in the originals, one set for each view of the edit: copies of other sheets read it.
                var originals = new List<HashSet<(int TableDefId, int ColumnDefId)>>();

                // ✎ B79 (правило людини 07.11: «пропускати лише погоджені; подані — з позначкою»): каскад пише й ПОДАНІ
                // аркуші періоду (затверджені — ніколи). Тут — подані аркуші, у які прогін справді записав (після коміту).
                var submittedWritten = new HashSet<(int SheetDefId, long? CopyId)>();

                // ✎ recalc-window: таблиці, які прохід ЧИТАЧА змінив у місяці, закритому для вводу (позначка чернеткам).
                var inputClosedTables = new HashSet<int>();

                // ✎ B79: річна розкладка — подані МІСЯЦІ року, чиє не-місячне число прогін змінив (воно живе в якорі й
                // пишеться за агрегатом року): позначка кожному такому місяцю, а не лише періоду прогону.
                var submittedYearWritten = new HashSet<(int PeriodKey, int SheetDefId)>();
                untold = TellCommittedAsync;
                try
                {
                    if (!item.Dirty.IsEmpty)
                    {
                        // RS: насіння оригіналу й кожної копії рахується окремим «видом» (самопосилання копії читає копію).
                        foreach (var (instanceId, dirty) in await DirtyByScopeAsync(item, documentId, periodKey, shared, ct)
                                     .ConfigureAwait(false))
                        {
                            var ofScope = new HashSet<(int TableDefId, int ColumnDefId)>();
                            periodWritten += await recalculation
                                .RecalculateAsync(
                                    instanceId, dirty, ct, ofScope, item.ApproverSheets, inputColumns, shared,
                                    submittedWritten: submittedWritten, submittedYearWritten: submittedYearWritten)
                                .ConfigureAwait(false);

                            if ((await shared.InstancesAsync(documentId, periodKey, ct).ConfigureAwait(false))
                                .Any(i => i.TableInstanceId == instanceId && i.SheetCopyId is null))
                            {
                                originals.Add(ofScope);
                            }

                            changed.UnionWith(ofScope);
                        }
                    }

                    // WW-03: період-читач (стан міг змінитись між постановкою й виконанням); подані аркуші відсікає сам запис
                    // прогону. ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 1 і 5): читач у місяці,
                    // закритому для вводу, рахується цілим, доки відкрите вікно проєкту; закритий поза вікном — ні. Виняток
                    // «закритий якір — лише не-місячні цілі» (B58/B24) прибрано.
                    if (item.Sources.Count > 0 && documentId != 0 && periods is not null)
                    {
                        var readerState = await periods.FindPeriodStateAsync(documentId, periodKey.Value, ct).ConfigureAwait(false);
                        if (readerState is { } knownState
                            && Ecr.Application.Calculations.RecalculationWritePolicy.Check(
                                await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false), knownState,
                                hasSubmittedSheets: false)
                            == Ecr.Application.Calculations.RecalculationWriteDenial.None)
                        {
                            var before = changed.Count == 0 ? null : changed.Select(c => c.TableDefId).ToHashSet();
                            try
                            {
                                periodWritten += await recalculation
                                    .RecalculateFromOtherPeriodsAsync(
                                        documentId, periodKey, item.Sources, ct, changed, shared,
                                        submittedWritten: submittedWritten, submittedYearWritten: submittedYearWritten)
                                    .ConfigureAwait(false);
                            }
                            finally
                            {
                                // ✎ recalc-window (план §6 п. 4): читач у місяці, закритому для вводу, змінив числа — таблиці,
                                // змінені саме цим проходом, дадуть чернеткам позначку «перераховано після закриття вводу».
                                // Also when a copy fails or is busy: the original before it is committed.
                                if (knownState == Ecr.Domain.Enums.PeriodState.Closed)
                                {
                                    inputClosedTables.UnionWith(
                                        changed.Select(c => c.TableDefId).Where(t => before is null || !before.Contains(t)));
                                }
                            }
                        }
                    }
                }
                catch (ConcurrencyConflictException busy) when (IsSheetBeingSubmitted(busy))
                {
                    // ⛔ X6-02: аркуш цього прогону подається (чи подання вже в черзі), а прогін
                    // інших аркушів у черзі за ним не стоїть (`EnterEditNoWaitAsync`). Це не провал
                    // і не ретрай (спроби 30/60/120 с вичерпались би за годину дедлайну): транзакція
                    // відкочена, нічого не записано — задача повертається в чергу, не рахуючи спроби.
                    // L2: інші періоди проходу це не зупиняє — вони дораховуються, а задача відкладається в кінці
                    // (повторний прохід по вже порахованих нічого не пише).
                    deferral ??= new JobDeferredException(RecalculationDocumentLock.DeferDelay, busy.Message);
                    postponed.Add((slot, item));
                    db.ChangeTracker.Clear();
                    await TellCommittedAsync().ConfigureAwait(false);
                    continue;
                }
                catch (Exception ex) when (RecalculationDocumentLock.IsLockWaitTimeout(ex))
                {
                    // ⛔ F1 (WW-02): вичерпане очікування блокування даних (`ECR-DOC-4091`, `lockTimeout`) — зайнятість, що
                    // минає; не ретрай 30/60/120 с із `Failed` і застарілими обчисленими колонками, а відкладення (див.
                    // `RecalculationJob`). Транзакція відкочена — нічого не записано.
                    deferral ??= RecalculationDocumentLock.LockWaitDeferral(ex, documentId);
                    postponed.Add((slot, item));
                    db.ChangeTracker.Clear();
                    await TellCommittedAsync().ConfigureAwait(false);
                    continue;
                }
                catch (JobDeferredException lost)
                {
                    // The document lock is gone (its session ended): another job may already calculate the document. Nothing of this
                    // write is committed; this month and those after it wait for the lock with the job.
                    deferral ??= lost;
                    postponed.Add((slot, item));
                    db.ChangeTracker.Clear();
                    await TellCommittedAsync().ConfigureAwait(false);

                    // After the telling: it may add the months that read what was committed, and without the lock they would be calculated for nothing.
                    postponed.AddRange(work.Select(p => (p.Key, p.Value)));
                    work.Clear();
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                {
                    // Any other error (a deadlock, a copy that can't be written) may come after the original was committed too: that is told, the job fails.
                    db.ChangeTracker.Clear();
                    try
                    {
                        await TellCommittedAsync().ConfigureAwait(false);
                    }
                    catch (Exception notTold) when (notTold is not OperationCanceledException)
                    {
                        if (logger is not null)
                        {
                            LogNotTold(logger, notTold, documentId);
                        }
                    }

                    throw;
                }

                written += periodWritten;
                passedPeriods.Add(slot);
                // A submission may have written the same numbers while this pass waited for its sheet: nothing is left to write, and
                // the documents that read this one hear of the change all the same - the submission does not tell them.
                if (periodWritten > 0 || changed.Any(c => !inputColumns.Contains(c)))
                {
                    writtenPeriods.Add(slot);
                }

                // ✎ PERF-06b (D-572): колонки, змінені в періоді (насіння й похідні), — з них хук джерела виводить місяці правки
                // річного/квартального документа-джерела.
                if (!changedColumnsByPeriod.TryGetValue(slot, out var periodColumns))
                {
                    changedColumnsByPeriod[slot] = periodColumns = [];
                }

                periodColumns.UnionWith(changed.Select(c => c.ColumnDefId));
                periodColumns.UnionWith(item.Dirty.Seeds.Select(s => s.ColumnDefId));

                await TellAsync(changed, submittedWritten, submittedYearWritten).ConfigureAwait(false);
                await NoteInputClosedAsync().ConfigureAwait(false);
                untold = null;

                // fx-copy-reads-edited-sheet: what changed in an original is read by the copies of other sheets too. The original is committed and a
                // job that starts again finds it unchanged, so the other months and the approvers have heard of it before the first copy is written.
                foreach (var ofOriginal in originals)
                {
                    var ofCopies = new HashSet<(int TableDefId, int ColumnDefId)>();
                    var submittedCopies = new HashSet<(int SheetDefId, long? CopyId)>();
                    untold = () => TellAsync(ofCopies, submittedCopies, []);
                    ExceptionDispatchInfo? failure = null;
                    try
                    {
                        written += await recalculation
                            .RecalculateCopiesReadingAsync(
                                documentId, periodKey, ofOriginal, shared, ct, ofCopies, submittedCopies, OrLaterAsync)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        // The copies before the one that failed are committed: that is told first.
                        failure = ExceptionDispatchInfo.Capture(ex);
                        db.ChangeTracker.Clear();
                    }

                    periodColumns.UnionWith(ofCopies.Select(c => c.ColumnDefId));
                    if (ofCopies.Count > 0)
                    {
                        writtenPeriods.Add(slot);
                    }

                    // A column of the original that changed as well has its readers already: they are worked out later, from the copies too.
                    ofCopies.ExceptWith(changed);
                    await TellAsync(ofCopies, submittedCopies, []).ConfigureAwait(false);
                    untold = null;
                    changed.UnionWith(ofCopies);
                    failure?.Throw();
                }

                // The month is put off, but the original or a copy may be committed before the busy one, and the next run finds it unchanged: that is
                // told now. The typed cells are not: they come with the job again.
                async Task TellCommittedAsync()
                {
                    changed.ExceptWith(inputColumns);
                    if (changed.Count > 0)
                    {
                        writtenPeriods.Add(slot);
                        if (!changedColumnsByPeriod.TryGetValue(slot, out var ofPeriod))
                        {
                            changedColumnsByPeriod[slot] = ofPeriod = [];
                        }

                        ofPeriod.UnionWith(changed.Select(c => c.ColumnDefId));
                    }

                    await TellAsync(changed, submittedWritten, submittedYearWritten).ConfigureAwait(false);
                    await NoteInputClosedAsync().ConfigureAwait(false);
                }

                // ✎ recalc-window (план §6 п. 4): чернетки місяця, закритого для вводу, чиї числа змінив каскад.
                Task NoteInputClosedAsync()
                    => TwiceAsync(() => SubmittedSheetRecalcLog
                        .WriteInputClosedAsync(
                            db, audit, clock, documentId, slot, [.. changed.Where(c => inputClosedTables.Contains(c.TableDefId))],
                            item.Sources.Select(s => (slot / 100 * 100) + s.SourceSequence).Distinct().ToList() is [var cause] && cause != slot ? cause : null,
                            telling));

                // What the pass has committed is told: the marks of submitted sheets and the readers in other months, by a formula or by a script. Told
                // for the copies and for a month that is put off as well: the next run finds their numbers unchanged and marks nobody.
                Task TellAsync(
                    HashSet<(int TableDefId, int ColumnDefId)> columns, HashSet<(int SheetDefId, long? CopyId)> submitted,
                    HashSet<(int PeriodKey, int SheetDefId)> submittedYear)
                    => TwiceAsync(() => TellOnceAsync(columns, submitted, submittedYear));

                async Task TellOnceAsync(
                    HashSet<(int TableDefId, int ColumnDefId)> columns, HashSet<(int SheetDefId, long? CopyId)> submitted,
                    HashSet<(int PeriodKey, int SheetDefId)> submittedYear)
                {
                    // An edit is followed by the recalculation of every month it wrote (OnEditedAsync); nothing followed the formulas of a run.
                    if (!ofEdit && readerMonths is not null)
                    {
                        foreach (var reader in await readerMonths.TakeMarkedByRunAsync(documentId, telling).ConfigureAwait(false))
                        {
                            writtenPeriods.Add(slot);
                            readerPasses[reader] = ReaderPassHistory.Union(readerPasses.GetValueOrDefault(reader), item.ReaderPasses);
                        }
                    }

                    // ✎ B79: поданий аркуш, у який каскад записав, — запис журналу й позначка «перераховано після подання»
                    // (той самий механізм, що B63/B83: `SheetRecalc/RecalculatedAfterSubmission`, читає картка документа).
                    // Подані місяці року (не-місячне число) — тим самим записом, за своїм періодом; місяць самого прогону, уже
                    // названий у `submittedWritten`, удруге не пишеться.
                    var marks = submittedYear
                        .GroupBy(m => m.PeriodKey)
                        .ToDictionary(g => g.Key, g => g.Select(m => (m.SheetDefId, CopyId: (long?)null)).ToHashSet());
                    if (submitted.Count > 0)
                    {
                        if (marks.TryGetValue(slot, out var own))
                        {
                            own.UnionWith(submitted);
                        }
                        else
                        {
                            marks[slot] = submitted;
                        }
                    }

                    foreach (var (markPeriod, markSheets) in marks.OrderBy(m => m.Key))
                    {
                        await SubmittedSheetRecalcLog
                            .WriteAsync(db, audit, clock, documentId, markPeriod, markSheets, telling)
                            .ConfigureAwait(false);
                    }

                    // WW-03: ланцюжок читачів — зміни цього прогону (насіння й похідні) йдуть в інші періоди року.
                    // L2: читачі дописуються в ЦЕЙ перелік (а не ставляться окремими задачами); без змін у записаному
                    // далі нічого не додається (ланцюжок завершується).
                    if (fanOut is not null && documentId != 0 && columns.Count > 0)
                    {
                        var readers = await fanOut
                            .FindReadersAsync(
                                documentId, periodKey, columns, onlyEarlierReaders: false, item.Hops + 1, telling, inputColumns, shared)
                            .ConfigureAwait(false);

                        foreach (var (reader, readerSources) in readers)
                        {
                            if (!work.TryGetValue(reader.Value, out var next))
                            {
                                work[reader.Value] = next = new PeriodWork();
                            }

                            foreach (var readerSource in readerSources)
                            {
                                next.AddSource(readerSource);
                            }

                            next.Hops = Math.Max(next.Hops, item.Hops + 1);
                            next.ReaderPasses = ReaderPassHistory.Union(next.ReaderPasses, item.ReaderPasses);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            // ⛔ D-8: непередбачений виняток посеред проходу. Ранні періоди вже закомічені, а ретрай виконає ПОЧАТКОВИЙ
            // payload (лише насіння) і не знайде читачів похідних колонок — тож поточний, відкладені й ще не оброблені
            // періоди-читачі ставляться окремою постановкою, і лише потім виняток іде далі (скасування не ловимо).
            db.ChangeTracker.Clear();
            IEnumerable<(int Slot, PeriodWork Item)> pending = postponed.Concat(work.Select(p => (p.Key, p.Value)));
            if (current is { } failed && failed.Item.Sources.Count > 0)
            {
                // ⛔ Збій у обробці САМОГО періоду-читача може бути детермінованим («отруйний» вхід): нова задача впала б
                // тут же й поставила б себе знову без кінця (ліміт спроб діє на кожну задачу окремо). Тому ланка несе
                // Hops + 1, а за `CrossPeriodFanOut.MaxHops` ланцюжок обривається.
                failed.Item.Hops++;
                if (failed.Item.Hops <= CrossPeriodFanOut.MaxHops)
                {
                    pending = pending.Append(failed);
                }
            }

            try
            {
                await RequeueSourcesAsync(documentId, pending, ofEdit, ct).ConfigureAwait(false);
            }
            catch (Exception requeueFailure) when (requeueFailure is not OperationCanceledException)
            {
                // Збій самої постановки не підміняє першопричину: ретрай і так піде за початковим винятком.
                if (logger is not null)
                {
                    LogRequeueFailed(logger, requeueFailure, documentId);
                }
            }

            // The months written before the failure are committed and the retry finds them unchanged: the dependents hear of them now.
            await AnnounceAsync(writtenPeriods, ct).ConfigureAwait(false);
            throw;
        }
        catch (Exception) when (writtenPeriods.Count > 0 || untold is not null)
        {
            // Cancelled: the job may never run again, and its token is of no use any more.
            db.ChangeTracker.Clear();
            using var limit = new CancellationTokenSource(CancelledAnnouncementLimit);
            telling = limit.Token;
            try
            {
                await MarkNotWorkedOutAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (logger is not null)
                {
                    LogNotTold(logger, ex, documentId);
                }

                db.ChangeTracker.Clear();
            }

            try
            {
                await AnnounceAsync(writtenPeriods, limit.Token).ConfigureAwait(false);
            }
            catch (Exception) when (limit.IsCancellationRequested)
            {
                // No answer in time: the recorded source state still marks the months (DocumentSourceIssues), the stop goes on.
            }

            throw;
        }

        // A cancelled job queues nothing. The months it has found and not worked out keep their old numbers, and run again it finds the months it has
        // written unchanged: they are marked, as those of a job that was lost. Not those the job was given: they come with it again, and if it never runs
        // again FailedFormulaJobMarks marks them.
        async Task MarkNotWorkedOutAsync()
        {
            if (untold is { } tell)
            {
                await tell().ConfigureAwait(false);
            }

            (int, CrossPeriodSource)[] found = [.. postponed.Concat(work.Select(p => (Slot: p.Key, Item: p.Value)))
                .Concat(current is { } stopped ? [stopped] : Array.Empty<(int Slot, PeriodWork Item)>())
                .SelectMany(p => p.Item.Sources.Select(source => (p.Slot, source)))
                .Distinct()
                .Where(p => !given.Contains(p))];
            if (readerMonths is not null && found.Length > 0)
            {
                await readerMonths.OnEditFailedAsync(documentId, [], found, telling).ConfigureAwait(false);
            }
        }

        // A copy that is being submitted, or whose data are locked, holds up only itself: the job comes back and finds it from the typed cells
        // again. Every other error goes on.
        async Task<int> OrLaterAsync(Func<Task<int>> copy)
        {
            try
            {
                return await copy().ConfigureAwait(false);
            }
            catch (ConcurrencyConflictException busy) when (IsSheetBeingSubmitted(busy))
            {
                deferral ??= new JobDeferredException(RecalculationDocumentLock.DeferDelay, busy.Message);
            }
            catch (Exception ex) when (RecalculationDocumentLock.IsLockWaitTimeout(ex))
            {
                deferral ??= RecalculationDocumentLock.LockWaitDeferral(ex, documentId);
            }

            db.ChangeTracker.Clear();
            return 0;
        }

        // The numbers are committed and the next run finds them unchanged, so what is told about them has no other chance: a deadlock or another passing
        // error gets a second try at once. Told twice, a sheet has two records of the same recalculation.
        async Task TwiceAsync(Func<Task> tell)
        {
            try
            {
                await tell().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (logger is not null)
                {
                    LogNotTold(logger, ex, documentId);
                }

                db.ChangeTracker.Clear();
                await tell().ConfigureAwait(false);
            }
        }

        // Tells the dependents of a source document about changed months; the numbers are committed by then.
        async Task AnnounceAsync(IEnumerable<int> periodKeys, CancellationToken token)
        {
            int[] changedPeriods = [.. periodKeys.Order()];

            if (fanOut is not null && readerPasses.Count > 0)
            {
                monthsInCircle = await fanOut
                    .EnqueueReaderPassesAsync(documentId, writtenPeriods.Min, readerPasses, token)
                    .ConfigureAwait(false);
            }

            if (completionHook is null || documentId == 0 || changedPeriods.Length == 0)
            {
                return;
            }

            // ⛔ perf: версії шаблонів — з уже прочитаних екземплярів проходу, щоб хук відсіяв не-джерело без бази.
            var announced = new ChangedPeriodsDictionary
            {
                [documentId] = changedPeriods,
                TemplateVersionIds = shared.TemplateVersionsOf(documentId, changedPeriods),
                ChangedColumns = changedColumnsByPeriod.ToDictionary(p => p.Key, p => (IReadOnlySet<int>)p.Value),
                PersonEdit = humanEdits.Count > 0,
            };
            await (seedPeriods.Count > 0
                    ? completionHook.OnCellsEditedAsync(announced, token)
                    : completionHook.OnSucceededAsync(announced, sourceHop: 0, token))
                .ConfigureAwait(false);
        }

        if (deferral is not null)
        {
            // ⛔ D-8: повтор отримає ЛИШЕ початковий payload; джерела відкладених періодів-читачів — окремою постановкою
            // (злиттям на ту саму ціль документа, тож дублікати зливаються й з самою відкладеною задачею).
            await RequeueSourcesAsync(documentId, postponed, ofEdit, ct).ConfigureAwait(false);
            await AnnounceAsync(writtenPeriods, ct).ConfigureAwait(false);
            throw deferral;
        }

        var summary = new JobProgressMessageEnvelope(
            FormulaRecalcOutcome.DoneKey,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [FormulaRecalcOutcome.WrittenParam] = written.ToString(CultureInfo.InvariantCulture),
                [FormulaRecalcOutcome.PeriodsParam] =
                    string.Join(',', writtenPeriods.Select(p => p.ToString(CultureInfo.InvariantCulture))),
            });
        await progress.ReportAsync(100, JobProgressMessageCodec.Encode(summary), ct).ConfigureAwait(false);

        // B179 L2 (Q1): УСПІШНИЙ прохід — документ-джерело змінився в періодах насіння й записаних; хук сам вирішує, чи
        // документ — джерело зв'язки за Any. Інші проходи кажуть лише про записані місяці (вище). Ланка — 0: правка
        // людини (чи читача іншого періоду) починає ланцюжок заново.
        // ✎ B179 L2b: прохід із НАСІННЯМ (правка комірок) — `OnCellsEditedAsync`: хук ставить власний перерахунок методологій
        // джерела, а споживачів — уже його успіх. Прохід лише з міжперіодних джерел (його ставить `CrossPeriodFanOut`, зокрема
        // сам `RecalculationJob`) — як у L2: власного перерахунку не ставить, тож петлі «перерахунок → формули → перерахунок» немає.
        await AnnounceAsync(writtenPeriods.Union(seedPeriods), ct).ConfigureAwait(false);
        if (monthsInCircle.Count > 0)
        {
            summary = RecalculationJob.MonthsInCircleEnvelope(monthsInCircle, summary);
            await progress.ReportAsync(100, JobProgressMessageCodec.Encode(summary), ct).ConfigureAwait(false);
        }

        if (completionHook?.QueueingFailed == true)
        {
            await DependentsNotQueued
                .ReportAsync(progress, summary, await RecalculationJob.DocumentNameAsync(db, documentId, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
        }

        // A failure here fails the job: the next attempt has the same cells. Swallowed, it would leave the months without the mark.
        if (readerMonths is not null)
        {
            await readerMonths.OnMonthInputsAsync(seedCells.Select(c => (documentId, c.Period, c.Column, c.Row)), ct).ConfigureAwait(false);
        }

        // ✎ D-577 (Q2): прохід із НАСІННЯМ (правка людини) — тихий автоперерахунок методологій документа за періоди правки
        // (відкладення й злиття — у тригері). Прохід лише з міжперіодних джерел його не ставить (петлі немає).
        if (editRecalculation is not null && seedPeriods.Count > 0)
        {
            // ✎ Огляд H1: періоди, де хук документа-джерела вже поставив власний перерахунок (з місяцями правки), — не дублюємо.
            // ✎ M5 (D-442, рішення людини): аркуші правки погоджувача — автоперерахунок пише їх без позначки.
            int[] editedPeriods = [.. writtenPeriods.Union(seedPeriods).Order()];
            await editRecalculation
                .OnEditedAsync(
                    documentId,
                    new EditedPeriods(editedPeriods)
                    {
                        TemplateVersionIds = shared.TemplateVersionsOf(documentId, editedPeriods),
                        ChangedColumns = changedColumnsByPeriod.ToDictionary(p => p.Key, p => (IReadOnlySet<int>)p.Value),
                        ApproverSheets = approverSheetsByPeriod,
                        AdminClosedPeriods = adminClosedPeriods,
                        SeedColumns = seedColumnsByPeriod,
                        Claimed = (completionHook as IOwnRecalculationClaims)?.OwnRecalculationQueued(documentId),
                    },
                    ct)
                .ConfigureAwait(false);
        }

        // fx-missed-month-looks-current: only a job of an edit asks. Neither a recalculation that fails nor the jobs of formulas it starts ask
        // for it again, so a formula that fails for good makes no loop.
        if (editRecalculation is not null && ofEdit)
        {
            await editRecalculation.OnLostFormulasAsync(documentId, lostMonths, passedPeriods, ct).ConfigureAwait(false);
        }
    }

    /// <summary>How long a cancelled job may still tell the dependents about the months it has written: a service that stops waits for it.</summary>
    private static readonly TimeSpan CancelledAnnouncementLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// RS: насіння періоду, розкладене за «видами» — оригінал і кожна копія аркуша (екземпляр-представник + його насіння).
    /// </summary>
    /// <remarks>
    /// ⚠ Звичайний випадок (насіння одного екземпляра або копій у документі немає) — рівно один виклик, як і доти.
    /// Екземпляр без відомого Id (<c>0</c>) відноситься до оригіналу.
    /// </remarks>
    private static async Task<IReadOnlyList<(long InstanceId, DirtySet Dirty)>> DirtyByScopeAsync(
        PeriodWork item, long documentId, PeriodKey periodKey, RecalculationSharedLoad shared, CancellationToken ct)
    {
        if (item.DirtyByInstance.Count <= 1 && item.InstanceId != 0)
        {
            return [(item.InstanceId, item.Dirty)];
        }

        var instances = await shared.InstancesAsync(documentId, periodKey, ct).ConfigureAwait(false);

        if (item.DirtyByInstance.Count <= 1 || instances.All(i => i.SheetCopyId is null))
        {
            var only = item.InstanceId != 0
                ? item.InstanceId
                : instances.Select(i => i.TableInstanceId).FirstOrDefault();

            return only == 0 ? [] : [(only, item.Dirty)];
        }

        var copyOf = instances.ToDictionary(i => i.TableInstanceId, i => i.SheetCopyId);
        var scopes = new SortedDictionary<long, (long InstanceId, DirtySet Dirty)>();
        foreach (var (seedInstance, seeds) in item.DirtyByInstance)
        {
            var copyId = copyOf.GetValueOrDefault(seedInstance);
            if (!scopes.TryGetValue(copyId ?? 0, out var scope))
            {
                var representative = seedInstance != 0
                    ? seedInstance
                    : instances.Where(i => i.SheetCopyId is null).Select(i => i.TableInstanceId).FirstOrDefault();
                scopes[copyId ?? 0] = scope = (representative, new DirtySet());
            }

            foreach (var seed in seeds.Seeds)
            {
                scope.Dirty.Add(seed);
            }
        }

        return [.. scopes.Values.Where(s => s.InstanceId != 0)];
    }

    /// <summary>D-8: ставить у чергу періоди-читачі відкладеної задачі разом із уже знайденими джерелами.</summary>
    private async Task RequeueSourcesAsync(
        long documentId, IEnumerable<(int Slot, PeriodWork Item)> pending, bool ofEdit, CancellationToken ct)
    {
        if (fanOut is null || documentId == 0)
        {
            return;
        }

        foreach (var (slot, item) in pending.Where(p => p.Item.Sources.Count > 0))
        {
            await fanOut.EnqueueSourcesAsync(documentId, new PeriodKey(slot), item.Sources, item.Hops, ofEdit, ct, item.ReaderPasses)
                .ConfigureAwait(false);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "formula-recalc: не вдалося поставити в чергу читачів після збою проходу, документ {DocumentId}.")]
    private static partial void LogRequeueFailed(ILogger logger, Exception exception, long documentId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "formula-recalc: the marks and the reader months of a written month were not told, document {DocumentId}.")]
    private static partial void LogNotTold(ILogger logger, Exception exception, long documentId);

    /// <summary>Стеля проходів одного запуску: (ланки ланцюжка + 1) × періоди року + запас; страховка від циклу.</summary>
    internal const int MaxPasses = (CrossPeriodFanOut.MaxHops + 1) * 13;

    /// <summary>Робота над одним періодом у проході: насіння, джерела змін з інших періодів, глибина ланцюжка.</summary>
    private sealed class PeriodWork
    {
        private readonly HashSet<CrossPeriodSource> _known = [];

        public DirtySet Dirty { get; } = new();

        /// <summary>RS: те саме насіння за екземпляром комірки (<c>0</c> — екземпляр невідомий).</summary>
        public Dictionary<long, DirtySet> DirtyByInstance { get; } = [];

        public void AddDirty(long instanceId, CellAddress address)
        {
            if (!DirtyByInstance.TryGetValue(instanceId, out var set))
            {
                DirtyByInstance[instanceId] = set = new DirtySet();
            }

            set.Add(address);
        }

        public List<CrossPeriodSource> Sources { get; } = [];

        public HashSet<int> ApproverSheets { get; } = [];

        public long InstanceId { get; set; }

        public int Hops { get; set; }

        /// <summary>The passes of reader months that led here (<see cref="ReaderPassHistory"/>).</summary>
        public int[]? ReaderPasses { get; set; }

        public bool IsEmpty => Dirty.IsEmpty && Sources.Count == 0;

        public void AddSource(CrossPeriodSource source)
        {
            if (_known.Add(source))
            {
                Sources.Add(source);
            }
        }
    }

    /// <summary>Відмова «аркуш подається» (<c>ECR-DOC-4091</c>, ключ <c>sheetBeingSubmitted</c>) — минає сама.</summary>
    /// <remarks>
    /// ⚠ За кодом і ключем каталогу, не за текстом: той самий <c>ECR-DOC-4091</c> несе й
    /// «структуру змінено» (<c>structureChanged</c>) — це вже не черга, а інша версія шаблону.
    /// ⚠ <c>internal</c>: той самий вердикт читає <see cref="RecalculationJob"/> (Y1-02) — одна
    /// класифікація на обидві задачі, не копія.
    /// </remarks>
    internal static bool IsSheetBeingSubmitted(ConcurrencyConflictException ex)
        => ex.ErrorCode == Domain.Errors.ErrorCodes.SheetBusy
           && ex.Details?.GetValueOrDefault("messageKey") is SheetBeingSubmittedKey;

    /// <summary>Документ екземпляра таблиці; <c>0</c> — екземпляра немає.</summary>
    /// <remarks>
    /// ⚠ З ключем періоду: <c>doc.TableInstance</c> партиціонована за ним. Немає
    /// екземпляра — лок не береться, а <see cref="RecalculationService.RecalculateAsync"/>
    /// нижче відмовить власним повідомленням.
    /// </remarks>
    internal static FormulaRecalculationRequest Parse(object? payload)
    {
        if (payload is FormulaRecalculationRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload);

        return JsonSerializer.Deserialize<FormulaRecalculationRequest>(json, PayloadOptions)
               ?? throw new InvalidOperationException(
                   "Formula recalculation job cannot be parsed: unknown payload shape.");
    }
}

/// <summary>Завдання на каскадний перерахунок формул.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці, у якому сталася правка.</param>
/// <param name="PeriodKey">Період правки.</param>
/// <param name="DocumentId">
/// WW-03: документ — коли <paramref name="TableInstanceId"/> = 0 (задача періоду-читача, екземпляра немає).
/// </param>
/// <param name="Cells">Змінені комірки — насіння каскаду.</param>
/// <remarks>
/// ⚠ Змінені комірки передаються ЯВНО, а не виводяться із «щось змінилося».
/// Без них перерахунок був би повним на кожну правку, і сенс графа
/// залежностей зник би разом із його вартістю.
/// </remarks>
public sealed record FormulaRecalculationRequest(
    long TableInstanceId, int PeriodKey, IReadOnlyList<DirtyCell> Cells, long DocumentId = 0);

/// <summary>Змінена комірка в завданні перерахунку.</summary>
/// <param name="RowId">Рядок документа.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="TableDefId">
/// WW-03: заповнене лише в елементі «у ІНШОМУ періоді змінилась ця колонка таблиці» (<c>RowId = 0</c>).
/// </param>
/// <param name="SourcePeriod">WW-03: номер періоду-джерела в році для такого елемента.</param>
/// <param name="Hops">
/// WW-03: скільки задач-читачів уже пройшов ланцюжок; стеля (<see cref="CrossPeriodFanOut.MaxHops"/>)
/// не дає розбіжному міжперіодному циклу ставити задачі безкінечно.
/// </param>
/// <param name="ApproverSheetDefId">
/// ✎ D-442: аркуш, на якому цю комірку змінив погоджувач поточного кроку (<c>RecalculationSeed</c>); лише його,
/// поданий, прогін має право перерахувати. <c>null</c> — звичайна правка.
/// </param>
/// <param name="OwnerInput">
/// Q-17: у елементі «у іншому періоді змінилась колонка» (<c>TableDefId</c> заповнене) змінено ВВЕДЕНИЙ стовпець
/// таблиці з маршрутизацією власності: читачі — формули з залежністю-коміркою зі зсувом 0, а не лише міжперіодні.
/// </param>
/// <param name="PeriodKey">
/// L2: період, якого стосується елемент (адреса комірки чи період-ЧИТАЧ для «джерела зміни»). Задача формул одна на
/// документ, тож період несе кожен елемент; <c>null</c> — період тіла задачі (старий формат у черзі).
/// </param>
/// <param name="TableInstanceId">L2: екземпляр таблиці комірки-насіння; <c>null</c> — екземпляр тіла задачі.</param>
/// <param name="AdminClosed">
/// ✎ P-1201-LIMITS: елемент — не комірка, а позначка «цей закритий період правив адміністратор» (<c>ClosedPeriodEditSeeds</c>).
/// </param>
/// <param name="HumanEdit">
/// ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-1): елемент — позначка «у цей період закомітила правку ЛЮДИНА» (PATCH, імпорт,
/// видалення рядка — <c>ClosedPeriodEditSeeds</c>). Системний запис при ЧИТАННІ (матеріалізація рядків дозволів, SHEETNAME нового
/// рядка) насіння дає, а цієї позначки — ні: закритий місяць, який лише відкрили, автоперерахунку не отримує.
/// </param>
/// <param name="OfEdit">
/// fx-common-column-freshness: a source ("a column changed in another month") found by the job of an edit, not by a full recalculation. Only
/// such a job asks for the recalculation of months whose formulas were lost. The marks of the months do not depend on it.
/// </param>
/// <param name="ReaderPasses">
/// fx-year-needs-no-second-press: the passes of reader months that led to the recalculation this comes from (<see cref="ReaderPassHistory"/>).
/// </param>
public sealed record DirtyCell(
    long RowId, int ColumnDefId, int? TableDefId = null, int? SourcePeriod = null, int? Hops = null,
    int? ApproverSheetDefId = null, bool? OwnerInput = null, int? PeriodKey = null, long? TableInstanceId = null,
    bool? AdminClosed = null,
    bool? HumanEdit = null,
    bool? OfEdit = null,
    int[]? ReaderPasses = null);

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Перерахунок: інкрементний за dirty-set або повний за адміністративною
/// командою.
/// </summary>
/// <remarks>
/// **Бюджет повного річного перерахунку — ≤ 10 хвилин** (ПРД-13). Базова лінія
/// чинної системи — 20 хвилин, і формулювання «не гірше» тут не застосовується.
/// Паралельність за пакетами графа і пакетне читання входів живуть в
/// <c>CalculationOrchestrator</c>; тут — розбір завдання, життєвий цикл
/// прогону і завершення.
/// <para>
/// ⚠ Клас реалізує <see cref="IRecalculationJob"/>, а не лише
/// <c>IBackgroundJob</c>. Маркер існує саме щоб use-case міг назвати задачу,
/// не знаючи її реалізації; без нього <c>EnqueueAsync&lt;IRecalculationJob&gt;</c>
/// не мав би що запустити — черга приймала б завдання, і не робилося б нічого.
/// </para>
/// <para>
/// ⛔ Прогін складається з ДВОХ конвеєрів, і порядок між ними гарантує КОД, а
/// не порядок викликів клієнта: спершу формули шаблону (<c>doc.CellValue</c>),
/// потім методології (<c>calc.CalculationResult</c>). Причина — у тому, звідки
/// методологія бере входи: <c>CalculationInputBuilder</c> читає
/// <c>ICellStore.ReadSliceAsync</c>, тобто рівно ту таблицю, у яку пишуть
/// формули шаблону. Порахувати методології першими означало б узяти входи
/// ДО того, як вони стали правильними, — і видати новий прогін із новою
/// контрольною сумою від застарілих чисел. Неправильне число без жодної
/// ознаки неправильності (директива №10 `W10.1`).
/// </para>
/// <para>
/// ⛔ P4 ФВ-9.8 (D-206, CAL-01): перерахунок ПРОЄКТУ (<c>DocumentId &lt;= 0</c> —
/// нічний розклад, <c>RunCalculationHandler</c>) більше НЕ рахує сам, а лише
/// розкладає роботу на ДОКУМЕНТНІ задачі — по одній на документ, через
/// <see cref="IBackgroundJobScheduler.EnqueueCoalescedAsync{TJob}"/>. Доти
/// документи йшли послідовно в одній задачі, і річний перерахунок 300 документів
/// не вкладався в 10 хвилин ПРД-13 за жодної кількості воркерів. Документна задача
/// рахує лише свій документ (усі періоди скоупу по порядку) і створює прогін
/// «документ × період», тож паралельні документи не витісняють актуальність один
/// одного (<c>UX_CalculationRun_Current</c> уже містить <c>DocumentId</c>).
/// Без планувальника (<paramref name="jobs"/> <c>null</c> — тести, утиліти) —
/// колишній послідовний шлях у цій самій задачі.
/// </para>
/// </remarks>
public sealed partial class RecalculationJob(
    EcrDbContext db,
    ICalculationRunner orchestrator,
    RunCalculationHandler runs,
    RecalculationService formulas,
    Domain.Abstractions.IClock clock,
    IBackgroundJobScheduler? jobs = null,
    RecalculationBudgetMonitor? budget = null,
    ILogger<RecalculationJob>? logger = null,
    ISheetEditGate? sheetGate = null,
    CrossPeriodFanOut? fanOut = null,
    IRecalcCommandTimeout? commandTimeout = null,
    IAuditWriter? audit = null,
    IRecalculationCompletionHook? completionHook = null,
    IMonthColumnRouter? monthRouter = null,
    IJobLeaseContext? lease = null,
    IJobQueue? queue = null,
    IDependencyGraphProvider? dependencyGraph = null,
    // ✎ P-1204-ISSUES-ONE-SOURCE (C2): тиха повторна перевірка перерахованих місяців; без неї (тести) — як доти.
    IRecalculationRevalidation? revalidation = null,
    // ✎ project-window (етап 2): системне типове зміщення вікна й резолвер; без них (тести) — 45 і вбудований.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    // PR4: process cache of template-version metadata (key = version + revision); without it (tests) — read per execution.
    Application.Ports.IMetadataCache? metadataCache = null,
    // ms-bindings-month-metadata: naming of month columns that the template does not link.
    Domain.Services.MonthColumnCodes? monthCodes = null,
    // fx-missed-month-looks-current: the months that read a changed number; without it they are not marked.
    ReaderMonthMarks? readerMonths = null,
    // G10: what is left to do after a switch, for a process that ends there; without them it is lost with the process, as before.
    IRecalcOutbox? outbox = null,
    SourceBindingGateCache? gateCache = null) : IRecalculationJob
{
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "RecalculationJob: перерахунок обірвано винятком; кореляція {CorrelationId}.")]
    private static partial void LogRecalculationFailed(ILogger logger, string correlationId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: документ {DocumentId}: зупинка бази (SqlException {SqlErrorNumber}: -2 таймаут команди, "
                  + "1205 жертва дедлока); перерахунок відкладено на {Delay}. Кожне відкладення — один рядок; стеля — JobDeferral.MaxDeferral.")]
    private static partial void LogSqlStallDeferred(ILogger logger, long documentId, int sqlErrorNumber, TimeSpan delay);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: документ {DocumentId}: не вдалося позначити {Runs} прогон(ів) Failed (зупинка бази); "
                  + "початковий виняток збережено.")]
    private static partial void LogMarkFailedFailed(ILogger logger, long documentId, int runs, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: document {DocumentId}: the state of its sources could not be read after {ElapsedMs} ms, so it is recorded as "
                  + "unknown and the document is marked. {Reason}")]
    private static partial void LogSourceStatesUnknown(ILogger logger, long documentId, long elapsedMs, string reason);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "RecalculationJob: документ {DocumentId}: пропущено затверджені аркуші (пар аркуш×період: {Count}).")]
    private static partial void LogSkippedSheets(ILogger logger, long documentId, int count);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: документ {DocumentId}: через спільну методологію перераховано прив'язок поза областю/пропущених аркушів: {Count}.")]
    private static partial void LogRecomputedOutsideScope(ILogger logger, long documentId, int count);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "RecalculationJob: перерахунок проєкту {ProjectId}: проєкт архівований або архівується — документ {DocumentId} "
                  + "пропущено (B69/B81: архівні дані не перераховуються).")]
    private static partial void LogArchivedProjectSkipped(ILogger logger, int projectId, long documentId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: задачу скасовано, а {Runs} незавершений(і) прогін(и) закрити не вдалося; їх закриє AbandonedWorkSweeper.")]
    private static partial void LogCloseCancelledFailed(ILogger logger, int runs, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: задачу перервано, а позначки «перераховано після подання» ({Sheets} аркуш(ів), документ {DocumentId}) записати не вдалося.")]
    private static partial void LogFlushMarksFailed(ILogger logger, long documentId, int sheets, Exception exception);

    /// <summary>Ключ каталогу причини: прогін закрито, бо задачу скасовано (L1b / D4).</summary>
    public const string CancelledRunKey = "jobs.calculationRunCancelled";

    /// <summary>Причина <c>calc.CalculationRun.ErrorMessage</c> прогону скасованої задачі — конверт мовою читача.</summary>
    public static readonly string CancelledRunReason =
        JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(CancelledRunKey));

    /// <summary>
    /// ✎ L1b / D4: прогони, які задача створила й не завершила, — <c>Failed</c> з причиною «скасовано» одразу на скасуванні.
    /// </summary>
    /// <remarks>
    /// ⛔ Без токена задачі (він уже скасований) і лише ті, що ДОСІ <c>Running</c> у БАЗІ (стан у пам'яті міг лишитися від
    /// відкоченого перемикання, тож умова — лише в UPDATE): завершений прогін періоду вже
    /// актуальний (чи замінений) і чіпати його не можна; прогін, який паралельно закрив прибиральник, — теж. Збій тут лише в
    /// журнал: скасування не підміняється новим винятком, а завислі прогони закриє <c>AbandonedWorkSweeper</c>, як доти.
    /// </remarks>
    private async Task CloseCancelledRunsAsync(IEnumerable<Domain.Entities.Calculations.CalculationRun?> runsOfJob)
    {
        var ids = runsOfJob
            .OfType<Domain.Entities.Calculations.CalculationRun>()
            .Where(run => run.Id > 0)
            .Select(run => run.Id)
            .ToList();
        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            db.ChangeTracker.Clear();
            var utcNow = clock.UtcNow;
            await db.CalculationRuns
                .Where(r => ids.Contains(r.Id) && r.Status == "Running")
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(r => r.Status, "Failed")
                        .SetProperty(r => r.FinishedAt, utcNow)
                        .SetProperty(r => r.ErrorMessage, CancelledRunReason),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Закриття — другорядне: скасування не підміняється збоєм бази.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCloseCancelledFailed(logger ?? NullLogger<RecalculationJob>.Instance, ids.Count, ex);
        }
    }

    /// <summary>Стеля прив'язок на прогін: методологій у системі — десятки.</summary>
    private const int MaxBindings = 5_000;

    /// <summary>Скільки шкали прогресу віддано формулам шаблону.</summary>
    /// <remarks>
    /// ⚠ Оркестратор методологій рахує власні відсотки від нуля
    /// (<c>CalculationOrchestrator</c>). Без масштабування шкала стрибала б
    /// назад — 40 %, потім знову 5 %, — і «скільки лишилося» перестало б
    /// щось означати саме тоді, коли прогін довгий і на нього дивляться.
    /// </remarks>
    private const int FormulaPhaseShare = 40;

    /// <summary>Скільки разів повторити транзакцію перемикання, коли аркуш саме подається (Y1-02).</summary>
    private const int CompletionBusyAttempts = 6;

    /// <summary>Пауза між повторами транзакції перемикання (Y1-02).</summary>
    /// <remarks>⚠ <c>init</c> — лише заради тестів: секунди очікування там не потрібні.</remarks>
    internal TimeSpan CompletionBusyDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>✎ D-568 (огляд b9, п. 3): стеля версій/імпортів у <c>ScriptFieldReadsAsync</c>.</summary>
    /// <remarks>⚠ <c>init</c> — лише заради тестів (стеля 5 000 у тесті недосяжна).</remarks>
    internal int ReadFieldsCap { get; init; } = DefaultReadFieldsCap;

    /// <summary>Ceiling of versions or imports read for the fields of scripts.</summary>
    internal const int DefaultReadFieldsCap = MaxBindings;

    /// <summary>Налаштування розбору завдання; спільні на всі виклики.</summary>
    /// <remarks>
    /// Один екземпляр на клас, а не на виклик: <c>JsonSerializerOptions</c>
    /// кешує метадані типів усередині, і новий об'єкт щоразу означає повторний
    /// розбір рефлексією на кожне завдання черги.
    /// </remarks>
    private static readonly JsonSerializerOptions PayloadOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>Ключ каталогу: задачу завершено без прогону, бо документ видалено (C-02a).</summary>
    public const string DocumentDeletedKey = "jobs.recalcDocumentDeleted";

    /// <summary>Catalog key: nothing was recalculated, the month was approved after the override was confirmed.</summary>
    public const string ApprovedLaterKey = "jobs.recalcApprovedLater";

    /// <summary>Whether a sheet of the document's month was approved after «approved too» was confirmed: nobody confirmed it.</summary>
    /// <remarks>One command, by the key of the document's month. A job queued before the moment was kept is not limited.</remarks>
    private async Task<bool> ApprovedAfterConfirmationAsync(RecalculationRequest request, CancellationToken ct)
        => request is { IncludeApproved: true, OverrideConfirmedAt: { } confirmedAt, PeriodKey: { } period }
           && await db.ApprovalStates.AsNoTracking()
               .AnyAsync(
                   s => s.DocumentId == request.DocumentId && s.PeriodKey == period
                        && s.Status == Domain.Enums.DocumentStatus.Approved && s.ApprovedAt > confirmedAt,
                   ct)
               .ConfigureAwait(false);

    /// <summary>The same right before the write, with the sheets held: approved while the job calculated - the retry leaves it out.</summary>
    /// <exception cref="ConcurrencyConflictException"><c>ECR-CALC-0409</c> <c>recalcStateChanged</c>.</exception>
    private async Task RefuseIfApprovedLaterAsync(RecalculationRequest request, int period, CancellationToken ct)
    {
        if (await ApprovedAfterConfirmationAsync(request, ct).ConfigureAwait(false))
        {
            throw StateChanged(request.DocumentId, period, sheetDefId: null);
        }
    }

    private async Task ReportDocumentDeletedAsync(long documentId, IJobProgress progress, CancellationToken ct)
    {
        if (logger is not null)
        {
            LogDocumentDeleted(logger, documentId);
        }

        await progress.ReportAsync(
                100,
                JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(DocumentDeletedKey)),
                ct)
            .ConfigureAwait(false);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "RecalculationJob: документ {DocumentId} видалено до виконання задачі — перерахунок пропущено.")]
    private static partial void LogDocumentDeleted(ILogger logger, long documentId);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ integ-recalc-whole-doc-onejob (PR5, D-561 budget step): a chain step that ends inside the step budget
    /// (<see cref="StepBudgetMs"/>) continues with the next step in the SAME execution — one claim, one job cache (shared
    /// reads once per press, not once per month) and no queue transition — as long as the queue sees nothing waiting for the
    /// document (<see cref="IJobQueue.TryContinueInPlaceAsync"/>). Over budget, or something waits: the queue continuation
    /// as before. <see cref="StepBudgetMs"/> = 0 — one month per step, as before.
    /// </remarks>
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        _claimBoundary = default;
        if (queue is not { SupportsContinuation: true } || lease?.Current is null)
        {
            await ExecuteInProcessChainAsync(payload, progress, ct).ConfigureAwait(false);
            return;
        }

        if (StepBudgetMs <= 0 || lease?.Current is not { } claim)
        {
            await ExecuteStepAsync(payload, progress, null, ct).ConfigureAwait(false);
            return;
        }

        var first = Parse(payload);
        await ReadWaitingPartsAsync(first, ct).ConfigureAwait(false);
        using var shared = CalculationJobCache.Begin(first.DocumentId > 0 ? first.DocumentId : null);

        // C05: the months of the claim share what people entered in the year, as in the chain without the queue. The document lock is free
        // between the months, so the store may hold an older number than the database. No later month is calculated from it: every write of
        // an entered cell queues its formulas (IFormulaRecalculationJob), with the automatic recalculation off too, and a waiting formula job
        // ends the claim after this month (TryContinueInPlaceAsync, 'edit'). What is parked instead makes the store forget (ParkAsync).
        using var ownerYear = first is { DocumentId: > 0, PeriodKey: null } ? formulas.BeginMultiPeriodOwnerSession() : null;
        var versions = await PublishedVersionsAsync(ct).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                await ExecuteStepAsync(payload, progress, shared, ct).ConfigureAwait(false);
                return;
            }
            catch (JobContinuedException next)
            {
                if (next.Delay > TimeSpan.Zero)
                {
                    throw;
                }

                // F429: the claim reads the versions of methodologies once. A publication marks the months with numbers or with a run that goes on;
                // a later month of this claim has neither, and with the version read before it would look up to date. The next claim reads anew.
                if (await PublishedVersionsAsync(ct).ConfigureAwait(false) != versions)
                {
                    throw;
                }

                var held = Stopwatch.GetElapsedTime(started);
                var decision = await queue
                    .TryContinueInPlaceAsync(claim, next.PayloadJson, next.SettleThrough, YieldRule(held), ct)
                    .ConfigureAwait(false);
                if (!decision.Continues)
                {
                    LogYield(claim.JobId, first.DocumentId, next.SettleThrough, held, decision);
                    throw;
                }

                payload = next.PayloadJson;
                InPlaceSteps++;
            }
        }
    }

    /// <summary>Tag of the one small question a claim asks after every month: was a methodology published meanwhile.</summary>
    internal const string PublishedVersionsTag = "published-versions-between-months";

    /// <summary>What a publication of any methodology changes: how many versions are published and when the last one was.</summary>
    private async Task<(int Count, DateTime? Last)> PublishedVersionsAsync(CancellationToken ct)
    {
        var published = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Status != TemplateVersionStatus.Draft)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Last = g.Max(v => v.PublishedAt) })
            .TagWith(PublishedVersionsTag)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return (published?.Count ?? 0, published?.Last);
    }

    /// <summary>
    /// integ-recalc-queue: for whom the chain gives up its slot at the end of a month. A person's work - at once
    /// (<see cref="YieldToQueuedAfterMs"/>); a system job - once it has waited <see cref="YieldToSystemAfterMs"/>, a system chain
    /// between its steps - <see cref="YieldToStartedAfterMs"/>. The chain then goes to the end of the line.
    /// </summary>
    /// <param name="held">How long this execution has been running.</param>
    internal QueueYieldRule YieldRule(TimeSpan held)
        => new(
            TimeSpan.FromMilliseconds(YieldToQueuedAfterMs),
            TimeSpan.FromMilliseconds(YieldToSystemAfterMs),
            TimeSpan.FromMilliseconds(YieldToStartedAfterMs),
            BudgetSpent: held.TotalMilliseconds >= StepBudgetMs);

    /// <summary>
    /// Record of a claim's end inside a chain (Debug; one line per claim, so its volume is bounded by the claims). Together with
    /// the worker's line of job phases it explains every re-claim gap.
    /// </summary>
    private void LogYield(string jobId, long documentId, int period, TimeSpan held, InPlaceDecision decision)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        LogChainYield(
            logger, jobId, documentId, period, decision.Reason ?? "lease", decision.WaiterJobId ?? "-", decision.WaitedMs ?? 0,
            InPlaceSteps + 1, (long)held.TotalMilliseconds);
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "RecalculationJob {JobId}: document {DocumentId} ends its claim after {Period}: {Reason}; waiting job "
                  + "{WaiterJobId} for {WaitedMs} ms; {Steps} month(s) in {HeldMs} ms.")]
    private static partial void LogChainYield(
        ILogger logger, string jobId, long documentId, int period, string reason, string waiterJobId, long waitedMs, int steps,
        long heldMs);

    /// <summary>Steps this instance ran in place (<see cref="ExecuteAsync"/>, PR5) — for tests and the progress log.</summary>
    internal int InPlaceSteps { get; private set; }

    /// <summary>The boundary this claim took (its value may be unknown); not taken yet, or dropped by a parked job.</summary>
    private (bool Taken, long? Value) _claimBoundary;

    /// <summary>
    /// perf-journal-boundary: the boundary of the inputs, taken once a claim. It costs a shared lock on the whole cell journal: it waits
    /// for every open writer, and every new writer of any document waits behind it (an edit beside an open import: up to half a second).
    /// Taken before the first month reads anything, it is true for the later months too. An edit written meanwhile isn't claimed as seen:
    /// it brings its own recalculation or, with that off, leaves a mark that the next press removes. Unknown is shared as well: asking
    /// again would make people wait again behind the same import.
    /// </summary>
    /// <remarks>
    /// ⛔ No renewal by age: a boundary later than what the claim has cached of other documents would say an edit was seen that was not.
    /// It is taken anew only together with those data, after a parked job (<see cref="ParkAsync"/>).
    /// </remarks>
    private async Task<long?> ClaimBoundaryAsync(CancellationToken ct)
    {
        if (!_claimBoundary.Taken)
        {
            _claimBoundary = (true, await CellChangeWatermarks.CommittedAsync(db, ct, logger: logger).ConfigureAwait(false));
        }

        return _claimBoundary.Value;
    }

    /// <summary>
    /// integ-recalc-atomic-visibility step 4 (human decision 21.12: a year switches month by month): without the database
    /// queue (Quartz, no queue) a document run over several months is the same chain as in the database queue, run in this
    /// execution - each month computes its formulas and methodologies and switches before the next month starts, so later
    /// months read the switched earlier ones and a failure in month k leaves months before k new and k onwards previous.
    /// </summary>
    /// <param name="payload">Job payload.</param>
    /// <param name="progress">Progress.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task ExecuteInProcessChainAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        var first = Parse(payload);
        if (first.DocumentId <= 0 || first.PeriodKey is not null)
        {
            await ExecuteStepAsync(payload, progress, null, ct).ConfigureAwait(false);
            return;
        }

        // The plan stays the one this mode had: the whole open year (a cascade - its months). "Only changed months" needs
        // the database queue, where a claim yields to the document's formula job; here a cascade of a nearby edit could be
        // missed by the decision (YearPressSkipsUnchangedMonthsTests).
        payload = first with { SkipUnchanged = false };

        // ⛔ Review MED-1: a deferral or retry of this job re-runs it with the payload it was queued with - the whole year
        // from January again, although the months before the failed one are switched. The chain keeps its cursor (the next
        // month's payload) per job, and a re-run of the same job with the same queued payload resumes from it.
        var jobId = (progress as IJobIdentity)?.JobId;
        var queued = JsonSerializer.Serialize(first, PayloadOptions);
        if (jobId is not null && ChainCursors.TryGetValue(jobId, out var cursor) && cursor.Queued == queued)
        {
            payload = cursor.Next;
        }

        await ReadWaitingPartsAsync(first, ct).ConfigureAwait(false);
        using var shared = CalculationJobCache.Begin(first.DocumentId);

        // ⛔ Review MED-1(b) (coordinator handoff 21.12: Quartz year x2 against main, SQL CPU x2): what main's year job did
        // once is done once for the whole chain (InProcessChainScope) - the document lock (held across the steps, as main
        // held it for the year), the existence checks, the registry wait and the chain's start, the owner-year prefetch;
        // the steps reuse the year-level reads of the first one. Superseded runs are purged after the lock, once.
        using var recalcQueries = Persistence.RecalcQueryScope.Enter();
        if (!await DocumentExistsAsync(first.DocumentId, ct).ConfigureAwait(false))
        {
            await ReportDocumentDeletedAsync(first.DocumentId, progress, ct).ConfigureAwait(false);
            ForgetCursor(jobId);
            return;
        }

        commandTimeout?.Apply();
        commandTimeout?.HoldConnection();
        var supersededRuns = new List<SupersededRun>();
        await using var purgeAfterLock = new PurgeAfterDocumentLock(runs, lease, supersededRuns, logger, ct);
        await using var documentLock = await AcquireDocumentLockAsync(first.DocumentId, null, ct).ConfigureAwait(false);
        if (!await DocumentExistsAsync(first.DocumentId, ct).ConfigureAwait(false))
        {
            await ReportDocumentDeletedAsync(first.DocumentId, progress, ct).ConfigureAwait(false);
            ForgetCursor(jobId);
            return;
        }

        await EnsureNotArchivedAsync(first, ct).ConfigureAwait(false);
        var chainStartedAt = await AwaitRegistryWritersAsync(ct).ConfigureAwait(false);
        using var ownerYear = formulas.BeginMultiPeriodOwnerSession();
        _inProcess = new InProcessChainScope(chainStartedAt, supersededRuns);
        try
        {
            await RunInProcessStepsAsync(payload, progress, shared, jobId, queued, ct).ConfigureAwait(false);
        }
        finally
        {
            _inProcess = null;
        }
    }

    /// <summary>The steps of an in-process chain, one month each, until the last (or a failure).</summary>
    private async Task RunInProcessStepsAsync(
        object payload, IJobProgress progress, CalculationJobCache.Scope shared, string? jobId, string queued,
        CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await ExecuteStepAsync(payload, progress, shared, ct, inProcessChain: true).ConfigureAwait(false);
                ForgetCursor(jobId);
                return;
            }
            catch (JobContinuedException next)
            {
                payload = next.PayloadJson;
                InPlaceSteps++;
                if (jobId is not null)
                {
                    RememberCursor(jobId, queued, next.PayloadJson);
                }
            }
            catch (OperationCanceledException)
            {
                // A cancelled job is not re-run (the adapter closes it); a new job of the same year starts from its plan.
                ForgetCursor(jobId);
                throw;
            }
        }
    }

    /// <summary>
    /// Whether, in a month of the request, a sheet other than <paramref name="sheetDefId"/> was marked as out of date (an entry without a
    /// row, see <see cref="UnlockedMonthRecalculation"/>) after the last run that calculated the whole document. A run that a newer one
    /// replaced served the mark too, therefore not only the current one. ⛔ The moment of the full calculation is compared, not only asked for:
    /// a run of one sheet or a reader pass knows it too, from the run before it (<see cref="Persistence.PartialRunInheritance"/>). In a month with an
    /// approved sheet no run is full: there the moment of the open sheets counts: an approved sheet cannot be calculated, and when it is returned it is marked
    /// anew or its document is calculated. Otherwise one mark would make every later run one of the document.
    /// A changed registry is marked once for the month, at the first table that reads it (<see cref="RegistryMonthMarks"/>): that is no mark of one
    /// sheet, and it counts for this sheet too. So does the new name of this very sheet: what reads the name on other sheets has no mark of its own.
    /// A month the year is done with (<see cref="RecalculationRequest.ChainDone"/>) is not calculated again and doesn't count: its own step marks the sheets
    /// that read it.
    /// </summary>
    /// <remarks>
    /// ⛔ The mark of a changed registry is written by a job, but its moment is that of the change: a run of one sheet that began in between would end it, or
    /// end before the job looks for months without a run, and the other sheets would count as current with old numbers. So the waiting intent of that job
    /// counts as the mark, for a registry that a formula of the document reads in a month without a current run. One statement sees the intent or the mark:
    /// the intent is closed after the marks are written.
    /// The indexes of the intents are named, as in <see cref="SourceCascadePendingGate"/>: the seek finds the waiting ones, and the narrow index the ones a
    /// dispatcher has taken, which are few.
    /// </remarks>
    internal static async Task<bool> OtherSheetIsMarkedAsync(
        EcrDbContext db, int projectId, RecalculationRequest request, int sheetDefId, CancellationToken ct)
    {
        var (first, last) = request switch
        {
            { PeriodKey: { } period } => (period, period),
            { Year: { } year } => ((year * 100) + 1, (year * 100) + 12),
            _ => (0, int.MaxValue),
        };
        // One list with the writer (OutOfDateMarks): an origin that is written is read here.
        var origins = string.Join(", ", OutOfDateMarks.Origins.Select((_, i) => "{" + (5 + i).ToString(CultureInfo.InvariantCulture) + "}"));
        var done = "{" + (5 + OutOfDateMarks.Origins.Count).ToString(CultureInfo.InvariantCulture) + "}";
        object[] arguments =
        [
            request.DocumentId, first, last, sheetDefId, projectId, .. OutOfDateMarks.Origins,
            JsonSerializer.Serialize(request.ChainDone ?? []),
        ];
        return (await db.Database
            .SqlQuery<int>(FormattableStringFactory.Create($$"""
                SELECT COUNT(*) AS Value
                  FROM (SELECT rc.PeriodKey, MAX(rc.ChangedAt) AS MarkedAt
                          FROM aud.RowChange AS rc
                          JOIN cfg.TableDef AS t ON t.Id = rc.TableDefId
                         WHERE rc.DocumentId = {0} AND rc.PeriodKey BETWEEN {1} AND {2} AND rc.TableRowId = 0 AND rc.[Action] = 3
                           AND rc.PeriodKey NOT IN (SELECT CAST(d.[value] AS int) FROM OPENJSON({{done}}) AS d)
                           AND rc.Origin IN ({{origins}})
                           AND (t.SheetDefId <> {3} OR rc.Origin IN (N'{{CellChangeOrigins.RegistryChanged}}', N'{{CellChangeOrigins.SheetNameChanged}}'))
                         GROUP BY rc.PeriodKey) AS m
                 WHERE NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                                    WHERE r.ProjectId = {4} AND r.PeriodKey = m.PeriodKey AND (r.DocumentId = {0} OR r.DocumentId IS NULL)
                                      AND r.StartedAt > m.MarkedAt AND r.Status IN (N'Current', N'Superseded', N'Succeeded')
                                      AND {{Persistence.FullCalculation.OpenSheetsSince("r")}} > m.MarkedAt)
                 UNION ALL
                SELECT COUNT(*)
                  FROM (SELECT w.DedupKey AS DedupKey
                          FROM itg.RecalcOutbox AS w WITH (FORCESEEK (UX_RecalcOutbox_Dedup (Kind)))
                         WHERE w.Kind = '{{RecalcIntents.RegistryMonthMark}}' AND w.DispatchedAt IS NULL AND w.ClaimedUntil IS NULL
                        UNION ALL
                        SELECT t.DedupKey
                          FROM itg.RecalcOutbox AS t WITH (INDEX (IX_RecalcOutbox_Pending))
                         WHERE t.Kind = '{{RecalcIntents.RegistryMonthMark}}' AND t.DispatchedAt IS NULL AND t.ClaimedUntil IS NOT NULL) AS o
                 WHERE EXISTS (SELECT 1
                                 FROM doc.Period AS p
                                 JOIN doc.TableInstance AS ti ON ti.PeriodKey = p.PeriodKey AND ti.DocumentId = {0}
                                 JOIN cfg.FormulaDef AS f ON f.TableDefId = ti.TableDefId AND f.IsDeleted = 0
                                 JOIN cfg.RegistryUse AS u ON u.SourceKind = 0 AND u.SourceId = f.Id
                                WHERE p.ProjectId = {4} AND p.PeriodKey BETWEEN {1} AND {2}
                                  AND p.PeriodKey NOT IN (SELECT CAST(d.[value] AS int) FROM OPENJSON({{done}}) AS d)
                                  AND u.RegistryDefId = TRY_CAST(SUBSTRING(o.DedupKey, 9, 20) AS int)
                                  AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                                                   WHERE r.ProjectId = {4} AND r.PeriodKey = p.PeriodKey AND (r.DocumentId = {0} OR r.DocumentId IS NULL)
                                                     AND r.Status = N'Current'))
                """,
                arguments))
            .ToListAsync(ct)
            .ConfigureAwait(false)).Exists(marked => marked > 0);
    }

    /// <summary>A timer may ring this much too early, and the start is cut down to the millisecond.</summary>
    private static readonly TimeSpan StepOfTheClock = TimeSpan.FromMilliseconds(17);

    /// <summary>Review MED-1: the in-process chain's cursor per job (queued payload, next month's payload, when).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Queued, string Next, DateTime At)>
        ChainCursors = new(StringComparer.Ordinal);

    /// <summary>How long a cursor of a job that is never re-run (failed for good) is kept.</summary>
    private static readonly TimeSpan ChainCursorLifetime = TimeSpan.FromDays(1);

    private void RememberCursor(string jobId, string queued, string next)
    {
        var now = clock.UtcNow;
        foreach (var (key, value) in ChainCursors)
        {
            if (now - value.At > ChainCursorLifetime)
            {
                ChainCursors.TryRemove(key, out _);
            }
        }

        ChainCursors[jobId] = (queued, next, now);
    }

    private static void ForgetCursor(string? jobId)
    {
        if (jobId is not null)
        {
            ChainCursors.TryRemove(jobId, out _);
        }
    }

    /// <summary>One step (or the whole job outside a chain); <paramref name="shared"/> — the job cache of the press (PR5).</summary>
    private async Task ExecuteStepAsync(
        object? payload, IJobProgress progress, CalculationJobCache.Scope? shared, CancellationToken ct,
        bool inProcessChain = false)
    {

        // PR4 (W1): the reads of this execution get the recalculation MAXDOP hint (RecalcQueryHintInterceptor).
        using var recalcQueries = Persistence.RecalcQueryScope.Enter();

        var request = Parse(payload);

        // Review MED-1(b): a step of an in-process chain - the year-level state the chain took once (InProcessChainScope).
        var chainScope = inProcessChain ? _inProcess : null;

        // ⛔ `ProjectId` визначається з ДОКУМЕНТА, коли payload його не несе, а
        // не приймається як 0. `RecalculateDocumentHandler` кладе в чергу
        // `new { DocumentId, PeriodKey }` — без `ProjectId` узагалі; при
        // розборі в non-nullable `int` це мовчки стає `0`. `CalculationRun`
        // із `ProjectId = 0` не проходить `FK_CalculationRun_Project`, і
        // `SaveChangesAsync` нижче кидав `SqlException 547` — виміряно живим
        // прогоном (директива №09 §1.3).
        var projectId = request.ProjectId > 0
            ? request.ProjectId
            : await db.Documents
                .AsNoTracking()
                .Where(d => d.Id == request.DocumentId)
                .Select(d => d.ProjectId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

        // ✎ C-02a (P-1206-FULL-UI-PASS): документ видалено, поки задача чекала в черзі, — рахувати нічого. Без цього
        // `projectId` лишався 0 (або проєкт з payload), `INSERT calc.CalculationRun` падав на FK_CR_Project і задача
        // закінчувалась ECR-SYS-0500. Тепер — штатне завершення «документ видалено», без прогону.
        if (request.DocumentId > 0 && chainScope is null
            && !await DocumentExistsAsync(request.DocumentId, ct).ConfigureAwait(false))
        {
            await ReportDocumentDeletedAsync(request.DocumentId, progress, ct).ConfigureAwait(false);
            return;
        }

        // ✎ D-577 (огляд H2 (b)): автоперерахунок після правки (`SkipIfFresh`) нічого не рахує, якщо актуальний прогін документа
        // за період уже новіший за останню зміну входів — людина встигла натиснути «Перерахувати» або його покрив інший прогін.
        // Без актуального прогону (ще не рахувалось) — рахує.
        if (request.SkipIfFresh && request.PeriodKey is { } freshPeriod
            && await FreshAsync(projectId, request.DocumentId, freshPeriod, ct).ConfigureAwait(false))
        {
            await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
            return;
        }

        if (await ApprovedAfterConfirmationAsync(request, ct).ConfigureAwait(false))
        {
            // Confirmed for the months approved then: this one was approved later, so the run goes on without the override.
            request = request with { IncludeApproved = false };
            if (await FanOutSkipAsync(request, ct).ConfigureAwait(false) == RecalculationWriteDenial.SheetsSubmitted)
            {
                await progress
                    .ReportKeyAsync(
                        100, ApprovedLaterKey,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["period"] = request.PeriodKey!.Value.ToString(CultureInfo.InvariantCulture),
                        },
                        ct)
                    .ConfigureAwait(false);
                return;
            }
        }

        // ✎ PSS-15 (D-562): роки нічного розкладу визначаються в момент виконання (тригер ставиться на старті і живе через
        // Новий рік) і в дочірні задачі йдуть уже числом. Розклад проєкту (є планувальник) вибирає їх сам — поточний і
        // попередній у пільговому строку (NightlyYears); тут — лише шлях без розкладу: поточний рік.
        if (request.Nightly && request.PeriodKey is null && request.Year is null
            && !(request.DocumentId <= 0 && jobs is not null))
        {
            request = request with { Year = await NightlyYearOfProjectAsync(projectId, ct).ConfigureAwait(false) };
        }

        // ⛔ P4 ФВ-9.8: проєкт — лише розклад на документні задачі, без прогону тут.
        if (request.DocumentId <= 0 && jobs is not null)
        {
            if (request.Nightly)
            {
                // ✎ PSS-15: нічний розклад ставить лише документи, які треба рахувати (D-562).
                await NightlyFanOutAsync(jobs, request with { ProjectId = projectId }, progress, ct).ConfigureAwait(false);
                return;
            }

            await FanOutAsync(jobs, request with { ProjectId = projectId }, progress, ct).ConfigureAwait(false);
            return;
        }

        // ⛔ Серіалізація ЗА ДОКУМЕНТОМ (P4, борг перед I2). Річна задача
        // (`doc{id}-year`) і поперіодна (`doc{id}-p{period}`) мають різні ключі
        // цілі, тож черга пускала їх одночасно. Річна перемикає актуальність УСІХ
        // своїх прогонів у кінці: коли поперіодна (новіший прогін) завершувалась
        // раніше, річна падала на `UX_CalculationRun_Current` — порушення
        // обмеження не ретраїться, і `Failed` ставали прогони всіх її періодів
        // (`RecalculationJobDocumentSerializationTests`). Лок сесійний, на окремому
        // з'єднанні: задача живе кількома транзакціями, і транзакційний лок не
        // накрив би її цілком; черга й пул лишаються як є.
        // Таймаут команд контексту ЗАДАЧІ (запис прогону, завершення/перемикання) піднімається до стелі
        // перерахунку; гілки оркестратора піднімають свої контексти самі (`IRecalcCommandTimeout`).
        commandTimeout?.Apply();

        // ✎ CALC-ENGINE-PERF (крок 7): одне з'єднання на всю область задачі.
        commandTimeout?.HoldConnection();

        // integ-recalc-self-heal: before the first read of an input; a claim that shares its cache read them before that cache.
        if (shared is null)
        {
            await ReadWaitingPartsAsync(request, ct).ConfigureAwait(false);
        }

        // ✎ PSS-04 (D-561, рішення людини 20.11): перерахунок документа за кілька періодів у черзі в базі — ЛАНЦЮЖОК кроків
        // по одному періоду: крок рахує формули й методології свого періоду, робить його актуальним (CompleteAsync),
        // звільняє лок документа й місце виконавця і продовжується наступним кроком (JobContinuedException → той самий
        // рядок черги з новим payload). Межа тривалості — на крок; між кроками йдуть інші задачі документа (правка комірки).
        // Порядок періодів — за зростанням, як і доти ([Period:-1]).
        // Without the database queue (Quartz, no queue) the same chain runs in process (ExecuteInProcessChainAsync).
        var claim = lease?.Current;
        var chain = request.DocumentId > 0 && request.PeriodKey is null
                    && ((claim is not null && queue is { SupportsContinuation: true }) || inProcessChain);

        // ✎ L1b / D5 (стенд Land 21.11): прибирання прогонів, які крок зняв з актуальності (D-560, ~141 тис. рядків на
        // прогін, DELETE TOP пакетами), ішло ВСЕРЕДИНІ лока документа: +47–111 с (~40 %) на крок, і правка комірки та
        // ручний перерахунок документа чекали. Тепер перемикання лише складає їх сюди, а прибирає `purgeAfterLock` — він
        // оголошений РАНІШЕ за лок, тож звільняється ПІСЛЯ нього (зворотний порядок `await using`). У черзі в базі —
        // ще пізніше: після фіксації рядка задачі воркером (IJobLeaseContext.TryRunAfterSettle), бо до неї документ для
        // claim зайнятий (Running, PSS-04). Семантика L3 та сама: лише передані прогони, стеля швидкого шляху; нічне вікно —
        // лише накопиченому.
        // Review MED-1(b): an in-process chain holds the lock for all its steps and purges after it (ExecuteInProcessChainAsync).
        var supersededRuns = chainScope?.SupersededRuns ?? [];
        await using var purgeAfterLock = chainScope is null
            ? new PurgeAfterDocumentLock(runs, lease, supersededRuns, logger, ct)
            : null;
        await using var documentLock = chainScope is not null
            ? null
            : await AcquireDocumentLockAsync(
                    request.DocumentId, request.PeriodKey is { } lockedPeriod ? [lockedPeriod] : null, ct)
                .ConfigureAwait(false);

        // F201: on which versions the year stands, asked once by the months of this job.
        var yearVersions = chainScope?.YearVersions ?? [];

        // ✎ C-02a: очікування лока документа може бути довгим — документ могли видалити за цей час; перевірка ще раз
        // ПЕРЕД першим записом прогону (INSERT calc.CalculationRun).
        if (request.DocumentId > 0 && chainScope is null
            && !await DocumentExistsAsync(request.DocumentId, ct).ConfigureAwait(false))
        {
            await ReportDocumentDeletedAsync(request.DocumentId, progress, ct).ConfigureAwait(false);
            return;
        }

        // ✎ Перф-аудит 20.11 (B80 N5): «залежні з затвердженими» — надмножина звичайних залежних того самого документа й
        // періоду. Звичайна, що стала в чергу, поки ця чекала лок (чи була на мить Running у циклі claim → відкладення), —
        // постановкою не покрита; але лок уже наш і входи ще не читані, тож її робота буде зроблена тут із надлишком.
        await CancelCoveredDependentsAsync(request, ct).ConfigureAwait(false);

        // ✎ PSS-06 (D-561): той самий принцип для БУДЬ-ЯКОЇ цілі того самого документа й періоду (кнопка, область аркуша,
        // авто, залежні, прохід читача, дитина розкладу): задачі, що чекають і чию роботу цей прогін робить з надлишком,
        // паркуються ДО першого читання — і закриваються разом із ним. Названий період відомий уже тут.
        if (request.DocumentId > 0 && request.PeriodKey is { } namedForCover)
        {
            await ParkCoveredAsync(request, namedForCover, [], ct).ConfigureAwait(false);
        }

        // ⛔ «CalculationRun ховає результати сусідніх документів» (третя
        // хвиля UX-PASS R4): прогін ОДНОГО документа (`request.DocumentId > 0`,
        // маршрут `RecalculateDocumentHandler`) несе свій `DocumentId`, щоб
        // `SwitchCurrentRunAsync` знімав актуальність лише в межах ЦЬОГО
        // документа, а не всього `(ProjectId, PeriodKey)`. Прогін усього
        // проєкту (`DocumentId <= 0` — нічний розклад чи адміністративна
        // команда) лишається `DocumentId = null`, як і завжди: він рахує ВСІ
        // документи проєкту заново, тож законно перекриває їх усіх.
        //
        // ⛔⛔ ОДИН ПРОГІН НА ПЕРІОД, а не один на рік. Прогін «на весь рік»
        // (`PeriodKey = null`, нічний розклад) раніше створював ОДИН
        // `CalculationRun` без періоду, а оркестратор пише результати без
        // ключа періоду (`ICalculationResultStore.WriteResultsAsync`) — сховище
        // бере його з прогону, `run.PeriodKey ?? 0`. Тобто кожне число нічного
        // перерахунку лягало в «період 0», якого не читає ні
        // `ReadCurrentAsync`, ні зріз `rpt.*`: нічний перерахунок рахував і
        // не показував нічого (`RecalculationJobYearRunResultsVisibilityTests`).
        // Прогін на кожен період дає і правильну партицію результатів, і
        // правильне перемикання актуальності (`SwitchCurrentRunAsync` — за
        // `(ProjectId, PeriodKey)`): ручний прогін січня перекриває нічний
        // лише в січні, а не лишає два актуальні прогони з подвоєними рядками.
        // Модель `CalculationRun` не змінюється — `PeriodKey` лишається
        // nullable для прогону, якому немає чого рахувати (див. нижче).
        // Review MED-1(b): the steps of an in-process chain start where the chain started (after its one registry wait), as
        // every month of main's year job did - the runs' registry moment matches the job cache's snapshots.
        var stepStartedAt = chainScope is null ? await AwaitRegistryWritersAsync(ct).ConfigureAwait(false) : clock.UtcNow;
        var startedAt = chainScope?.StartedAt ?? stepStartedAt;

        // A run of one sheet carries the numbers of the other sheets over and is newer than their marks "out of date": the old number would
        // count as current. So while such a mark stands in a month of the request (a year template asks for the whole year), everything is
        // calculated, whatever sheet was asked for. ⛔ Asked after the start is taken: a mark written while the job waited for the document or for a
        // registry is older than the start, so this run would end it.
        if (request.SheetDefId is { } onlySheet && request.DocumentId > 0
            && await OtherSheetIsMarkedAsync(db, projectId, request, onlySheet, ct).ConfigureAwait(false))
        {
            request = request with { SheetDefId = null };
            if (shared is null)
            {
                await ReadWaitingPartsAsync(request, ct).ConfigureAwait(false);   // a run of one sheet has not read them
            }
        }

        var periodRuns = new SortedDictionary<int, (Domain.Entities.Calculations.CalculationRun Run, ModuleProfile Profile)>();
        Domain.Entities.Calculations.CalculationRun? yearRun = null;

        // RC14 (P2-4): що переносити в прогін періоду (лише для прогону області аркуша).
        var carryOvers = new Dictionary<int, List<ResultCarryOver>>();

        // UAT-recalc-ux: періоди, які прогін рахував, за документами — для журналу пропущених/перерахованих поданих.
        var scopeByDocument = new Dictionary<long, int[]>();

        // ✎ MS: затверджені аркуші читачів, яких не перераховано через затвердження, — для позначки «пропущено».
        var blockedReaders = new Dictionary<long, IReadOnlySet<(int Period, int SheetDefId)>>();

        // ✎ LAND-YEAR L2b: (документ, період-читач, періоди-власники), чиї результати читали скрипти цього періоду.
        var foreignOwnerReads = new List<(long DocumentId, int Period, IReadOnlyCollection<int> Owners)>();

        // ✎ B79: подані аркуші, у яких прогін справді змінив хоч одне число (комірки формул — зі шляху запису; результати
        // методологій — порівнянням у транзакції перемикання). Лише вони отримують позначку «перераховано після подання».
        var submittedChanges = new SubmittedSheetChanges();

        // ✎ Позначка після подання (e2e «SHEETNAME: copy marker», 21.11): журнал аркушів (SheetLogAsync) уже записав позначки
        // змінених поданих аркушів. Доти задача, перервана ПІСЛЯ запису формул (витіснення кнопкою «Перерахувати» —
        // Exclusive, межа тривалості, відкладення, збій), губила позначку назавжди: числа поданого аркуша вже інші, а
        // наступний прогін змін не бачить і позначки не ставить. Див. FlushSubmittedMarksAsync.
        var submittedMarksWritten = false;

        // F247: the periods whose new run is in use.
        var switched = new HashSet<int>();

        // G10: what the switches have stored for another process, until this one has done it.
        var switchedMonths = new List<RecalcIntentTicket>();

        // D2-03: що перевірити перед перемиканням актуальності кожного періоду — аркуші, які прогін
        // ПЕРЕРАХУВАВ методологіями (за документами), і чи період ще дозволяє запис.
        var completionGuards = new Dictionary<int, List<SheetGuard>>();
        var yearHolds = new Dictionary<int, List<YearResultHold>>();

        // L-4: рядки, яким не підійшло жодне правило; назовні — лише кількість і номери.
        var unmatchedRows = new List<UnmatchedRow>();
        var rejectedRows = new List<RejectedRow>();

        // AN-164/AN-180: рядки, закриті правилом, без жодного значення через відсутні входи формул.
        var missingInputRows = new List<RejectedRow>();

        // G14: методології без опублікованих версій — привʼязки пропущено, прогін не падає.
        var skippedUnpublished = new SortedSet<int>();

        // ✎ PSS-04: період цього кроку ланцюжка і ті, що лишились після нього (за зростанням).
        int? stepPeriod = null;
        IReadOnlyList<int> remaining = [];

        // Months of the plan the chain may not write any more, with the reason (RefusedPlannedMonths).
        string[] refusedMonths = request.ChainRefused ?? [];

        // The last calculation issue this step reported.
        JobProgressMessageEnvelope? lastIssue = null;

        // integ-recalc-atomic-visibility step 4: "recalculated after submission" entries the chain already wrote (an
        // earlier step's year-level write marks later months too) - one entry per sheet-month per chain, as one job had.
        var sheetLogged = chain ? new HashSet<string>(request.ChainSheetLogged ?? [], StringComparer.Ordinal) : null;

        // perf-chain-only-months-that-read-changes: with what each month is calculated, and what the watching has found in this chain so far.
        var monthSetups = new Dictionary<int, (string? Setup, string? Tables)>();
        var laterMonths = (request.ChainLaterMonths ?? []).ToList();

        // ✎ PERF-01/02: відкриті періоди скоупу ланцюжка і рішення плану (одне на виконання кроку).
        IReadOnlyList<int> openPeriods = [];

        // ✎ S1: the step after which later readers may be appended, and whether its numbers changed: formula cells
        // (stepFormulasChanged) and methodology results (stepNumbersChanged, decided at the step's run completion; null - the
        // step had no run, so only formulas count).
        (int Step, IReadOnlyList<int> Open)? extendAfterStep = null;
        var stepFormulasChanged = false;
        bool? stepNumbersChanged = null;
        ChainPlanDecision? chainDecision = null;

        // ✎ PSS-04: прогрес кроку — частина шкали всього ланцюжка (зроблені періоди + цей + решта).
        var chainProgress = chain ? new ChainProgress(progress, request.ChainDone?.Length ?? 0, request.ChainTotal) : null;
        if (chainProgress is not null)
        {
            progress = chainProgress;
        }

        Domain.Entities.Calculations.CalculationRun NewRun(int? periodKey)
            => new(
                projectId, periodKey, request.TriggeredByUserId, startedAt,
                documentId: request.DocumentId > 0 ? request.DocumentId : null);

        // ✎ W15z M7 (огляд b11 №3): межа входів прогону документа — закомічений журнал комірок до читання входів; періоди, які
        // прогін перерахував ЦІЛКОМ (решта — min з межею попереднього актуального прогону), і ця попередня межа.
        long? inputsWatermark = null;
        var fullPeriods = new HashSet<int>();
        var previousInputsWatermarks = new Dictionary<int, long?>();

        // fx-registry-use-complete: the run a partial run inherits from (PartialRunInheritance).
        var previousRunIds = new Dictionary<int, long?>();
        var previousRuns = new Dictionary<int, SheetMoments.PreviousRun?>();
        var calculatedSheets = new Dictionary<int, IReadOnlyDictionary<int, bool>>();

        // ✎ P-1123-20: стан джерел, які бачить прогін (знято на старті разом із межею), і стан попереднього актуального.
        string? sourceStates = null;
        var previousSourceStates = new Dictionary<int, string?>();
        // ✎ Огляд b11 №4 (LOW): IncludeApproved (-dependents-approved) ПЕРЕПИСУЄ затверджені аркуші — не неповний сам по собі;
        // неповним його робить лише справжній пропуск (перенесення, область аркуша, період без формул).
        var partialAll = request.SheetDefId is not null || request.ForeignOwnerPass;

        // The approved sheets this run leaves out, by period: the rest of a partly calculated month records the source state per sheet.
        IReadOnlyDictionary<int, HashSet<int>> leftOut = new Dictionary<int, HashSet<int>>();
        var formulaPeriods = new HashSet<int>();
        var hasApprovedMonth = false;

        // H20: runs of this job that gave nothing new, with the runs that stayed in their place.
        var stayedRuns = new Dictionary<long, long>();
        JobProgressMessageEnvelope? summary = null;

        async Task<(Domain.Entities.Calculations.CalculationRun Run, ModuleProfile Profile)> RunForAsync(int periodKey)
        {
            if (!periodRuns.TryGetValue(periodKey, out var entry))
            {
                var givesReason = false;
                bool? keptGivesReason = null;
                if (request.DocumentId > 0)
                {
                    // Read with the previous run or with the setup; only the first run of a month that has read no setup asks for it alone.
                    var switchOfHidden = db.Database.SqlQuery<string>(
                        $"SELECT s.Value AS [Value] FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {HiddenOwnerRules.SettingKey}");

                    // With the project: the index of current runs begins with it, and a run has the project of its document.
                    var previous = await db.CalculationRuns.AsNoTracking()
                        .Where(r => r.ProjectId == projectId && r.DocumentId == request.DocumentId && r.PeriodKey == periodKey
                                    && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus)
                        .Select(r => new
                        {
                            r.Id, r.InputsCellChangeWatermark, r.SourceStateJson, r.StartedAt, r.FinishedAt, r.InputsAsOfUtc, r.FullAsOfUtc, r.ModulesProfileJson,
                            GivesReason = switchOfHidden.FirstOrDefault(),
                        })
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);
                    previousInputsWatermarks[periodKey] = previous?.InputsCellChangeWatermark;
                    previousRunIds[periodKey] = previous?.Id;
                    previousRuns[periodKey] = previous is null
                        ? null
                        : new(
                            previous.StartedAt, previous.ModulesProfileJson,
                            Persistence.FullCalculation.ByItself(previous.StartedAt, previous.FullAsOfUtc, previous.ModulesProfileJson),
                            previous.FinishedAt, previous.InputsAsOfUtc);
                    // ✎ Огляд b11 №5: попереднього документного прогону немає — числа, яких неповний прогін не чіпав, невідомо звідки.
                    previousSourceStates[periodKey] = previous is null ? DocumentSourceIssues.UnknownState : previous.SourceStateJson;
                    if (LaterMonths != UnreadChanges.Off)
                    {
                        monthSetups[periodKey] = (
                            await SetupAsync(request.DocumentId, periodKey / 100, ct).ConfigureAwait(false),
                            await TablesOfMonthAsync(request.DocumentId, periodKey, ct).ConfigureAwait(false));
                    }

                    var setting = previous is null && _setupGivesReason is null
                        ? (await switchOfHidden.ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault()
                        : previous?.GivesReason;
                    givesReason = _setupGivesReason
                        ?? await Persistence.MethodologyStore.OfJobAsync(HiddenOwnerRules.IsOn(setting), ct).ConfigureAwait(false);

                    // F400: a run of a part of the month stays with the position of the rest, and says so: the next night then calculates the whole month.
                    if (partialAll && previous is not null)
                    {
                        keptGivesReason = givesReason =
                            previous.ModulesProfileJson?.Contains(ModuleProfile.HiddenGivesReasonOn, StringComparison.Ordinal) == true;
                    }
                }

                entry = (NewRun(periodKey), new ModuleProfile());

                // A month without methodologies too: otherwise it would count as calculated with the other position for ever.
                entry.Profile.RecordHiddenGivesReason(givesReason);
                periodRuns.Add(periodKey, entry);
                db.CalculationRuns.Add(entry.Run);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                if (keptGivesReason is { } kept)
                {
                    orchestrator.KeepHiddenGivesReason(entry.Run.Id, kept);
                }
            }

            return entry;
        }

        // ✎ DESIGN-calc-speedup (Lane 1): метадані й константи розрахунку (lookup-довідники, масштаби, джерела знімків
        // довідників, програми версій) — раз на ЦЕ виконання задачі, а не на кожну прив'язку × період. Не на процес.
        // ✎ integ-recalc-stamp: a document job writes only its own document - data of OTHER documents (the HSE400 source stamp) is within its bounds
        // read once.
        using var ownCache = shared is null ? CalculationJobCache.Begin(request.DocumentId > 0 ? request.DocumentId : null) : null;
        var jobCache = shared ?? ownCache!;

        // ✎ P6b (project-window §7a #5): архівований проєкт / перенесений в архів період — відмова ДО першого запису прогону
        // (названий період нижче створює `calc.CalculationRun` одразу); гейт стану періодів нижче цей запит не повторює.
        if (request.DocumentId > 0 && chainScope is null)
        {
            await EnsureNotArchivedAsync(request, ct).ConfigureAwait(false);
        }

        // integ-recalc-atomic-visibility (human decision 21.12): the document's formulas are computed but written only in the
        // period's switch transaction, together with its methodology results (beforeSwitch below). Mid-run readers see the
        // previous full state; cancel or failure disposes the scope and leaves it. Methodologies read the new values through
        // FormulaOverlay. The cell-edit path (FormulaRecalculationJob) does not use this scope.
        // A one-period run or a chain step (one period per step): without the database queue a multi-period document run is
        // an in-process chain (ExecuteInProcessChainAsync, DESIGN step 4), so each month switches before the next reads it.
        using var deferredFormulas = request.DocumentId > 0
                                     && (chain || request.PeriodKey is not null)
            ? formulas.BeginDeferredWrites(PendingFormulaMaxCells)
            : null;

        try
        {
            // ⛔ Створення й ПЕРШЕ збереження — ВСЕРЕДИНІ `try`, а не до нього.
            // Раніше стояли до `try`: коли сам `INSERT` провалювався (рівно
            // так і сталося з `ProjectId = 0` вище), виняток летів МИМО catch
            // нижче — і задача лишалася `Running` назавжди, хоча catch
            // виглядав так, ніби мав це перехопити.
            //
            // ✎ W15z M7 (огляд b11 №3): межа — ДО першого читання входів (формули, методології); лише прогін документа.
            if (request.DocumentId > 0)
            {
                // Review MED-1(b): an in-process chain takes the inputs watermark once, at its start (main's year job did).
                if (chainScope is { InputsWatermarkTaken: true })
                {
                    inputsWatermark = chainScope.InputsWatermark;
                }
                else
                {
                    inputsWatermark = await ClaimBoundaryAsync(ct).ConfigureAwait(false);
                    if (chainScope is not null)
                    {
                        chainScope.InputsWatermark = inputsWatermark;
                        chainScope.InputsWatermarkTaken = true;
                    }
                }

                sourceStates = await SourceStatesAsync(request, ct).ConfigureAwait(false);

                // perf-chain-only-months-that-read-changes: read before the inputs, so a setup changed while the step runs is another one next time.
                _setup = null;
                _projectOf = (request.DocumentId, projectId);
                if (LaterMonths != UnreadChanges.Off && (request.Year ?? request.PeriodKey / 100) is { } setupYear)
                {
                    var setup = await SetupAsync(request.DocumentId, setupYear, ct, request.PeriodKey).ConfigureAwait(false);
                    if (await jobCache.Cache.ForgetOtherSetupAsync(setup, ct).ConfigureAwait(false))
                    {
                        // What the setup itself keeps for the job (the switch of the reasons) went too: read with the rest, not against it.
                        _setup = null;
                        _ = await SetupAsync(request.DocumentId, setupYear, ct, request.PeriodKey).ConfigureAwait(false);
                    }
                }
                else
                {
                    _ = await jobCache.Cache.ForgetOtherSetupAsync(null, ct).ConfigureAwait(false);
                }
            }

            // ⚠ Названий період — прогін створюється ОДРАЗУ, як і завжди.
            if (request.PeriodKey is { } requestedPeriod)
            {
                await RunForAsync(requestedPeriod).ConfigureAwait(false);
            }

            // ⛔ Q-151/Q-162 (аудит фази 1). `RunCalculationHandler` УЖЕ ставив
            // у чергу payload без `DocumentId` (нуль після розбору JSON) —
            // документація поля прямо казала «нуль — усі документи проєкту»,
            // але сюди ніхто не дійшов: фільтр нижче на `DocumentId == 0`
            // завжди повертав ПОРОЖНІЙ перелік прив'язок, а прогін завершувався
            // `Succeeded` над нулем документів. Тепер `DocumentId <= 0` справді
            // означає «усі документи проєкту» — рішення людини: «так, потрібен
            // явний маршрут».
            var documentIds = request.DocumentId > 0
                ? (IReadOnlyList<long>)[request.DocumentId]
                : await ProjectDocumentIdsAsync(projectId, ct).ConfigureAwait(false);

            for (var i = 0; i < documentIds.Count; i++)
            {
                var documentId = documentIds[i];
                var docRequest = request with { DocumentId = documentId };

                // ⛔⛔ ГЕЙТ СТАНУ ПЕРІОДУ — ТУТ, на самому шляху запису, а не
                // на HTTP-вході. До цього фіксу його на цьому шляху не було
                // ЗОВСІМ, хоча `RecalculateDocumentHandler` у власному
                // коментарі стверджував протилежне: мовляв, стан періоду
                // перевіряє `RunCalculationHandler`, «якому задача передає
                // керування». Передачі не існувало — задача кличе з нього лише
                // `CompleteAsync` (завершення прогону, де періодів немає
                // взагалі), а `RecalculationService` не мав перевірки стану
                // періоду жодної. Отже ФВ-9.7 тримався рівно на одному з трьох
                // маршрутів (перерахунок ПРОЄКТУ), а маршрут документа й нічний
                // розклад переписували числа закритих і поданих періодів мовчки
                // й «успішно».
                //
                // ⚠ Гейт свідомо стоїть у ЗАДАЧІ, а не тільки в обробниках: усі
                // три маршрути сходяться саме тут, і перевірка на кожному вході
                // окремо — це знову три копії рішення, які розійдуться.
                // Обробник документа перевіряє те саме ще й до черги, але це
                // швидка відмова заради людини (422 замість «jobId, який
                // нічого не зробить»), а не другий гейт.
                var awaitingOpen = new HashSet<int>();
                var refused = await RefusedPeriodsOnceAsync(chainScope, docRequest, awaitingOpen, submittedChanges, ct)
                    .ConfigureAwait(false);

                // Названий період, створений наперед (вище), — ще не відкритий місяць: прогону методологій за ним не буде, а
                // завершити його означало б зробити порожній прогін актуальним і сховати результати цього місяця.
                // Свіжий прогін без жодного результату прибирається (кілька документів — він міг бути вже спільним).
                // ✎ D-575: так само не відкритий місяць — стан періоду спільний для всіх документів проєкту, тож і за кількох.
                if (request.PeriodKey is { } namedAnchor
                    && awaitingOpen.Contains(namedAnchor)
                    && periodRuns.TryGetValue(namedAnchor, out var unusedRun))
                {
                    periodRuns.Remove(namedAnchor);

                    // ✎ P-1124: проблеми прогону (FK_CIssue_Run) — до рядка прогону. У свіжого прогону їх бути не
                    // повинно (пишуться лише на перемиканні); виклик тримає інваріант «без сиріт» за будь-якого стану.
                    await CalculationIssueRunCleanup.DeleteForRunsAsync(db, [unusedRun.Run.Id], ct).ConfigureAwait(false);
                    db.CalculationRuns.Remove(unusedRun.Run);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }

                // ⚠ Один документ — той самий діапазон 0…100, що й завжди
                // (i=0, Count=1 дає floor=0, ceiling=100): жодна наявна
                // поведінка не змінюється. Кілька документів ділять шкалу
                // порівну між собою.
                var floor = i * 100 / documentIds.Count;
                var ceiling = (i + 1) * 100 / documentIds.Count;
                var formulaCeiling = floor + ((ceiling - floor) * FormulaPhaseShare / 100);

                // ⛔ КРОК 1 — формули шаблону, і саме ВСЕРЕДИНІ `try`. Відмова
                // тут мусить позначити прогін `Failed` із причиною, а не
                // лишити його `Running` назавжди: рівно цей клас дефекту в
                // цьому файлі вже коштував розбору двічі (`D2-285`, `D2-286`).
                //
                // ⚠ Q-326: повідомлення прогресу — структурований конверт
                // (ключ каталогу + параметри), не готовий український текст.
                // Префікс «Документ N (i з M): » — окремий шар композиції
                // (`jobs.documentPrefix`), застосований лише коли документів
                // кілька — той самий умовний префікс, що й раніше, але тепер
                // РЕЗОЛВИТЬСЯ мовою читача при `GET /api/v1/jobs/{jobId}`, а
                // не записаний однією мовою назавжди.
                await progress
                    .ReportAsync(
                        floor,
                        JobProgressMessageCodec.Encode(WithDocumentPrefix(
                            new JobProgressMessageEnvelope("jobs.recalcFormulas"),
                            documentId, i + 1, documentIds.Count)),
                        ct)
                    .ConfigureAwait(false);

                // ⛔ Періоди, у які цей прогін МАЄ ПРАВО писати, рахуються ОДИН
                // раз і обслуговують ОБИДВА конвеєри. Раніше фаза формул
                // вираховувала їх у себе всередині, а фаза методологій не
                // вираховувала взагалі — саме звідти й узявся `PeriodKey(0)`
                // нижче (див. коментар біля виклику оркестратора).
                var periods = chainScope?.ScopePeriods ?? await ScopePeriodsAsync(docRequest, refused, ct).ConfigureAwait(false);
                if (chainScope is not null)
                {
                    chainScope.ScopePeriods = periods;
                }

                // ✎ PERF-01/02 (D-564a/D-564b): план ланцюжка — які з відкритих періодів рахувати. Перший крок кнопки річного
                // документа вирішує «лише змінені + місяць на екрані»; злите натискання (ChainRecheck) дописує змінені
                // зроблені й пропущені місяці; далі — решта плану. Повний ланцюжок (нічний, розклад, «Повний») — усі.
                if (chain && periods.Count > 0)
                {
                    openPeriods = periods;
                    chainDecision ??= await PlanChainAsync(docRequest, periods, ct, stepwise: LaterMonths == UnreadChanges.Skip)
                        .ConfigureAwait(false);
                    periods = Planned(periods, chainDecision);
                }
                else if (!chain && periods.Count > 0 && request.CascadePeriods is not null && !request.ForceFull)
                {
                    // ✎ PERF-06 (D-566): каскад без ланцюжка (немає оренди черги в базі) — той самий план: періоди каскаду й
                    // пізніші читачі їхніх обчислених чисел, за зростанням однією задачею.
                    periods = Planned(periods, await PlanChainAsync(docRequest, periods, ct).ConfigureAwait(false));
                }

                // ✎ PSS-04/06: крок ланцюжка — лише ПЕРШИЙ період решти скоупу. Задачі, що чекають на нього, паркуються
                // до читання входів; якщо щось запарковано — стан періодів перечитується (рішення «що рахувати»
                // ухвалено до паркування), і якщо крок після цього інший — запарковане повертається в чергу.
                if (chain && periods.Count > 0)
                {
                    var step = periods[0];
                    if (await ParkCoveredAsync(request, step, periods, ct).ConfigureAwait(false) > 0)
                    {
                        // PR5 AC-5: the in-place step took the source states from the press memo (month 1); the parked job brings a
                        // newer source write (ForgetForeignData) - the step records the states it calculates with, read again.
                        if (request.DocumentId > 0)
                        {
                            // Before the states and everything else read anew: the boundary must not be later than they are.
                            inputsWatermark = await ClaimBoundaryAsync(ct).ConfigureAwait(false);
                        }

                        if (shared is not null && request.DocumentId > 0)
                        {
                            sourceStates = await SourceStatesAsync(request, ct).ConfigureAwait(false);
                        }

                        awaitingOpen.Clear();
                        refused = await RefusedPeriodsAsync(docRequest, ct, awaitingOpen, submittedChanges).ConfigureAwait(false);
                        periods = await ScopePeriodsAsync(docRequest, refused, ct).ConfigureAwait(false);
                        openPeriods = periods;
                        periods = Planned(periods, chainDecision!);
                        if (periods.Count == 0 || periods[0] != step)
                        {
                            await queue!.UnparkAsync(claim!, ct).ConfigureAwait(false);
                        }
                    }

                    if (periods.Count > 0)
                    {
                        stepPeriod = periods[0];
                        remaining = [.. periods.Skip(1)];
                        periods = [periods[0]];
                        chainProgress!.Total = chainProgress.Done + periods.Count + remaining.Count;
                    }
                }

                if (chain)
                {
                    refusedMonths = RefusedPlannedMonths(request, refused);
                }

                if (request.DocumentId > 0 && periods.Count > 0)
                {
                    // Before the first input is read, after the last wait for another job: the rows of the runs first, then the saves that
                    // did not see them (JournalOrder). A save that came during a wait is read and marks the month all the same: one mark
                    // too many is allowed here, a missing one is not.
                    foreach (var period in periods)
                    {
                        await RunForAsync(period).ConfigureAwait(false);
                    }

                    if (!await JournalOrder.WrittenAsync(db, request.DocumentId, ct).ConfigureAwait(false))
                    {
                        await DropRunsAsync(periodRuns, ct).ConfigureAwait(false);
                        throw new JobDeferredException(
                            RecalculationDocumentLock.DeferDelay,
                            "A change of the document is still being saved; recalculation deferred.",
                            JournalOrder.Resource(request.DocumentId))
                        { ExhaustedKey = JobDeferral.SaveStillOpenKey };
                    }

                    // The same question as after the start: a mark that was still being saved then is committed now. What this run has left out for its one
                    // sheet can't be made up for here, so it begins again; then the first question sees the mark, and this one isn't asked any more.
                    if (request.SheetDefId is { } stillOnly
                        && await OtherSheetIsMarkedAsync(db, projectId, request, stillOnly, ct).ConfigureAwait(false))
                    {
                        await DropRunsAsync(periodRuns, ct).ConfigureAwait(false);
                        throw new JobDeferredException(
                            RecalculationDocumentLock.DeferDelay,
                            "Another sheet of the document was marked as out of date while the recalculation was waiting; it begins again with the whole document.");
                    }
                }

                IReadOnlyList<int> methodologyScope = periods;

                // ⛔ RC15 (P2-A): перерахунок УСЬОГО документа пропускає ЗАТВЕРДЖЕНІ аркуші: ні їхні комірки
                // (їх не пише `RecalculationService`), ні результати методологій (прив'язки пропускаються нижче;
                // результати переносяться з попереднього прогону) не змінюються.
                // ✎ B79 (слово людини 16.11): подані аркуші перераховує КОЖЕН прогін, і нічний теж; пропуск — лише затверджені.
                // ✎ F13 p218: і для області аркуша — період із затвердженим оригіналом тепер допускається заради його
                // копій-чернеток, а методології оригіналу (його прив'язки) мусять лишитися пропущеними.
                // An in-process chain has read both, or neither.
                var (skippedSheets, approvedCopies, approvedMonths) =
                    chainScope is { ApprovedSheets: { } sheetsOfChain, ApprovedCopies: { } copiesOfChain, ApprovedStatePeriods: { } monthsOfChain }
                    ? (sheetsOfChain, copiesOfChain, monthsOfChain)
                    : await ApprovalsAsync(docRequest, ct).ConfigureAwait(false);
                if (chainScope is not null)
                {
                    chainScope.ApprovedSheets = skippedSheets;
                    chainScope.ApprovedCopies = approvedCopies;
                }

                leftOut = skippedSheets;

                deferredFormulas?.NeverWritten(skippedSheets, approvedCopies);
                var skippedPairs = skippedSheets.Where(pair => periods.Contains(pair.Key)).Sum(pair => pair.Value.Count);
                if (logger is not null && skippedPairs > 0)
                {
                    LogSkippedSheets(logger, documentId, skippedPairs);
                }

                // ✎ W15z M7 (огляд b11 №3): періоди з будь-яким затвердженим станом (оригінал чи копія) — їхні числа прогін
                // не переписує, тож межа входів періоду не вища за межу попереднього актуального прогону.
                var approvedStatePeriods = request.DocumentId > 0 ? approvedMonths : [];
                hasApprovedMonth = approvedStatePeriods.Count > 0;
                if (chainScope is not null)
                {
                    chainScope.ApprovedStatePeriods = approvedStatePeriods;
                }

                // ✎ b29 recalc-whole-doc (AC-1): прив'язки методологій і їхній розклад — ДО фази формул. Порядок усередині
                // документа задає граф залежностей (формули — порядок публікації шаблону через аркуші, методології — пачки за
                // ребрами читання результатів), а не Id аркуша; цикл між методологіями відмовляє ДО будь-якого запису —
                // ні комірок формул, ні результатів (раніше формули періоду вже були записані, коли цикл знаходився).
                // Прив'язки не залежать від чисел, які пише фаза формул (екземпляри, прив'язки, затверджені аркуші).
                var (bindingPlan, bindingsRead) = await BindingsOnceAsync(
                        chainScope, docRequest, methodologyScope, remaining, skippedSheets, ct)
                    .ConfigureAwait(false);
                var bindingsByPeriod = bindingPlan.Bindings;
                jobCache.Cache.Announce(bindingsByPeriod.Values.SelectMany(b => b).Select(b => b.MethodologyId));
                blockedReaders[documentId] = bindingPlan.BlockedReaders;
                if (logger is not null && bindingsRead && bindingPlan.RecomputedOnInactive > 0)
                {
                    LogRecomputedOutsideScope(logger, documentId, bindingPlan.RecomputedOnInactive);
                }

                var methodologyPeriods = request.PeriodKey is { } namedPeriod
                    ? (awaitingOpen.Contains(namedPeriod) ? [] : (IReadOnlyList<int>)[namedPeriod])
                    : methodologyScope;
                foreach (var period in methodologyPeriods)
                {
                    await orchestrator
                        .EnsureSchedulableAsync(
                            documentId, new PeriodKey(period), bindingsByPeriod.GetValueOrDefault(period) ?? [], ct)
                        .ConfigureAwait(false);
                }

                var stepChanged = chain || MarksSinglePeriod(request, chain) ? new Dictionary<int, HashSet<(int TableDefId, int ColumnDefId)>>() : null;
                var cells = await FormulasAsync(
                        docRequest, periods, submittedChanges, yearVersions, ct, stepChanged, WakesLaterReaders(docRequest, chain))
                    .ConfigureAwait(false);

                // ✎ PERF-01 (D-564a, огляд H1): план вужчий за рік — пізніші місяці, що читають обчислені числа цього кроку
                // (формули з [Period:-k]/[Period:#k], місячні розрахункові колонки), дописуються в план (CrossReadsAsync).
                // ✎ S1 (SQL profile 19.12): only if the step's numbers really changed — formula cells here, methodology results at
                // run completion (StepResultChangesAsync); an unchanged month does not wake later readers.
                stepFormulasChanged = stepChanged is not null && stepChanged.Values.Any(c => c.Count > 0);
                if (chain && stepPeriod is { } extendFrom && stepChanged is not null
                    && openPeriods.Any(p => p > extendFrom && !remaining.Contains(p)))
                {
                    extendAfterStep = (extendFrom, openPeriods);
                }

                await progress
                    .ReportAsync(
                        formulaCeiling,
                        JobProgressMessageCodec.Encode(WithDocumentPrefix(
                            new JobProgressMessageEnvelope(
                                "jobs.recalcFormulasDone",
                                new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    ["cells"] = cells.ToString(CultureInfo.InvariantCulture),
                                }),
                            documentId, i + 1, documentIds.Count)),
                        ct)
                    .ConfigureAwait(false);

                // ⛔ КРОК 2 — методології, і лише тепер: їхні входи щойно
                // стали актуальними.
                await progress
                    .ReportAsync(
                        formulaCeiling,
                        JobProgressMessageCodec.Encode(WithDocumentPrefix(
                            new JobProgressMessageEnvelope("jobs.recalcMethodologiesStart"),
                            documentId, i + 1, documentIds.Count)),
                        ct)
                    .ConfigureAwait(false);

                // ⛔ ОДИН прогін на ПЕРІОД (`RunForAsync`) на всі документи —
                // `CalculationRun` прив'язаний до проєкту й періоду
                // (`FK_CalculationRun_Project`), не до документа. Профілі модулів
                // зводяться в сумарний запис прогону періоду —
                // `ModuleProfile.Record` акумулює за кодом модуля, тож повторний
                // виклик на кожен документ саме те, для чого метод і існує.
                //
                // ⛔⛔ ПОПЕРІОДНО, а не одним викликом на весь прогін. Раніше
                // тут стояло `new PeriodKey(request.PeriodKey ?? 0)`: один
                // ключ на весь документ. Для прогону «на весь рік»
                // (`PeriodKey = null` — нічний розклад,
                // `NightlyRecalculationScheduling`) періоду в завданні немає за
                // побудовою, і `?? 0` давав `PeriodKey(0)` — ключ, який НЕ є
                // періодом (`PeriodKey.IsValid` — false, `A7-28`).
                // `CalculationOrchestrator.PeriodDateAsync` шукав межі такого
                // періоду, не знаходив і кидав `ECR-PRD-0404`. Отже нічний
                // повний перерахунок падав для БУДЬ-ЯКОГО проєкту з активними
                // прив'язками методологій — і, судячи з коду, падав завжди:
                // задача за розкладом, яка ніколи не працювала саме для того
                // випадку, заради якого існує. Порожній список прив'язок
                // рятував лише тому, що оркестратор виходить на
                // `bindings.Count == 0` ДО обчислення дати.
                //
                // ⛔ Правильна одиниця тут — ПЕРІОД, а не документ, і це не
                // судження про зручність, а вимога: версія методології
                // резолвиться ЗА ДАТОЮ ПЕРІОДУ (ФВ-9.3, `MethodologyResolver`),
                // тож рік — це потенційно різні версії в різних місяцях.
                // Порахувати весь рік з одним ключем означало б застосувати
                // до грудня редакцію методології, чинну в січні, — тихо
                // неправильне число в регульованому звіті. Той самий принцип,
                // що вже діє у фазі формул («періоди беруться з ЕКЗЕМПЛЯРІВ
                // таблиць, а не з `request.PeriodKey`») і в моделі даних:
                // `calc.CalculationResult` партиціонований ВЛАСНИМ
                // `PeriodKey`, а `CalculationRun.PeriodKey` — nullable саме
                // тому, що один прогін має право накрити весь рік.
                //
                // ⚠ Названий період дає рівно ОДИН виклик із тим самим ключем,
                // що й раніше: маршрут кнопки «Перерахувати» не змінюється ні
                // на крок. І саме тому список періодів для методологій — НЕ
                // той самий, що для формул. Названий період лишається в ньому
                // НАВІТЬ тоді, коли екземплярів таблиць у ньому немає: так цей
                // код поводився завжди (оркестратор отримував ключ завдання й
                // повертався на порожніх прив'язках), і на це спирається
                // `DocumentId_нуль_перераховує_УСІ_документи_проєкту` —
                // документ без жодного екземпляра мусить бути ВИДИМО
                // перерахованим, а не мовчки пропущеним. Вивести й цей випадок
                // з екземплярів означало б замість дефекту річного прогону
                // завести дефект «документ тихо випав із прогону».
                //
                // ⛔ Для прогону БЕЗ названого періоду такого запасного ключа
                // не існує за визначенням — там єдине джерело правди про
                // періоди це екземпляри таблиць. Підставити туди нуль і був
                // початковий дефект.
                // ✎ D-575: названий не відкритий місяць — без прогону методологій (як закритий якір).
                // ✎ b29: перелік періодів методологій складено вище, до фази формул (`methodologyPeriods`).
                scopeByDocument[documentId] = [.. methodologyScope.Union(methodologyPeriods)];

                // ⛔ RC14 (приймальна №10, P2-4) + RC15 (P2-C): прогін області аркуша чи документа з пропущеними
                // аркушами стає актуальним для ВСЬОГО документа й періоду, тож результати методологій, яких він
                // не рахував (прив'язані лише до таблиць інших/пропущених аркушів), переносяться в нього з
                // попереднього актуального прогону (`CompleteAsync` → `CarryOverResultsAsync`), а не зникають.
                // Перелік складає `BindingsAsync` за періодами.

                for (var p = 0; p < methodologyPeriods.Count; p++)
                {
                    var period = methodologyPeriods[p];

                    // Смуга прогресу фази методологій ділиться порівну між
                    // періодами — так само, як уся шкала ділиться між
                    // документами вище.
                    var periodFloor =
                        formulaCeiling + ((ceiling - formulaCeiling) * p / methodologyPeriods.Count);
                    var periodCeiling =
                        formulaCeiling + ((ceiling - formulaCeiling) * (p + 1) / methodologyPeriods.Count);

                    var (run, runProfile) = await RunForAsync(period).ConfigureAwait(false);

                    if (periods.Contains(period))
                    {
                        formulaPeriods.Add(period);
                    }

                    if (periods.Contains(period) && (request.IncludeApproved || !approvedStatePeriods.Contains(period))
                        && !bindingPlan.CarryOver.ContainsKey(period) && !bindingPlan.CarryOverInstances.ContainsKey(period)
                        && !bindingPlan.CarryOverHeld.ContainsKey(period))
                    {
                        fullPeriods.Add(period);
                    }

                    // ✎ integ-recalc-chain (AC-1, B79): що прогін перерахував у періоді — межа входів плану кнопки року
                    // (`PlanningInputsAsync`). Лише документний прогін; прохід читача (ForeignOwnerPass) — без ключа.
                    if (request.DocumentId > 0 && periods.Contains(period) && !request.ForeignOwnerPass)
                    {
                        runProfile.RecordInputsScope(request.SheetDefId is { } scopeSheet
                            ? ModuleProfile.SheetInputsScope(scopeSheet)
                            : ModuleProfile.DocumentInputsScope);
                    }

                    calculatedSheets[period] = bindingPlan.CalculatedSheets.GetValueOrDefault(period) ?? ReadOnlyDictionary<int, bool>.Empty;
                    if (!completionGuards.TryGetValue(period, out var periodGuards))
                    {
                        completionGuards[period] = periodGuards = [];
                    }

                    periodGuards.Add(new SheetGuard(
                        documentId,
                        bindingPlan.ActiveSheets.GetValueOrDefault(period) ?? [],
                        bindingsByPeriod.GetValueOrDefault(period) ?? [])
                    {
                        Plan = bindingPlan,
                    });

                    if (bindingPlan.CarryOver.TryGetValue(period, out var carryMethodologies))
                    {
                        if (!carryOvers.TryGetValue(period, out var periodCarry))
                        {
                            carryOvers[period] = periodCarry = [];
                        }

                        periodCarry.Add(new ResultCarryOver(documentId, carryMethodologies));
                    }

                    // ✎ D-557: затверджені екземпляри спільних методологій — їхні числа лишаються старими.
                    if (bindingPlan.CarryOverInstances.TryGetValue(period, out var sharedMethodologies)
                        && bindingPlan.CarryOverInstanceIds.TryGetValue(period, out var sharedInstances))
                    {
                        if (!carryOvers.TryGetValue(period, out var periodCarry))
                        {
                            carryOvers[period] = periodCarry = [];
                        }

                        periodCarry.Add(new ResultCarryOver(documentId, sharedMethodologies, sharedInstances));
                    }

                    // R4: a methodology only an approval still holds: the numbers of that sheet, not of the others it was bound to.
                    if (bindingPlan.CarryOverHeld.TryGetValue(period, out var heldCarries))
                    {
                        if (!carryOvers.TryGetValue(period, out var periodCarry))
                        {
                            carryOvers[period] = periodCarry = [];
                        }

                        periodCarry.AddRange(heldCarries.Select(h => new ResultCarryOver(documentId, h.MethodologyIds, h.TableInstanceIds)));
                    }

                    // fx-year-result-approved-month: before the methodologies, so that every one of them reads the numbers that stay.
                    // The approvals the run has read count only when they are those of all months.
                    if (await HeldYearResultsAsync(
                                documentId, period, bindingsByPeriod.GetValueOrDefault(period) ?? [], bindingPlan, request,
                                request is { PeriodKey: null, IncludeApproved: false } ? skippedSheets : null, ct)
                            .ConfigureAwait(false) is { } hold)
                    {
                        if (!yearHolds.TryGetValue(period, out var periodHolds))
                        {
                            yearHolds[period] = periodHolds = [];
                        }

                        periodHolds.Add(hold);
                        if (hold.Results.Count > 0)
                        {
                            orchestrator.HoldResults(run.Id, hold.Results);
                        }
                    }

                    // H20: the same rows are not written again. Not where numbers of the present run stay on purpose. A month approved
                    // meanwhile is refused before the comparison is settled (GuardYearResultsAsync).
                    if (request.DocumentId > 0 && previousRunIds.GetValueOrDefault(period) is { } presentRunId
                        && !carryOvers.ContainsKey(period)
                        && (!yearHolds.TryGetValue(period, out var yearStays) || yearStays.TrueForAll(h => h.Approvals.Count == 0 && h.Results.Count == 0)))
                    {
                        await runs.CompareWithPresentAsync(run.Id, presentRunId, ct).ConfigureAwait(false);
                    }

                    var profile = await orchestrator
                        .RunAsync(
                            run.Id,
                            documentId,
                            new PeriodKey(period),
                            bindingsByPeriod.TryGetValue(period, out var periodBindings)
                                ? periodBindings
                                : [],
                            new PhaseProgress(
                                progress, periodFloor, periodCeiling, "jobs.phaseMethodologies"),

                            // RT-23a: довідники — станом на момент прогону (AC-7).
                            run.RegistryAsOfUtc,
                            ct)
                        .ConfigureAwait(false);

                    if (profile.ForeignOwnerReads.Count > 0)
                    {
                        foreignOwnerReads.Add((documentId, period, [.. profile.ForeignOwnerReads]));
                    }

                    if (bindingPlan.PartialTables.TryGetValue(period, out var partialTables))
                    {
                        profile.ExcludeTables(partialTables);
                    }

                    runProfile.Merge(profile);
                    unmatchedRows.AddRange(profile.UnmatchedRows);
                    rejectedRows.AddRange(profile.RejectedRows);
                    missingInputRows.AddRange(profile.MissingInputRows);
                    skippedUnpublished.UnionWith(profile.SkippedUnpublishedMethodologies);
                }
            }

            // ⚠ Рік, у якому немає жодного періоду в скоупі (жодного
            // екземпляра таблиць або всі періоди закриті), лишає по собі один
            // прогін без періоду — як і раніше: задача за розкладом мусить
            // лишати слід (профіль пишеться завжди, J-1), а результатів у
            // такого прогону немає, тож «періоду 0» він не наповнить.
            // ✎ PSS-04: крок ланцюжка без прогону (якір B24 — лише формули; решту періодів закрили між кроками) прогону «без
            // періоду» не лишає — лише ланцюжок, у якому не було жодного періоду взагалі.
            // ✎ PERF-01: і ланцюжок, план якого пропустив усі місяці як незмінні, — без прогону «без періоду».
            if (periodRuns.Count == 0
                && !(chain && (stepPeriod is not null || (request.ChainDone?.Length ?? 0) > 0 || chainDecision is { Skipped.Count: > 0 })))
            {
                yearRun = NewRun(periodKey: null);
                db.CalculationRuns.Add(yearRun);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await runs.CompleteAsync(yearRun.Id, new ModuleProfile(), ct, purgeLater: supersededRuns).ConfigureAwait(false);
            }

            // Завершення — прикладний сценарій: профіль і перемикання
            // актуальності однією транзакцією (ФВ-9.11) — на кожен період.
            //
            // ⛔ D2-03: стан аркушів і періоду ПЕРЕЧИТУЄТЬСЯ в транзакції перемикання. Рішення
            // «що рахувати» (`ApprovalsAsync`, `RefusedPeriodsAsync`) ухвалено на старті
            // документа, а методологічна фаза триває хвилини: подання аркуша чи закриття
            // періоду в цьому вікні інакше мовчки підмінило б числа поданого/затвердженого
            // аркуша (живе посилання, `SubmitSheetHandler`) або записало б у закритий період.
            //
            // ⛔ Y1-02: «аркуш подається» (`EnterEditNoWaitAsync` на 2-му й далі аркуші, X6-02) минає
            // за секунди. Повторюється лише КОРОТКА транзакція перемикання — методології вже
            // пораховано, і ретрай усієї задачі перерахував би їх заново саме в пік дедлайну. Відмова
            // відкочує перемикання цілком (перевірка — перша в транзакції), тож повтор безпечний.
            // Вичерпано — задача відкладається (нижче, `catch`), а не падає.
            // ✎ W15z M7 (огляд b11 №3): межа входів — ДО перемикання актуальності (актуальний прогін без межі лише тримав би
            // позначку). Не цілком перерахований період — min з межею попереднього актуального прогону; невідома — NULL.
            if (request.DocumentId > 0)
            {
                foreach (var (period, (run, runProfile)) in periodRuns)
                {
                    var partial = partialAll || !fullPeriods.Contains(period);
                    if (partial)
                    {
                        runProfile.RecordSheets(SheetMoments.AfterPartialRun(
                            previousRuns.GetValueOrDefault(period), calculatedSheets.GetValueOrDefault(period) ?? ReadOnlyDictionary<int, bool>.Empty, run.StartedAt));
                        runProfile.RecordNumbersSince(NumbersSinceAfter(
                            request, previousRuns.GetValueOrDefault(period), run.StartedAt, formulaPeriods.Contains(period), leftOut.GetValueOrDefault(period) ?? []));
                    }

                    // F130: this run replaces the one an approved number of the year is known from.
                    if (hasApprovedMonth
                        && await NumbersBeforeApprovalAsync(request, period, previousRuns.GetValueOrDefault(period), ct)
                            .ConfigureAwait(false) is { } beforeApproval)
                    {
                        runProfile.RecordNumbersBeforeApproval(beforeApproval);
                    }

                    var watermark = EffectiveInputsWatermark(
                        inputsWatermark, partial, previousInputsWatermarks.GetValueOrDefault(period));

                    // ✎ P-1123-20: стан джерел — той самий принцип: неповний період лишає стан попереднього актуального.
                    var state = partial
                        ? await PartialSourceStateAsync(
                                request, period, previousSourceStates.GetValueOrDefault(period),
                                formulaPeriods.Contains(period) ? sourceStates : null, leftOut, ct)
                            .ConfigureAwait(false)
                        : sourceStates;

                    // Review MED-1(b): all in one statement per run (a known value only; an unknown one leaves the column).
                    runProfile.RecordFirstRun(await PartialRunInheritance
                        .ApplyAsync(db, run.Id, previousRunIds.GetValueOrDefault(period), partial, watermark, state, ct, monthRouter is { AllVersions: true })
                        .ConfigureAwait(false));
                }
            }

            await ReadUnwritableMonthsAsync(request, ct).ConfigureAwait(false);
            var unchangedPeriods = new HashSet<int>();
            var monthChanges = new Dictionary<int, MonthChange>();
            var mayBeRead = periodRuns.Count > 0 && await MayBeReadAsync(request, ct).ConfigureAwait(false);
            foreach (var (period, (run, profile)) in periodRuns)
            {
                var guards = completionGuards.GetValueOrDefault(period) ?? [];
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        // ✎ Позначка після подання: зміни результатів — у набір прогону ЛИШЕ після коміту перемикання. Спроба,
                        // яку відкочено (повтор транзакції, скасування посеред неї), набору не чіпає: інакше аварійний запис
                        // позначок (FlushSubmittedMarksAsync) позначив би аркуш, чиї числа так і не змінилися.
                        var periodResultChanges = new SubmittedSheetChanges();

                        // ✎ fx-s1 review MED: the period's run reproduced the previous numbers (S1 mark written) — its readers
                        // need no pass. Reset per attempt: a rolled-back attempt's mark is gone.
                        var periodUnchanged = false;

                        // integ-recalc-atomic-visibility: what this attempt wrote of the period's deferred formulas.
                        FormulaWriteOutputs? formulaOutputs = null;
                        var waitingParts = _waitingParts;

                        // Review LOW-3: a newer run of the document is already current - this switch is refused as
                        // superseded, and its (older) formulas are discarded, not written over the newer state.
                        var formulasSuperseded = false;

                        // H20: every row came out as the present run holds it, so that run stays.
                        var presentStays = false;
                        var verdictsOfAttempt = new List<string>();
                        IReadOnlyList<RecalcIntentTicket> leftToDo = [];
                        IReadOnlyList<(int SheetDefId, long? SheetCopyId, bool OnlyYearTotal)> closedOfFormulas = [];
                        await runs
                            .CompleteAsync(
                                run.Id, profile, ct, carryOvers.GetValueOrDefault(period),
                                async token =>
                                {
                                    periodUnchanged = false;
                                    formulaOutputs = null;
                                    formulasSuperseded = false;
                                    presentStays = false;
                                    verdictsOfAttempt.Clear();
                                    leftToDo = [];
                                    closedOfFormulas = [];
                                    var pendingFormulas = deferredFormulas?.HasPending(period) == true;

                                    // ⛔ Review MED-2 (AN-139, X6-02): the formulas take the document structure - first, while
                                    // nothing is held, then the sheets (guards below, then the formula sheets without waiting).
                                    // Before, the guards held their sheets and the formula write then queued for the structure
                                    // behind a version move: submit (structure S, its sheet X) -> switch -> move -> submit.
                                    if (pendingFormulas && sheetGate is not null)
                                    {
                                        await sheetGate
                                            .EnterStructureForPeriodAsync(request.DocumentId, exclusive: false, period, token)
                                            .ConfigureAwait(false);
                                    }

                                    // All sheets that decide about the results of the year, the run's own among them, in one pass.
                                    var heldSheets = yearHolds.TryGetValue(period, out var holds)
                                        ? await GuardYearResultsAsync(period, guards, holds, request, token).ConfigureAwait(false)
                                        : new HeldSheetStates();

                                    await GuardSheetsAsync(period, guards, request, heldSheets, token).ConfigureAwait(false);

                                    // The month: read and held once per switch, after the last sheet that is waited for - the
                                    // formula write calls it between its sheets and its cells, otherwise it runs below.
                                    var monthHeld = false;
                                    async Task HoldMonthOnceAsync(CancellationToken t)
                                    {
                                        if (!monthHeld)
                                        {
                                            await HoldMonthAsync(projectId, period, guards, request, t).ConfigureAwait(false);
                                            await RefuseIfApprovedLaterAsync(request, period, t).ConfigureAwait(false);
                                            monthHeld = true;
                                        }
                                    }

                                    if (pendingFormulas
                                        && await NewerCurrentRunAsync(projectId, request.DocumentId, period, run.Id, token)
                                            .ConfigureAwait(false))
                                    {
                                        formulasSuperseded = true;
                                        pendingFormulas = false;
                                    }

                                    // integ-recalc-atomic-visibility: the period's formulas - in this transaction, after the
                                    // gates and before the change checks, carry-over and the switch (one publication per month).
                                    if (pendingFormulas)
                                    {
                                        var attemptOutputs = new FormulaWriteOutputs { StartedAt = run.StartedAt };
                                        await formulas.ApplyDeferredAsync(
                                                deferredFormulas!, period, attemptOutputs, token, HoldMonthOnceAsync,
                                                sheetsHeld: sheetGate is not null && guards.Any(g => g.Sheets.Count > 0))
                                            .ConfigureAwait(false);
                                        formulaOutputs = attemptOutputs;
                                        if (attemptOutputs.ChangedColumns.Count > 0)
                                        {
                                            stepFormulasChanged = true;
                                            await MarkSheetsBehindAsync(
                                                    request, period, attemptOutputs.ChangedColumns, chain,
                                                    YearInMemoryOf(chainScope, request, period), token)
                                                .ConfigureAwait(false);
                                        }
                                    }

                                    await HoldMonthOnceAsync(token).ConfigureAwait(false);

                                    // F419: a number of the year that stays for an approved month keeps the mark of its registry.
                                    var beforeKept = formulaOutputs is { KeptYearNumbers: true }
                                        ? await Persistence.KeptYearNumbers.HoldBackAsync(db, run.Id, token).ConfigureAwait(false)
                                        : null;
                                    profile.RecordKeptNumbers(beforeKept is null ? null : run.StartedAt, beforeKept);

                                    // ✎ B79: після воріт (стан аркушів уже під блокуванням) і ДО переносу й перемикання —
                                    // поки є з чим порівнювати.
                                    var attemptChanges = new SubmittedSheetChanges();
                                    var changedNumbers = new ChangedNumbers();
                                    var goneResults = new Dictionary<long, List<GoneResult>>();
                                    IReadOnlyList<MonthNumbers.ResultColumn>? switchedColumns = null;
                                    async Task<IReadOnlyList<MonthNumbers.ResultColumn>> SwitchedColumnsOnceAsync()
                                        => switchedColumns ??= await SwitchedColumnsAsync(request.DocumentId, period, guards, token).ConfigureAwait(false);

                                    // H20: before the first comparison of the two runs. A column that begins or stops to show a result is written
                                    // down from the results of the new run, so that run must have them.
                                    presentStays = await runs
                                        .SettleUnchangedAsync(
                                            run.Id, async _ => (await SwitchedColumnsOnceAsync().ConfigureAwait(false)).Count == 0, token)
                                        .ConfigureAwait(false);
                                    if (presentStays)
                                    {
                                        goneResults[request.DocumentId] = [];
                                    }
                                    else
                                    {
                                        await ResultChangesAsync(
                                                run.Id, period, guards, attemptChanges, changedNumbers, submittedChanges, goneResults, token)
                                            .ConfigureAwait(false);
                                    }

                                    // The new run has no rows of its own then: every number of the year would count as vanished.
                                    if (!presentStays && yearHolds.TryGetValue(period, out var ofYear))
                                    {
                                        await YearResultChangesAsync(run.Id, period, ofYear, request, heldSheets, attemptChanges, changedNumbers, token)
                                            .ConfigureAwait(false);
                                        await CarryOverHeldStepsAsync(run.Id, period, ofYear, token).ConfigureAwait(false);
                                    }

                                    foreach (var (month, ofMonth) in changedNumbers)
                                    {
                                        await SubmittedSheetResultNote.WriteAsync(db, clock.UtcNow, month, ofMonth, token).ConfigureAwait(false);
                                    }

                                    periodResultChanges = attemptChanges;

                                    // After the carry-over, asked for at most once per attempt.
                                    IReadOnlyList<ChangedResultScope>? stepResults = presentStays ? [] : null;
                                    async Task<IReadOnlyList<ChangedResultScope>> StepResultsAsync()
                                        => stepResults ??= await StepResultChangesAsync(run.Id, period, guards, goneResults, token).ConfigureAwait(false);

                                    // ✎ S1: did the step change its numbers — while the old results are still current (before the
                                    // switch). Unchanged: the run records the run whose numbers it reproduced (NumbersChangedRunId),
                                    // so the planner's "owner is newer than reader" rule does not wake readers for it.
                                    // ✎ fx-s1: also the single-period reader pass (MarksSinglePeriod).
                                    // Review MED-1(b): an in-process chain plans the whole year (or a cascade's months) up front,
                                    // as main's year job - the comparison only where the step may extend the plan.
                                    if (request.DocumentId > 0
                                        && ((chain && stepPeriod == period && (!inProcessChain || extendAfterStep is not null))
                                            || (MarksSinglePeriod(request, chain) && request.PeriodKey == period)))
                                    {
                                        stepNumbersChanged = stepFormulasChanged
                                            || (await StepResultsAsync().ConfigureAwait(false)).Count > 0
                                            || (await SwitchedColumnsOnceAsync().ConfigureAwait(false)).Count > 0;
                                        periodUnchanged = stepNumbersChanged == false
                                            && await MarkNumbersUnchangedAsync(db, run.Id, request.DocumentId, period, token)
                                                .ConfigureAwait(false) > 0;
                                    }

                                    var recorded = await MarkReaderMonthsAsync(
                                            request, period, run.Id, guards, formulaOutputs?.ChangedColumns ?? [], StepResultsAsync,
                                            SwitchedColumnsOnceAsync, YearInMemoryOf(chainScope, request, period), token)
                                        .ConfigureAwait(false);
                                    if (carryOvers.ContainsKey(period))
                                    {
                                        await RecordForApprovedSheetsAsync(
                                                request, period, run.Id, guards, StepResultsAsync, SwitchedColumnsOnceAsync, goneResults, recorded, token)
                                            .ConfigureAwait(false);
                                    }

                                    // perf-chain-only-months-that-read-changes: what this run changes, while the previous one is current.
                                    if (monthSetups.TryGetValue(period, out var setup))
                                    {
                                        monthChanges[period] = await RecordMonthChangesAsync(
                                                run.Id, request.DocumentId, period, previousRunIds.GetValueOrDefault(period), profile, StepResultsAsync,
                                                guards, goneResults, carryOvers.GetValueOrDefault(period), setup, token)
                                            .ConfigureAwait(false);
                                    }

                                    waitingParts = await SettleWaitingPartsAsync(
                                            request, projectId, period, run.Id, presentStays ? previousRunIds[period]!.Value : run.Id, token)
                                        .ConfigureAwait(false);

                                    // The month is judged as it was before this run. Afterwards the present run says something else.
                                    if (presentStays && LaterMonths == UnreadChanges.Watch
                                        && monthChanges.TryGetValue(period, out var changeOfPresent))
                                    {
                                        await WatchLaterMonthAsync(
                                                request, period, changeOfPresent, openPeriods, chain, inputsWatermark, verdictsOfAttempt, token)
                                            .ConfigureAwait(false);
                                    }

                                    if (formulaOutputs is { ChangedColumns.Count: > 0 } written && submittedChanges.IsInputClosed(request.DocumentId, period))
                                    {
                                        closedOfFormulas = await SubmittedSheetRecalcLog
                                            .InputClosedScopesAsync(db, request.DocumentId, period, written.ChangedColumns, token)
                                            .ConfigureAwait(false);
                                    }

                                    leftToDo = await StoreSwitchedMonthAsync(
                                            request, period, run.Id, previousRunIds.GetValueOrDefault(period),
                                            mayBeRead && (!presentStays || formulaOutputs?.ChangedColumns.Count > 0), attemptChanges, formulaOutputs,
                                            closedOfFormulas, token)
                                        .ConfigureAwait(false);
                                },
                                purgeLater: supersededRuns)
                            .ConfigureAwait(false);
                        _waitingParts = waitingParts;
                        switched.Add(period);
                        switchedMonths.AddRange(leftToDo);
                        if (presentStays)
                        {
                            // The run of this calculation is gone; what follows is written to the one that stayed.
                            stayedRuns[run.Id] = previousRunIds[period]!.Value;
                            laterMonths.AddRange(verdictsOfAttempt);
                        }
                        submittedChanges.UnionWith(periodResultChanges);
                        if (periodUnchanged)
                        {
                            unchangedPeriods.Add(period);
                        }

                        if (formulasSuperseded)
                        {
                            deferredFormulas!.Committed(period);
                        }

                        if (formulaOutputs is not null)
                        {
                            deferredFormulas!.Committed(period);
                            await FormulasWrittenAsync(request, period, formulaOutputs, submittedChanges, chain, yearVersions, ct, closedOfFormulas)
                                .ConfigureAwait(false);
                        }

                        if (LaterMonths == UnreadChanges.Watch && !formulasSuperseded && !presentStays
                            && monthChanges.TryGetValue(period, out var monthChange))
                        {
                            await WatchLaterMonthAsync(request, period, monthChange, openPeriods, chain, inputsWatermark, laterMonths, ct)
                                .ConfigureAwait(false);
                        }

                        break;
                    }
                    catch (ConcurrencyConflictException busy)
                        when (attempt < CompletionBusyAttempts && FormulaRecalculationJob.IsSheetBeingSubmitted(busy))
                    {
                        await Task.Delay(CompletionBusyDelay, ct).ConfigureAwait(false);
                    }
                }
            }

            // integ-recalc-atomic-visibility: a period with formulas but without a methodology run (nothing to switch) - its
            // formulas are written now, after every switched period, as before in their own transaction per view.
            if (deferredFormulas is not null)
            {
                foreach (var period in deferredFormulas.PendingPeriods)
                {
                    var outputs = new FormulaWriteOutputs { StartedAt = startedAt };

                    // «Approved too» with a moment: the month and the approvals are read again with the sheets held, as in a switch.
                    Func<CancellationToken, Task>? hold = request is { IncludeApproved: true, OverrideConfirmedAt: not null }
                        ? async token =>
                        {
                            await HoldMonthAsync(projectId, period, [new SheetGuard(request.DocumentId, [], [])], request, token)
                                .ConfigureAwait(false);
                            await RefuseIfApprovedLaterAsync(request, period, token).ConfigureAwait(false);
                        }
                        : null;
                    using (readerMonths?.FollowFormulasOfRun(lease?.Current?.JobId, [period], YearInMemoryOf(chainScope, request, period)))
                    {
                        await formulas.ApplyDeferredAsync(deferredFormulas, period, outputs, ct, hold).ConfigureAwait(false);
                    }

                    deferredFormulas.Committed(period);
                    if (outputs.ChangedColumns.Count > 0)
                    {
                        stepFormulasChanged = true;
                        await MarkSheetsBehindAsync(request, period, outputs.ChangedColumns, chain, YearInMemoryOf(chainScope, request, period), ct)
                            .ConfigureAwait(false);
                    }

                    await FormulasWrittenAsync(request, period, outputs, submittedChanges, chain, yearVersions, ct).ConfigureAwait(false);
                }
            }

            // ✎ PERF-01 (D-564a, огляд H2): межа журналу комірок у мить завершення — ще під локом документа. Кожен запис комірки
            // документа ПІСЛЯ цього прогону (каскад формул з іншого місяця бере той самий лок) отримає більший Id: планувальник
            // кнопки року порівнює Id, а не годинники Api і воркера. Збій тут лишає NULL — місяць буде порахований (безпечно).
            if (request.DocumentId > 0)
            {
                foreach (var (_, (run, _)) in periodRuns)
                {
                    // A journal that never had a row: IDENT_CURRENT is already 1, the id the first row will get - it would count as seen.
                    await db.Database
                        .ExecuteSqlAsync(
                            $"""
                             UPDATE calc.CalculationRun
                                SET CellChangeWatermark = CASE WHEN EXISTS (SELECT 1 FROM aud.CellChange)
                                                               THEN CAST(IDENT_CURRENT('aud.CellChange') AS bigint) ELSE 0 END
                              WHERE Id = {stayedRuns.GetValueOrDefault(run.Id, run.Id)}
                             """,
                            ct)
                        .ConfigureAwait(false);
                }
            }

            // ✎ Огляд M1 (PSS-06): період, який цей прогін СПРАВДІ порахував (і він уже актуальний), — запарковані на нього
            // закриваються тут і лише тут. Решту запаркованих поверне в чергу кінець задачі: свого результату вони не
            // отримали, тож хай рахують і звітують самі.
            if ((chain ? stepPeriod : request.DocumentId > 0 ? request.PeriodKey : null) is { } computed)
            {
                await SettleParkedAsync(request.DocumentId, computed, ct).ConfigureAwait(false);
            }

            // ✎ PERF-01 (D-564a, review H1) + S1: a plan narrower than the year — later months that read the step's computed numbers
            // join the plan (CrossReadsAsync), but only if the step really changed numbers (formulas or methodology results).
            if (extendAfterStep is { } moved && LaterMonths == UnreadChanges.Skip && request.CascadePeriods is not null && !request.ForceFull)
            {
                var behind = await LaterMonthsThatReadChangesAsync(
                        request.DocumentId, moved.Step, [.. moved.Open.Where(q => q > moved.Step && !remaining.Contains(q))], ct)
                    .ConfigureAwait(false);
                remaining = [.. remaining.Union(behind).Order()];
                chainProgress!.Total = chainProgress.Done + 1 + remaining.Count;
            }
            else if (extendAfterStep is { } extend && (stepNumbersChanged ?? stepFormulasChanged))
            {
                remaining = await ExtendWithLaterReadersAsync(request.DocumentId, extend.Step, extend.Open, remaining, ct)
                    .ConfigureAwait(false);
                chainProgress!.Total = chainProgress.Done + 1 + remaining.Count;
            }

            // ✎ LAND-YEAR L2b: читач (скрипт, колонка Calculated чужого місяця) порахований від результатів періоду-власника,
            // який цей же прогін перераховував: «актуальними» результати стають лише на перемиканні вище, тож читач бачив
            // ПОПЕРЕДНІ числа власника (як і формули з [Period:#k], WW-03). Другий прохід — coalesced-задача періоду-читача
            // після перемикання; вона читає вже нові числа (ForeignOwnerPass); її читачів ставить EnqueueReadersOfPassAsync.
            // ✎ PSS-04 / огляд M3: у ланцюжку періоди стають актуальними по одному, тож читач читає вже нові числа РАНІШИХ
            // власників. Читач ПІЗНІШОГО власника ланцюжка (ще не перерахованого) й читачі поза рештою ланцюжка (MS) отримують
            // прохід ОДРАЗУ, на цьому кроці: прохід стоїть у FIFO за ланцюжком (крок зберігає своє місце), тож іде після
            // нього, а скасований чи провалений посеред року ланцюжок не лишає вже актуальних місяців без проходу.
            if (chain && jobs is not null && !request.ForeignOwnerPass)
            {
                foreach (var reader in foreignOwnerReads
                             .Where(r => r.Owners.Any(remaining.Contains))
                             .Select(r => r.Period)
                             .Distinct()
                             .Order())
                {
                    await EnqueueReaderPassAsync(request, request.DocumentId, reader, ct).ConfigureAwait(false);
                }
            }
            else
            {
                await EnqueueForeignOwnerReadersAsync(request, scopeByDocument, foreignOwnerReads, ct).ConfigureAwait(false);
            }

            // ✎ MS: прогін лише періоду-власника (кнопка «Перерахувати» місяця) не рахував читачів інших періодів — вони
            // лишилися б зі старими числами власника. Читачів визначають матеріалізовані дані (calc.MethodologyReadTable,
            // прив'язки, роутер місяців), нової таблиці-індексу немає. У ланцюжку — без читачів із РЕШТИ ланцюжка: їх
            // порахують пізніші кроки вже з новими числами власника.
            // ✎ fx-s1 review MED (1000 users): a period whose run reproduced the previous numbers (S1 mark) wakes no readers —
            // before, every press queued up to 11 reader passes for an unchanged owner.
            await EnqueueOwnerPeriodReadersAsync(
                    request, ChangedOwnerScope(scopeByDocument, request.DocumentId, unchangedPeriods), ct,
                    inProcessChain ? InProcessChainMonths(request, stepPeriod, remaining) : chain ? remaining : null,
                    chainScope?.OutsideReaders, LaterMonths == UnreadChanges.Skip
                        ? monthChanges.ToDictionary(c => c.Key, c => c.Value.Columns)
                        : null)
                .ConfigureAwait(false);
            if (request is { ForeignOwnerPass: true, PeriodKey: { } passed, DocumentId: > 0 })
            {
                await EnqueueReadersOfPassAsync(request, passed, ct).ConfigureAwait(false);
            }

            // ✎ UAT-recalc-ux: журнал аркушів — пропущені затверджені й перераховані подані (журнал змін + повідомлення
            // задачі). Після перемикання: записується лише те, що справді стало актуальним.
            // ✎ B79: поданий аркуш — лише якщо прогін змінив у ньому хоч одне число (`submittedChanges`).
            var sheetLog = await SheetLogAsync(
                    request, scopeByDocument, submittedChanges, ct, blockedReaders, sheetLogged, chainScope?.ApprovedStatePeriods)
                .ConfigureAwait(false);
            submittedMarksWritten = true;

            // L-4: «No matching rule … row N». Не помилка й не відмова - решта рядків уже
            // пораховано; це слід у повідомленні задачі, щоб рядок без правила не зник мовчки.
            if (unmatchedRows.Count > 0)
            {
                await progress
                    .ReportAsync(100, JobProgressMessageCodec.Encode(lastIssue = NoMatchingRuleEnvelope(unmatchedRows)), ct)
                    .ConfigureAwait(false);
            }

            // L2-6: правило категорії не дало ключа окремим рядкам - відхилено лише їх, документ
            // порахований; номери рядків (без значень і назв колонок) у повідомленні задачі.
            if (rejectedRows.Count > 0)
            {
                await progress
                    .ReportAsync(100, JobProgressMessageCodec.Encode(lastIssue = CategoryRuleRejectedEnvelope(rejectedRows)), ct)
                    .ConfigureAwait(false);
            }

            // AN-180: рядки без значення через відсутні входи формул (проблема MissingInputs) - номери рядків у
            // повідомленні задачі, щоб тихого нуля не було й тут; колонки до заповнення - у банері над сіткою.
            if (missingInputRows.Count > 0)
            {
                await progress
                    .ReportAsync(100, JobProgressMessageCodec.Encode(lastIssue = MissingInputsEnvelope(missingInputRows)), ct)
                    .ConfigureAwait(false);
            }

            // G14: привʼязана методологія без опублікованої версії - попередження, а не відмова.
            if (skippedUnpublished.Count > 0)
            {
                await progress
                    .ReportAsync(100, JobProgressMessageCodec.Encode(lastIssue = UnpublishedMethodologyEnvelope(skippedUnpublished)), ct)
                    .ConfigureAwait(false);
            }

            if (remaining.Count == 0)
            {
                ReportLaterMonths(request.DocumentId, laterMonths);
                await KeepLaterMonthsAsync(request.DocumentId, laterMonths, ct).ConfigureAwait(false);
            }

            // ✎ UAT-recalc-ux: підсумок журналу аркушів — ОСТАННІМ повідомленням задачі (сторінка задач показує його);
            // поіменний перелік — у журналі змін (`SheetRecalc`).
            JobProgressMessageEnvelope? sheetLogEnvelope = sheetLog.Skipped + sheetLog.RecalculatedSubmitted > 0
                ? new JobProgressMessageEnvelope(
                    "jobs.recalcSheetLog",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["skipped"] = sheetLog.Skipped.ToString(CultureInfo.InvariantCulture),
                        ["recalculatedSubmitted"] = sheetLog.RecalculatedSubmitted.ToString(CultureInfo.InvariantCulture),
                    })
                : null;

            // ✎ PERF-01 (D-564a): останній крок ланцюжка, план якого пропустив незмінні місяці, — підсумок «пропущено незмінні»
            // (з підсумком журналу аркушів усередині): людина бачить, ЩО не перераховано і чому.
            var outcome = sheetLogEnvelope;
            if (chain && remaining.Count == 0 && chainDecision is { Skipped.Count: > 0 } decided)
            {
                if (logger is not null && logger.IsEnabled(LogLevel.Information))
                {
                    var skippedText = string.Join(',', decided.Skipped);
                    LogSkippedUnchanged(logger, request.DocumentId, skippedText);
                }

                outcome = SkippedUnchangedEnvelope(decided.Skipped, sheetLogEnvelope);
            }

            if (chain && remaining.Count == 0 && refusedMonths.Length > 0)
            {
                // The calculation issue reported above stays readable inside this summary (review L3).
                outcome = RefusedMonthsEnvelope(
                    refusedMonths, outcome ?? lastIssue, await DocumentNameAsync(db, request.DocumentId, ct).ConfigureAwait(false));
            }

            if (_monthsInCircle.Count > 0)
            {
                outcome = MonthsInCircleEnvelope(_monthsInCircle, outcome);
            }

            summary = outcome;
            if (outcome is not null)
            {
                await progress.ReportAsync(100, JobProgressMessageCodec.Encode(outcome), ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // ⛔ L1b / D4 (стенд Land 21.11): скасування (POST /jobs/{id}/cancel, межа тривалості, зупинка служби) — за
            // станом ТОКЕНА, а не типом винятку (драйвер посеред запиту кидає SqlException «Operation cancelled by user»,
            // див. JobWorker L2-01). Доти прогони кроку лишалися `Running` до AbandonedWorkSweeper (2 год): гілка нижче
            // OCE не бачила, а SqlException вела в маркування токеном, що вже скасований. Закриваємо тут, без токена.
            using var deadline = new CancellationTokenSource(FlushMarksTimeout);
            await CloseCancelledRunsAsync(periodRuns.Values.Select(entry => entry.Run).Append(yearRun)).ConfigureAwait(false);
            var marked = submittedMarksWritten
                || await FlushSubmittedMarksAsync(request, submittedChanges, deadline.Token).ConfigureAwait(false);
            if (await TellAfterInterruptionAsync(request, scopeByDocument, switched, supersededRuns, chainScope, deadline.Token)
                    .ConfigureAwait(false) && marked)
            {
                await CloseAfterInterruptionAsync(switchedMonths, deadline.Token).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ⛔ Трекер очищається ПЕРЕД повторним записом. `EcrDbContext` тут
            // — ТОЙ САМИЙ скоуп-інстанс, яким `QuartzJobAdapter` пише
            // `itg.JobProgress` (`JobProgressStore`, той самий DI-скоуп): якщо
            // лишити в трекері сутність, чий `INSERT` щойно провалився,
            // НАСТУПНЕ `SaveChangesAsync` — навіть чуже, запис прогресу в
            // `itg.JobProgress` — повторно спробує вставити той самий
            // зіпсований рядок і провалиться теж. Тоді `QuartzJobAdapter`
            // не зможе позначити задачу `Failed`, і вона лишиться `Running`
            // назавжди — це і є справжня причина «задача висить 0 %»
            // (директива №09 §1.3), а не сам факт «catch не викликається».
            db.ChangeTracker.Clear();

            // Прогін позначається `Failed` лише якщо його `INSERT` УСПІШНО
            // відбувся (`run.Id` призначений базою): позначати нема чого,
            // якщо самого рядка в базі немає.
            //
            // ⚠ Прогонів тут може бути кілька (по одному на період): позначаються
            // вставлені й НЕ завершені. Уже завершений прогін періоду став
            // актуальним і зняв актуальність із попереднього — позначити його
            // `Failed` означало б лишити той період без актуальних результатів.
            var started = periodRuns.Values
                .Select(entry => entry.Run)
                .Append(yearRun)
                .OfType<Domain.Entities.Calculations.CalculationRun>()
                .Where(run => run.Id > 0 && run.Status == "Running" && !stayedRuns.ContainsKey(run.Id))
                .ToList();

            if (started.Count > 0)
            {
                // ⛔ SEC (TIER2): `calc.CalculationRun.ErrorMessage` читає клієнт (результати,
                // журнал прогонів). Сирий `ex.Message` довільного винятку (БД, файл, мережа)
                // туди не йде: власний виняток продукту — його текст, решта — код каталогу +
                // кореляція; повний виняток лишається в журналі сервера (його кидає далі
                // `throw;` нижче, плюс запис тут із тією ж кореляцією).
                var correlationId = SafeErrorText.NewCorrelationId();
                if (!SafeErrorText.IsOwn(ex))
                {
                    LogRecalculationFailed(logger ?? NullLogger<RecalculationJob>.Instance, correlationId, ex);
                }

                var errorText = SafeErrorText.For(ex, correlationId, "the recalculation");
                foreach (var run in started)
                {
                    db.CalculationRuns.Attach(run);
                    run.Complete("Failed", clock.UtcNow, profileJson: null, errorMessage: errorText);
                }

                // ⛔ Маркування `Failed` — другорядне: якщо й воно впало (зупинка бази стоїть і тут: той самий
                // `-2`/1205), початковий виняток НЕ губиться і НЕ підміняється — інакше новий `SqlException` пішов би
                // повз `SqlStallClassifier` нижче просто в `JobRetryPolicy` (30/60/120 с), і відкладення
                // (пріоритет) не відбулось би. Прогони лишаються `Running`: повтор/відкладення створить нові, а
                // завислі закриє наступне очищення прогонів.
                try
                {
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                }
                catch (Exception markFailure) when (markFailure is not OperationCanceledException)
                {
                    db.ChangeTracker.Clear();
                    LogMarkFailedFailed(
                        logger ?? NullLogger<RecalculationJob>.Instance, request.DocumentId, started.Count, markFailure);
                }
            }

            // ✎ Позначка після подання: закомічені зміни поданих аркушів — і при відкладенні, і при збої (повтор задачі
            // змін уже не побачить).
            using var deadline = new CancellationTokenSource(FlushMarksTimeout);
            var marked = submittedMarksWritten
                || await FlushSubmittedMarksAsync(request, submittedChanges, deadline.Token).ConfigureAwait(false);
            if (await TellAfterInterruptionAsync(request, scopeByDocument, switched, supersededRuns, chainScope, deadline.Token)
                    .ConfigureAwait(false) && marked)
            {
                await CloseAfterInterruptionAsync(switchedMonths, deadline.Token).ConfigureAwait(false);
            }

            // ⛔ Y1-02: «аркуш подається» (фаза формул — `RecalculationService.EnterSheetsAsync`, або
            // вичерпані повтори перемикання вище) — не провал і не ретрай: `JobRetryPolicy` дає лише
            // 30/60/120 с, що вичерпалось би за годину дедлайну, і прогін лишився б `Failed`, а
            // методології — застарілими (`staleMethodologyResults` блокує наступне «Подати»). Як і
            // `FormulaRecalculationJob`: задача повертається в чергу, не рахуючи спроби (межа —
            // `JobDeferral.MaxDeferral`). Незавершені прогони вже позначено вище — повтор створить нові.
            if (ex is ConcurrencyConflictException busy && FormulaRecalculationJob.IsSheetBeingSubmitted(busy))
            {
                throw new JobDeferredException(RecalculationDocumentLock.DeferDelay, busy.Message);
            }

            // ⛔ F1 (WW-02): `ECR-DOC-4091` «lockTimeout» (SqlException 1222 після `SET LOCK_TIMEOUT` запису комірок)
            // — стан зайнятості, а не вердикт про дані: чужа довга операція чи сусідні прогони, що ескалювали
            // блокування, мине. Раніше він ішов у `JobRetryPolicy` (3 ретраї, 30+60+120 с) і задача падала
            // `Failed` із застарілими числами в документі (70 із 91 після переносу версії). Тепер — відкладення
            // без спроби ретраю, потік і слот вільні; стеля — `JobDeferral.MaxDeferral`, після неї `Failed` із
            // конвертом «ресурс зайнятий» (причина видна), а кнопка «Перерахувати» проєкту лишається повтором.
            if (RecalculationDocumentLock.IsLockWaitTimeout(ex))
            {
                throw RecalculationDocumentLock.LockWaitDeferral(ex, request.DocumentId);
            }

            // ⛔ Зупинка бази (15.10, EcrLandUi): автоприріст файлу `Ecr_hot` стояв 71 с, `SqlException -2`
            // (CommandTimeout) вистрілив у трьох прогонах одночасно, і три задачі пішли в `JobRetryPolicy`
            // (30/60/120 с) — по собі лишились `Failed`-прогони. Таймаут команди й жертва дедлока (1205) — як і
            // 1222 вище, стан бази, що минає, а не вердикт про дані: відкладення без спроби ретраю, слот і
            // applock вільні. Стеля та сама — `JobDeferral.MaxDeferral` (30 хв від першого відкладення); після
            // неї задача `Failed` з конвертом «ресурс зайнятий» (нескінченного відкладення немає), а систематичний
            // таймаут стає видимим. Незавершені прогони вже позначено `Failed` вище, повтор створить нові.
            if (SqlStallClassifier.Find(ex) is { } stall)
            {
                var stallDelay = RecalculationDocumentLock.LockWaitDeferDelay(request.DocumentId);

                // Оператор бачить SQL-таймаут (-2/1205) у журналі, а не лише «ресурс зайнятий» після стелі.
                LogSqlStallDeferred(
                    logger ?? NullLogger<RecalculationJob>.Instance, request.DocumentId, stall.Number, stallDelay);

                throw new JobDeferredException(
                    stallDelay,
                    "Database stalled (command timeout or deadlock victim); recalculation deferred.",
                    RecalculationDocumentLock.Resource(request.DocumentId));
            }

            // ✎ PERF-06 (D-566, огляд F1): крок ланцюжка каскаду впав — решта плану (з дописаними злиттям місяцями й пізнішими
            // читачами) їде з винятком; якщо провал остаточний (без ретраю), виконавець ставить її новою задачею каскаду на ту
            // саму ціль, а рядок цієї — Failed з місяцем провалу (JobFailureFollowUp). Повтор кроку (транзієнтний збій) іде з
            // payload як є. Сам місяць провалу — у новій задачі немає: його прогін Failed (видно в журналі прогонів), а
            // детерміновану помилку повтор не виправить.
            if (chain && request.CascadePeriods is not null && stepPeriod is { } failedStep)
            {
                // Months may be left out: the plan never held the readers of this step, they join only after a successful one.
                var behind = LaterMonths == UnreadChanges.Skip && !request.ForceFull
                    ? await LaterReadersOfFailedStepAsync(request.DocumentId, failedStep, openPeriods, ct).ConfigureAwait(false)
                    : [];
                int[] rest = [.. remaining.Concat(request.CascadeAppend ?? []).Concat(behind).Where(p => p != failedStep).Distinct().Order()];
                if (rest.Length > 0)
                {
                    JobFailureFollowUp.Attach(
                        ex, JsonSerializer.Serialize(CascadeFollowUpRequest(request, rest), PayloadOptions), failedStep, rest);
                }
            }

            throw;
        }

        // ПРД-13 (НФ-8.6.4): вимір ПІСЛЯ завершення — лише читає годинник, логіки перерахунку не торкається.
        // Провалена задача сюди не доходить: тривалість до відмови не є тривалістю перерахунку.
        // ✎ PSS-04 / огляд M2: ланцюжок — один вимір після ОСТАННЬОГО кроку: сума часу РОБОТИ кроків (ChainElapsedMs),
        // без очікувань у черзі між ними — інакше річний розклад давав би хибне «понад бюджет» і Degraded на /health/ready.
        var chainContinues = chain && remaining.Count > 0;
        var worked = TimeSpan.FromMilliseconds(request.ChainElapsedMs ?? 0) + (clock.UtcNow - stepStartedAt);
        try
        {
            if (budget is not null && !chainContinues)
            {
                await budget
                    .ObserveAsync(projectId, request.DocumentId, fullYear: request.PeriodKey is null, worked, progress, ct)
                    .ConfigureAwait(false);
            }

            // B179 L2: після УСПІШНОГО прогону — документи й періоди, які він рахував (провалений сюди не доходить); ланка —
            // з постановки залежного (ланцюжок документів-джерел).
            // ✎ PSS-04: у ланцюжку — після КОЖНОГО кроку: період уже актуальний, залежні від нього не чекають решти року.
            if (completionHook is not null && scopeByDocument.Count > 0)
            {
                var completed = await CompletedForHookAsync(request, scopeByDocument, supersededRuns, chainScope, ct).ConfigureAwait(false);
                await completionHook.OnSucceededAsync(completed, request.SourceHop, ct).ConfigureAwait(false);
                if (completionHook.QueueingFailed && !chainContinues)
                {
                    await DependentsNotQueued
                        .ReportAsync(
                            progress,
                            summary,
                            request.DocumentId > 0
                                ? await DocumentNameAsync(db, request.DocumentId, ct).ConfigureAwait(false)
                                : string.Join(", ", completed.Keys.Order()),
                            ct)
                        .ConfigureAwait(false);
                }
            }

            if (completionHook is not { QueueingFailed: true })
            {
                await CloseSwitchedMonthsAsync(switchedMonths, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // F247: cancelled before the readers are told, or meanwhile. What is queued already is queued once.
            using var deadline = new CancellationTokenSource(FlushMarksTimeout);
            if (await TellAfterInterruptionAsync(request, scopeByDocument, switched, supersededRuns, chainScope, deadline.Token)
                    .ConfigureAwait(false))
            {
                await CloseAfterInterruptionAsync(switchedMonths, deadline.Token).ConfigureAwait(false);
            }

            throw;
        }

        // ✎ P-1204-ISSUES-ONE-SOURCE (C2): після УСПІШНОГО прогону документа — тиха перевірка саме перерахованих місяців (лише
        // тих, що вже мають збережену перевірку); перерахунок проєкту (без документа) її не робить.
        if (revalidation is not null && request.DocumentId > 0 && scopeByDocument.Count > 0)
        {
            await revalidation.RevalidateAsync(scopeByDocument, ct).ConfigureAwait(false);
        }

        if (chainContinues)
        {
            int[] chainDone = [.. ChainScope(request, scopeByDocument).GetValueOrDefault(request.DocumentId) ?? []];
            var next = request with
            {
                ChainAfter = stepPeriod,
                ChainDone = chainDone,
                ChainElapsedMs = (long)Math.Max(0, worked.TotalMilliseconds),

                // ✎ L1b / D3: шкала наступного кроку — з його першого звіту: зроблені (з цим кроком) + решта скоупу.
                // ✎ PERF-02: місяць, дописаний на повтор, рахується ще раз (крок, а не місяць) — N лише росте.
                ChainTotal = chainDone.Length + remaining.Count,

                // ✎ PERF-01/02: решта плану, пропущені незмінні, перевірку злиття виконано.
                ChainPlan = [.. remaining],
                ChainSkipped = chainDecision is { Skipped.Count: > 0 } skippedSoFar ? [.. skippedSoFar.Skipped] : null,
                ChainRecheck = false,
                ChainRefused = refusedMonths.Length > 0 ? refusedMonths : null,
                ChainSheetLogged = sheetLogged is { Count: > 0 } ? [.. sheetLogged.Order(StringComparer.Ordinal)] : null,

                ChainLaterMonths = laterMonths.Count > 0 ? [.. laterMonths] : null,

                // ✎ PERF-06 (D-566): злиті періоди каскаду й затравки вже в плані (решті) — наступний крок їх не дописує вдруге.
                CascadeAppend = null,
                CascadeSeeds = null,
                PersonEdit = request.PersonEdit || _coversPersonEdit,
            };

            // ✎ PSS-06: задачі документа, що чекають на ПІЗНІШІ періоди ланцюжка, — його ж робота: паркуються до кроку
            // свого періоду (закриються тоді ж), а не рахуються окремо перед ним, щоб ланцюжок порахував їх удруге.
            await ParkRemainingAsync(next, remaining, ct).ConfigureAwait(false);
            next = next with { PersonEdit = next.PersonEdit || _coversPersonEdit };

            // ✎ Огляд H2: без відкладення — крок зберігає місце ланцюжка в FIFO; правці комірки документа, що чекає, claim
            // лейна перерахунку поступається сам (DbJobQueue.EditFirstExclusion).
            throw new JobContinuedException(JsonSerializer.Serialize(next, PayloadOptions), TimeSpan.Zero, stepPeriod!.Value);
        }
    }

    /// <summary>
    /// ✎ PSS-04: періоди, які ланцюжок уже зробив (зі зробленими цим кроком), — у формі <c>scopeByDocument</c>.
    /// </summary>
    private static Dictionary<long, int[]> ChainScope(RecalculationRequest request, Dictionary<long, int[]> scopeByDocument)
    {
        // ✎ PERF-02 (D-564b): зроблений місяць, дописаний злиттям на повтор, лишається в переліку двічі — це лічильник КРОКІВ
        // шкали «період k з N» (k не стрибає назад); множиною «зроблені» переліку користуються через Distinct.
        var done = (request.ChainDone ?? []).Concat(scopeByDocument.GetValueOrDefault(request.DocumentId) ?? []).Order().ToArray();
        return done.Length == 0 ? [] : new Dictionary<long, int[]> { [request.DocumentId] = done };
    }

    /// <summary>
    /// ✎ PSS-06 (D-561): чи прогін <paramref name="coverer"/> за період <paramref name="period"/> робить роботу задачі
    /// <paramref name="candidate"/> з надлишком — тоді та, що чекає, паркується (<see cref="IJobQueue.ParkCoveredAsync"/>).
    /// </summary>
    /// <remarks>
    /// Покрита — задача ОДНОГО періоду того самого документа, обсяг якої не ширший: аркуш (ціла задача покриває будь-який
    /// аркуш, аркуш — лише той самий), затверджені (перекриття адміністратора покриває звичайну, не навпаки), прохід
    /// читача (звичайний прогін покриває прохід, прохід — лише прохід: він не ставить нових проходів), ланка джерел
    /// (покривна з меншою чи тією самою ланкою — її хук не впреться в стелю раніше). Задачі «за рік»/ланцюжки не
    /// покриваються: їхній обсяг ширший за один період.
    /// </remarks>
    internal static bool Covers(RecalculationRequest coverer, int period, RecalculationRequest candidate)
    {
        ArgumentNullException.ThrowIfNull(coverer);
        ArgumentNullException.ThrowIfNull(candidate);

        return candidate.PeriodKey == period
               && candidate.ChainAfter is null
               && SameOrNarrowerScope(coverer, candidate);
    }

    /// <summary>The scope part of <see cref="Covers"/>, whatever the months: document, sheet, approved, pass, source link, person.</summary>
    private static bool SameOrNarrowerScope(RecalculationRequest coverer, RecalculationRequest candidate)
        => candidate.DocumentId == coverer.DocumentId
               && candidate.DocumentId > 0
               // Review H2: the covering run has read versions, bindings and registry entries once for its whole claim; parking
               // clears only data of other documents. A job queued because a setting changed needs a claim of its own.
               && !candidate.SettingsChanged
               && (coverer.SheetDefId is null || coverer.SheetDefId == candidate.SheetDefId)
               && (!candidate.IncludeApproved || CoversOverride(coverer, candidate))
               && (!coverer.ForeignOwnerPass || candidate.ForeignOwnerPass)
               && coverer.SourceHop <= candidate.SourceHop
               && SameAttribution(coverer.TriggeredByUserId, candidate.TriggeredByUserId)
               && SameAttribution(coverer.OverrideUserId, candidate.OverrideUserId)
               // ✎ Огляд B26: закритий період задачі рахує лише прогін, якому адміністратор його відкрив; інакше покривна
               // пропустить закритий якір (формули лише для нього), а запарковану SettleParked закрила б «виконаною».
               && (candidate.AdminClosedPeriods?.All(coverer.AllowsClosed) ?? true);

    /// <summary>The covering run may rewrite everything the candidate may: its confirmation is not the earlier one.</summary>
    private static bool CoversOverride(RecalculationRequest coverer, RecalculationRequest candidate)
        => coverer.IncludeApproved
           && (coverer.OverrideConfirmedAt is not { } until || candidate.OverrideConfirmedAt <= until);

    /// <summary>
    /// integ-recalc-queue: a source cascade that waits is the chain's own work when EVERY month of it is still ahead
    /// (<paramref name="ahead"/> - not read yet) in the running chain: it is then parked as a whole and closed after the last of
    /// them. One month behind - it runs on its own: that month was computed from the source before the change.
    /// </summary>
    /// <param name="coverer">The running chain.</param>
    /// <param name="ahead">Months of the chain whose inputs are not read yet.</param>
    /// <param name="candidate">The waiting job.</param>
    /// <remarks>
    /// Not covered: a changed setting (<see cref="RecalculationRequest.SettingsChanged"/>, review H2), a cascade with seeds (<see cref="RecalculationRequest.CascadeSeeds"/> wakes readers of months it does not
    /// compute itself), one between its own steps, a full recalculation. The rest is <see cref="SameOrNarrowerScope"/>. Later
    /// readers of the covered months the chain adds to its plan itself (<c>ExtendWithLaterReadersAsync</c>).
    /// </remarks>
    internal static bool CoversCascade(RecalculationRequest coverer, IReadOnlyCollection<int> ahead, RecalculationRequest candidate)
    {
        ArgumentNullException.ThrowIfNull(coverer);
        ArgumentNullException.ThrowIfNull(ahead);
        ArgumentNullException.ThrowIfNull(candidate);

        return candidate is { PeriodKey: null, CascadePeriods.Length: > 0, CascadeSeeds: null or { Length: 0 }, CascadeAppend: null }
               && candidate is { ChainAfter: null, ForceFull: false, IncludeApproved: false }
               && candidate.CascadePeriods.All(ahead.Contains)
               && SameOrNarrowerScope(coverer, candidate);
    }

    /// <summary>
    /// ✎ Огляд L6: чия це робота. Задачу, яку поставила людина (чи перекриття адміністратора), покриває лише прогін ТІЄЇ
    /// САМОЇ людини: журнал аркушів («хто перерахував», «чиє перекриття й причина») і задача, яку людина опитує, мусять
    /// лишатись правдивими. Системна задача (без автора) покривається будь-яким прогоном.
    /// </summary>
    private static bool SameAttribution(int? coverer, int? candidate) => candidate is null || candidate == coverer;

    /// <summary>
    /// ✎ PSS-06: паркує задачі документа, що чекають на <paramref name="period"/> і чию роботу робить цей прогін.
    /// </summary>
    /// <returns>Скільки запарковано (0 — черга не вміє, оренди немає, покритих немає).</returns>
    /// <remarks>
    /// ⚠ Оптимізація, а не умова коректності: збій — у журнал, прогін іде далі (щонайбільше подвійна робота).
    /// </remarks>
    /// <param name="request">The covering run.</param>
    /// <param name="period">The month whose inputs it reads next.</param>
    /// <param name="ahead">Months of the chain not read yet (with <paramref name="period"/>); empty - not a chain, no cascade is covered.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task<int> ParkCoveredAsync(
        RecalculationRequest request, int period, IReadOnlyList<int> ahead, CancellationToken ct)
        => (await ParkAsync(request, [period], ahead, ct).ConfigureAwait(false)).Count;

    /// <summary>✎ PSS-06: паркує задачі документа на ПІЗНІШІ періоди ланцюжка (до їхнього кроку).</summary>
    /// <remarks>
    /// ⛔ Огляд H2 (§6 п. 2, ФВ-12.2): ручний перерахунок і автоперерахунок (<c>-auto</c>) на пізніший місяць НЕ паркуються —
    /// вони не чекають годинами, поки ланцюжок дійде до їхнього місяця; їх покриває лише крок їхнього ж періоду, якщо вони
    /// ще чекають на його старті.
    /// </remarks>
    private Task<IReadOnlyList<string>> ParkRemainingAsync(
        RecalculationRequest next, IReadOnlyList<int> remaining, CancellationToken ct)
        => ParkAsync(next, remaining, remaining, ct, laterPeriods: true);

    /// <summary>
    /// integ-recalc-queue: this execution covers a job that a person's edit caused (<see cref="RecalculationRequest.PersonEdit"/>):
    /// the cascades it causes from now on carry a person's change too.
    /// </summary>
    private bool _coversPersonEdit;

    /// <summary>What the completion hook is told: the periods, the months of the edit as far as they are known, and the replaced runs.</summary>
    private async Task<IReadOnlyDictionary<long, int[]>> CompletedForHookAsync(
        RecalculationRequest request, Dictionary<long, int[]> scope, List<SupersededRun> replacedRuns,
        InProcessChainScope? chainScope, CancellationToken ct)
    {
        // ✎ PERF-06b (D-572): місяці правки річного/квартального джерела — лише з доказом, що його методології й формули не
        // переносять зміну в інші місяці; сумнів — увесь рік.
        IReadOnlyDictionary<long, int[]> completed = scope;
        if (request is { SourceMonths.Length: > 0, PeriodKey: { } autoPeriod })
        {
            var known = new Dictionary<int, IReadOnlySet<int>>
            {
                [autoPeriod] = request.SourceMonths.Where(m => m != SourceDocumentChangeHook.OtherMonths).ToHashSet(),
            };
            var proven = !request.SourceMonths.Contains(SourceDocumentChangeHook.OtherMonths)
                && await SourceKeepsMonthsAsync(request.DocumentId, ct).ConfigureAwait(false);
            var withMonths = new ChangedPeriodsDictionary
            {
                SourceMonths = proven ? known : null,
                SomeSourceMonths = proven ? null : known,
            };
            foreach (var (doc, periods) in scope)
            {
                withMonths[doc] = periods;
            }

            completed = withMonths;
        }

        completed = await ForCompletionHookAsync(chainScope, request.DocumentId, completed, ct).ConfigureAwait(false);
        if (request.PersonEdit || _coversPersonEdit)
        {
            completed = FromPersonEdit(completed);
        }

        // F104: asked for by a write that does not say its months, or merged with one.
        if (NobodySaysTheMonths(request))
        {
            var asked = AsChanged(completed);
            asked.SourceMonthsUnknown = true;
            completed = asked;
        }

        // F247: their results are still stored, they are removed after the lock of the document.
        if (replacedRuns.Count > 0)
        {
            var replaced = AsChanged(completed);
            replaced.ReplacedRuns = [.. replacedRuns];
            completed = replaced;
        }

        return completed;
    }

    /// <summary>
    /// F247: the job stops after the new runs of some periods are in use, and before the hook. The next attempt compares with these runs, so it can't
    /// see a month they have dropped: the readers are told now. What the next attempt tells again is the same job of the queue while it waits.
    /// </summary>
    /// <remarks>Without the token of the job, within one limit with <see cref="FlushSubmittedMarksAsync"/>; a failure goes to the log only.</remarks>
    /// <returns>Whether nobody is left to be told.</returns>
    private async Task<bool> TellAfterInterruptionAsync(
        RecalculationRequest request, Dictionary<long, int[]> scopeByDocument, HashSet<int> switched,
        IReadOnlyCollection<SupersededRun> supersededRuns, InProcessChainScope? chainScope, CancellationToken deadline)
    {
        var replaced = supersededRuns.Where(r => switched.Contains(r.PeriodKey)).ToList();
        if (completionHook is null || replaced.Count == 0)
        {
            return completionHook is null;
        }

        var scope = scopeByDocument
            .Select(d => (d.Key, Periods: d.Value.Where(switched.Contains).ToArray()))
            .Where(d => d.Periods.Length > 0)
            .ToDictionary(d => d.Key, d => d.Periods);
        try
        {
            var completed = await CompletedForHookAsync(request, scope, replaced, chainScope, deadline).ConfigureAwait(false);
            await completionHook.OnSucceededAsync(completed, request.SourceHop, deadline).ConfigureAwait(false);
            return !completionHook.QueueingFailed && replaced.Select(r => r.PeriodKey).Distinct().Count() == switched.Count;
        }
#pragma warning disable CA1031 // The interruption itself is what the job reports.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogReadersNotTold(logger ?? NullLogger<RecalculationJob>.Instance, request.DocumentId, ex);
            return false;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: the job was interrupted, and the documents that read document {DocumentId} could not be asked to recalculate.")]
    private static partial void LogReadersNotTold(ILogger logger, long documentId, Exception exception);

    /// <summary>The completed periods for the hook, marked as a person's change.</summary>
    private static ChangedPeriodsDictionary FromPersonEdit(IReadOnlyDictionary<long, int[]> completed)
    {
        var marked = AsChanged(completed);
        marked.PersonEdit = true;
        return marked;
    }

    private static ChangedPeriodsDictionary AsChanged(IReadOnlyDictionary<long, int[]> completed)
    {
        if (completed is ChangedPeriodsDictionary known)
        {
            return known;
        }

        var marked = new ChangedPeriodsDictionary();
        foreach (var (document, periods) in completed)
        {
            marked[document] = periods;
        }

        return marked;
    }

    private async Task<IReadOnlyList<string>> ParkAsync(
        RecalculationRequest coverer, IReadOnlyList<int> periods, IReadOnlyList<int> ahead, CancellationToken ct,
        bool laterPeriods = false)
    {
        if (queue is not { SupportsContinuation: true } || lease?.Current is not { } claim || coverer.DocumentId <= 0
            || periods.Count == 0)
        {
            return [];
        }

        try
        {
            var covered = new List<CoveredJob>();
            var personEdits = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in await queue.ListQueuedForDocumentAsync(coverer.DocumentId, ct).ConfigureAwait(false))
            {
                if (!string.Equals(row.Lane, JobLanes.Recalc, StringComparison.Ordinal)
                    || !string.Equals(row.JobCode, JobListKinds.RecalculationJobCode, StringComparison.Ordinal)
                    || string.Equals(row.JobId, claim.JobId, StringComparison.Ordinal)
                    || TryParse(row.PayloadJson) is not { } candidate)
                {
                    continue;
                }

                // Review M2: a cascade a person's edit caused does not wait for later months of a chain - only the month whose
                // step begins now may cover it.
                var months = !candidate.PersonEdit ? ahead : laterPeriods || ahead.Count == 0 ? [] : periods;
                if (CoversCascade(coverer, months, candidate))
                {
                    covered.Add(new CoveredJob(row.JobId, candidate.CascadePeriods!.Max(), candidate.CascadePeriods, row.PayloadJson));
                    if (candidate.PersonEdit)
                    {
                        personEdits.Add(row.JobId);
                    }

                    continue;
                }

                if (candidate.PeriodKey is not { } candidatePeriod
                    || !periods.Contains(candidatePeriod)
                    || !Covers(coverer, candidatePeriod, candidate)
                    || (laterPeriods && (candidate.TriggeredByUserId is not null
                                         || row.TargetKey?.EndsWith(AutoTargetSuffix, StringComparison.Ordinal) == true)))
                {
                    continue;
                }

                covered.Add(new CoveredJob(row.JobId, candidatePeriod, PayloadJson: row.PayloadJson));
                if (candidate.PersonEdit)
                {
                    personEdits.Add(row.JobId);
                }
            }

            if (covered.Count == 0)
            {
                return [];
            }

            var parked = await queue.ParkCoveredAsync(claim, covered, ct).ConfigureAwait(false);
            _coversPersonEdit |= parked.Any(personEdits.Contains);

            // ✎ integ-recalc-stamp (review L #1354, HIGH): a parked job is closed by THIS run - it must see its reason (a new source
            // write): data of other documents cached by the job (the HSE400 source stamp) is read again.
            if (parked.Count > 0)
            {
                CalculationJobCache.Current?.ForgetForeignData();

                // C05: and the numbers of this document an earlier month of the claim has read.
                formulas.ForgetOwnerReads();

                // perf-journal-boundary: and with a boundary that holds that write. The parked job is closed as done, so nothing
                // would raise an older one: an approval right after would leave a mark no recalculation removes.
                _claimBoundary = default;
            }

            if (parked.Count > 0 && logger is not null && logger.IsEnabled(LogLevel.Information))
            {
                var shownPeriods = string.Join(", ", periods);
                var shownJobs = string.Join(", ", parked);
                LogParked(logger, coverer.DocumentId, shownPeriods, shownJobs);
            }

            return parked;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogParkFailed(logger ?? NullLogger<RecalculationJob>.Instance, coverer.DocumentId, ex);
            return [];
        }
    }

    /// <summary>Закінчення цілі автоперерахунку (<see cref="CalculationTrigger.AutoTargetOf"/>).</summary>
    private const string AutoTargetSuffix = "-auto";

    /// <summary>✎ Огляд M1: закриває запарковані на порахований <paramref name="period"/> (збій — у журнал: їх поверне кінець задачі).</summary>
    private async Task SettleParkedAsync(long documentId, int period, CancellationToken ct)
    {
        if (queue is not { SupportsContinuation: true } || lease?.Current is not { } claim)
        {
            return;
        }

        try
        {
            await queue.SettleParkedAsync(claim, period, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogParkFailed(logger ?? NullLogger<RecalculationJob>.Instance, documentId, ex);
        }
    }

    private static RecalculationRequest? TryParse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RecalculationRequest>(payload, PayloadOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "RecalculationJob: документ {DocumentId}, періоди {Periods}: запарковано задачі {JobIds} — їхню роботу робить "
                  + "цей прогін (PSS-06); закриються разом із ним.")]
    private static partial void LogParked(ILogger logger, long documentId, string periods, string jobIds);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: документ {DocumentId}: не вдалося запаркувати покриті задачі чи прочитати чергу документа; "
                  + "перерахунок іде далі (щонайбільше подвійна робота).")]
    private static partial void LogParkFailed(ILogger logger, long documentId, Exception exception);

    /// <summary>
    /// ✎ Перф-аудит 20.11 (B80 N5): задача «з затвердженими» після взяття лока документа скасовує звичайну задачу
    /// залежних того самого документа й періоду, що ЧЕКАЄ (конверт «покрито задачею {jobId}»).
    /// </summary>
    /// <remarks>
    /// ⛔ Безпечно саме тут: тригер ставить звичайну ПІСЛЯ коміту зміни, що її викликала, а ця задача ще не прочитала
    /// жодного входу — отже прочитає й ту зміну. Виконувану звичайну не чіпаємо (лок у нас — виконуваної немає).
    /// <para>
    /// ⚠ Оптимізація, а не умова коректності: збій скасування — у журнал, перерахунок іде далі (звичайна виконається
    /// окремо, щонайбільше подвійна робота). Якщо ж ця задача сама провалиться, скасовану поверне
    /// <see cref="ApprovedDependentsFallback"/>.
    /// </para>
    /// </remarks>
    private async Task CancelCoveredDependentsAsync(RecalculationRequest request, CancellationToken ct)
    {
        if (!request.IncludeApproved || jobs is null || request.DocumentId <= 0 || request.PeriodKey is not { } period)
        {
            return;
        }

        try
        {
            await jobs
                .CancelQueuedAsync<IRecalculationJob>(
                    CalculationTrigger.DependentsTargetOf(request.DocumentId, new PeriodKey(period)), lease?.Current?.JobId, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCancelCoveredFailed(logger ?? NullLogger<RecalculationJob>.Instance, request.DocumentId, period, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: документ {DocumentId}, період {PeriodKey}: не вдалося скасувати звичайну задачу залежних, "
                  + "покриту задачею «з затвердженими»; перерахунок іде далі (щонайбільше подвійна робота).")]
    private static partial void LogCancelCoveredFailed(ILogger logger, long documentId, int periodKey, Exception exception);

    /// <summary>
    /// ✎ LAND-YEAR L2b: ставить другий прохід для періодів-читачів, що читали результати періодів-власників, перерахованих
    /// у ТОМУ САМОМУ прогоні (їхні нові числа стали актуальними лише після перемикання).
    /// </summary>
    /// <param name="request">Завдання; <see cref="RecalculationRequest.ForeignOwnerPass"/> — його читачів ставить <see cref="EnqueueReadersOfPassAsync"/>.</param>
    /// <param name="scopeByDocument">Періоди, які прогін рахував, за документами.</param>
    /// <param name="reads">Читачі: документ, період, періоди-власники.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task EnqueueForeignOwnerReadersAsync(
        RecalculationRequest request,
        Dictionary<long, int[]> scopeByDocument,
        List<(long DocumentId, int Period, IReadOnlyCollection<int> Owners)> reads,
        CancellationToken ct)
    {
        if (jobs is null || request.ForeignOwnerPass || reads.Count == 0)
        {
            return;
        }

        foreach (var (documentId, period, owners) in reads)
        {
            if (!scopeByDocument.TryGetValue(documentId, out var scope)
                || !owners.Any(owner => owner != period && scope.Contains(owner)))
            {
                continue;
            }

            await EnqueueReaderPassAsync(request, documentId, period, ct).ConfigureAwait(false);
        }
    }

    private static RecalculationRequest ReaderPassRequest(RecalculationRequest request, long documentId, int period)
        => request with
        {
            DocumentId = documentId,
            PeriodKey = period,
            Year = null,
            SheetDefId = null,
            FanOutParentJobId = null,
            ForeignOwnerPass = true,
            ReaderPasses = ReaderPassHistory.With(request.ReaderPasses, period),
            ChainAfter = null,
            ChainDone = null,
            ChainElapsedMs = null,
            ChainTotal = null,
            SkipUnchanged = false,
            ForceFull = false,
            ScreenPeriods = null,
            // ✎ AC-45: виняток адміністратора — лише названий ним документ і період, не його читачі.
            AdminClosedPeriods = null,
            ChainPlan = null,
            ChainSkipped = null,
            ChainRecheck = false,
            ChainLaterMonths = null,
            CascadePeriods = null,
            CascadeAppend = null,
            CascadeSeeds = null,
        };

    /// <summary>
    /// ✎ PERF-06 (огляд F1): нова задача каскаду (не ланцюжок) на періоди <paramref name="periods"/> — решта роботи ланцюжка,
    /// крок якого остаточно впав.
    /// </summary>
    private static RecalculationRequest CascadeFollowUpRequest(RecalculationRequest request, int[] periods)
        => request with
        {
            ChainAfter = null,
            ChainDone = null,
            ChainElapsedMs = null,
            ChainTotal = null,
            ChainPlan = null,
            ChainSkipped = null,
            ChainRecheck = false,
            CascadePeriods = periods,
            CascadeAppend = null,
            CascadeSeeds = null,
        };

    /// <summary>
    /// ✎ MS: ставить coalesced-прохід періодам-читачам, ЯКІ ПОЗА прогоном, коли прогін перерахував період-власник колонок
    /// <c>Calculated</c> цих читачів (місячні колонки версії YearWithMonthColumns, не-місячні — якір року).
    /// </summary>
    /// <param name="request">Завдання; <see cref="RecalculationRequest.ForeignOwnerPass"/> — його читачів ставить <see cref="EnqueueReadersOfPassAsync"/>.</param>
    /// <param name="scopeByDocument">Періоди, які прогін рахував, за документами.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="alsoExclude">✎ PSS-04 / огляд M3: періоди-читачі, яких прохід не ставить (решта ланцюжка порахує їх сама).</param>
    /// <param name="handledByChain">Review MED-1(b): readers an in-process chain already handled; filled with new ones.</param>
    /// <param name="changes">Month to its changed columns, when only the scripts that read them are to follow; <c>null</c> - every reader.</param>
    /// <remarks>
    /// <para>
    /// Читач періоду Q — методологія-скрипт, що читає (<c>calc.MethodologyReadTable</c>) таблицю документа, у якої колонка
    /// <c>Calculated</c> для Q має власника з перерахованих періодів (<see cref="IMonthColumnRouter.ForeignColumnsAsync"/>),
    /// і яка прив'язана до екземпляра таблиці в Q. Документ не місячного проєкту й версії без розкладки року не платять
    /// нічого, окрім одного читання роутера на рік скоупу (✎ B2 L4: версія РОКУ, <see cref="ReaderPeriodsByYearAsync"/>).
    /// </para>
    /// <para>
    /// ✎ F7 (огляд PERF-06): і колонки <c>Formula</c> — їх переписує прогін власника й каскад (D-566), а скрипт іншого місяця
    /// через псевдонім таблиці (<c>Src.F[m]</c>) доти лишався зі старим числом. ✎ D-568: і читач власної таблиці
    /// (<c>row.F[m]</c>) — за полями, які скрипт читає (<c>calc.MethodologyReadField</c>, записані при публікації).
    /// </para>
    /// <para>
    /// ⛔ Затверджені аркуші читача не перераховуються (D-328, D-493): прохід Q їх пропускає й лишає позначку
    /// «пропущено» (<see cref="SheetLogAsync"/>). Період, де затверджено ВСЕ (чи закритий, чи проєкт архівний), прохід не
    /// ставить — як розклад проєкту; позначку в разі «затверджено все» пишемо тут же, бо проходу, що її писав би, не буде.
    /// </para>
    /// </remarks>
    private async Task EnqueueOwnerPeriodReadersAsync(
        RecalculationRequest request, Dictionary<long, int[]> scopeByDocument, CancellationToken ct,
        IReadOnlyList<int>? alsoExclude = null, HashSet<int>? handledByChain = null,
        IReadOnlyDictionary<int, IReadOnlyCollection<int>?>? changes = null)
    {
        if (jobs is null || monthRouter is not { Enabled: true } || request.ForeignOwnerPass || scopeByDocument.Count == 0)
        {
            return;
        }

        foreach (var (documentId, scope) in scopeByDocument)
        {
            if (scope.Length == 0)
            {
                continue;
            }

            // ✎ B2 L4: таблиці й прив'язки — версії РОКУ скоупу, а не чинної версії документа (рік до міграції «з місяця X»
            // лишається на старій версії, і його екземпляри лежать на таблицях старої версії).
            // perf-chain-only-months-that-read-changes: one month whose changed columns are known wakes only the scripts that read them.
            var only = documentId == request.DocumentId && scope.Length == 1 && changes?.GetValueOrDefault(scope[0]) is { } known
                ? known.ToHashSet()
                : null;
            foreach (var period in await ReaderPeriodsByYearAsync(documentId, scope, ct, only).ConfigureAwait(false))
            {
                // ✎ Огляд M3: читача з решти ланцюжка порахує його пізніший крок.
                if (alsoExclude is not null && alsoExclude.Contains(period))
                {
                    continue;
                }

                // Review MED-1(b): one pass (or one log entry of a skipped one) per reader outside the chain, as main's year
                // job - the pass waits for the document lock the chain holds, so it reads the numbers of all its months.
                if (documentId == request.DocumentId && handledByChain?.Add(period) == false)
                {
                    continue;
                }

                var child = ReaderPassRequest(request, documentId, period);
                var skip = await ReaderPassSkipAsync(child, ct).ConfigureAwait(false);
                if (skip == RecalculationWriteDenial.None)
                {
                    await EnqueueReaderPassAsync(request, documentId, period, ct).ConfigureAwait(false);
                }
                else if (skip == RecalculationWriteDenial.SheetsSubmitted)
                {
                    await SheetLogAsync(
                            child, new Dictionary<long, int[]> { [documentId] = [period] }, new SubmittedSheetChanges(), ct)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// ✎ fx-s1 review MED: the owner scope without the document's periods whose run reproduced the previous numbers (S1 mark
    /// written in the completion transaction). Other documents and unmarked periods stay — their change is unknown.
    /// </summary>
    /// <param name="scopeByDocument">Periods the run recalculated, by document.</param>
    /// <param name="documentId">The job's document.</param>
    /// <param name="unchangedPeriods">Its periods marked unchanged.</param>
    internal static Dictionary<long, int[]> ChangedOwnerScope(
        Dictionary<long, int[]> scopeByDocument, long documentId, IReadOnlySet<int> unchangedPeriods)
    {
        if (unchangedPeriods.Count == 0 || !scopeByDocument.TryGetValue(documentId, out var own))
        {
            return scopeByDocument;
        }

        var scope = new Dictionary<long, int[]>(scopeByDocument) { [documentId] = [.. own.Where(p => !unchangedPeriods.Contains(p))] };
        return scope;
    }

    /// <summary>Чи ставити прохід читача: <see cref="RecalculationWriteDenial.None"/> — так.</summary>
    private async Task<RecalculationWriteDenial> ReaderPassSkipAsync(RecalculationRequest child, CancellationToken ct)
    {
        try
        {
            return await FanOutSkipAsync(child, ct).ConfigureAwait(false);
        }
        catch (Ecr.Application.Errors.BusinessRuleException)
        {
            // Закритий період поза вікном проєкту тощо: прохід лише відмовив би.
            return RecalculationWriteDenial.WindowClosed;
        }
    }

    /// <summary>
    /// ✎ D-568: що читає з ВЛАСНОЇ таблиці методологія-скрипт (усі її опубліковані/застарілі версії й бібліотеки, які вони
    /// імпортують), — з <c>calc.MethodologyReadField</c>.
    /// </summary>
    /// <param name="All">Читає будь-що: версія без запису (до D-568, дозапис не дійшов) чи скрипт, що не скомпілювався.</param>
    /// <param name="Fields">Поле → «місячне читається за інший місяць».</param>
    internal sealed record ScriptFieldReads(bool All, IReadOnlyDictionary<string, bool> Fields)
    {
        /// <summary>Codes of the outputs of its versions; none - not known.</summary>
        public IReadOnlySet<string> Outputs { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Чи читає скрипт місяця-читача число колонки <paramref name="column"/>, чий власник — інший період.</summary>
        /// <param name="column">Колонка з чужим власником.</param>
        /// <param name="monthNames">Імена, які тримає місячна колонка (<see cref="Domain.Services.MonthColumnNames"/>).</param>
        public bool ReadsForeign(Domain.Entities.Configuration.ColumnDef column, IReadOnlyList<string> monthNames)
        {
            if (All)
            {
                return true;
            }

            // Не-місячна колонка річної розкладки (власник — якір): будь-яке читання поля з іншого місяця.
            if (!column.IsMonthColumn || column.MonthNumber is null)
            {
                return Fields.ContainsKey(column.Code);
            }

            // A month column: by its code (row.X_M10) it is the same number in every month; by its name it counts only for ANOTHER month.
            return Fields.ContainsKey(column.Code) || monthNames.Any(n => Fields.TryGetValue(n, out var otherMonths) && otherMonths);
        }

        /// <summary>The same for a script whose number counts in one month: a column of that month is not of another one.</summary>
        /// <param name="column">Column that may be read.</param>
        /// <param name="monthNames">Names the month column holds.</param>
        /// <param name="works">That month (<see cref="MonthColumnReads.OnlyMonthOf"/>); <c>null</c> - every month.</param>
        public bool ReadsForeign(Domain.Entities.Configuration.ColumnDef column, IReadOnlyList<string> monthNames, byte? works)
            => !(MonthColumnReads.MonthOf(column) is { } month && !MonthColumnReads.TakesInOtherMonth(month, works))
               && ReadsForeign(column, monthNames);

        /// <summary>Whether what the script works out may be made of <paramref name="column"/>, of its own month or of another.</summary>
        /// <param name="column">Column that may be read.</param>
        /// <param name="monthNames">Names the month column holds.</param>
        /// <param name="works">The only month in which its number counts; <c>null</c> - every month.</param>
        public bool Reads(Domain.Entities.Configuration.ColumnDef column, IReadOnlyList<string> monthNames, byte? works)
        {
            if (All || Fields.ContainsKey(column.Code))
            {
                return true;
            }

            if (MonthColumnReads.MonthOf(column) is not { } month)
            {
                return false;
            }

            // By the name for its own month only: a number of a single month takes the number of that month.
            return monthNames.Any(n => Fields.TryGetValue(n, out var otherMonths) && (otherMonths || works is null || works == month));
        }
    }

    /// <summary>Глибина імпортів бібліотек при зборі полів читання (як у <c>ScriptsReadMonthColumnsAsync</c>).</summary>
    private const int MaxReadFieldImportDepth = 8;

    /// <summary>
    /// ✎ D-568: поля власної таблиці, які читають методології-скрипти <paramref name="methodologyIds"/>; методології без
    /// опублікованої версії-скрипта (формульні) — не в словнику.
    /// </summary>
    internal Task<Dictionary<int, ScriptFieldReads>> ScriptFieldReadsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
        => ScriptFieldReadsAsync(db, ReadFieldsCap, methodologyIds, ct);

    /// <summary>The same for a reader outside the job (the mark of an approved month).</summary>
    internal static async Task<Dictionary<int, ScriptFieldReads>> ScriptFieldReadsAsync(
        Persistence.EcrDbContext db, int cap, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        var result = new Dictionary<int, ScriptFieldReads>();
        var versionsOf = new Dictionary<int, List<int>>();
        var importsOf = new Dictionary<int, List<int>>();
        var pending = methodologyIds.Distinct().ToList();

        // ✎ Огляд b9, п. 3: стеля версій чи імпортів обрізала б перелік ДОВІЛЬНО — методологія без зібраних версій виглядала б
        // формульною (не читачем). Стеля досягнута — кожна методологія «читає будь-що» (зайвий прохід, не пропущений).
        var capped = false;
        for (var depth = 0; pending.Count > 0; depth++)
        {
            var batch = pending.Where(id => !versionsOf.ContainsKey(id)).ToList();
            pending.Clear();
            if (batch.Count == 0)
            {
                break;
            }

            var versions = await db.MethodologyVersions
                .AsNoTracking()
                .Where(v => batch.Contains(v.MethodologyId)
                            && v.Engine == Domain.Enums.MethodologyEngine.Script
                            && (v.Status == Domain.Enums.TemplateVersionStatus.Published
                                || v.Status == Domain.Enums.TemplateVersionStatus.Deprecated))
                .Select(v => new { v.Id, v.MethodologyId })
                .OrderBy(v => v.Id)
                .Take(cap + 1)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (versions.Count > cap)
            {
                capped = true;
                break;
            }

            foreach (var id in batch)
            {
                versionsOf[id] = [.. versions.Where(v => v.MethodologyId == id).Select(v => v.Id)];
            }

            if (versions.Count == 0)
            {
                continue;
            }

            var versionIds = versions.Select(v => v.Id).ToList();
            var imports = await db.MethodologyImports
                .AsNoTracking()
                .Where(i => versionIds.Contains(i.MethodologyVersionId))
                .Select(i => new { i.MethodologyVersionId, i.ImportedMethodologyId })
                .OrderBy(i => i.MethodologyVersionId)
                .ThenBy(i => i.ImportedMethodologyId)
                .Take(cap + 1)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (imports.Count > cap)
            {
                capped = true;
                break;
            }

            foreach (var version in versions)
            {
                importsOf[version.Id] = [.. imports.Where(i => i.MethodologyVersionId == version.Id).Select(i => i.ImportedMethodologyId)];
            }

            // Імпорти глибше за стелю не розібрано — «читає будь-що» (позначка нижче через відсутній запис).
            if (depth < MaxReadFieldImportDepth)
            {
                pending.AddRange(imports.Select(i => i.ImportedMethodologyId));
            }
        }

        if (capped)
        {
            foreach (var methodologyId in methodologyIds.Distinct())
            {
                result[methodologyId] = new ScriptFieldReads(true, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase));
            }

            return result;
        }

        var allVersionIds = versionsOf.Values.SelectMany(v => v).Distinct().ToList();
        if (allVersionIds.Count == 0)
        {
            return result;
        }

        // The outputs in the same command.
        var rows = await db.Database
            .SqlQuery<FieldOrOutput>($"""
                SELECT f.MethodologyVersionId, f.FieldCode, f.OtherMonths, CAST(0 AS bit) AS IsOutput
                  FROM calc.MethodologyReadField AS f
                 WHERE f.MethodologyVersionId IN (SELECT CAST(j.value AS int) FROM OPENJSON({JsonSerializer.Serialize(allVersionIds)}) AS j)
                UNION ALL
                SELECT o.MethodologyVersionId, o.Code, CAST(0 AS bit), CAST(1 AS bit)
                  FROM calc.MethodologyOutput AS o
                 WHERE o.MethodologyVersionId IN (SELECT CAST(j.value AS int) FROM OPENJSON({JsonSerializer.Serialize(allVersionIds)}) AS j)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byVersion = rows.Where(r => !r.IsOutput).GroupBy(r => r.MethodologyVersionId).ToDictionary(g => g.Key, g => g.ToList());
        var outputs = rows.Where(r => r.IsOutput).ToLookup(r => r.MethodologyVersionId, r => r.FieldCode);

        foreach (var methodologyId in methodologyIds.Distinct())
        {
            if (versionsOf.GetValueOrDefault(methodologyId) is not { Count: > 0 })
            {
                continue;
            }

            var all = false;
            var fields = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<int>();
            var queue = new Queue<int>([methodologyId]);
            while (queue.Count > 0 && !all)
            {
                var current = queue.Dequeue();
                if (!seen.Add(current))
                {
                    continue;
                }

                // Методологія, чиї версії не зібрано (імпорт за стелею глибини), — невідомо, отже «будь-що».
                if (!versionsOf.TryGetValue(current, out var versions))
                {
                    all = true;
                    break;
                }

                foreach (var versionId in versions)
                {
                    if (!byVersion.TryGetValue(versionId, out var read))
                    {
                        all = true;
                        break;
                    }

                    foreach (var field in read.Where(r => r.FieldCode.Length > 0))
                    {
                        if (field.FieldCode == Domain.Entities.Calculations.MethodologyReadField.AllFields)
                        {
                            all = true;
                        }

                        fields[field.FieldCode] = fields.GetValueOrDefault(field.FieldCode) || field.OtherMonths;
                    }

                    foreach (var imported in importsOf.GetValueOrDefault(versionId) ?? [])
                    {
                        queue.Enqueue(imported);
                    }
                }
            }

            result[methodologyId] = new ScriptFieldReads(all, fields)
            {
                Outputs = versionsOf[methodologyId].SelectMany(id => outputs[id]).ToHashSet(StringComparer.OrdinalIgnoreCase),
            };
        }

        return result;
    }

    /// <summary>A field a version reads, or (<see cref="IsOutput"/>) the code of one of its outputs.</summary>
    private sealed record FieldOrOutput(int MethodologyVersionId, string FieldCode, bool OtherMonths, bool IsOutput);

    /// <summary>
    /// Колонка, число якої період-читач бере в періоду-власника і яку переписує прогін власника: <c>Calculated</c> (результат
    /// методології) і ✎ F7 <c>Formula</c> (формула шаблону, яку переписує й каскад формул). fx-one-cell-two-numbers: and an entered
    /// column that a formula writes into; for one foreign column the same rule is <see cref="ForeignColumn.OwnerComputes"/>.
    /// </summary>
    private static bool HasOwnerReadColumn(Domain.Entities.Configuration.TableDef table)
        => table.Columns.Any(c => !c.IsDeleted && c.IsComputed)
           || Application.Recalculation.FormulaOutputs.ColumnsOf(table).Overlaps(table.Columns.Where(c => !c.IsDeleted).Select(c => c.Id));

    /// <summary>
    /// ✎ B2 L4: маршрут документа для проходів читачів за РОКОМ — (документ, рік) → маршрут версії періоду цього року, або
    /// <c>null</c>, якщо версія року не маршрутизує обчислювані (<see cref="IMonthColumnRouter.RoutesComputedVersion"/>).
    /// </summary>
    /// <remarks>
    /// Кеш задачі (scoped, як і маршрутизатор): перший запит року бере свій період, решта кроків задачі (вибірковий крок (5),
    /// прохід читачів після кроків) його перевикористовують — один запит маршрутизатора на (документ, рік), як доти один на
    /// документ. Версія в межах року однакова, коли версія має таблицю <c>MonthsInColumns</c>: міграція «з місяця X» зсуває
    /// початок на січень (<c>MigrateDocumentVersionHandler.EffectiveFrom</c>). ⚠ Відомий край: версія, чиї маршрутизовані
    /// таблиці — лише річні аркуші <c>PerPeriodInstance</c>, може змінитися посеред року; тоді групування за роком неточне.
    /// </remarks>
    private readonly Dictionary<(long DocumentId, int Year), MonthRoutingDocument?> _computedRoutingOfYear = [];

    /// <summary>Маршрут року періоду <paramref name="period"/> (див. <see cref="_computedRoutingOfYear"/>).</summary>
    private async Task<MonthRoutingDocument?> ComputedRoutingOfYearAsync(long documentId, int period, CancellationToken ct)
    {
        var key = (documentId, new PeriodKey(period).Year);
        if (!_computedRoutingOfYear.TryGetValue(key, out var routing))
        {
            routing = await monthRouter!.GetDocumentAsync(documentId, new PeriodKey(period), ct).ConfigureAwait(false);
            if (routing is not null && !monthRouter.RoutesComputedVersion(routing.TemplateVersionId))
            {
                routing = null;
            }

            _computedRoutingOfYear[key] = routing;
        }

        return routing;
    }

    /// <summary>
    /// ✎ B2 L4: <see cref="ReaderPeriodsOfOwnersAsync"/> рік за роком — кожен рік скоупу зі своїм маршрутом
    /// (<see cref="ComputedRoutingOfYearAsync"/>); рік, чия версія не маршрутизує обчислювані, нічого не дає.
    /// </summary>
    internal async Task<IReadOnlyList<int>> ReaderPeriodsByYearAsync(
        long documentId, IReadOnlyCollection<int> scope, CancellationToken ct, IReadOnlySet<int>? onlyColumns = null)
    {
        var result = new List<int>();
        foreach (var ofYear in scope.Distinct().GroupBy(p => new PeriodKey(p).Year).OrderBy(g => g.Key))
        {
            int[] periods = [.. ofYear.Order()];
            if (await ComputedRoutingOfYearAsync(documentId, periods[0], ct).ConfigureAwait(false) is { } routing)
            {
                result.AddRange(await ReaderPeriodsOfOwnersAsync(routing, periods, onlyColumns, ct).ConfigureAwait(false));
            }
        }

        return result;
    }

    /// <summary>
    /// Періоди року (поза <paramref name="scope"/>), де є читач колонки <c>Calculated</c> чи ✎ F7 <c>Formula</c> з власником у
    /// <paramref name="scope"/>.
    /// </summary>
    /// <remarks>⛔ B2 L4: <paramref name="routing"/> — маршрут версії РОКУ <paramref name="scope"/> (<see cref="ReaderPeriodsByYearAsync"/>).</remarks>
    private async Task<IReadOnlyList<int>> ReaderPeriodsOfOwnersAsync(
        MonthRoutingDocument routing, int[] scope, IReadOnlySet<int>? onlyColumns, CancellationToken ct)
    {
        var meta = await OwnerReaderMetadataAsync(routing.TemplateVersionId, ct).ConfigureAwait(false);
        if (meta is null)
        {
            return [];
        }

        var (tables, readers, edges, bound, fieldReads, monthNames) = meta;

        var candidates = new List<int>();
        foreach (var year in scope.Select(p => new PeriodKey(p).Year).Distinct())
        {
            candidates.AddRange(
                (await OwnerYearKeysAsync(routing.ProjectId, year, ct).ConfigureAwait(false))
                .Where(key => !scope.Contains(key)));
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var instances = await OwnerReaderInstancesAsync(routing, meta, candidates, ct).ConfigureAwait(false);

        // ✎ integ-recalc-chain (AC-2): методології таблиці — без повторів (прив'язка є на КОЖНУ колонку, тож та сама методологія
        // траплялась сотні разів), «чи читає скрипт чуже поле» — раз на (методологію, колонку) за виклик: відповідь не залежить
        // від періоду. На копії live (doc 96) ця перевірка в циклі періоди × таблиці × прив'язки × колонки була ~3,5 с CPU
        // з ~6,7 с натискання.
        var readersOfTable = bound
            .GroupBy(b => b.TableDefId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(b => (b.MethodologyId, b.OnlyMonth)).Distinct().ToArray());
        var readsForeign = new Dictionary<(int Methodology, int Column), bool>();
        bool ReadsForeignOf(int methodologyId, ScriptFieldReads reads, ForeignColumn f)
        {
            if (!readsForeign.TryGetValue((methodologyId, f.Column.Id), out var value))
            {
                value = reads.ReadsForeign(f.Column, monthNames[f.Column.TableDefId].NamesOf(f.Column));
                readsForeign[(methodologyId, f.Column.Id)] = value;
            }

            return value;
        }

        var result = new List<int>();
        foreach (var inPeriod in instances.GroupBy(i => i.PeriodKeyValue))
        {
            var month = new PeriodKey(inPeriod.Key).Sequence;
            var tableDefIds = inPeriod.Select(i => i.TableDefId).ToHashSet();
            var copied = inPeriod.Where(i => i.HasCopy).Select(i => i.TableDefId).ToHashSet();
            var periodReaders = bound.Where(b => tableDefIds.Contains(b.TableDefId)).Select(b => b.MethodologyId).ToHashSet();
            var readCodes = readers
                .Where(r => periodReaders.Contains(r.MethodologyId))
                .Select(r => r.TableCode)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var table in tables.Where(t => tableDefIds.Contains(t.Id)))
            {
                var owned = (await monthRouter!
                        .ForeignColumnsAsync(routing, table, new PeriodKey(inPeriod.Key), ct)
                        .ConfigureAwait(false))
                    .Where(f => f.OwnerComputes && scope.Contains(f.OwnerPeriod.Value)
                                && onlyColumns?.Contains(f.Column.Id) != false)
                    .ToList();
                if (owned.Count == 0)
                {
                    continue;
                }

                var foreign = owned
                    .Where(f => f.Column.DataType == Domain.Enums.CellDataType.Calculated)
                    .Select(f => f.Column.Id)
                    .ToHashSet();

                // Читач через псевдонім таблиці (calc.MethodologyReadTable; ✎ F7 — і для колонок Formula), читач власної
                // таблиці за ребром на методологію-джерело колонки Calculated (MS) або ✎ D-568 — прив'язаний скрипт, що читає
                // саме це поле: не-місячне (власник — якір) будь-як, місячне — за ІНШИЙ місяць (calc.MethodologyReadField).
                var sources = bound
                    .Where(b => b.TableDefId == table.Id && foreign.Contains(b.ColumnDefId))
                    .Select(b => b.MethodologyId)
                    .ToHashSet();
                var consumers = edges.Where(e => sources.Contains(e.ToMethodologyId)).Select(e => e.FromMethodologyId).ToHashSet();
                // A number that counts in one month only is not worth a pass in another (MonthColumnReads.OnlyMonthOf). A copy shows it in every month.
                var ownReader = readersOfTable.GetValueOrDefault(table.Id, [])
                    .Any(r => consumers.Contains(r.MethodologyId)
                              || ((r.OnlyMonth is null || r.OnlyMonth == month || copied.Contains(table.Id)) && fieldReads.TryGetValue(r.MethodologyId, out var reads)
                                  && owned.Exists(f => ReadsForeignOf(r.MethodologyId, reads, f))));
                if (ownReader || readCodes.Contains(table.Code))
                {
                    result.Add(inPeriod.Key);
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>Прив'язка (таблиця, колонка, методологія) для проходу читачів.</summary>
    internal sealed record OwnerReaderBinding(int TableDefId, int ColumnDefId, int MethodologyId)
    {
        /// <summary>The only month in which its number counts (<see cref="MonthColumnReads.OnlyMonthOf"/>); <c>null</c> - every month.</summary>
        public byte? OnlyMonth { get; init; }
    }

    /// <summary>
    /// Метадані проходу читачів версії шаблону: маршрутизовані таблиці з колонками-власниками, читачі таблиць, ребра
    /// методологій, прив'язки, поля, які читають скрипти, і імена місячних колонок за таблицею.
    /// </summary>
    private sealed record OwnerReaderMetadata(
        IReadOnlyList<Domain.Entities.Configuration.TableDef> Tables,
        IReadOnlyList<ReadTableReader> Readers,
        IReadOnlyList<MethodologyEdge> Edges,
        IReadOnlyList<OwnerReaderBinding> Bound,
        IReadOnlyDictionary<int, ScriptFieldReads> FieldReads,
        IReadOnlyDictionary<int, Domain.Services.MonthColumnNames> MonthNames);

    /// <summary>
    /// ✎ recalc-perf (AC-4 fx-live-b64-meds): метадані проходу читачів — раз на версію шаблону за виконання задачі, а не на
    /// кожного власника. Гілка (5) плану ланцюжка (<see cref="ChangedMonthsCoreAsync"/>) питає читачів КОЖНОГО місяця-власника
    /// окремо: на копії live b88 (doc 96, 11 відкритих місяців) це було 11 повних завантажень структури версії (таблиці з усіма
    /// колонками, прив'язки, ребра, поля скриптів) — ~0,6 с кожне. Конфігурація в межах одного виконання не змінюється.
    /// <c>null</c> — читачів у версії немає (прохід нічого не дає).
    /// </summary>
    private readonly Dictionary<int, OwnerReaderMetadata?> _ownerReaderMetadata = [];

    /// <summary>
    /// ✎ recalc-perf: екземпляри (період, таблиця) документа з прив'язаними таблицями — раз на (документ, рік) за виконання;
    /// кожен власник фільтрує свої періоди-кандидати в пам'яті.
    /// </summary>
    private readonly Dictionary<(long DocumentId, int Year), List<(int PeriodKeyValue, int TableDefId, bool HasCopy)>> _ownerReaderInstances = [];

    /// <summary>Лічильник завантажень метаданих проходу читачів (лише тести: стеля запитів не росте з числом власників).</summary>
    internal int OwnerReaderMetadataLoads { get; private set; }

    private async Task<OwnerReaderMetadata?> OwnerReaderMetadataAsync(int templateVersionId, CancellationToken ct)
    {
        if (_ownerReaderMetadata.TryGetValue(templateVersionId, out var cached))
        {
            return cached;
        }

        var loaded = await LoadOwnerReaderMetadataAsync(templateVersionId, ct).ConfigureAwait(false);
        OwnerReaderMetadataLoads++;
        _ownerReaderMetadata[templateVersionId] = loaded;
        return loaded;
    }

    private async Task<List<(int PeriodKeyValue, int TableDefId, bool HasCopy)>> OwnerReaderInstancesAsync(
        MonthRoutingDocument routing, OwnerReaderMetadata meta, IReadOnlyCollection<int> candidates, CancellationToken ct)
    {
        var result = new List<(int PeriodKeyValue, int TableDefId, bool HasCopy)>();
        var copied = MonthColumnReads.CopiedSheets(db, routing.DocumentId);
        foreach (var year in candidates.Select(p => new PeriodKey(p).Year).Distinct())
        {
            var key = (routing.DocumentId, year);
            if (!_ownerReaderInstances.TryGetValue(key, out var ofYear))
            {
                var yearKeys = await OwnerYearKeysAsync(routing.ProjectId, year, ct).ConfigureAwait(false);
                var boundTableDefIds = meta.Bound.Select(b => b.TableDefId).Distinct().ToList();
                ofYear = [.. (await db.TableInstances
                        .AsNoTracking()
                        .OriginalOnly()
                        .Where(i => i.DocumentId == routing.DocumentId
                                    && yearKeys.Contains(i.PeriodKeyValue)
                                    && boundTableDefIds.Contains(i.TableDefId))
                        .Select(i => new
                        {
                            i.PeriodKeyValue,
                            i.TableDefId,
                            HasCopy = db.TableDefs.Any(t => t.Id == i.TableDefId && copied.Contains(t.SheetDefId)),
                        })
                        .Distinct()
                        .OrderBy(i => i.PeriodKeyValue)
                        .ThenBy(i => i.TableDefId)
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    .Select(i => (i.PeriodKeyValue, i.TableDefId, i.HasCopy))];
                _ownerReaderInstances[key] = ofYear;
            }

            result.AddRange(ofYear.Where(i => candidates.Contains(i.PeriodKeyValue)));
        }

        // fx-recalc-owner-readers-cut: no ceiling here - a silent cut dropped the late pairs (period x table of the year are
        // at most 12 x the tables of the template).
        return result;
    }

    /// <summary>✎ Огляд #1337 (AC-R2): ключі періодів року проєкту — один запит маршрутизатора на (проєкт, рік) за виконання.</summary>
    private readonly Dictionary<(int ProjectId, int Year), List<int>> _ownerYearKeys = [];

    private async Task<List<int>> OwnerYearKeysAsync(int projectId, int year, CancellationToken ct)
    {
        if (!_ownerYearKeys.TryGetValue((projectId, year), out var keys))
        {
            keys = [.. await monthRouter!.YearPeriodKeysAsync(projectId, year, ct).ConfigureAwait(false)];
            _ownerYearKeys[(projectId, year)] = keys;
        }

        return keys;
    }

    /// <summary>Cache kind of <see cref="VersionTablesAsync"/> in <see cref="Application.Ports.IMetadataCache"/>.</summary>
    internal const string VersionTablesCacheKind = "recalc-version-tables";

    /// <summary>Number of database reads of <see cref="VersionTablesAsync"/> (tests: the cache serves repeat executions).</summary>
    internal int VersionTablesLoads { get; private set; }

    /// <summary>
    /// PR4 (SQL profile Q1): the tables of a template version with their columns. The old single query with
    /// <c>Include(Columns)</c> produced a cartesian product (about 15 thousand rows per call, 495 thousand per press) and ran
    /// once per execution. Now split queries, cached per template version AND revision (a published change or a draft edit
    /// bumps the revision, and <c>IMetadataCache.InvalidateAsync</c> drops it).
    /// ⚠ The cached TableDef/ColumnDef entities (AsNoTracking) are SHARED by all jobs of the process: read them, never
    /// modify or attach them.
    /// </summary>
    private Task<List<Domain.Entities.Configuration.TableDef>> VersionTablesAsync(int templateVersionId, CancellationToken ct)
    {
        async Task<List<Domain.Entities.Configuration.TableDef>> LoadAsync(CancellationToken token)
        {
            VersionTablesLoads++;

            // The router needs the formulas of a table (ForeignColumn.WrittenByFormula). The structure in the cache has them: the same
            // objects, not a second copy of thousands of formula texts.
            if (metadataCache is not null)
            {
                var structure = await metadataCache.GetAsync(templateVersionId, token).ConfigureAwait(false);
                return [.. structure.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted).OrderBy(t => t.Id)];
            }

            return await db.TableDefs
                .AsNoTracking()
                .AsSplitQuery()
                .Include(t => t.Columns)
                .Include(t => t.Formulas)
                .Where(t => !t.IsDeleted
                            && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == templateVersionId))
                .OrderBy(t => t.Id)
                .ToListAsync(token)
                .ConfigureAwait(false);
        }

        return metadataCache is null
            ? LoadAsync(ct)
            : metadataCache.GetDerivedAsync(templateVersionId, VersionTablesCacheKind, LoadAsync, ct);
    }

    private async Task<OwnerReaderMetadata?> LoadOwnerReaderMetadataAsync(int templateVersionId, CancellationToken ct)
    {
        var tables = (await VersionTablesAsync(templateVersionId, ct).ConfigureAwait(false))
            .Where(t => monthRouter!.AppliesToTable(t) && HasOwnerReadColumn(t))
            .ToList();
        if (tables.Count == 0)
        {
            return null;
        }

        var runtime = new ScriptRuntimeStore(db);
        var readers = await runtime
            .GetReadersOfTablesAsync([.. tables.Select(t => t.Code).Distinct(StringComparer.OrdinalIgnoreCase)], ct)
            .ConfigureAwait(false);

        // ✎ MS: читач ВЛАСНОЇ таблиці (`rows from TA; … row.X[m]`) таблицею читання не позначений (вона лише для
        // псевдонімів `table Src = …`), зате публікація пише ребро «читач → джерело» (calc.MethodologyDependency) на
        // методологію, чий вихід лежить у колонці X. Тож читачі колонки — ті, хто має ребро на її методології-джерела.
        var edges = await runtime.GetDependencyEdgesAsync(ct).ConfigureAwait(false);

        var tableIds = tables.Select(t => t.Id).ToList();
        var bound = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && tableIds.Contains(b.TableDefId))
            .Select(b => new
            {
                b.TableDefId,
                b.ColumnDefId,
                b.MethodologyId,
                YearLayout = db.TemplateVersions.Any(v => v.Id == templateVersionId && v.Layout == Domain.Enums.TemplateLayout.YearWithMonthColumns),
            })
            .Distinct()
            .OrderBy(b => b.TableDefId)
            .ThenBy(b => b.ColumnDefId)
            .ThenBy(b => b.MethodologyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ D-568: поля власної таблиці, які читають прив'язані скрипти (calc.MethodologyReadField, записані при публікації).
        var fieldReads = bound.Count == 0
            ? new Dictionary<int, ScriptFieldReads>()
            : await ScriptFieldReadsAsync([.. bound.Select(b => b.MethodologyId).Distinct()], ct).ConfigureAwait(false);
        if (bound.Count == 0 || (readers.Count == 0 && edges.Count == 0 && fieldReads.Count == 0))
        {
            return null;
        }

        ILookup<int, Domain.Services.MonthLink>? links = null;
        if (fieldReads.Count > 0)
        {
            var live = tables.SelectMany(t => t.Columns).Where(c => !c.IsDeleted).Select(c => c.Id).ToHashSet();
            links = (await db.MonthInputAliases
                    .AsNoTracking()
                    .Where(a => tableIds.Contains(a.TableDefId))
                    .Select(a => new { a.TableDefId, a.Alias, a.MonthNumber, a.ColumnDefId })
                    .OrderBy(a => a.ColumnDefId)
                    .ThenBy(a => a.Alias)
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .Where(a => live.Contains(a.ColumnDefId))
                .ToLookup(a => a.TableDefId, a => new Domain.Services.MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId));
        }

        var monthNames = tableIds.ToDictionary(
            id => id, id => new Domain.Services.MonthColumnNames(links?[id] ?? [], monthCodes ?? Domain.Services.MonthColumnCodes.Default));

        return new OwnerReaderMetadata(
            tables, readers, edges,
            MonthColumnReads.Bound(
                // Whether the document has a copy is asked with its instances: these are the data of the version.
                bound.Select(b => (b.TableDefId, b.ColumnDefId, b.MethodologyId, b.YearLayout)), tables, fieldReads, edges),
            fieldReads, monthNames);
    }

    /// <summary>
    /// Розкладає перерахунок проєкту на документні задачі (P4 ФВ-9.8) і
    /// завершується, не чекаючи їх.
    /// </summary>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="request">Завдання проєкту з уже визначеним <c>ProjectId</c>.</param>
    /// <param name="progress">Канал прогресу батьківської задачі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Дочірня задача несе ВСЕ завдання батька, крім <c>DocumentId</c>: період,
    /// автора; погоджень перерахунку закритого періоду більше немає (D-468, 07.11): закритий
    /// період відмовляє гейт стану (<see cref="RefusedPeriodsAsync"/>) — шлях один, Reopen.
    /// <para>
    /// ⚠ Злиття, а не витіснення: повторний нічний запуск, поки документна задача
    /// ще в черзі, не ставить другу (<c>EnqueueCoalescedAsync</c>), і не перериває
    /// ту, що вже рахує. Ціль названого періоду — та сама, що в кнопки документа
    /// (<see cref="Ecr.Application.Documents.RecalculateDocumentHandler.TargetOf"/>):
    /// нічний і ручний перерахунок того самого документа й періоду — одна робота.
    /// </para>
    /// <para>
    /// ⚠ Батько не чекає дочірніх: задача, що тримає слот пулу в очікуванні задач
    /// того самого пулу, за малого пулу (черга в базі — 4 слоти) блокує саме тих,
    /// кого чекає. Стан кожного документа видно окремим рядком черги.
    /// </para>
    /// </remarks>
    private async Task FanOutAsync(
        IBackgroundJobScheduler scheduler,
        RecalculationRequest request,
        IJobProgress progress,
        CancellationToken ct)
    {
        var documentIds = await ProjectDocumentIdsAsync(request.ProjectId, ct).ConfigureAwait(false);
        var enqueued = 0;

        foreach (var documentId in documentIds)
        {
            // Позначка батька — щоб статус показував «розкладено N, виконано M».
            var child = request with
            {
                DocumentId = documentId,
                FanOutParentJobId = (progress as IJobIdentity)?.JobId,
            };

            // ✎ UAT-recalc-ux: документ, у якому за названий період подано/затверджено ВСЕ, не ставиться — дочірня
            // задача відмовила б 4221 і зробила б перерахунок проєкту «з помилками», хоча пропуск поданих аркушів —
            // штатна поведінка. Те саме рішення, що й на шляху запису (`RefusedPeriodsAsync`).
            //
            // ⛔ B81 (F13 #877): той самий виклик для АРХІВОВАНОГО проєкту кидав `ProjectArchived` (B69) — і валив
            // БАТЬКІВСЬКУ задачу посеред розкладу, хоча відмова тут штатна: архівні дані не перераховуються. Тепер
            // документ пропускається з рядком журналу, а батько завершується «розкладено N».
            if (child.PeriodKey is not null)
            {
                var skip = await FanOutSkipAsync(child, ct).ConfigureAwait(false);
                if (skip == RecalculationWriteDenial.ProjectArchived && logger is not null)
                {
                    LogArchivedProjectSkipped(logger, request.ProjectId, documentId);
                }

                if (skip != RecalculationWriteDenial.None)
                {
                    continue;
                }
            }

            enqueued++;

            var target = child.PeriodKey is { } period
                ? Ecr.Application.Documents.RecalculateDocumentHandler.TargetOf(documentId, new PeriodKey(period))
                : Ecr.Application.Documents.RecalculateDocumentHandler.YearTargetOf(documentId);

            await scheduler
                .EnqueueCoalescedAsync<IRecalculationJob>(target, child, ct, child.TriggeredByUserId)
                .ConfigureAwait(false);
        }

        await progress
            .ReportAsync(
                100,
                JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                    "jobs.recalcFannedOut",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["count"] = enqueued.ToString(CultureInfo.InvariantCulture),
                    })),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Причина запису журналу для затвердженого аркуша, перерахованого за перекриттям адміністратора.</summary>
    /// <param name="reason">Причина, введена адміністратором.</param>
    private static string OverrideChangeReason(string? reason)
    {
        var text = "recalc-approved-override: " + (reason ?? string.Empty).Trim();
        return text.Length <= 400 ? text : text[..400];
    }

    /// <summary>
    /// ✎ recalc-window (план §6 п. 4): аркуші (з копіями) таблиць, у яких фаза формул змінила збережені числа місяця,
    /// закритого для вводу, — у набір позначок прогону.
    /// </summary>
    /// <remarks>
    /// ⚠ Змінені колонки шлях запису віддає за таблицею, без копії аркуша: позначку отримує аркуш таблиці й кожна його
    /// копія, що має цю таблицю в місяці. Один запит на місяць — і лише для місяця, закритого для вводу.
    /// </remarks>
    private async Task NoteInputClosedFormulaChangesAsync(
        long documentId, int period, HashSet<(int TableDefId, int ColumnDefId)> changed, SubmittedSheetChanges marks,
        CancellationToken ct, IReadOnlyList<(int SheetDefId, long? SheetCopyId, bool OnlyYearTotal)>? known = null)
    {
        foreach (var scope in known
                     ?? await SubmittedSheetRecalcLog.InputClosedScopesAsync(db, documentId, period, changed, ct).ConfigureAwait(false))
        {
            marks.AddInputClosed(documentId, period, scope.SheetDefId, scope.SheetCopyId, scope.OnlyYearTotal);
        }
    }

    /// <summary>
    /// ✎ recalc-window (план §6 п. 4): записи журналу «перераховано після закриття вводу» — чернеткам (і поверненим на
    /// доопрацювання), чиї числа прогін змінив у місяці, закритому для вводу. Поданий аркуш має власну позначку (B79),
    /// затверджений не перераховується — обидва тут відсіюються за станом на момент запису.
    /// </summary>
    /// <param name="request">Завдання.</param>
    /// <param name="changes">Набір позначок прогону.</param>
    /// <param name="source">Хто записав: <c>run</c> — журнал аркушів прогону; <c>interruptedRun</c> — перерваний прогін.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки записів зроблено.</returns>
    private async Task<int> InputClosedLogAsync(RecalculationRequest request, SubmittedSheetChanges changes, string source, CancellationToken ct)
    {
        if (audit is null || changes.InputClosedCount == 0)
        {
            return 0;
        }

        var written = 0;
        foreach (var group in changes.InputClosedItems.GroupBy(c => (c.DocumentId, c.PeriodKey)))
        {
            var (documentId, periodKey) = group.Key;
            written += await SubmittedSheetRecalcLog
                .WriteInputClosedSheetsAsync(
                    db, audit, clock, documentId, periodKey, [.. group.Select(c => (c.SheetDefId, c.SheetCopyId, c.OnlyYearTotal))], ct,
                    changedByUserId: request.TriggeredByUserId ?? 0, source: source, stored: _storedEntries)
                .ConfigureAwait(false);
        }

        return written;
    }

    /// <summary>✎ Огляд L-4: стеля запису позначок перерваної задачі (<see cref="FlushSubmittedMarksAsync"/>).</summary>
    private static readonly TimeSpan FlushMarksTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Позначка «перераховано після подання» для задачі, перерваної до журналу аркушів (<see cref="SheetLogAsync"/>):
    /// скасування (витіснення кнопкою «Перерахувати», межа тривалості, зупинка служби), відкладення чи збій.
    /// </summary>
    /// <param name="request">Завдання.</param>
    /// <param name="changes">Закомічені зміни поданих аркушів: комірки формул (шлях запису — після коміту) і результати
    /// методологій періодів, чиє перемикання вже закомічене.</param>
    /// <param name="deadline">The limit, shared with <see cref="TellAfterInterruptionAsync"/>: a stopped worker has little time left.</param>
    /// <remarks>
    /// <para>
    /// ⛔ e2e «SHEETNAME: copy marker» (21.11): кнопка «Перерахувати» (Exclusive) скасовує виконуваний автоперерахунок того
    /// самого документа й періоду. Фаза формул комітить комірки ОДРАЗУ, а позначку ставив лише журнал аркушів у самому кінці
    /// задачі. Скасована між ними задача лишала подані числа зміненими без позначки, а прогін, що її витіснив, змін уже не
    /// бачив (B79: позначка — лише за зміну) — погоджувач не дізнавався, що подане змінилося.
    /// </para>
    /// <para>
    /// Без токена задачі (він уже скасований) і без «пропущених затверджених»: їх журнал аркушів пише лише за прогін, що
    /// дійшов до кінця. Збій тут лише в журнал — початковий виняток (скасування, відкладення) не підміняється.
    /// </para>
    /// <para>
    /// ✎ Огляд L-4: власна стеля (<see cref="FlushMarksTimeout"/>), а не <c>CancellationToken.None</c>: зупинка служби чи
    /// завислий SQL не тримають скасовану задачу (і слот виконавця) без кінця. Вичерпано — той самий шлях, що збій: журнал.
    /// </para>
    /// </remarks>
    /// <returns>Whether every mark is written.</returns>
    private async Task<bool> FlushSubmittedMarksAsync(RecalculationRequest request, SubmittedSheetChanges changes, CancellationToken deadline)
    {
        if ((changes.Count == 0 && changes.InputClosedCount == 0) || audit is null)
        {
            return changes.Count == 0 && changes.InputClosedCount == 0;
        }

        try
        {
            // ✎ recalc-window: і позначки «перераховано після закриття вводу» (чернетки закритого для вводу місяця).
            await InputClosedLogAsync(request, changes, "interruptedRun", deadline).ConfigureAwait(false);

            foreach (var group in changes.Items.GroupBy(c => (c.DocumentId, c.PeriodKey)))
            {
                await SubmittedSheetRecalcLog
                    .WriteAsync(
                        db, audit, clock, group.Key.DocumentId, group.Key.PeriodKey,
                        [.. group.Select(c => (c.SheetDefId, c.SheetCopyId))], deadline,
                        changedByUserId: request.TriggeredByUserId ?? 0, source: "interruptedRun", stored: _storedEntries)
                    .ConfigureAwait(false);
            }

            return true;
        }
#pragma warning disable CA1031 // Позначка — другорядне: скасування/відкладення не підміняється збоєм журналу.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFlushMarksFailed(logger ?? NullLogger<RecalculationJob>.Instance, request.DocumentId, changes.Count, ex);
            return false;
        }
    }

    /// <summary>
    /// ✎ UAT-recalc-ux (слово людини 07.11: «це також має логуватися»): пише в журнал змін кожен пропущений
    /// затверджений аркуш і кожен перерахований поданий (по запису на аркуш × період, <c>SheetRecalc</c>).
    /// </summary>
    /// <param name="request">Завдання.</param>
    /// <param name="scopeByDocument">Періоди, які прогін рахував, за документами.</param>
    /// <param name="changes">✎ B79: подані аркуші, у яких прогін змінив хоч одне число.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="blockedReaders">✎ MS: затверджені аркуші читачів, яких не перераховано (див. <c>BindingPlan.BlockedReaders</c>), за документами.</param>
    /// <param name="chainLogged">Chain (step 4): submitted sheet-months already logged by this chain; filled with new ones.</param>
    /// <param name="approvedPeriodsOfChain">
    /// Review MED-1(b): an in-process chain's periods with an approved sheet state (taken once); a step with none of them in
    /// its periods, no blocked reader and no changed submitted sheet has nothing to log and reads nothing.
    /// </param>
    /// <returns>Скільки пропущено і скільки поданих перераховано зі зміною чисел.</returns>
    /// <remarks>
    /// ⚠ Запис на АРКУШ, а не один на задачу: позначку «перераховано після подання» читає картка документа саме за
    /// аркушем і періодом (<c>RecalculationSkips.AuditCorrelation</c>), і саме цей запис пізніший за <c>SubmittedAt</c>.
    /// Аркуш області (<c>SheetDefId</c>) обмежує обидва переліки цим аркушем.
    /// <para>
    /// ⛔ B79 (слово людини 16.11): поданий аркуш отримує запис і позначку ЛИШЕ коли прогін справді змінив у ньому хоч
    /// одне збережене число (<see cref="SubmittedSheetChanges"/>) — на КОЖНОМУ шляху цієї задачі: нічний розклад, кнопка,
    /// автоперерахунок після збору й залежних. Доти позначався кожен поданий аркуш області, а нічний розклад через це
    /// поданих не чіпав узагалі. Прогін над незмінними входами поданому аркушу не лишає ні запису, ні позначки.
    /// </para>
    /// </remarks>
    private async Task<(int Skipped, int RecalculatedSubmitted)> SheetLogAsync(
        RecalculationRequest request, Dictionary<long, int[]> scopeByDocument, SubmittedSheetChanges changes,
        CancellationToken ct, Dictionary<long, IReadOnlySet<(int Period, int SheetDefId)>>? blockedReaders = null,
        HashSet<string>? chainLogged = null, IReadOnlySet<int>? approvedPeriodsOfChain = null)
    {
        var entries = new List<StructureChangeRecord>();
        var skipped = 0;
        var recalculated = 0;
        var now = clock.UtcNow;

        foreach (var (documentId, scope) in scopeByDocument)
        {
            // ✎ B79: не-місячне число річної розкладки змінює прогін якоря, а позначку отримують подані місяці РОКУ —
            // вони можуть лежати поза областю прогону (кнопка за названий місяць, закритий якір B24 з порожньою областю).
            // Затверджені поза областю в «пропущені» не йдуть: прогін їх і не мав рахувати.
            var periods = scope.Union(changes.PeriodsOf(documentId)).ToArray();
            if (periods.Length == 0)
            {
                continue;
            }

            // ✎ F13 p218 #788: по СКОУПУ (аркуш × копія, RS) — подана копія перераховується з позначкою й записом журналу,
            // затверджена — пропускається із записом, так само як оригінал (правило людини 07.11).
            // ✎ B138: версія без погодження — нічого не «пропущено» й не «перераховано після подання».
            // ✎ MS: затверджений аркуш читача, якого не перераховано через затвердження, позначається і поза областю аркуша.
            var blocked = blockedReaders is not null && blockedReaders.TryGetValue(documentId, out var blockedSet)
                ? blockedSet
                : new HashSet<(int Period, int SheetDefId)>();
            // Review MED-1(b): a step of an in-process chain with nothing to log skips the read - no approved state in its
            // periods (the chain's skip decision, ApprovalsAsync), no blocked reader, no changed submitted sheet.
            if (approvedPeriodsOfChain is not null && documentId == request.DocumentId && blocked.Count == 0
                && changes.PeriodsOf(documentId).Count == 0 && !periods.Any(approvedPeriodsOfChain.Contains))
            {
                continue;
            }

            var blockedSheetIds = blocked.Select(b => b.SheetDefId).Distinct().ToList();
            var rows = await db.ApprovalStates
                .AsNoTracking()
                .ExceptWorkflowNone(db)
                .Where(a => a.DocumentId == documentId && periods.Contains(a.PeriodKey)
                            && (request.SheetDefId == null || a.SheetDefId == request.SheetDefId
                                || blockedSheetIds.Contains(a.SheetDefId))
                            && (a.Status == Domain.Enums.DocumentStatus.Approved
                                || a.Status == Domain.Enums.DocumentStatus.Submitted))
                .Join(db.SheetDefs, a => a.SheetDefId, s => s.Id, (a, s) => new { a.SheetDefId, a.SheetCopyId, a.PeriodKey, a.Status, s.TemplateVersionId, s.Code })
                .OrderBy(r => r.PeriodKey).ThenBy(r => r.SheetDefId).ThenBy(r => r.SheetCopyId)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                var approvedRow = row.Status == Domain.Enums.DocumentStatus.Approved;

                // ✎ B80 N5: перекриття адміністратора — затверджений аркуш НЕ пропущено, а перераховано; запис журналу
                // називає, хто, чому й який затверджений аркуш (рішення людини 19.11: «все логується»).
                var approvedRecalculated = approvedRow && request.IncludeApproved;

                if (request.SheetDefId is { } areaSheet && row.SheetDefId != areaSheet
                    && !(approvedRow && row.SheetCopyId is null && blocked.Contains((row.PeriodKey, row.SheetDefId))))
                {
                    continue;
                }

                // ✎ M5 (D-442, рішення людини): поданий аркуш, який правив погоджувач поточного кроку, — автоперерахунок
                // після його правки позначки «перераховано після подання» не ставить (це його власна правка).
                if (!approvedRow && request.ApproverSheets is { Length: > 0 } approverSheets
                    && approverSheets.Contains(row.SheetDefId))
                {
                    continue;
                }

                // ✎ B79: поданий аркуш, у якому прогін не змінив жодного числа, — без запису й без позначки.
                if (!approvedRow && !changes.Contains(documentId, row.PeriodKey, row.SheetDefId, row.SheetCopyId))
                {
                    continue;
                }

                // Chain (step 4): an earlier step already wrote this sheet-month's entry.
                if (!approvedRow && chainLogged is not null
                    && !chainLogged.Add(string.Create(
                        CultureInfo.InvariantCulture, $"{row.PeriodKey}:{row.SheetDefId}:{row.SheetCopyId}")))
                {
                    continue;
                }

                // ✎ B79: затверджений аркуш періоду поза областю прогону (період додано лише заради поданих місяців року).
                // fx-year-result-approved-month: "approved too" changes what the month shows from the first month of the year.
                if (approvedRow && !scope.Contains(row.PeriodKey)
                    && !(approvedRecalculated && changes.Contains(documentId, row.PeriodKey, row.SheetDefId, row.SheetCopyId)))
                {
                    continue;
                }

                if (approvedRow && !approvedRecalculated)
                {
                    skipped++;
                }
                else
                {
                    recalculated++;
                }

                entries.Add(new StructureChangeRecord(
                    now,
                    TemplateVersionId: row.TemplateVersionId,
                    EntityType: RecalculationSkips.AuditEntityType,
                    EntityId: row.SheetDefId,
                    ChangeClass: Domain.Enums.ChangeClass.Safe,
                    Operation: approvedRecalculated
                        ? RecalculationSkips.AuditRecalculatedApproved
                        : approvedRow ? RecalculationSkips.AuditSkippedApproved : RecalculationSkips.AuditRecalculatedAfterSubmission,
                    OldJson: null,
                    NewJson: JsonSerializer.Serialize(new
                    {
                        documentId,
                        sheetDefId = row.SheetDefId,
                        sheetCopyId = row.SheetCopyId,
                        sheetCode = row.Code,
                        periodKey = row.PeriodKey,
                        state = row.Status.ToString(),
                        reason = approvedRecalculated ? "approvedOverride" : approvedRow ? "approved" : "recalculatedAfterSubmission",
                        overrideReason = approvedRecalculated ? request.OverrideReason : null,
                    }),
                    ChangeReason: approvedRecalculated
                        ? OverrideChangeReason(request.OverrideReason)
                        : approvedRow ? "recalc-skipped-approved" : "recalc-after-submission",
                    ChangedByUserId: approvedRecalculated ? request.OverrideUserId ?? request.TriggeredByUserId ?? 0 : request.TriggeredByUserId ?? 0,
                    CorrelationId: RecalculationSkips.AuditCorrelation(documentId, row.SheetDefId, row.PeriodKey, row.SheetCopyId)));
            }
        }

        // ✎ recalc-window (план §6 п. 4): чернетки, чиї числа прогін змінив у місяці, закритому для вводу.
        await InputClosedLogAsync(request, changes, "run", ct).ConfigureAwait(false);

        if (audit is not null)
        {
            await SubmittedSheetRecalcLog.WriteEntriesAsync(db, audit, request.DocumentId, entries, _storedEntries, ct).ConfigureAwait(false);
        }

        return (skipped, recalculated);
    }

    /// <summary>
    /// Чи пропустити документ у розкладі проєкту: у названому періоді подано/затверджено все (рахувати нічого) або
    /// проєкт архівований чи архівується (B81) — <see cref="RecalculationWriteDenial.None"/>, якщо ставити.
    /// </summary>
    private async Task<RecalculationWriteDenial> FanOutSkipAsync(RecalculationRequest child, CancellationToken ct)
    {
        try
        {
            _ = await RefusedPeriodsAsync(child, ct).ConfigureAwait(false);
            return RecalculationWriteDenial.None;
        }
        catch (Ecr.Application.Errors.BusinessRuleException refused)
            when (refused.Details is { } details
                  && details.TryGetValue("denial", out var denial)
                  && (denial as string == nameof(RecalculationWriteDenial.SheetsSubmitted)
                      || denial as string == nameof(RecalculationWriteDenial.ProjectArchived)))
        {
            return denial as string == nameof(RecalculationWriteDenial.ProjectArchived)
                ? RecalculationWriteDenial.ProjectArchived
                : RecalculationWriteDenial.SheetsSubmitted;
        }
    }

    /// <summary>Повний перерахунок формул шаблону для документа й періодів завдання.</summary>
    /// <returns>Скільки комірок перераховано.</returns>
    /// <remarks>
    /// ⛔ Повний, а не інкрементний. Інкрементний шлях
    /// (<c>PatchCellsHandler</c> → <c>IFormulaRecalculationJob</c>) бере
    /// формули з набору змінених комірок, тож формула, ДОДАНА в шаблон після
    /// введення даних, не потрапляє в нього ніколи — і залишалася б
    /// непорахованою нескінченно.
    ///
    /// ⚠ Періоди приходять готовим списком із <see cref="ScopePeriodsAsync"/>
    /// — уже відфільтровані гейтом запису й упорядковані ЗА ЗРОСТАННЯМ.
    /// Формула шаблону має право читати попередній період
    /// (<c>[Period:-1]</c>), і зворотний порядок порахував би лютий зі старого
    /// січня, а потім січень — правильно, але вже нікому.
    /// </remarks>
    /// <param name="request">Завдання перерахунку.</param>
    /// <param name="periods">Періоди в скоупі запису, за зростанням.</param>
    /// <param name="submittedChanges">✎ B79: куди скласти подані аркуші, де записано змінену комірку формули.</param>
    /// <param name="yearVersions">What this job has read of the versions of its years.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="changedOut">✎ PERF-01: куди скласти змінені колонки за періодом (дописування читачів у план ланцюжка).</param>
    /// <param name="wakeLaterReaders">✎ PERF-06b: будити й пізніших читачів (<see cref="WakesLaterReaders"/>).</param>
    private async Task<int> FormulasAsync(
        RecalculationRequest request, IReadOnlyList<int> periods, SubmittedSheetChanges submittedChanges,
        Dictionary<ValueTuple<long, int>, IReadOnlyList<int?>> yearVersions, CancellationToken ct,
        Dictionary<int, HashSet<(int TableDefId, int ColumnDefId)>>? changedOut = null,
        bool wakeLaterReaders = false)
    {
        var written = 0;
        var changedByPeriod = changedOut ?? new Dictionary<int, HashSet<(int TableDefId, int ColumnDefId)>>();

        // PR3 review: the step's formula passes share one owner-read session that prefetches the owner year once.
        using var ownerYear = formulas.BeginMultiPeriodOwnerSession();

        foreach (var period in periods)
        {
            var changed = new HashSet<(int TableDefId, int ColumnDefId)>();
            changedByPeriod[period] = changed;

            // ✎ B79: подані аркуші пише кожен прогін (нічний теж); затверджені — ніколи. Шлях запису повертає ті подані
            // аркуші, де він справді записав змінену комірку, — другого читання для цього не треба.
            var submittedWritten = new HashSet<(int SheetDefId, long? CopyId)>();

            // Річна розкладка: не-місячне число (якір, агрегат року) — поданим МІСЯЦЯМ року, а не періоду прогону.
            var submittedYearWritten = new HashSet<(int PeriodKey, int SheetDefId)>();

            // ⛔ Огляд M-1: злиття — у `finally`. Прогін періоду йде по «видах» (оригінал, кожна копія), і кожен комітить
            // сам; набори наповнюються лише ПІСЛЯ коміту виду. Скасування чи відкладення посеред виду №2 інакше губило б
            // закомічені зміни виду №1 — і аварійний запис позначок (FlushSubmittedMarksAsync) їх не бачив би.
            try
            {
                written += await formulas
                    .RecalculateAllAsync(
                        request.DocumentId, new PeriodKey(period), ct, request.SheetDefId, changed,
                        writeSubmitted: true,
                        writeApproved: request.IncludeApproved,
                        submittedWritten: submittedWritten,
                        submittedYearWritten: submittedYearWritten,
                        allowClosed: request.AllowsClosed(period))
                    .ConfigureAwait(false);
            }
            finally
            {
                submittedChanges.AddRange(request.DocumentId, period, submittedWritten);
                foreach (var (month, sheetDefId) in submittedYearWritten)
                {
                    submittedChanges.Add(request.DocumentId, month, sheetDefId, sheetCopyId: null);
                }
            }

            // ✎ recalc-window (план §6 п. 4): місяць закритий для вводу, а формули змінили збережені числа — аркуші змінених
            // таблиць ідуть у позначку «перераховано після закриття вводу» (подані й затверджені відсіє журнал аркушів).
            if (changed.Count > 0 && submittedChanges.IsInputClosed(request.DocumentId, period))
            {
                await NoteInputClosedFormulaChangesAsync(request.DocumentId, period, changed, submittedChanges, ct)
                    .ConfigureAwait(false);
            }
        }

        // ⛔ WW-03: прохід за зростанням коректний для читачів ПІЗНІШЕ за джерело (`[Period:-1]`,
        // `[Period:#k]` з k раніше). Читач РАНІШЕ за джерело (`[Period:#k]`, k пізніше) порахований
        // від ще не оновленого джерела — другий, цільовий прохід: coalesced-задача періоду-читача
        // лише на формули з міжперіодним ребром. Рахується один раз після всіх періодів.
        if (fanOut is not null)
        {
            foreach (var (period, changed) in changedByPeriod)
            {
                if (changed.Count > 0)
                {
                    await fanOut
                        .EnqueueReadersAsync(
                            request.DocumentId, new PeriodKey(period), changed, onlyEarlierReaders: !wakeLaterReaders, hops: 1, ct,
                            readerPasses: request.ReaderPasses, yearVersions: yearVersions)
                        .ConfigureAwait(false);
                }
            }
        }

        return written;
    }

    /// <summary>
    /// integ-recalc-atomic-visibility: after a period's deferred formulas are committed - the same follow-ups
    /// <see cref="FormulasAsync"/> does after an immediate write: submitted-sheet marks, the "recalculated after input
    /// closed" note and the readers of other periods.
    /// </summary>
    /// <param name="request">The job request (one document).</param>
    /// <param name="period">Period whose formulas were committed.</param>
    /// <param name="outputs">What the write produced.</param>
    /// <param name="submittedChanges">The run's submitted-sheet changes.</param>
    /// <param name="chain">The run is a chain step of the database queue.</param>
    /// <param name="yearVersions">What this job has read of the versions of its years.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="closed">The changed sheets of a month closed for input, when the switch has read them; <c>null</c> - they are read here.</param>
    private async Task FormulasWrittenAsync(
        RecalculationRequest request, int period, FormulaWriteOutputs outputs, SubmittedSheetChanges submittedChanges,
        bool chain, Dictionary<ValueTuple<long, int>, IReadOnlyList<int?>> yearVersions, CancellationToken ct,
        IReadOnlyList<(int SheetDefId, long? SheetCopyId, bool OnlyYearTotal)>? closed = null)
    {
        submittedChanges.AddRange(request.DocumentId, period, outputs.SubmittedWritten);
        foreach (var (month, sheetDefId) in outputs.SubmittedYearWritten)
        {
            submittedChanges.Add(request.DocumentId, month, sheetDefId, sheetCopyId: null);
        }

        if (outputs.ChangedColumns.Count == 0)
        {
            return;
        }

        if (submittedChanges.IsInputClosed(request.DocumentId, period))
        {
            await NoteInputClosedFormulaChangesAsync(request.DocumentId, period, outputs.ChangedColumns, submittedChanges, ct, closed)
                .ConfigureAwait(false);
        }

        if (fanOut is not null)
        {
            await fanOut
                .EnqueueReadersAsync(
                    request.DocumentId, new PeriodKey(period), outputs.ChangedColumns,
                    onlyEarlierReaders: !WakesLaterReaders(request, chain), hops: 1, ct, readerPasses: request.ReaderPasses,
                    yearVersions: yearVersions)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>, live Quartz): чи прогін будить і ПІЗНІШИХ читачів своїх змінених чисел
    /// (<c>[Period:-k]</c>, <c>[Period:#k]</c>, чужі колонки річної розкладки) — так для прогону ОДНОГО періоду поза ланцюжком
    /// (залежні періоду, <c>-auto</c>, натискання місяця): пізніших періодів у ньому немає, і без цього вони лишалися б зі
    /// старим числом — зокрема після звуження каскаду до періоду-власника місяця правки. Рік і ланцюжок (черга в базі:
    /// <c>ExtendWithLaterReadersAsync</c>) рахують пізніші самі — там, як доти, лише раніші.
    /// </summary>
    /// <param name="request">Завдання документа.</param>
    /// <param name="chain">Прогін — крок ланцюжка черги в базі.</param>
    internal static bool WakesLaterReaders(RecalculationRequest request, bool chain)
        => !chain && request is { PeriodKey: not null, CascadePeriods: null };

    /// <summary>
    /// Періоди документа, у які цей прогін має право писати, ЗА ЗРОСТАННЯМ.
    /// </summary>
    /// <param name="request">Завдання; <c>PeriodKey = null</c> — увесь рік.</param>
    /// <param name="refused">Періоди, у які запис заборонений (ФВ-9.7, ФВ-9.17).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ключі періодів; порожньо — записувати нема куди.</returns>
    /// <remarks>
    /// ⚠ Періоди беруться з ЕКЗЕМПЛЯРІВ таблиць, а не з <c>request.PeriodKey</c>:
    /// той може бути <c>null</c> — «повний рік», — і <c>new PeriodKey(0)</c> тоді
    /// виглядав би як звичайний період, у якому просто нічого немає
    /// (<c>A7-28</c>, <c>PeriodKey.IsValid</c>).
    ///
    /// ⛔ Метод спільний для ОБОХ конвеєрів (формули шаблону й методології), і
    /// саме в цьому суть виправлення: доти цей розрахунок жив усередині фази
    /// формул, а фаза методологій не робила його взагалі — і тому єдина на всі
    /// періоди отримувала ключ із завдання, тобто нуль для річного прогону.
    /// Одне джерело скоупу означає, що обидві фази не можуть розійтися в тому,
    /// які періоди прогін вважає своїми.
    ///
    /// ⚠ Q-331: коли <c>SheetDefId</c> заданий, скоуп звужується до періодів, у
    /// яких є ХОЧ ОДНА таблиця ЦЬОГО аркуша — період, де аркуш порожній,
    /// однаково не запише жодної комірки; фільтр лише економить прогони, що
    /// напевно нічого не запишуть.
    ///
    /// ⛔ Періоди, у які писати не можна, ВИЛУЧАЮТЬСЯ зі скоупу запису
    /// (ФВ-9.7, ФВ-9.17). Для явно названого періоду сюди вже не доходить —
    /// <see cref="RefusedPeriodsAsync"/> відмовив винятком; це фільтр для
    /// прогону «на весь рік» (нічний розклад, <c>PeriodKey = null</c>), де
    /// відмовляти цілим прогоном не можна: у будь-якому році після січня є
    /// закриті періоди, і нічний перерахунок перестав би працювати назавжди.
    ///
    /// ⚠ ЗА ЗРОСТАННЯМ, і це не косметика. Формула шаблону має право читати
    /// попередній період (<c>[Period:-1]</c>), і зворотний порядок порахував
    /// би лютий зі старого січня, а потім січень — правильно, але вже нікому.
    /// </remarks>
    internal async Task<IReadOnlyList<int>> ScopePeriodsAsync(
        RecalculationRequest request, IReadOnlySet<int> refused, CancellationToken ct)
    {
        // ✎ LAND-YEAR B59: «увесь рік» кнопки річного документа — лише ключі свого календарного року.
        var fromKey = request.FromKey;
        var toKey = request.ToKey;

        Task<List<int>> ScopesAsync(IQueryable<Ecr.Domain.Entities.Documents.TableInstance> instances)
        {
            var scopesQuery = instances
                .Where(i => request.PeriodKey == null || i.PeriodKeyValue == request.PeriodKey)
                .Where(i => i.PeriodKeyValue >= fromKey && i.PeriodKeyValue <= toKey);

            if (request.SheetDefId is { } scopeSheetId)
            {
                scopesQuery = scopesQuery.Where(i =>
                    db.TableDefs.Any(td => td.Id == i.TableDefId && td.SheetDefId == scopeSheetId));
            }

            return scopesQuery
                .Select(i => i.PeriodKeyValue)
                .Distinct()
                // Ascending: the earliest periods first - the following ones are computed from them (`[Period:-1]`).
                // fx-recalc-owner-readers-cut: every period of the scope, no silent cut.
                .OrderBy(key => key)
                .ToListAsync(ct);
        }

        // ⚠ O3d: з ключем партиції (DocumentInstancesQuery). Порожньо — колишній пошук
        // без ключа: документ, чиї екземпляри лежать лише в періодах без рядка в
        // doc.Period, дає той самий скоуп, що й до O3d. Метод `internal` саме заради тесту
        // цього шляху (AN-13 D4, RecalculationScopeFallbackTests).
        var scopes = await ScopesAsync(DocumentInstancesQuery(db, request.DocumentId)).ConfigureAwait(false);
        if (scopes.Count == 0)
        {
            scopes = await ScopesAsync(db.TableInstances.AsNoTracking().Where(i => i.DocumentId == request.DocumentId))
                .ConfigureAwait(false);
        }

        return [.. scopes.Where(key => !refused.Contains(key)).OrderBy(key => key)];
    }

    /// <summary>
    /// Пари «таблиця × методологія» активних прив'язок (W15z, C11_10 на T9a_28).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableDefIds">Таблиці екземплярів прогону.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Різні пари; рівно те, що потрібно розкладу прогону.</returns>
    /// <remarks>
    /// ⛔ Раніше читалися РЯДКИ прив'язок за <c>Id</c> зі стелею <see cref="MaxBindings"/> (5 000): річна розкладка
    /// (D-474) дає по прив'язці на кожен місяць кожного виходу, і в LAND_UI 1.0.20.0 їх 9 300 - стеля мовчки відрізала
    /// найновіші, і методологія, чиї прив'язки опинились за межею (C11_10 на T9a_28 після клону), просто не рахувалась:
    /// без помилки, без попередження, результати зникали (репетиція W15z на копії живої бази, 23.11). Розкладу прогону
    /// потрібна лише пара (таблиця, методологія) - її й читаємо, DISTINCT у базі. Стеля лишається, але переповнення - відмова,
    /// а не обрізання.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Пар більше за <see cref="MaxBindings"/>.</exception>
    internal static async Task<List<BindingRow>> BindingPairsAsync(
        EcrDbContext db, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tableDefIds);
        var ids = tableDefIds.Distinct().Order().ToList();

        var pairs = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && ids.Contains(b.TableDefId))
            .Select(b => new { b.TableDefId, b.MethodologyId })
            .Distinct()
            .OrderBy(p => p.TableDefId).ThenBy(p => p.MethodologyId)
            .Take(MaxBindings + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return Whole([.. pairs.Select(p => new BindingRow(p.TableDefId, p.MethodologyId))]);
    }

    /// <summary>The pairs, or a refusal when there are more of them than a run takes.</summary>
    private static List<BindingRow> Whole(List<BindingRow> pairs)
    {
        if (pairs.Count > MaxBindings)
        {
            throw new InvalidOperationException(
                $"More than {MaxBindings} 'table x methodology' pairs in the run: the run does not silently truncate bindings.");
        }

        return pairs;
    }

    /// <summary>
    /// Екземпляри таблиць документа з ключем партиції (O3d, I2-2 ФВ-9.8).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ.</param>
    /// <returns>Незавершений запит; фільтри й проєкцію добирає викликач.</returns>
    /// <remarks>
    /// ⛔ Ключі <c>doc.TableInstance</c> — <c>(PeriodKey, …)</c> в усіх індексах
    /// (<c>PK</c> — <c>PeriodKey, Id</c>; <c>UQ</c> — <c>PeriodKey, DocumentId, TableDefId</c>),
    /// і предикат лише за <c>DocumentId</c> сканує <c>UQ_TableInstance</c> у всіх 25
    /// партиціях. <c>PeriodKey IN (SELECT PeriodKey FROM doc.Period)</c> — як у
    /// <c>RowStore.TableInstancesByIdQuery</c> — дає по seek'у на період. Замір на
    /// <c>EcrPerfI2</c> (док 326, фактичний план): скоуп періодів 1 984 читання / 70 мс ЦП →
    /// 66 / 0 мс (24 партиції з seek'ом замість скану 25).
    /// Only the months of the document's own project: those of the others hold nothing of it, and each costs a seek (F150).
    /// Both seeks are named: asked without them, a server with a nearly empty database reads the tables of all documents in every partition, and keeps
    /// that plan when the database fills up.
    /// <para>⚠ Екземпляр, чийого періоду немає в <c>doc.Period</c>, цей запит не знайде
    /// (FK на <c>doc.Period</c> немає) — тому викликачі мають запасний шлях без ключа.</para>
    /// </remarks>
    public static IQueryable<Ecr.Domain.Entities.Documents.TableInstance> DocumentInstancesQuery(
        EcrDbContext db, long documentId)
    {
        ArgumentNullException.ThrowIfNull(db);

        return db.TableInstances
            .FromSql($"""
                SELECT x.*
                  FROM doc.Document AS d
                  JOIN doc.Period AS p WITH (FORCESEEK (UQ_Period (ProjectId))) ON p.ProjectId = d.ProjectId
                  JOIN doc.TableInstance AS x WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                    ON x.PeriodKey = p.PeriodKey AND x.DocumentId = d.Id
                 WHERE d.Id = {documentId}
                """)
            .AsNoTracking();
    }

    /// <summary>A table a document has in some month.</summary>
    /// <param name="TableDefId">Table.</param>
    /// <param name="TemplateVersionId">Template version of the table.</param>
    /// <param name="TemplateId">Its template.</param>
    internal sealed record DocumentTable(int TableDefId, int TemplateVersionId, int TemplateId);

    /// <summary>The tables of a document in all its months, each once, with the template versions they are of.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The order is fixed: the document, the months of its project, its tables there, and only then their versions. A plan the server makes while the
    /// database is nearly empty begins with the versions and asks every month of the installation for every table: 145 thousand pages with forty
    /// projects, and it is kept when the database fills up. A table in a month that is not a period of the project is not found here; no way to
    /// make one is known.
    /// </remarks>
    internal static Task<List<DocumentTable>> DocumentTablesAsync(EcrDbContext db, long documentId, CancellationToken ct)
        => db.Database
            .SqlQuery<DocumentTable>($"""
                SELECT i.TableDefId, s.TemplateVersionId, v.TemplateId
                  FROM (SELECT DISTINCT x.TableDefId
                          FROM doc.Document AS d
                          JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
                          JOIN doc.TableInstance AS x WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                            ON x.PeriodKey = p.PeriodKey AND x.DocumentId = d.Id
                         WHERE d.Id = {documentId}) AS i
                  JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                OPTION (FORCE ORDER, LOOP JOIN)
                """)
            .ToListAsync(ct);

    /// <summary>Прив'язки методологій до таблиць документа, РОЗКЛАДЕНІ ЗА ПЕРІОДАМИ.</summary>
    /// <param name="request">Завдання перерахунку.</param>
    /// <param name="periods">Періоди в скоупі запису, за зростанням.</param>
    /// <param name="skippedSheets">Пропущені (затверджені; ✎ B79 — подані рахуються) аркуші за періодами; їхні таблиці не рахуються.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Прив'язки за ключем періоду; періоду без прив'язок у мапі немає.</returns>
    /// <remarks>
    /// Прив'язка живе в <c>cfg.CalculationBinding</c> і посилається на
    /// <c>TableDefId</c> — опис таблиці. Прогін працює з ЕКЗЕМПЛЯРАМИ, тому
    /// опис розгортається в екземпляри цього документа й періоду.
    ///
    /// ⛔ Саме МАПА ЗА ПЕРІОДАМИ, а не один плаский список. Плаский список був
    /// половиною дефекту річного прогону: він чесно містив екземпляри всіх
    /// місяців року, але віддавався оркестраторові разом з ОДНИМ ключем
    /// періоду — і той різнорідний набір рахувався так, ніби весь належить
    /// одному періоду. Версія методології резолвиться за датою періоду
    /// (ФВ-9.3), а входи (<c>CalculationInputBuilder</c>) читаються зрізом
    /// періоду, тож «період прив'язки» — не метадані, а частина самого
    /// розрахунку.
    /// </remarks>
    private async Task<BindingPlan> BindingsAsync(
        RecalculationRequest request, IReadOnlyList<int> periods,
        Dictionary<int, HashSet<int>> skippedSheets, CancellationToken ct)
    {
        // ⚠ Q-331: методологія прив'язана до `TableDefId`, тобто до конкретної
        // таблиці — і, транзитивно, до аркуша, якому та таблиця належить
        // (`TableDef.SheetDefId`). Звузити прив'язки до аркуша тут БЕЗПЕЧНО
        // так само, як і формули шаблону вище: методологія рахує РЕЗУЛЬТАТ у
        // `calc.CalculationResult` для таблиці цього аркуша, а вхідні дані
        // (`CalculationInputBuilder`) читає з `doc.CellValue` без огляду на
        // те, прив'язку якого аркуша перераховує цей прогін.
        // ⛔ Той самий гейт і для МЕТОДОЛОГІЙ: їхній результат лягає в
        // `calc.CalculationResult` для екземпляра таблиці конкретного періоду,
        // тож екземпляр закритого періоду мусить випасти зі списку прив'язок,
        // а не лише з фази формул. Тепер це не окремий фільтр, а наслідок
        // спільного скоупу: `periods` уже пройшли `ScopePeriodsAsync`, тобто
        // закритого січня в них немає. Дві копії фільтра, які колись стояли
        // тут і у фазі формул, розійтися більше не можуть.
        var scopeKeys = periods.ToList();

        // ⚠ O3d: ключ партиції тут УЖЕ є — `PeriodKey IN (@scopeKeys1, …)` (EF 10 —
        // окремі параметри): фактичний план на EcrPerfI2, док 326 — 12 seek'ів, 40 читань.
        // Додатковий `IN (SELECT PeriodKey FROM doc.Period)` дав би 24 seek'и / 64 читання,
        // тобто гірше, — тому не доданий.
        // G09: a change of a binding marks the months that have a run. A month the job has not begun has none, so the methodologies of the tables come
        // with the month's own instances, one row each: nothing about them is kept from an earlier month of the job.
        var read = await (
                from i in db.TableInstances
                    .AsNoTracking()
                    .OriginalOnly()   // RS: методології прив'язані до таблиць оригіналу; копії рахує лише фаза формул
                where i.DocumentId == request.DocumentId && scopeKeys.Contains(i.PeriodKeyValue)
                from methodologyId in db.CalculationBindings
                    .Where(b => b.TableDefId == i.TableDefId && b.IsActive)
                    .Select(b => (int?)b.MethodologyId)
                    .Distinct()
                    .DefaultIfEmpty()
                orderby i.PeriodKeyValue, i.Id
                select new
                {
                    i.Id,
                    i.TableDefId,
                    i.PeriodKeyValue,
                    SheetDefId = db.TableDefs.Where(td => td.Id == i.TableDefId).Select(td => td.SheetDefId).FirstOrDefault(),
                    MethodologyId = methodologyId,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        List<InstanceRow> instances =
            [.. read.Select(r => new InstanceRow(r.Id, r.TableDefId, r.PeriodKeyValue, r.SheetDefId)).Distinct()];

        if (instances.Count == 0)
        {
            return BindingPlan.Empty;
        }

        var tableDefIds = instances.Select(i => i.TableDefId).Distinct().ToList();
        var bindings = Whole(
        [
            .. read.Where(r => r.MethodologyId is not null)
                .Select(r => new BindingRow(r.TableDefId, r.MethodologyId!.Value))
                .Distinct()
                .OrderBy(b => b.TableDefId)
                .ThenBy(b => b.MethodologyId),
        ]);

        // R4: an approved month keeps the methodologies it was approved with. Without this a binding switched off later would leave
        // the results of the approved sheet out of the next run for good. Read only when the months have approved sheets at all.
        Dictionary<(int Period, int TableDefId), List<int>> approvedMethodologies = skippedSheets.Values.Any(s => s.Count > 0) || request.IncludeApproved
            ? (await ApprovedBindingReads
                    .ReadAsync(db, cache: null, request.DocumentId, scopeKeys, tableDefIds, present: false, ct)
                    .ConfigureAwait(false))
                .Approved
                .Where(a => a.SheetCopyId is null)
                .ToDictionary(a => (a.PeriodKey, a.TableDefId), a => a.Items.Select(i => i.MethodologyId).Distinct().Order().ToList())
            : [];

        // ⛔ RC15 (P2-A/P2-C): які таблиці прогін ПЕРЕРАХОВУЄ («активні») — а які ні:
        //  - область аркуша: лише таблиці цього аркуша;
        //  - весь документ: усі, КРІМ пропущених (поданих/затверджених) аркушів періоду.
        // Методологія, чия прив'язка є хоч в одній активній таблиці періоду, рахується ЦІЛКОМ (усі її
        // прив'язки в періоді): результат лягає за методологією й рядком, а не за таблицею, тож відокремити
        // рядки «чужого» аркуша від «своїх» неможливо, і перенесення старих рядків разом із новими подвоїло б
        // їх. Методології, що прив'язані ЛИШЕ до неактивних таблиць, прогін не рахує — їхні результати
        // переносяться (`ResultCarryOver`) з попереднього актуального прогону.
        bool IsActive(InstanceRow row)
            => (request.SheetDefId is not { } scope || row.SheetDefId == scope)
               && !(skippedSheets.TryGetValue(row.PeriodKeyValue, out var skipped) && skipped.Contains(row.SheetDefId));

        var methodologiesByTable = bindings
            .GroupBy(b => b.TableDefId)
            .ToDictionary(g => g.Key, g => g.Select(b => b.MethodologyId).Distinct().ToList());
        List<int> methodologiesOf(InstanceRow row)
            => approvedMethodologies.GetValueOrDefault((row.PeriodKeyValue, row.TableDefId))
               ?? methodologiesByTable.GetValueOrDefault(row.TableDefId)
               ?? [];

        var touchedByPeriod = instances
            .Where(IsActive)
            .GroupBy(i => i.PeriodKeyValue)
            .ToDictionary(
                g => g.Key,
                g => g.SelectMany(i => methodologiesOf(i)).ToHashSet());

        // ✎ MS (план §13.1, §13.9): методології-скрипти, що ЧИТАЮТЬ таблицю активного екземпляра, і всі, хто читає
        // результати перерахованих, — теж перераховуються, АЛЕ не на затверджених аркушах (D-328, D-493, B79):
        // читач, що живе лише на затвердженому аркуші, лишається зі своїми числами (їх переносить CarryOver), а аркуш
        // отримує ту саму позначку «пропущено, затверджений» (SheetLogAsync), що й формульний залежний.
        var blockedReaders = new HashSet<(int Period, int SheetDefId)>();
        await ExtendTouchedWithScriptReadersAsync(
                instances, IsActive, skippedSheets, methodologiesOf, touchedByPeriod, blockedReaders, ct)
            .ConfigureAwait(false);

        // R4: what only an approval holds; the present bindings do not name it for any table of the period.
        var presentByPeriod = instances
            .GroupBy(i => i.PeriodKeyValue)
            .ToDictionary(g => g.Key, g => g.SelectMany(i => methodologiesByTable.GetValueOrDefault(i.TableDefId) ?? []).ToHashSet());
        bool OnlyHeld(InstanceRow row, int methodologyId)
            => !presentByPeriod[row.PeriodKeyValue].Contains(methodologyId)
               && !(touchedByPeriod.GetValueOrDefault(row.PeriodKeyValue)?.Contains(methodologyId) ?? false);
        List<(InstanceRow Row, int MethodologyId)> heldPairs =
            [.. instances.SelectMany(i => methodologiesOf(i).Where(m => OnlyHeld(i, m)).Select(m => (i, m)))];

        var carryByPeriod = new Dictionary<int, IReadOnlyCollection<int>>();
        var partialByPeriod = new Dictionary<int, IReadOnlySet<long>>();
        foreach (var group in instances.GroupBy(i => i.PeriodKeyValue))
        {
            var touched = touchedByPeriod.GetValueOrDefault(group.Key) ?? [];
            var carry = group
                .SelectMany(i => methodologiesOf(i))
                .Where(id => !touched.Contains(id))
                .Distinct()
                .Order()
                .ToList();
            if (carry.Count > 0)
            {
                carryByPeriod[group.Key] = carry;

                // Таблиця, де одна методологія рахується (спільна з активним аркушем), а інша переноситься: рядки,
                // які закрила перенесена, цей прогін бачить «без правила».
                var partial = group
                    .Where(i => methodologiesOf(i).Any(id => !touched.Contains(id)))
                    .Select(i => i.Id)
                    .ToHashSet();
                if (partial.Count > 0)
                {
                    partialByPeriod[group.Key] = partial;
                }
            }
        }

        // ⚠ `Distinct` — усередині групи періоду, а не над плоским набором:
        // однакова пара (екземпляр, методологія) неможлива в двох періодах,
        // бо екземпляр належить рівно одному періоду, але робити `Distinct`
        // після групування чесніше — воно тоді означає рівно те, що написано.
        // ✎ D-557: СПІЛЬНА методологія (прив'язана і до затвердженої, і до незатвердженої таблиці) рахується на
        // незатверджених, а затверджені екземпляри лишаються зі старими числами: результат має `TableInstanceId`, тож
        // прив'язку затвердженого екземпляра прогін не рахує, а її результати переносяться (`CarryOverInstances`).
        // An approved sheet is never calculated. A result without a table instance (before D-401) is carried over to the instance that shows it, by the key
        // of the row (CarryOverResultsAsync). Only the methodologies that nothing but an approval holds ask whether such results exist.
        var heldIds = heldPairs.Select(p => p.Row.Id).Distinct().ToList();
        // ⛔ Джерело результатів — те саме, що в `CarryOverResultsAsync` (`CurrentRunSelection`: документний прогін
        // періоду має перевагу над проєктним). ✎ D-560: з перечитуванням прогонів (прибирання витіснених одразу).
        var legacyPeriods = heldIds.Count == 0
            ? []
            : (await CurrentRunSelection.ApprovedAttributionAsync(
                    db,
                    request.DocumentId,
                    [.. heldPairs.Select(p => p.Row.PeriodKeyValue).Distinct()],
                    heldIds,
                    ct)
                .ConfigureAwait(false)).LegacyPeriods;

        bool IsApproved(InstanceRow row)
            => skippedSheets.TryGetValue(row.PeriodKeyValue, out var approved) && approved.Contains(row.SheetDefId);

        var carryInstances = new Dictionary<int, (HashSet<int> Methodologies, HashSet<long> Instances)>();
        foreach (var i in instances.Where(IsApproved))
        {
            var touchedHere = touchedByPeriod.GetValueOrDefault(i.PeriodKeyValue);
            var shared = methodologiesOf(i)
                .Where(m => touchedHere?.Contains(m) ?? false)
                .ToList();
            if (shared.Count == 0)
            {
                continue;
            }

            if (!carryInstances.TryGetValue(i.PeriodKeyValue, out var entry))
            {
                carryInstances[i.PeriodKeyValue] = entry = ([], []);
            }

            entry.Methodologies.UnionWith(shared);
            entry.Instances.Add(i.Id);
        }

        // R4 (review of part 2): carried over whole, a methodology switched off everywhere would keep its numbers on the open
        // sheets too, run after run. Where results without a table instance exist the sheets cannot be told apart: whole, as before.
        var heldByPeriod = new Dictionary<int, IReadOnlyList<HeldCarryOver>>();
        foreach (var period in heldPairs.Where(p => !legacyPeriods.Contains(p.Row.PeriodKeyValue)).GroupBy(p => p.Row.PeriodKeyValue))
        {
            // Methodologies of the same table instances go in one copy.
            heldByPeriod[period.Key] =
            [
                .. period
                    .GroupBy(p => p.MethodologyId, p => p.Row.Id)
                    .Select(g => (MethodologyId: g.Key, Instances: g.Distinct().Order().ToList()))
                    .GroupBy(g => string.Join(',', g.Instances), StringComparer.Ordinal)
                    .Select(g => new HeldCarryOver([.. g.Select(m => m.MethodologyId).Order()], g.First().Instances)),
            ];

            var held = period.Select(p => p.MethodologyId).ToHashSet();
            List<int> whole = [.. carryByPeriod[period.Key].Where(m => !held.Contains(m))];
            if (whole.Count > 0)
            {
                carryByPeriod[period.Key] = whole;
            }
            else
            {
                carryByPeriod.Remove(period.Key);
            }
        }

        var recomputedOnSubmitted = 0;
        var byPeriod = instances
            .Where(i => !IsApproved(i))
            .SelectMany(i => methodologiesOf(i)
                .Where(m => touchedByPeriod.GetValueOrDefault(i.PeriodKeyValue)?.Contains(m) ?? false)
                .Select(m => new PeriodBindingRow(i.PeriodKeyValue, new CalculationBindingRef(i.Id, m))))
            .GroupBy(row => row.PeriodKeyValue)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<CalculationBindingRef>)
                    [.. group.Select(row => row.Binding).Distinct()]);

        // Чесне попередження: спільна методологія перерахована й на ПОДАНОМУ аркуші (рахунок — лише для журналу).
        foreach (var i in instances.Where(i => !IsActive(i)))
        {
            recomputedOnSubmitted += byPeriod.TryGetValue(i.PeriodKeyValue, out var list)
                ? list.Count(b => b.TableInstanceId == i.Id)
                : 0;
        }

        // D2-03: аркуші, чиї таблиці прогін перерахував методологіями, — їх перевіряє `GuardSheetsAsync`.
        // Also those that a run of one sheet calculates along, a shared methodology or a reader: approved meanwhile, they keep their numbers.
        var activeSheets = instances
            .Where(i => byPeriod.TryGetValue(i.PeriodKeyValue, out var periodBindings)
                        && periodBindings.Any(b => b.TableInstanceId == i.Id))
            .GroupBy(i => i.PeriodKeyValue)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<int>)[.. g.Select(i => i.SheetDefId).Distinct().Order()]);

        return new BindingPlan(byPeriod, carryByPeriod, recomputedOnSubmitted, activeSheets, partialByPeriod, blockedReaders)
        {
            Tables = tableDefIds,
            Pairs = bindings,
            CarryOverInstances = carryInstances.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyCollection<int>)[.. pair.Value.Methodologies.Order()],
                EqualityComparer<int>.Default),
            CarryOverInstanceIds = carryInstances.ToDictionary(
                pair => pair.Key, pair => (IReadOnlyCollection<long>)[.. pair.Value.Instances.Order()]),
            CarryOverHeld = heldByPeriod,
            CalculatedSheets = instances
                .GroupBy(i => i.PeriodKeyValue)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyDictionary<int, bool>)g.GroupBy(i => i.SheetDefId, methodologiesOf)
                        .Where(sheet => sheet.Any(m => m.Count > 0))
                        .ToDictionary(
                            sheet => sheet.Key,
                            sheet => !(skippedSheets.TryGetValue(g.Key, out var approved) && approved.Contains(sheet.Key))
                                     && sheet.All(m => m.TrueForAll(id => touchedByPeriod.GetValueOrDefault(g.Key)?.Contains(id) ?? false)))),
        };
    }

    /// <summary>
    /// Додає до «зачеплених» методологій періоду (а) ті, чиї опубліковані версії-скрипти читають код таблиці будь-якого
    /// активного екземпляра цього періоду (<c>calc.MethodologyReadTable</c>), і (б) транзитивно всіх, хто читає
    /// результати вже зачеплених (<c>calc.MethodologyDependency</c>).
    /// </summary>
    /// <param name="instances">Екземпляри таблиць документа в скоупі.</param>
    /// <param name="isActive">Чи екземпляр перераховується цим прогоном.</param>
    /// <param name="approvedSheets">Затверджені аркуші за періодами (<see cref="ApprovalsAsync"/>): їх не перераховує жоден прогін.</param>
    /// <param name="methodologiesOf">Methodologies of an instance: those of the approval for an approved month, the present ones otherwise.</param>
    /// <param name="touchedByPeriod">Зачеплені методології за періодами; доповнюється на місці.</param>
    /// <param name="blockedReaders">
    /// Затверджені аркуші (період, аркуш) із читачами, які довелося б перерахувати, але затвердження не дозволяє: для них
    /// <see cref="SheetLogAsync"/> пише позначку «пропущено» навіть коли аркуш поза областю прогону.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Формульний документ платить двома дрібними читаннями на прогін (коди таблиць, читачі) — ребер і читачів
    /// там немає, і множини лишаються без змін. Читачі, прив'язок яких у документі нема, у перелік прив'язок не
    /// потрапляють: його складають прив'язки, а не цей набір.
    /// <para>
    /// ⛔ Затверджений аркуш не перераховується (D-328, D-493: пропускаються лише затверджені; B79). Читач потрапляє в
    /// набір періоду, лише коли має прив'язку на НЕзатвердженому екземплярі цього періоду (аркуш поза областю прогону —
    /// так, затверджений — ні); через не доданого читача ланцюг далі не йде: його числа не змінилися. Читач, прив'язаний
    /// і до затвердженої, і до незатвердженої таблиці, рахується цілком, як і кожна спільна методологія (RC15, D-328).
    /// </para>
    /// </remarks>
    private async Task ExtendTouchedWithScriptReadersAsync(
        IReadOnlyList<InstanceRow> instances,
        Func<InstanceRow, bool> isActive,
        Dictionary<int, HashSet<int>> approvedSheets,
        Func<InstanceRow, List<int>> methodologiesOf,
        Dictionary<int, HashSet<int>> touchedByPeriod,
        HashSet<(int Period, int SheetDefId)> blockedReaders,
        CancellationToken ct)
    {
        var active = instances.Where(isActive).ToList();
        if (active.Count == 0 || touchedByPeriod.Count == 0)
        {
            return;
        }

        var defIds = active.Select(i => i.TableDefId).Distinct().Order().ToList();
        var codeById = await CalculationJobCache.SharedReadAsync(
                "table-codes:" + string.Join(',', defIds),
                async () => (IReadOnlyDictionary<int, string>)await db.TableDefs
                    .AsNoTracking()
                    .Where(t => defIds.Contains(t.Id))
                    .OrderBy(t => t.Id)
                    .Select(t => new { t.Id, t.Code })
                    .ToDictionaryAsync(t => t.Id, t => t.Code, ct)
                    .ConfigureAwait(false),
                ct)
            .ConfigureAwait(false);

        var store = new ScriptRuntimeStore(db);
        var readers = await store
            .GetReadersOfTablesAsync([.. codeById.Values.Distinct(StringComparer.OrdinalIgnoreCase)], ct)
            .ConfigureAwait(false);
        var edges = await store.GetDependencyEdgesAsync(ct).ConfigureAwait(false);
        if (readers.Count == 0 && edges.Count == 0)
        {
            return;
        }

        var readersOfSource = edges.ToLookup(e => e.ToMethodologyId, e => e.FromMethodologyId);
        foreach (var (period, touched) in touchedByPeriod)
        {
            var codes = active
                .Where(i => i.PeriodKeyValue == period)
                .Select(i => codeById.GetValueOrDefault(i.TableDefId))
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Методології, прив'язані до НЕзатверджених екземплярів періоду: лише їх можна перераховувати.
            var recalculable = instances
                .Where(i => i.PeriodKeyValue == period
                            && !(approvedSheets.TryGetValue(period, out var approved) && approved.Contains(i.SheetDefId)))
                .SelectMany(i => methodologiesOf(i))
                .ToHashSet();
            var blocked = new HashSet<int>();
            foreach (var reader in readers.Where(r => codes.Contains(r.TableCode)))
            {
                if (recalculable.Contains(reader.MethodologyId))
                {
                    touched.Add(reader.MethodologyId);
                }
                else if (!touched.Contains(reader.MethodologyId))
                {
                    blocked.Add(reader.MethodologyId);
                }
            }

            var frontier = new Queue<int>(touched);
            while (frontier.TryDequeue(out var source))
            {
                foreach (var reader in readersOfSource[source])
                {
                    if (recalculable.Contains(reader))
                    {
                        if (touched.Add(reader))
                        {
                            frontier.Enqueue(reader);
                        }
                    }
                    else if (!touched.Contains(reader))
                    {
                        blocked.Add(reader);
                    }
                }
            }

            foreach (var i in instances.Where(i => i.PeriodKeyValue == period
                                                   && approvedSheets.TryGetValue(period, out var approved)
                                                   && approved.Contains(i.SheetDefId)
                                                   && methodologiesOf(i).Any(m => blocked.Contains(m) && !touched.Contains(m))))
            {
                blockedReaders.Add((period, i.SheetDefId));
            }
        }
    }

    /// <summary>Results of methodologies that only approvals still hold, of the table instances named.</summary>
    private sealed record HeldCarryOver(IReadOnlyCollection<int> MethodologyIds, IReadOnlyCollection<long> TableInstanceIds);

    /// <summary>Прив'язки методологій за періодами, що переносити з попереднього прогону, і лічильник для журналу.</summary>
    /// <param name="Bindings">Прив'язки, які рахує прогін, за ключем періоду.</param>
    /// <param name="CarryOver">Методології, чиї результати переносяться з попереднього актуального прогону, за періодом.</param>
    /// <param name="RecomputedOnInactive">
    /// Скільки прив'язок неактивних (поза областю/пропущених) таблиць перераховано через спільну методологію.
    /// </param>
    /// <param name="ActiveSheets">
    /// D2-03: аркуші, чиї таблиці прогін перераховує методологіями, за періодом (за зростанням Id).
    /// </param>
    /// <param name="BlockedReaders">
    /// Затверджені аркуші (період, аркуш), де читач результатів/таблиць перерахованого джерела НЕ перераховано, бо аркуш затверджено.
    /// </param>
    /// <param name="PartialTables">
    /// Екземпляри таблиць періоду, де хоч одна прив'язана методологія переноситься, а не рахується. Їхні рядки прогін
    /// бачить не всіма методологіями, тож діагностика рядків (без правила, відхилені) і заміна проблем таблиці для них
    /// не робиться — лишаються проблеми попереднього повного проходу (live 11.11, doc 96: хибне NoMatchingRule).
    /// </param>
    private sealed record BindingPlan(
        IReadOnlyDictionary<int, IReadOnlyList<CalculationBindingRef>> Bindings,
        IReadOnlyDictionary<int, IReadOnlyCollection<int>> CarryOver,
        int RecomputedOnInactive,
        IReadOnlyDictionary<int, IReadOnlyList<int>> ActiveSheets,
        IReadOnlyDictionary<int, IReadOnlySet<long>> PartialTables,
        IReadOnlySet<(int Period, int SheetDefId)> BlockedReaders)
    {
        /// <summary>Tables whose bindings the plan has read.</summary>
        public List<int> Tables { get; init; } = [];

        /// <summary>G09: the methodologies those tables were bound to, ordered as <see cref="BindingPairsAsync"/> gives them.</summary>
        public IReadOnlyList<BindingRow> Pairs { get; init; } = [];

        /// <summary>✎ D-557: спільні методології періоду, чиї результати ЗАТВЕРДЖЕНИХ екземплярів переносяться (а не рахуються).</summary>
        public IReadOnlyDictionary<int, IReadOnlyCollection<int>> CarryOverInstances { get; init; }
            = ReadOnlyDictionary<int, IReadOnlyCollection<int>>.Empty;

        /// <summary>✎ D-557: ті затверджені екземпляри таблиць, за якими переносяться <see cref="CarryOverInstances"/>.</summary>
        public IReadOnlyDictionary<int, IReadOnlyCollection<long>> CarryOverInstanceIds { get; init; }
            = ReadOnlyDictionary<int, IReadOnlyCollection<long>>.Empty;

        /// <summary>R4: what only the approvals hold: the methodologies and the table instances of the approved sheets.</summary>
        public IReadOnlyDictionary<int, IReadOnlyList<HeldCarryOver>> CarryOverHeld { get; init; }
            = ReadOnlyDictionary<int, IReadOnlyList<HeldCarryOver>>.Empty;

        /// <summary>Whether the run takes the results of the methodology in this table over from the present run.</summary>
        /// <param name="period">Month.</param>
        /// <param name="tableInstanceId">Table instance.</param>
        /// <param name="methodologyId">Methodology.</param>
        public bool CarriesOver(int period, long tableInstanceId, int methodologyId)
            => (CarryOver.TryGetValue(period, out var whole) && whole.Contains(methodologyId))
               || (CarryOverInstances.TryGetValue(period, out var shared) && shared.Contains(methodologyId)
                   && CarryOverInstanceIds.TryGetValue(period, out var instances) && instances.Contains(tableInstanceId))
               || (CarryOverHeld.TryGetValue(period, out var held)
                   && held.Any(h => h.MethodologyIds.Contains(methodologyId) && h.TableInstanceIds.Contains(tableInstanceId)));

        /// <summary>The results of approved sheets that the run takes over from the present one, although it may calculate their methodology.</summary>
        /// <param name="period">Month.</param>
        public IEnumerable<(long Instance, int MethodologyId)> TakenOver(int period)
            => (CarryOverInstances.GetValueOrDefault(period) ?? [])
                .SelectMany(m => (CarryOverInstanceIds.GetValueOrDefault(period) ?? []).Select(i => (i, m)))
                .Concat((CarryOverHeld.GetValueOrDefault(period) ?? []).SelectMany(h => h.MethodologyIds.SelectMany(m => h.TableInstanceIds.Select(i => (i, m)))));

        /// <summary>
        /// By month: every sheet with methodologies, and whether the run calculates all of them (the sheet asked for and those that only
        /// read it; never an approved one).
        /// </summary>
        public IReadOnlyDictionary<int, IReadOnlyDictionary<int, bool>> CalculatedSheets { get; init; }
            = ReadOnlyDictionary<int, IReadOnlyDictionary<int, bool>>.Empty;

        /// <summary>Порожній план: нічого не рахується й не переноситься.</summary>
        public static readonly BindingPlan Empty = new(
            ReadOnlyDictionary<int, IReadOnlyList<CalculationBindingRef>>.Empty,
            ReadOnlyDictionary<int, IReadOnlyCollection<int>>.Empty,
            0,
            ReadOnlyDictionary<int, IReadOnlyList<int>>.Empty,
            ReadOnlyDictionary<int, IReadOnlySet<long>>.Empty,
            new HashSet<(int Period, int SheetDefId)>());
    }

    /// <summary>Аркуші документа, які прогін періоду перерахував методологіями (D2-03).</summary>
    /// <param name="DocumentId">Документ.</param>
    /// <param name="Sheets">Аркуші за зростанням Id — у цьому порядку беруться блокування.</param>
    /// <param name="Bindings">✎ B79: прив'язки (екземпляр × методологія), які прогін періоду перерахував для документа.</param>
    private sealed record SheetGuard(
        long DocumentId, IReadOnlyList<int> Sheets, IReadOnlyList<CalculationBindingRef> Bindings)
    {
        /// <summary>What the run takes over from the present one for the document.</summary>
        public BindingPlan Plan { get; init; } = BindingPlan.Empty;
    }

    /// <summary>
    /// D2-03: перевірка перед перемиканням актуальності прогону періоду — у ТІЙ САМІЙ
    /// транзакції (<see cref="RunCalculationHandler.CompleteAsync"/>, <c>beforeSwitch</c>).
    /// </summary>
    /// <param name="period">Період прогону.</param>
    /// <param name="guards">Перераховані аркуші за документами.</param>
    /// <param name="request">
    /// Завдання: ✎ B80 N5 — явне перекриття «й затверджені» (затверджені аркуші скоупу не відмовляють).
    /// </param>
    /// <param name="held">Sheets the switch has locked already, with their states: not locked and not read again.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="ConcurrencyConflictException">
    /// <c>ECR-CALC-0409</c> <c>recalcStateChanged</c>: аркуш ЗАТВЕРДЖЕНО
    /// під час прогону (період — <see cref="HoldMonthAsync"/>). Відмова відкочує перемикання; прогін стає <c>Failed</c>,
    /// попередній лишається актуальним, а повтор задачі (<c>JobRetryPolicy</c> повторює
    /// конфлікт стану) планує вже з новим станом — затверджений аркуш пропустить і перенесе.
    /// ✎ B79: аркуш, ПОДАНИЙ під час прогону, не відмовляє — подані перераховує кожен прогін; позначку він отримає,
    /// якщо числа змінилися (<see cref="ResultChangesAsync"/> читає стан уже під цим блокуванням).
    /// </exception>
    /// <remarks>
    /// ⛔ Аркуш — через спільне блокування <see cref="ISheetEditGate.EnterEditAsync"/>, яке
    /// подання бере винятково: подання, що йшло паралельно, до цього моменту вже
    /// зафіксоване (і ми його бачимо) або чекатиме нашого коміту (і тоді перевірить
    /// <c>IsStale</c> уже за новим прогоном). Блокування — за зростанням (документ, аркуш),
    /// як у <c>RecalculationService.EnterSheetsAsync</c>. Без воріт (пряме конструювання в
    /// тестах) — той самий стан читається без блокування.
    /// </remarks>
    private async Task GuardSheetsAsync(
        int period, IReadOnlyList<SheetGuard> guards, RecalculationRequest request, HeldSheetStates held, CancellationToken ct)
    {
        var includeApproved = request.IncludeApproved;

        // ⛔ X6-02: чекати дозволено лише перший аркуш — поки нічого не тримаємо. Далі без
        // черги: інакше, чекаючи аркуш N із S на попередніх, перемикання ставило б за собою
        // подання тих аркушів і автозбереження їхніх редакторів. Відмова (`ECR-DOC-4091`)
        // відкочує перемикання, як і `recalcStateChanged`; викликач повторює лише цю транзакцію,
        // а вичерпавши повтори — відкладає задачу (Y1-02).
        var holdsAny = held.Count > 0;

        foreach (var guard in guards.OrderBy(g => g.DocumentId))
        {
            foreach (var sheetDefId in guard.Sheets)
            {
                var status = held.TryGetValue((guard.DocumentId, new SheetPeriod(sheetDefId, null, period)), out var known)
                    ? known
                    : sheetGate is not null
                    ? await (holdsAny
                            ? sheetGate.EnterEditNoWaitAsync(guard.DocumentId, sheetDefId, new PeriodKey(period), ct)
                            : sheetGate.EnterEditAsync(guard.DocumentId, sheetDefId, new PeriodKey(period), ct))
                        .ConfigureAwait(false)
                    : await db.ApprovalStates
                        .AsNoTracking()
                        .OriginalOnly()
                        .ExceptWorkflowNone(db) // ✎ B138: як SheetEditGate - версія без погодження = Draft
                        .Where(a => a.DocumentId == guard.DocumentId && a.SheetDefId == sheetDefId && a.PeriodKey == period)
                        .Select(a => (Domain.Enums.DocumentStatus?)a.Status)
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false) ?? Domain.Enums.DocumentStatus.Draft;
                holdsAny = true;

                // ✎ B79 (слово людини 16.11): поданий аркуш перемикає будь-який прогін, і нічний теж; затверджений — ніколи,
                // ✎ B80 N5 (D-554): крім явного перекриття адміністратора (`IncludeApproved`) — аркуш у скоупі саме через нього.
                if (status is Domain.Enums.DocumentStatus.Approved && !includeApproved)
                {
                    throw StateChanged(guard.DocumentId, period, sheetDefId);
                }
            }
        }
    }

    /// <summary>
    /// Reads the month again and holds it to the end of the switch: neither the formulas nor the results of a closed month
    /// change. Called after the sheets, the formula sheets included (<see cref="GuardSheetsAsync"/>): read earlier, a period
    /// closed while the switch waits for a sheet would get the new numbers, and closing would wait for that sheet too.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="period">Period of the run.</param>
    /// <param name="guards">Documents of the run.</param>
    /// <param name="request">The job's request: its administrator exception (AC-45) lets a closed month be written.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException"><c>ECR-CALC-0409</c> <c>recalcStateChanged</c>: closed meanwhile.</exception>
    /// <exception cref="Ecr.Application.Errors.BusinessRuleException"><c>ECR-CALC-4221</c>: archiving started meanwhile.</exception>
    /// <remarks>A period without a row does not refuse, as in <see cref="RefusedPeriodsAsync"/>; an archive always does.</remarks>
    private async Task HoldMonthAsync(
        int projectId, int period, IReadOnlyList<SheetGuard> guards, RecalculationRequest request, CancellationToken ct)
    {
        if (guards.Count == 0)
        {
            await GuardPeriodWithoutDocumentsAsync(projectId, period, request, ct).ConfigureAwait(false);
            return;
        }

        // The same rule and the same held read as a formula write outside the switch (RecalculationService). The real store, on
        // this transaction: the rule must not depend on what the job was composed with. One command per document; a run has one
        // document (a project request is split into document jobs, FanOutAsync).
        var months = new PeriodStore(db, clock, windowDefaults, windowResolver);
        foreach (var documentId in guards.Select(g => g.DocumentId).Distinct().Order())
        {
            var denial = await months
                .HoldForRecalculationAsync(documentId, period, request.AllowsClosed(period), ct)
                .ConfigureAwait(false);
            if (denial != RecalculationWriteDenial.None)
            {
                throw RecalculationWritePolicy.ChangedMidRun(denial, documentId, period);
            }
        }
    }

    /// <summary>The project and the period of a run without documents, right before its switch (<see cref="HoldMonthAsync"/>).</summary>
    /// <remarks>
    /// Such a run carries no results: every document of a run adds its guard in the loop that computes it, so no guard means a
    /// project without documents. Not reachable in the product - a project request is split into document jobs whenever there is
    /// a scheduler (<see cref="FanOutAsync"/>). The period is held here all the same, so that no switch reads it unprotected.
    /// </remarks>
    private async Task GuardPeriodWithoutDocumentsAsync(
        int projectId, int period, RecalculationRequest request, CancellationToken ct)
    {
        // ⛔ B69: архівація могла початися, поки прогін рахував, — перемикання в архівованому проєкті не відбувається.
        // ✎ P6b: і сам факт перенесення періоду в архів — у тому самому запиті (без нового звернення).
        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new
            {
                p.Status,
                p.IsArchiving,
                LastArchiveDirection = db.ArchiveRuns
                    .Where(r => r.ProjectId == p.Id && r.Status == "Completed" && r.FromPeriodKey <= period && r.ToPeriodKey >= period)
                    .OrderByDescending(r => r.StartedAt)
                    .Select(r => r.Direction)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (project is not null
            && RecalculationWritePolicy.CheckProject(
                project.Status, project.IsArchiving, project.LastArchiveDirection == Domain.Entities.Integration.ArchiveRun.ToArchive)
                is var projectDenial
            && projectDenial != RecalculationWriteDenial.None)
        {
            throw RecalculationWritePolicy.Reject(projectDenial, period);
        }

        // ⛔ X6-01: стан — ЕФЕКТИВНИЙ (F-08), а не збережений: прогін, що завершується між
        // `ComputedCloseAt` і найближчою годинною задачею станів, інакше перемикав актуальність
        // у вже закритому періоді без погодження S1.
        // ✎ recalc-window (рішення людини 12.12): закритий для вводу місяць перемикається, доки відкрите вікно проєкту.
        var months = request.AllowsClosed(period)
            ? db.Periods.Where(p => p.ProjectId == projectId && p.PeriodKeyValue == period)
            : db.Periods.FromSql(
                $"SELECT * FROM doc.Period WITH (REPEATABLEREAD, ROWLOCK) WHERE ProjectId = {projectId} AND PeriodKey = {period}");
        var stateRow = (await EffectiveStatesAsync(months, ct)
                .ConfigureAwait(false))
            .FirstOrDefault();
        var state = stateRow?.State;
        var window = stateRow?.Window ?? RecalculationWindowState.Open;

        if (state == Domain.Enums.PeriodState.Closed && request.AllowsClosed(period))
        {
            state = Domain.Services.DocumentPeriodReopenRule.Apply(Domain.Enums.PeriodState.Closed, true);
        }

        if (state is { } current
            && RecalculationWritePolicy.Check(window, current, false) != RecalculationWriteDenial.None)
        {
            throw StateChanged(0, period, sheetDefId: null);
        }
    }

    /// <summary>
    /// Review LOW-3: a newer run of the same document and period is current - the switch of <paramref name="runId"/> is
    /// refused as superseded (<c>SwitchCurrentRunAsync</c>, the same rule: same document axis, larger Id).
    /// </summary>
    private Task<bool> NewerCurrentRunAsync(int projectId, long documentId, int period, long runId, CancellationToken ct)
        => db.CalculationRuns
            .AsNoTracking()
            .AnyAsync(
                r => r.ProjectId == projectId
                     && r.PeriodKey == period
                     && r.DocumentId == documentId
                     && r.Id > runId
                     && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus,
                ct);

    /// <summary>Configuration key of <see cref="PendingFormulaMaxCells"/> (DESIGN 2).</summary>
    public const string PendingFormulaMaxCellsKey = FormulaWriteDeferral.MaxCellsKey;

    /// <summary>Default of <see cref="PendingFormulaMaxCellsKey"/>.</summary>
    public const int DefaultPendingFormulaMaxCells = FormulaWriteDeferral.DefaultMaxCells;

    /// <summary>Value of <see cref="PendingFormulaMaxCellsKey"/> for new instances.</summary>
    public static int ConfiguredPendingFormulaMaxCells { get; private set; } = DefaultPendingFormulaMaxCells;

    /// <summary>
    /// Review LOW-1 (DESIGN 2): unwritten formula cells one step may hold until its switches; past it the step fails closed
    /// (nothing written, the previous state stays).
    /// </summary>
    public int PendingFormulaMaxCells { get; init; } = ConfiguredPendingFormulaMaxCells;

    /// <summary>Configuration key of <see cref="CellChangeSkewSeconds"/>.</summary>
    public const string CellChangeSkewSecondsKey = "Jobs:Recalculation:CellChangeSkewSeconds";

    /// <summary>
    /// Fallback of <see cref="CellChangeSkewSeconds"/> when the key is absent: the project's D-562 allowance (60 min, the same as
    /// <see cref="NightlyInputsSkew"/> and <see cref="NightlyInputChangeQuery.SubmitRecalculationMargin"/>; pinned by a test,
    /// equal to appsettings.json).
    /// </summary>
    public const int DefaultCellChangeSkewSeconds = 3600;

    /// <summary>Smallest accepted <see cref="CellChangeSkewSeconds"/> (a clock skew allowance near zero masks real changes).</summary>
    public const int MinCellChangeSkewSeconds = 60;

    /// <summary>
    /// S1 review (MED): clock skew allowance between the hosts that stamp <c>aud.CellChange.ChangedAt</c> and the job, used as
    /// the lower <c>ChangedAt</c> bound of the "written after the previous run" check. Set once at startup.
    /// </summary>
    public static int CellChangeSkewSeconds { get; private set; } = DefaultCellChangeSkewSeconds;

    /// <summary>Configuration key of <see cref="StepBudgetMs"/> (PR5).</summary>
    public const string StepBudgetMsKey = "Jobs:Recalculation:StepBudgetMs";

    /// <summary>
    /// Value of <see cref="StepBudgetMsKey"/> for new instances (absent — 0, one month per chain step as before;
    /// appsettings sets the shipped value).
    /// </summary>
    public static int ConfiguredStepBudgetMs { get; private set; }

    /// <summary>
    /// ✎ PR5: how long one chain step may keep running further months in place (ms); 0 — one month per step.
    /// </summary>
    public int StepBudgetMs { get; init; } = ConfiguredStepBudgetMs;

    /// <summary>Configuration key of <see cref="YieldToQueuedAfterMs"/> (review #1366 MED).</summary>
    public const string YieldToQueuedAfterMsKey = "Jobs:Recalculation:YieldToQueuedAfterMs";

    /// <summary>
    /// Default of <see cref="YieldToQueuedAfterMsKey"/>: 1 ms — the step yields at the next month boundary once a claimable job
    /// of another target waits. Measured on the live copy (#1366, 3 runs each, waits with both workers busy): 1 ms gave p50
    /// 2.8 s / p95 7.1 s, 2000 ms gave 3.5 s / 8.1 s; the per-step chain gave 35–180 s.
    /// </summary>
    public const int DefaultYieldToQueuedAfterMs = 1;

    /// <summary>Value of <see cref="YieldToQueuedAfterMsKey"/> for new instances.</summary>
    public static int ConfiguredYieldToQueuedAfterMs { get; private set; } = DefaultYieldToQueuedAfterMs;

    /// <summary>
    /// ✎ Review #1366 MED (fairness, 1000 users): an in-place step yields its slot once a job of another target has been
    /// waiting in the lane this long (ms); 0 — no such yield (only the document's own waiters).
    /// </summary>
    public int YieldToQueuedAfterMs { get; init; } = ConfiguredYieldToQueuedAfterMs;

    /// <summary>Configuration key of <see cref="YieldToSystemAfterMs"/>.</summary>
    public const string YieldToSystemAfterMsKey = "Jobs:Recalculation:YieldToSystemAfterMs";

    /// <summary>
    /// Default of <see cref="YieldToSystemAfterMsKey"/> (decision 22.12): a system job - the cascade of a batch, a nightly run -
    /// may wait 30 s behind a running chain; its months are shown as out of date meanwhile.
    /// </summary>
    public const int DefaultYieldToSystemAfterMs = 30_000;

    /// <summary>Value of <see cref="YieldToSystemAfterMsKey"/> for new instances.</summary>
    public static int ConfiguredYieldToSystemAfterMs { get; private set; } = DefaultYieldToSystemAfterMs;

    /// <summary>
    /// integ-recalc-queue: how long a system job waits (ms) before a chain gives up its slot to it (<see cref="YieldRule"/>);
    /// 0 - a chain never does.
    /// </summary>
    public int YieldToSystemAfterMs { get; init; } = ConfiguredYieldToSystemAfterMs;

    /// <summary>Configuration key of <see cref="YieldToStartedAfterMs"/>.</summary>
    public const string YieldToStartedAfterMsKey = "Jobs:Recalculation:YieldToStartedAfterMs";

    /// <summary>
    /// Default of <see cref="YieldToStartedAfterMsKey"/>: 10 minutes. Two hundred chains need up to 17 minutes for one month each
    /// (5 s a month, one slot): with a shorter patience they would stop each other after every month, and each stop costs a claim
    /// that reads the settings again; with a longer one a half-calculated document would wait too long for its next month.
    /// </summary>
    public const int DefaultYieldToStartedAfterMs = 600_000;

    /// <summary>Value of <see cref="YieldToStartedAfterMsKey"/> for new instances.</summary>
    public static int ConfiguredYieldToStartedAfterMs { get; private set; } = DefaultYieldToStartedAfterMs;

    /// <summary>
    /// integ-recalc-queue: how long a system chain between its steps waits (ms) before a running chain gives up its slot to it;
    /// 0 - a running chain never does.
    /// </summary>
    public int YieldToStartedAfterMs { get; init; } = ConfiguredYieldToStartedAfterMs;

    /// <summary>Applies <see cref="StepBudgetMsKey"/> (absent — 0), <see cref="YieldToQueuedAfterMsKey"/>, <see cref="YieldToSystemAfterMsKey"/> and <see cref="YieldToStartedAfterMsKey"/>.</summary>
    /// <param name="configuration">Application configuration.</param>
    public static void ConfigureStepBudget(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var ms = int.TryParse(
            configuration[StepBudgetMsKey], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
        ArgumentOutOfRangeException.ThrowIfNegative(ms);
        ConfiguredStepBudgetMs = ms;

        var wait = int.TryParse(
            configuration[YieldToQueuedAfterMsKey], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var waitValue)
            ? waitValue
            : DefaultYieldToQueuedAfterMs;
        ArgumentOutOfRangeException.ThrowIfNegative(wait);
        ConfiguredYieldToQueuedAfterMs = wait;

        var systemWait = int.TryParse(
            configuration[YieldToSystemAfterMsKey], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var systemWaitValue)
            ? systemWaitValue
            : DefaultYieldToSystemAfterMs;
        ArgumentOutOfRangeException.ThrowIfNegative(systemWait);
        ConfiguredYieldToSystemAfterMs = systemWait;

        var startedWait = int.TryParse(
            configuration[YieldToStartedAfterMsKey], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var startedWaitValue)
            ? startedWaitValue
            : DefaultYieldToStartedAfterMs;
        ArgumentOutOfRangeException.ThrowIfNegative(startedWait);
        ConfiguredYieldToStartedAfterMs = startedWait;

        var maxCells = int.TryParse(
            configuration[PendingFormulaMaxCellsKey], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var maxCellsValue)
            ? maxCellsValue
            : DefaultPendingFormulaMaxCells;
        ArgumentOutOfRangeException.ThrowIfNegative(maxCells);
        ConfiguredPendingFormulaMaxCells = maxCells;
    }

    /// <summary>Applies <see cref="CellChangeSkewSecondsKey"/> (absent — <see cref="DefaultCellChangeSkewSeconds"/>).</summary>
    /// <param name="configuration">Application configuration.</param>
    public static void ConfigureCellChangeSkew(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var seconds = int.TryParse(
            configuration[CellChangeSkewSecondsKey], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : DefaultCellChangeSkewSeconds;
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, MinCellChangeSkewSeconds);
        CellChangeSkewSeconds = seconds;
    }

    /// <summary>
    /// ✎ S1: the step reproduced the numbers of the previous current run of the document and period — record the run whose
    /// numbers they are (its own <c>NumbersChangedRunId</c>, else its Id). No previous document run — stays NULL (this run).
    /// </summary>
    /// <remarks>
    /// ✎ S1 review (HIGH): "the step wrote nothing" compares with the CURRENT cells, not with the previous run's numbers — an
    /// incremental formula recalculation after an edit may already have rewritten the period. So the previous run counts only
    /// if no cell of the document × period was written after it (<c>aud.CellChange.Id</c> above its
    /// <c>CellChangeWatermark</c>, any origin); unknown watermark — not marked (the run is its own numbers).
    /// <para>
    /// S1 review (MED): <c>Id &gt; watermark</c> is the real condition, but on its own it is a residual filter over the whole
    /// audit history of the document × period. The <c>ChangedAt</c> lower bound (the previous run's end minus
    /// <see cref="CellChangeSkewSeconds"/>) makes it a range seek with partition elimination; any write after the run
    /// (its Id is above the watermark) is stamped no earlier than that bound, up to the clock skew between hosts.
    /// </para>
    /// <para>
    /// S1 re-check (HIGH): submit-recalculation writes (<see cref="Application.Documents.CellChangeOrigins.SubmitRecalculationCorrelation"/>)
    /// run without the document lock, so their Id may be at or below the watermark of a run that finished in parallel. They
    /// block the mark by time instead — from the previous run's end minus
    /// <see cref="NightlyInputChangeQuery.SubmitRecalculationMargin"/>, as in the planner. The index does not have the correlation: three pages for each
    /// entry of the month since then, most of them written by the previous run itself.
    /// </para>
    /// </remarks>
    internal static Task<int> MarkNumbersUnchangedAsync(EcrDbContext db, long runId, long documentId, int period, CancellationToken ct)
        => db.Database.ExecuteSqlAsync(
            $"""
            UPDATE calc.CalculationRun
               SET NumbersChangedRunId = prev.Numbers
              FROM calc.CalculationRun
             CROSS APPLY (SELECT TOP (1) COALESCE(p.NumbersChangedRunId, p.Id) AS Numbers, p.CellChangeWatermark,
                                     COALESCE(p.FinishedAt, p.StartedAt) AS Ended
                            FROM calc.CalculationRun AS p
                           WHERE p.DocumentId = {documentId} AND p.PeriodKey = {period}
                             AND p.Status = {Domain.Entities.Calculations.CalculationRun.CurrentStatus} AND p.Id <> {runId}
                           ORDER BY p.Id DESC) AS prev
             WHERE calc.CalculationRun.Id = {runId}
               AND prev.CellChangeWatermark IS NOT NULL
               AND NOT EXISTS (SELECT 1
                                 FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                WHERE c.DocumentId = {documentId} AND c.PeriodKey = {period}
                                  AND c.ChangedAt >= DATEADD(second, -{CellChangeSkewSeconds}, prev.Ended)
                                  AND c.Id > prev.CellChangeWatermark)
               AND NOT EXISTS (SELECT 1
                                 FROM aud.CellChange AS s WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                WHERE s.DocumentId = {documentId} AND s.PeriodKey = {period}
                                  AND s.ChangedAt >= DATEADD(second, -{SubmitMarginSeconds}, prev.Ended)
                                  AND s.CorrelationId = {Application.Documents.CellChangeOrigins.SubmitRecalculationCorrelation})
            """,
            ct);

    /// <summary>
    /// ✎ fx-s1: the owner fan-out's reader pass (<see cref="RecalculationRequest.ForeignOwnerPass"/>, one named period) also
    /// records unchanged numbers (S1 mark), like a chain step. Unmarked, it ran after every press and its run counted as a newer
    /// owner for every reader, so the next press woke them all again (live b91: 10 of 12 months per press).
    /// </summary>
    /// <remarks>
    /// Other single-period runs (auto, dependents) keep their own Id as the numbers: a reader whose owner was recalculated
    /// by them is still woken (review H1, M4 branch 5).
    /// </remarks>
    /// <param name="request">The job request.</param>
    /// <param name="chain">The run is a chain step.</param>
    internal static bool MarksSinglePeriod(RecalculationRequest request, bool chain)
        => !chain && request is { DocumentId: > 0, PeriodKey: not null, ForeignOwnerPass: true };

    private static int SubmitMarginSeconds => (int)NightlyInputChangeQuery.SubmitRecalculationMargin.TotalSeconds;

    /// <summary>
    /// ✎ S1: the methodology numbers the step's new run changed (any document of the step) — the same symmetric difference as
    /// <see cref="ResultChangesAsync"/>, before the run switch — and the numbers that go because nothing works them out any more.
    /// </summary>
    private async Task<IReadOnlyList<ChangedResultScope>> StepResultChangesAsync(
        long runId, int period, IReadOnlyList<SheetGuard> guards, Dictionary<long, List<GoneResult>> gone, CancellationToken ct)
    {
        var changed = new List<ChangedResultScope>();
        foreach (var byDocument in guards.Where(g => g.Bindings.Count > 0).GroupBy(g => g.DocumentId))
        {
            var methodologies = byDocument.SelectMany(g => g.Bindings).Select(b => b.MethodologyId).Distinct().ToList();

            // The numbers of an approved sheet that shares a methodology are taken over after this: missing in the new run now, but not changed.
            var plans = byDocument.Select(g => g.Plan).ToList();
            changed.AddRange((await runs.ChangedResultsAsync(runId, byDocument.Key, methodologies, ct).ConfigureAwait(false))
                .Where(c => c.TableInstanceId is not { } instance || !plans.Exists(p => p.CarriesOver(period, instance, c.MethodologyId))));
        }

        await ReadGoneAsync(runId, period, guards, gone, ct).ConfigureAwait(false);
        changed.AddRange(guards
            .Select(g => g.DocumentId)
            .Distinct()
            .SelectMany(d => gone.GetValueOrDefault(d) ?? [])
            .GroupBy(r => (r.MethodologyId, r.Instance, r.OutputCode))
            .Select(g => new ChangedResultScope(g.Key.MethodologyId, g.Key.Instance, g.Count(), g.Key.OutputCode)));
        return changed;
    }

    /// <summary>
    /// ✎ B79: подані аркуші періоду, у яких новий прогін змінив результати методологій, — у <paramref name="changes"/>.
    /// Виконується в транзакції перемикання після <see cref="GuardSheetsAsync"/>, до переносу й перемикання.
    /// </summary>
    /// <param name="runId">Новий прогін періоду (ще не актуальний).</param>
    /// <param name="period">Період прогону.</param>
    /// <param name="guards">Аркуші, які прогін перерахував методологіями, за документами.</param>
    /// <param name="changes">Куди скласти змінені подані аркуші.</param>
    /// <param name="numbers">Where the count of the changed numbers goes.</param>
    /// <param name="inputClosedFacts">✎ recalc-window: набір прогону з місяцями, закритими для вводу (<see cref="RefusedPeriodsAsync"/>).</param>
    /// <param name="gone">The results that go with the switch, by document, as far as they are read.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// <para>
    /// ⚠ Чому тут, а не на шляху запису: прогін пише ВСІ результати заново під новим <c>CalculationRunId</c>, тож
    /// «записано» нічого не каже про зміну. Єдине місце, де старі й нові числа існують разом і старі ще актуальні, —
    /// ця транзакція (після коміту старі прибираються, Q-17). Порівняння — у сховищі
    /// (<see cref="RunCalculationHandler.ChangedResultsAsync"/>), одним запитом на документ, і лише за методологіями,
    /// які прогін перерахував (перенесені в новому прогоні ще відсутні й змінитися не могли).
    /// </para>
    /// <para>
    /// ⚠ Зміна відноситься до аркуша через екземпляр таблиці результату (D-401); результат без екземпляра — до всіх
    /// таблиць, до яких методологія прив'язана в цьому прогоні (той самий рівень, на якому задача вирішує «рахувати чи
    /// переносити»: результат лягає за методологією й рядком). Тобто в сумнівному випадку позначка ставиться.
    /// </para>
    /// <para>
    /// Запитів: один на стани (усі документи періоду) і, лише коли серед них є подані, один на екземпляри таблиць і
    /// по одному порівнянню на документ із поданим аркушем. Період без поданих аркушів коштує один короткий запит.
    /// Повтор транзакції (Y1-02) безпечний: набір ідемпотентний.
    /// </para>
    /// </remarks>
    private async Task ResultChangesAsync(
        long runId, int period, IReadOnlyList<SheetGuard> guards, SubmittedSheetChanges changes, ChangedNumbers numbers,
        SubmittedSheetChanges inputClosedFacts, Dictionary<long, List<GoneResult>> gone, CancellationToken ct)
    {
        var recalculated = guards.Where(g => g.Bindings.Count > 0).ToList();

        // Also a document without a methodology: it may have lost the last one, and its numbers go with this switch.
        var documentIds = guards.Select(g => g.DocumentId).Where(d => d > 0).Distinct().ToList();
        if (documentIds.Count == 0)
        {
            return;
        }

        var (yearFrom, yearTo) = (period / 100 * 100, (period / 100 * 100) + 99);

        // ✎ recalc-window (план §6 п. 4): документи, для яких місяць закритий для вводу (факт зібрав гейт прогону), —
        // зміна результатів методологій їхніх чернеток дає позначку «перераховано після закриття вводу». Той самий запит
        // станів, лише з затвердженими (їх позначка не стосується).
        var inputClosedDocuments = documentIds.Where(d => inputClosedFacts.IsInputClosed(d, period)).ToHashSet();
        var states = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db) // ✎ B138: версія без погодження «поданих» не має — як у SheetLogAsync
            .Where(a => documentIds.Contains(a.DocumentId) && a.PeriodKey >= yearFrom && a.PeriodKey <= yearTo
                        && (a.Status == Domain.Enums.DocumentStatus.Submitted
                            || (inputClosedDocuments.Count > 0 && a.PeriodKey == period && a.Status == Domain.Enums.DocumentStatus.Approved)))
            .Select(a => new { a.DocumentId, a.SheetDefId, a.PeriodKey, a.SheetCopyId, a.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        await VanishedResultsAsync(
                runId,
                period,
                guards,
                [
                    .. states
                        .Where(a => a.Status == Domain.Enums.DocumentStatus.Submitted)
                        .Select(a => new SubmittedMonth(a.DocumentId, a.SheetDefId, a.PeriodKey, a.SheetCopyId ?? 0L)),
                ],
                changes, numbers, gone, ct)
            .ConfigureAwait(false);
        var submitted = states
            .Where(a => a.PeriodKey == period && a.Status == Domain.Enums.DocumentStatus.Submitted)
            .Select(a => (a.DocumentId, a.SheetDefId, CopyKey: a.SheetCopyId ?? 0L))
            .ToHashSet();
        var approved = states
            .Where(a => a.Status == Domain.Enums.DocumentStatus.Approved)
            .Select(a => (a.DocumentId, a.SheetDefId, CopyKey: a.SheetCopyId ?? 0L))
            .ToHashSet();
        if (recalculated.Count == 0 || (submitted.Count == 0 && inputClosedDocuments.Count == 0))
        {
            return;
        }

        var submittedDocuments = submitted.Select(s => s.DocumentId).Union(inputClosedDocuments).Distinct().ToList();
        var sheetOfInstance = (await db.TableInstances
                .AsNoTracking()
                .Where(i => submittedDocuments.Contains(i.DocumentId) && i.PeriodKeyValue == period)
                .Join(db.TableDefs, i => i.TableDefId, td => td.Id, (i, td) => new { i.Id, i.TableDefId, td.SheetDefId, i.SheetCopyId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(x => x.Id, x => (x.SheetDefId, x.SheetCopyId, x.TableDefId));

        var changesOf = new List<(SheetGuard Guard, IReadOnlyList<ChangedResultScope> Changed)>();
        foreach (var guard in recalculated.Where(g => submittedDocuments.Contains(g.DocumentId)))
        {
            changesOf.Add((guard, await runs
                .ChangedResultsAsync(runId, guard.DocumentId, [.. guard.Bindings.Select(b => b.MethodologyId).Distinct()], ct)
                .ConfigureAwait(false)));
        }

        // fx-held-year-submitted-false-mark: only the original has results of a methodology, so it alone can be shown by other months.
        var elsewhere = await ShownByOtherMonthsAsync(
                period,
                changesOf
                    .SelectMany(c => c.Changed, (c, change) => (c.Guard.DocumentId, Instance: change.TableInstanceId ?? 0L))
                    .Where(c => sheetOfInstance.TryGetValue(c.Instance, out var of) && of.SheetCopyId is null)
                    .Select(c => (c.DocumentId, c.Instance, sheetOfInstance[c.Instance].TableDefId))
                    .ToHashSet(),
                ct)
            .ConfigureAwait(false);

        foreach (var (guard, changed) in changesOf)
        {
            foreach (var change in changed)
            {
                var shownElsewhere = change is { TableInstanceId: { } instance, OutputCode: { } output }
                    && elsewhere.Contains((instance, change.MethodologyId, output.ToUpperInvariant()));
                IEnumerable<long> tables = change.TableInstanceId is { } table
                    ? new[] { table }
                    : guard.Bindings.Where(b => b.MethodologyId == change.MethodologyId).Select(b => b.TableInstanceId);

                foreach (var tableInstanceId in tables)
                {
                    if (!sheetOfInstance.TryGetValue(tableInstanceId, out var sheet))
                    {
                        continue;
                    }

                    var scopeKey = (guard.DocumentId, sheet.SheetDefId, sheet.SheetCopyId ?? 0L);
                    if (submitted.Contains(scopeKey))
                    {
                        // A number of the year is told by the run of the first month (YearResultChangesAsync).
                        if (shownElsewhere)
                        {
                            continue;
                        }

                        changes.Add(guard.DocumentId, period, sheet.SheetDefId, sheet.SheetCopyId);
                        numbers.Add(period, scopeKey, change.Numbers);
                    }
                    else if (inputClosedDocuments.Contains(guard.DocumentId) && !approved.Contains(scopeKey))
                    {
                        changes.AddInputClosed(guard.DocumentId, period, sheet.SheetDefId, sheet.SheetCopyId);
                    }
                }
            }
        }
    }

    /// <summary>Відмова D2-03: стан аркуша чи періоду змінився під час перерахунку.</summary>
    private static ConcurrencyConflictException StateChanged(long documentId, int period, int? sheetDefId)
        => new(
            "ECR-CALC-0409",
            $"Стан аркуша чи періоду {period.ToString(CultureInfo.InvariantCulture)} документа "
            + $"{documentId.ToString(CultureInfo.InvariantCulture)} змінився під час перерахунку: результати не застосовано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0409.recalcStateChanged",
                // Text: the stored reason of a job keeps only strings (JobFailureText.ForStored).
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                ["periodKey"] = period.ToString(CultureInfo.InvariantCulture),
                ["sheetDefId"] = sheetDefId?.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Документ (скоуп), для якого <see cref="EnsureNotArchivedAsync"/> уже пройшла в цьому виконанні.</summary>
    private (long DocumentId, int From, int To)? _archiveChecked;

    /// <summary>
    /// ⛔ B69 + ✎ P6b (project-window §7a #5): відмова <see cref="RecalculationWriteDenial.ProjectArchived"/>, якщо проєкт
    /// документа архівований/архівується АБО хоч один період скоупу ПЕРЕНЕСЕНО в архів (останній завершений
    /// <c>itg.ArchiveRun</c> проєкту, що його покрив, — <c>ToArchive</c>; той самий критерій, що
    /// <c>ArchiveAwareCellReader.IsArchivedAsync</c>). Один запит; повтор для того самого документа й скоупу — без запиту.
    /// </summary>
    /// <remarks>
    /// Відколи резолв екземпляра знаходить архівні екземпляри (P6b), прогін за перенесений рік уже не падає з 404 —
    /// тож відмова мусить стояти ДО першого запису (<c>INSERT calc.CalculationRun</c> названого періоду), інакше в
    /// гарячому <c>calc.*</c> перенесеного періоду лишився б хоча б <c>Failed</c>-прогін. Код помилки не тимчасовий —
    /// <c>JobRetryPolicy</c> не повторює (без циклу падінь).
    /// </remarks>
    private async Task EnsureNotArchivedAsync(RecalculationRequest request, CancellationToken ct)
    {
        var scopeFrom = request.PeriodKey ?? request.FromKey;
        var scopeTo = request.PeriodKey ?? request.ToKey;
        if (_archiveChecked == (request.DocumentId, scopeFrom, scopeTo))
        {
            return;
        }

        var archived = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == request.DocumentId)
            .Join(db.Projects.AsNoTracking(), d => d.ProjectId, p => p.Id, (d, p) => new
            {
                p.Status,
                p.IsArchiving,
                LastArchiveDirection = db.ArchiveRuns
                    .Where(r => r.ProjectId == p.Id && r.Status == "Completed" && r.FromPeriodKey <= scopeTo && r.ToPeriodKey >= scopeFrom)
                    .OrderByDescending(r => r.StartedAt)
                    .Select(r => r.Direction)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (archived is not null
            && RecalculationWritePolicy.CheckProject(
                archived.Status, archived.IsArchiving, archived.LastArchiveDirection == Domain.Entities.Integration.ArchiveRun.ToArchive)
                is var projectDenial
            && projectDenial != RecalculationWriteDenial.None)
        {
            throw RecalculationWritePolicy.Reject(projectDenial, request.PeriodKey ?? 0, request.DocumentId);
        }

        _archiveChecked = (request.DocumentId, scopeFrom, scopeTo);
    }

    /// <summary>
    /// Періоди документа, у які цей прогін писати НЕ МАЄ ПРАВА (ФВ-9.7, ФВ-9.17).
    /// </summary>
    /// <param name="request">Завдання; <c>PeriodKey = null</c> — увесь рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ключі періодів, у які запис заборонений.</returns>
    /// <exception cref="Ecr.Application.Errors.BusinessRuleException">
    /// <c>ECR-CALC-4221</c> — завдання назвало КОНКРЕТНИЙ період, і писати в
    /// нього не можна.
    /// </exception>
    /// <remarks>
    /// ⛔ Дві різні поведінки, і різниця не косметична.
    /// <list type="bullet">
    /// <item>
    /// Період названий ЯВНО (кнопка «Перерахувати» на документі) — ВИНЯТОК.
    /// Тихо не зробити нічого й повернути «успішно» означало б показати
    /// людині «перераховано» там, де не перераховано нічого; цей самий клас
    /// мовчазної відмови в цьому файлі вже ловили (Q-331).
    /// </item>
    /// <item>
    /// Період не названий (<c>PeriodKey = null</c> — нічний розклад,
    /// перерахунок проєкту за весь рік) — ВИЛУЧЕННЯ зі скоупу. Запит не
    /// називав закритого періоду: він сказав «усе, що можна перерахувати».
    /// Відмовити цілим прогоном означало б зупинити нічний перерахунок
    /// назавжди, щойно закриється перший період року.
    /// </item>
    /// </list>
    ///
    /// ⚠ Правило — НЕ тут, а в <see cref="RecalculationWritePolicy"/>: тут
    /// лише збирання фактів у гранулярності задачі. Саме роздвоєння правила
    /// (одна копія в <c>RunCalculationHandler</c> і жодної на цьому шляху) і
    /// було дефектом.
    ///
    /// ⚠ Подані аркуші рахуються ЗА ДОКУМЕНТОМ, а не за проєктом, як у
    /// <c>IWorkflowStore.HasSubmittedSheetsAsync</c>: прогін тут звужений до
    /// одного документа, і блокувати його через поданий аркуш СУСІДНЬОГО
    /// документа того ж проєкту було б ширше за правило (ФВ-9.17 — про зріз,
    /// а зріз належить аркушу документа).
    /// </remarks>
    /// <param name="awaitingOpen">
    /// ✎ D-575: куди скласти періоди, які ще не відкрито (<c>Scheduled</c> активного проєкту), — вони вилучаються зі скоупу
    /// (ні формул, ні прогону методологій, ні <c>calc.CalculationRun</c>/<c>CalculationResult</c>), і названий такий період
    /// теж не відмовляє, а просто нічого не рахує; <c>null</c> — не збирати (рішення те саме).
    /// </param>
    /// <param name="marks">
    /// ✎ recalc-window (план §6 п. 4): куди записати місяці скоупу, ЗАКРИТІ ДЛЯ ВВОДУ (ефективний стан <c>Closed</c> без
    /// винятку «відкрито для документа»), які прогін усе ж рахує, — чернетки, чиї числа він там змінить, отримають
    /// позначку «перераховано після закриття вводу»; <c>null</c> — не збирати (рішення те саме).
    /// </param>
    private async Task<IReadOnlySet<int>> RefusedPeriodsAsync(
        RecalculationRequest request, CancellationToken ct, HashSet<int>? awaitingOpen = null,
        SubmittedSheetChanges? marks = null)
    {
        // ⛔ B69: архівований (чи той, що архівується) проєкт — відмова цілим прогоном, і роком, і названим періодом. Нижче
        // виняток «місяць відкрито для документа» піднімає закритий місяць до Grace; виняток, що пережив архівацію,
        // інакше пускав прогін писати в архівований проєкт.
        await EnsureNotArchivedAsync(request, ct).ConfigureAwait(false);

        // ⛔ X6-01: ефективний стан (F-08) — те саме правило, що й у `HoldMonthAsync`
        // і в рішенні про запис; інакше прогін, допущений тут за збереженим `Grace`, падав би
        // на перемиканні за ефективним `Closed` і повторювався до годинної задачі станів.
        // ✎ LAND-YEAR B59: рік кнопки річного документа звужує й стани (решта років у скоуп не потрапляє).
        var fromKey = request.FromKey;
        var toKey = request.ToKey;
        var states = await EffectiveStatesAsync(
                db.Periods.Where(p => db.Documents.Any(d => d.Id == request.DocumentId && d.ProjectId == p.ProjectId)
                                      && (request.PeriodKey == null || p.PeriodKeyValue == request.PeriodKey)
                                      && p.PeriodKeyValue >= fromKey && p.PeriodKeyValue <= toKey),
                ct)
            .ConfigureAwait(false);

        // ⛔ Приймальна 08.11 (i7): місяць, відкритий лише для ЦЬОГО документа, у скоупі його перерахунку (як Grace);
        // решта документів того самого місяця винятку не мають і пропускають його, як і раніше.
        // Запит — лише коли є закритий місяць: інакше піднімати нічого.
        var inputClosed = new HashSet<int>();
        if (states.Exists(s => s.State == Domain.Enums.PeriodState.Closed))
        {
            var reopened = await ReopenedPeriodsAsync([request.DocumentId], request.PeriodKey, ct).ConfigureAwait(false);

            // ✎ recalc-window: «закрито для вводу» — до обходу адміністратора (AC-45 вводу людям не відкриває).
            inputClosed = [.. states
                .Where(s => s.State == Domain.Enums.PeriodState.Closed && !reopened.Contains((request.DocumentId, s.PeriodKeyValue)))
                .Select(s => s.PeriodKeyValue)];
            states = [.. states.Select(s => s with
            {
                State = Domain.Services.DocumentPeriodReopenRule.Apply(
                    s.State, request.AllowsClosed(s.PeriodKeyValue) || reopened.Contains((request.DocumentId, s.PeriodKeyValue))),
            })];
        }

        // ⛔ RC15 (P2-A): для області аркуша (`SheetDefId`) період відхиляється, коли поданий САМ цей аркуш; для
        // УСЬОГО документа — лише коли ВСІ аркуші, що мають таблиці в періоді, пропущені (рахувати
        // нічого). Частково пропущені періоди лишаються в скоупі: такі аркуші пропускає `ApprovalsAsync`.
        // ✎ B79: «пропущений» — лише ЗАТВЕРДЖЕНИЙ; період, де все подано, рахується (і нічним розкладом теж).
        // ✎ F13 p218 (P2, правило людини 07.11 «пропускати лише погоджені, решту перераховувати; подані — з позначкою»):
        // «рахувати нічого» — це КОЖЕН екземплярний скоуп (аркуш × копія, RS) періоду пропущений, а не лише оригінал.
        // Доти стан брався з оригіналу (`OriginalOnly`): затверджений оригінал відмовляв періодом (4221) і чернетці-копії
        // того самого аркуша (SHEETNAME після перейменування, ручний «Перерахувати» документа з копіями). Пропуск
        // затверджених — по аркушу у фазі формул (`RecalculationService.EnterSheetsAsync`) і методологій (`IsActive`).
        var skippedScopes = request.IncludeApproved
            ? new HashSet<(int PeriodKey, int SheetDefId, long CopyKey)>()
            : await SkippedScopesAsync(request, ct).ConfigureAwait(false);
        var candidatePeriods = skippedScopes.Select(s => s.PeriodKey).Distinct().ToList();
        HashSet<int> submittedKeys = [];

        if (candidatePeriods.Count > 0)
        {
            var instanceScopes = await db.TableInstances
                .AsNoTracking()
                .Where(i => i.DocumentId == request.DocumentId && candidatePeriods.Contains(i.PeriodKeyValue))
                .Join(db.TableDefs, i => i.TableDefId, td => td.Id, (i, td) => new { i.PeriodKeyValue, td.SheetDefId, i.SheetCopyId })
                .Where(x => request.SheetDefId == null || x.SheetDefId == request.SheetDefId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);

            submittedKeys = [.. candidatePeriods.Where(period =>
            {
                var scopes = instanceScopes
                    .Where(x => x.PeriodKeyValue == period)
                    .Select(x => (x.SheetDefId, CopyKey: x.SheetCopyId ?? 0))
                    .Distinct()
                    .ToList();
                return scopes.Count > 0 && scopes.All(s => skippedScopes.Contains((period, s.SheetDefId, s.CopyKey)));
            })];
            submittedKeys.ExceptWith(await AnchorsWithOpenRowsAsync(request, submittedKeys, ct).ConfigureAwait(false));
        }

        var refused = new HashSet<int>();
        _refusalReasons.Clear();

        // ⛔ ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 1 і 5): закритий для вводу місяць
        // рахується ЦІЛИМ, доки відкрите вікно проєкту; відмова (вилучення) — лише закритому місяцю поза вікном. Виняток
        // «закритий якір річної розкладки у відкритому році — лише не-місячні цілі» (B24, D-494) разом із цим прибрано:
        // його вигадали для перерахунку закритого місяця.

        foreach (var period in states)
        {
            // ⛔ D-575 (рішення людини 23.11, P-1123-9): місяць, якого ще не відкрито, не рахується НІЧИМ — ні формулами, ні
            // методологіями. Одна точка для всіх шляхів задачі (рік, період, нічний розклад, перерахунок після міграції,
            // F9/«Перерахувати», каскад): поза скоупом — ні прогону, ні результатів. Наявні рядки не чіпаються.
            if (period.AwaitingOpen)
            {
                refused.Add(period.PeriodKeyValue);
                awaitingOpen?.Add(period.PeriodKeyValue);
                continue;
            }

            var denial = RecalculationWritePolicy.Check(
                period.Window, period.State, submittedKeys.Contains(period.PeriodKeyValue));

            if (denial == RecalculationWriteDenial.None)
            {
                if (inputClosed.Contains(period.PeriodKeyValue))
                {
                    marks?.NoteInputClosed(request.DocumentId, period.PeriodKeyValue);
                }

                continue;
            }

            refused.Add(period.PeriodKeyValue);
            _refusalReasons[period.PeriodKeyValue] =
                denial == RecalculationWriteDenial.SheetsSubmitted ? RefusedApproved : RefusedClosed;

            if (request.PeriodKey == period.PeriodKeyValue)
            {
                throw RecalculationWritePolicy.Reject(denial, period.PeriodKeyValue, request.DocumentId);
            }
        }

        // ⚠ Період, рядка якого в `doc.Period` немає, у відмову НЕ потрапляє:
        // «стану не знайшли» — це не «стан заборонний». Такий випадок падає
        // нижче своїм власним повідомленням (`RecalculationService.PeriodOf`,
        // `ECR-PRD-0404`), і підміняти його чужим кодом означало б сховати
        // справжню причину за правдоподібною.
        return refused;
    }

    /// <summary>
    /// Екземплярні скоупи (період, аркуш, копія; <c>0</c> — оригінал), які прогін ПРОПУСКАЄ: лише затверджені.
    /// Те саме правило, що <see cref="ApprovalsAsync"/>, але з копіями (RS): стан копії свій.
    /// </summary>
    /// <remarks>
    /// ⛔ B79 (слово людини 16.11: «якщо документ поданий або інші статуси окрім погоджений ми маємо перераховувати його
    /// якщо вхідні дані для нього змінилися»): поданий аркуш перераховує КОЖЕН прогін — кнопка, автоперерахунок після
    /// збору й залежних і нічний розклад. Доти нічний розклад (<c>TriggeredByUserId = null</c>, без
    /// <c>RecalculateSubmitted</c>) подані мовчки пропускав, бо інакше кожна ніч позначала б усі подані аркуші; тепер
    /// позначку ставить не факт прогону, а зміна чисел (<see cref="SubmittedSheetChanges"/>), тож причина пропуску зникла.
    /// </remarks>
    private async Task<HashSet<(int PeriodKey, int SheetDefId, long CopyKey)>> SkippedScopesAsync(
        RecalculationRequest request, CancellationToken ct)
    {
        var fromKey = request.FromKey;
        var toKey = request.ToKey;
        // ✎ B138: версія без погодження нічого не пропускає (старі стани після переносу версії не діють).
        var rows = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(s => s.DocumentId == request.DocumentId
                        && (request.PeriodKey == null || s.PeriodKey == request.PeriodKey)
                        && s.PeriodKey >= fromKey && s.PeriodKey <= toKey
                        && (request.SheetDefId == null || s.SheetDefId == request.SheetDefId)
                        && s.Status == Domain.Enums.DocumentStatus.Approved)
            .Select(s => new { s.PeriodKey, s.SheetDefId, s.SheetCopyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => (r.PeriodKey, r.SheetDefId, r.SheetCopyId ?? 0L))];
    }

    /// <summary>
    /// ✎ W15z M7 (огляд b11 №3): межа входів чисел документа × періоду після прогону. Цілком перерахований період — межа
    /// старту прогону; не цілком (затверджені стани, перенесення, область аркуша, без формул) — <c>min</c> із межею
    /// попереднього актуального прогону: числа, яких прогін не чіпав, лишилися звідти. Будь-яка невідома — <c>null</c>.
    /// </summary>
    /// <param name="start">Закомічена межа журналу на старті прогону.</param>
    /// <param name="partial">Чи період перераховано не цілком.</param>
    /// <param name="previous">Межа попереднього актуального прогону тієї ж осі (немає — <c>null</c>).</param>
    /// <returns>Межа або <c>null</c>.</returns>
    internal static long? EffectiveInputsWatermark(long? start, bool partial, long? previous)
        => !partial ? start
            : start is { } own && previous is { } before ? Math.Min(own, before)
            : null;

    /// <summary>
    /// ✎ P-1123-20: стан джерел документа запиту за його роки (<c>DocumentSourceIssues.SourceStatesJsonAsync</c>) — ДО читання
    /// входів. ✎ Огляд b11 №5 (HIGH): не вдалося (без графа, будь-який збій) — явне «невідомо»
    /// (<see cref="DocumentSourceIssues.UnknownState"/>), яке позначку ставить, а не гасить; скасування — далі.
    /// </summary>
    private async Task<string> SourceStatesAsync(RecalculationRequest request, CancellationToken ct)
    {
        if (dependencyGraph is null)
        {
            return DocumentSourceIssues.UnknownState;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            IReadOnlyCollection<int> years = request.PeriodKey is { } named ? [named / 100]
                : request.Year is { } year ? [year]
                : await db.TableInstances.AsNoTracking()
                    .Where(i => i.DocumentId == request.DocumentId)
                    .Select(i => i.PeriodKeyValue / 100)
                    .Distinct()
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            // ✎ PR5: the in-place steps of one press share the job cache — and the source fingerprints taken for it (12 reads
            // of the sources' state per whole-document press before). A parked job brings a new source write: the foreign
            // generation grows (ForgetForeignData) and the states are read again.
            var key = string.Join(',', years.Order());
            if (CalculationJobCache.Current is { } cache && _sourceStatesMemo is { } memo && ReferenceEquals(memo.Cache, cache)
                && memo.Generation == cache.ForeignGeneration && memo.DocumentId == request.DocumentId
                && string.Equals(memo.Years, key, StringComparison.Ordinal))
            {
                return memo.States;
            }

            SourceStateReads++;
            var states = await new DocumentSourceIssues(db, dependencyGraph)
                .SourceStatesJsonAsync(request.DocumentId, years, ct)
                .ConfigureAwait(false);
            if (CalculationJobCache.Current is { } current
                && !string.Equals(states, DocumentSourceIssues.UnknownState, StringComparison.Ordinal))
            {
                _sourceStatesMemo = new SourceStatesMemo(current, current.ForeignGeneration, request.DocumentId, key, states);
            }

            return states;
        }
#pragma warning disable CA1031 // Будь-який збій знімка — «невідомо» (позначка), а не зупинка перерахунку.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // A cancelled command may end in an error of the server.
            ct.ThrowIfCancellationRequested();
            if (logger is not null)
            {
                LogSourceStatesUnknown(
                    logger, request.DocumentId, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, FailureWithoutItsText.Of(ex));
            }

            return DocumentSourceIssues.UnknownState;
        }
    }

    /// <summary>What a run records of a month it calculated only in part (<see cref="NumbersSince"/>).</summary>
    /// <param name="request">Payload.</param>
    /// <param name="previous">Current run of the month before it.</param>
    /// <param name="startedAt">Start of the run.</param>
    /// <param name="formulas">It calculated the formulas of the month.</param>
    /// <param name="leftOut">Approved sheets it left out in the month.</param>
    private static NumbersSince NumbersSinceAfter(
        RecalculationRequest request, SheetMoments.PreviousRun? previous, DateTime startedAt, bool formulas, HashSet<int> leftOut)
        => request switch
        {
            // Of an approved original only its copies are calculated. A pass over the readers of another month calculates the month as a run of the document does.
            _ when !formulas => NumbersSince.AfterPart(previous),
            { SheetDefId: { } sheet } => leftOut.Contains(sheet) ? NumbersSince.AfterPart(previous) : NumbersSince.AfterSheet(previous, startedAt, sheet),
            _ => NumbersSince.AfterDocument(previous, startedAt, leftOut),
        };

    /// <summary>The state a run records for a month it calculated only in part (<see cref="DocumentSourceIssues.WithSheets"/>).</summary>
    /// <param name="request">Payload.</param>
    /// <param name="period">Period.</param>
    /// <param name="previous">State of the previous current run.</param>
    /// <param name="current">State the run has seen; <c>null</c> - it did not calculate the formulas of this month.</param>
    /// <param name="leftOut">Approved sheets it left out, by period.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<string?> PartialSourceStateAsync(
        RecalculationRequest request, int period, string? previous, string? current,
        IReadOnlyDictionary<int, HashSet<int>> leftOut, CancellationToken ct)
    {
        // A pass over readers of another document's numbers calculates single tables, not sheets.
        if (request.ForeignOwnerPass || current is null || string.Equals(previous, current, StringComparison.Ordinal)
            || SeenSourceStates.Parse(previous) is null)
        {
            return previous;
        }

        // An approved sheet, also one approved while the run was calculating, keeps its numbers: it is not up to date.
        var skipped = leftOut.GetValueOrDefault(period) ?? [];
        var sheets = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == request.DocumentId && i.PeriodKeyValue == period
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                where (request.SheetDefId == null || t.SheetDefId == request.SheetDefId)
                      && !db.ApprovalStates.Any(x => x.DocumentId == request.DocumentId && x.PeriodKey == period
                                                     && x.SheetDefId == t.SheetDefId && x.SheetCopyId == i.SheetCopyId
                                                     && x.Status == Domain.Enums.DocumentStatus.Approved)
                select new { t.SheetDefId, i.SheetCopyId })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return DocumentSourceIssues.WithSheets(
            previous, current,
            [.. sheets.Where(s => s.SheetCopyId is not null || !skipped.Contains(s.SheetDefId)).Select(s => (s.SheetDefId, s.SheetCopyId))]);
    }

    /// <summary>✎ PR5: source states of the press (<see cref="SourceStatesAsync"/>), valid for one job cache and generation.</summary>
    private sealed record SourceStatesMemo(
        CalculationJobCache Cache, long Generation, long DocumentId, string Years, string States);

    private SourceStatesMemo? _sourceStatesMemo;

    /// <summary>Source-state reads of this instance (<see cref="SourceStatesAsync"/>) — tests: once per press, not per month.</summary>
    internal int SourceStateReads { get; private set; }

    /// <summary>What is approved in the document, in one command: both questions are asked in every step.</summary>
    /// <param name="request">Завдання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Skipped: ключ періоду → аркуші, які прогін ПРОПУСКАЄ: лише затверджені (ФВ-9.17, ✎ B79), of the named month or of all.
    /// Copies: the approved copies of the same months; the formulas leave each of them out on its own.
    /// StateMonths (✎ W15z M7): періоди документа з будь-яким затвердженим станом аркуша (оригінал чи копія).
    /// </returns>
    private async Task<(Dictionary<int, HashSet<int>> Skipped, List<(int PeriodKey, int SheetDefId, long CopyId)> Copies, HashSet<int> StateMonths)>
        ApprovalsAsync(RecalculationRequest request, CancellationToken ct)
    {
        var approved = db.ApprovalStates
            .AsNoTracking()
            .Where(s => s.DocumentId == request.DocumentId && s.Status == Domain.Enums.DocumentStatus.Approved);
        var months = approved.Select(s => new { s.PeriodKey, SheetDefId = 0, CopyId = 0L }).Distinct();

        // RS: стан копії не робить затвердженим аркуш-оригінал; копії мають власні ворота у фазі формул (EnterSheetsAsync).
        // ✎ B79: поданий аркуш перераховує будь-який прогін (кнопка, тригери, нічний розклад); пропуск — лише затверджені.
        var rows = await (request.IncludeApproved
                ? months
                : approved
                    .ExceptWorkflowNone(db) // ✎ B138: версія без погодження нічого не пропускає
                    .Where(s => request.PeriodKey == null || s.PeriodKey == request.PeriodKey)
                    .Select(s => new { s.PeriodKey, s.SheetDefId, CopyId = s.SheetCopyId ?? 0L })
                    .Concat(months))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return (
            rows.Where(row => row.SheetDefId != 0 && row.CopyId == 0)
                .GroupBy(row => row.PeriodKey)
                .ToDictionary(group => group.Key, group => group.Select(row => row.SheetDefId).ToHashSet()),
            [.. rows.Where(row => row.CopyId != 0).Select(row => (row.PeriodKey, row.SheetDefId, row.CopyId))],
            [.. rows.Where(row => row.SheetDefId == 0).Select(row => row.PeriodKey)]);
    }

    /// <summary>
    /// Скільки перерахунок чекає на запис даних довідника, який читають методології, перш ніж
    /// відкластися (Z5-01), мс. Менше за <see cref="LockWaitGuard.LockTimeoutMs"/>: задача тримає місце
    /// лейна й applock документа, а відкладення їх звільняє.
    /// </summary>
    internal const int RegistryWriterWaitMs = 5_000;

    /// <summary>Ресурс у <see cref="JobDeferredException"/> відкладення через запис довідника (Z5-01).</summary>
    internal const string RegistryWriterResource = "cfg.RegistryDef";

    /// <summary>Ресурс <c>sp_getapplock</c> для перерахунку документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <returns>Ім'я ресурсу.</returns>
    public static string DocumentLockResource(long documentId) => RecalculationDocumentLock.Resource(documentId);

    /// <summary>
    /// Чекає комітів записів даних довідників, що вже почалися, перш ніж прогін візьме <c>startedAt</c>
    /// (X3-03 / D1-03).
    /// </summary>
    /// <remarks>
    /// ⛔ Знімок довідника прогону — <c>AS OF RegistryAsOfUtc</c> (від <c>startedAt</c>), а <c>PeriodStart</c>
    /// рядка темпоральної таблиці — ПОЧАТОК транзакції запису. Запис, що почався до старту прогону й
    /// комітиться після читання знімка, у знімок не потрапляв, а його <c>DataChangedAt &lt; StartedAt</c>
    /// гасив позначку «застаріло» (<c>StaleResultsQuery</c>, <c>RegistryImpactStore</c>): число на старому
    /// довіднику жило до випадкового перерахунку. Кожен запис даних довідника першим оператором своєї
    /// транзакції бере X-лок рядка <c>cfg.RegistryDef</c> (<c>UnitOfWork.ApplyRegistryRevisionBumpsAsync</c>),
    /// тож S-читання <c>DataRevision</c> під <c>READCOMMITTEDLOCK</c> (а не версії RCSI) чекає саме їх.
    /// <c>MAX(DataRevision)</c>, а не <c>COUNT(*)</c>: лічильник оптимізатор узяв би з некластерного
    /// індексу, якого оновлення ревізії не блокує.
    /// <para>
    /// ⚠ Залишок вікна — мілісекунди між міткою <c>DataChangedAt</c> і першим <c>UPDATE</c> писача. Якщо
    /// писач готується в зовнішній транзакції ДО першого збереження (rescan синку, <c>beforeSave</c>
    /// імпорту), його мітка <c>DataChangedAt</c> ставиться при збереженні, тобто ПІСЛЯ <c>startedAt</c>, і
    /// позначка «застаріло» спрацьовує. Лок береться поза транзакцією й звільняється одразу; задача тримає
    /// лише сесійний applock документа, якого писачі довідника не беруть. Не SQL Server (тести на інших
    /// провайдерах) — без очікування.
    /// </para>
    /// <para>
    /// ⛔ Z5-01 (аудит R8). Раніше читалася ВСЯ <c>cfg.RegistryDef</c> без межі очікування: скан брав S на
    /// кожному рядку, тож перерахунок будь-якого проєкту чекав на запис БУДЬ-ЯКОГО довідника (імпорт CSV з
    /// правилами, синк із rescan у тій самій транзакції) до <c>CommandTimeout</c> (60 с), тримаючи місце
    /// лейна й applock документа, а далі — повтори <c>JobRetryPolicy</c>. Тепер:
    /// (1) лише довідники з ребром «формула версії методології» (<c>RegistryUse.SourceKind = 1</c>) — рівно
    /// той набір, для якого існує позначка «застаріло» (<c>StaleResultsQuery</c>, <c>RegistryImpactStore</c>
    /// фільтрують за тим самим видом ребра); запис довідника без такого ребра результатів методологій не
    /// гасить і чекати його нема чого; рядки — пошуком по PK (<c>FORCESEEK</c>), без скану чужих;
    /// (2) межа очікування — <see cref="RegistryWriterWaitMs"/> (<c>SET LOCK_TIMEOUT</c>); вичерпана —
    /// <see cref="JobDeferredException"/>, як зайнятий документ: місце воркера й applock звільняються,
    /// повтор — через <see cref="RecalculationDocumentLock.DeferDelay"/> під стелею
    /// <see cref="JobDeferral.MaxDeferral"/>. Прогону на знімку без незакоміченого запису з погашеною
    /// позначкою, як і раніше, не буває.
    /// </para>
    /// <para>
    /// fx-registry-use-complete: registries of template formulas (<c>SourceKind = 0</c>) too - a change of them marks the month as well.
    /// </para>
    /// <para>
    /// ⚠ <c>SET LOCK_TIMEOUT</c> — налаштування сеансу: <c>SET</c> і читання йдуть одним відкритим
    /// з'єднанням контексту, після читання ліміт знімається (з'єднання, відкрите тут, закривається — пул
    /// скидає сеанс; уже відкрите — <c>SET LOCK_TIMEOUT -1</c>), щоб решта операторів задачі не отримала
    /// 1222.
    /// </para>
    /// <para>
    /// fx-mark-order N-2: one registry can be changed while another is waited for, so the start is not "after the last wait" but the moment at
    /// which all of them were free together (<see cref="RegistrySaves.FreeAtAsync"/>).
    /// </para>
    /// </remarks>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The start of the run: what is changed in a registry later than this marks the month.</returns>
    private async Task<DateTime> AwaitRegistryWritersAsync(CancellationToken ct)
    {
        if (!db.Database.IsSqlServer())
        {
            return clock.UtcNow;
        }

        var saves = new RegistrySaves(db, clock);

        // One connection for all steps: the limit of a wait is a setting of the session.
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            // The change a registry had open when the run came: waited for one registry at a time, and nothing is held meanwhile.
            long? began = null;
            long passed = 0;
            var apart = false;
            while (true)
            {
                if (await saves.FreeAsync(ct).ConfigureAwait(false) is { } free)
                {
                    // A start so close behind a change that two clocks could not tell which came first would not end the mark of that change
                    // (RegistryMonthMarks.ClockMargin), although the run has read it. It lets that time pass, once: a change that comes meanwhile may
                    // leave one mark too many, and a run is not held up for ever. Without such a change nothing is waited for.
                    // The change may even be a little ahead: its moment is rounded up, and another server may have written it.
                    var margin = TimeSpan.FromMilliseconds(RegistryMonthMarks.ClockMargin);
                    var behind = free.At - free.ChangedAt;
                    if (apart || behind is not { } since || since < -margin || since > margin)
                    {
                        return free.At;
                    }

                    apart = true;
                    await Task.Delay(margin - since + StepOfTheClock, ct).ConfigureAwait(false);
                    continue;
                }

                if (began is null)
                {
                    var from = Stopwatch.GetTimestamp();
                    if (!await saves.EachWrittenAsync(RegistryWriterWaitMs, ct).ConfigureAwait(false))
                    {
                        throw new JobDeferredException(
                            RecalculationDocumentLock.DeferDelay,
                            "Registry data write is still in progress; recalculation deferred.",
                            RegistryWriterResource);
                    }

                    began = from;
                    passed = Stopwatch.GetTimestamp();
                    continue;
                }

                var left = RegistryWriterWaitMs - (int)Stopwatch.GetElapsedTime(passed).TotalMilliseconds;
                if (left <= 0 || !await saves.EachWrittenAsync(left, ct).ConfigureAwait(false))
                {
                    // Every registry has been free since the wait began, so what is open now began later and gets a later moment. A run that
                    // starts at the beginning of the wait is right about all that is before it, and what is open marks the month.
                    return clock.UtcNow - Stopwatch.GetElapsedTime(began.Value);
                }
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Removes the runs of this step that have calculated nothing: a run put off leaves no trace.</summary>
    private async Task DropRunsAsync(
        SortedDictionary<int, (Domain.Entities.Calculations.CalculationRun Run, ModuleProfile Profile)> periodRuns, CancellationToken ct)
    {
        var unused = periodRuns.Values.Select(entry => entry.Run).ToList();
        periodRuns.Clear();
        await CalculationIssueRunCleanup.DeleteForRunsAsync(db, [.. unused.Select(run => run.Id)], ct).ConfigureAwait(false);
        db.CalculationRuns.RemoveRange(unused);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Бере ексклюзивний лок документа на весь час задачі.</summary>
    /// <returns><c>null</c> — лок не потрібен (перерахунок проєкту без планувальника, не SQL Server).</returns>
    /// <remarks>
    /// ⛔ O1 (I2 ФВ-9.8): очікування — лише <see cref="RecalculationDocumentLock.BusyWait"/>,
    /// а не 15 хв. Документ рахує інша задача — <see cref="JobDeferredException"/>:
    /// виконавець повертає задачу в чергу, звільнивши слот, без спроби ретраю.
    /// <para>
    /// ✎ integ-recalc-coalesce: <paramref name="periods"/> — довговічна позначка прогону (поперіодна задача); річна —
    /// без неї.
    /// </para>
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="periods">Періоди позначки.</param>
    /// <param name="ct">Скасування.</param>
    private Task<DocumentRecalcLease?> AcquireDocumentLockAsync(
        long documentId, IReadOnlyCollection<int>? periods, CancellationToken ct)
        => RecalculationDocumentLock.AcquireAsync(db, documentId, RecalculationDocumentLock.BusyWait, ct, periods);

    /// <summary>Усі документи проєкту — для перерахунку «на весь проєкт».</summary>
    /// <remarks>
    /// Q-151/Q-162: саме цей перелік замінює «нуль документів» на «усі
    /// документи проєкту», коли <c>DocumentId</c> у завданні — 0 або менше.
    /// </remarks>
    private async Task<IReadOnlyList<long>> ProjectDocumentIdsAsync(int projectId, CancellationToken ct)
        => await db.Documents
            .AsNoTracking()
            .Where(d => d.ProjectId == projectId)
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Загортає повідомлення в конверт «Документ N (i з M): {message}»
    /// (<c>jobs.documentPrefix</c>), коли документів кілька — той самий умовний
    /// префікс, що діяв тут ДО <c>Q-326</c>, лише тепер структурований.
    /// </summary>
    /// <param name="inner">Повідомлення нижчого шару.</param>
    /// <param name="documentId">Документ поточної ітерації.</param>
    /// <param name="index">Порядковий номер документа, від 1.</param>
    /// <param name="count">Скільки всього документів у прогоні.</param>
    private static JobProgressMessageEnvelope WithDocumentPrefix(
        JobProgressMessageEnvelope inner, long documentId, int index, int count)
        => count > 1
            ? new JobProgressMessageEnvelope(
                "jobs.documentPrefix",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["id"] = documentId.ToString(CultureInfo.InvariantCulture),
                    ["index"] = index.ToString(CultureInfo.InvariantCulture),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                },
                inner)
            : inner;

    /// <summary>Скільки номерів рядків без правила називає повідомлення.</summary>
    private const int NoMatchingRuleRowsShown = 10;

    /// <summary>
    /// Конверт «No matching rule … row N» (<c>jobs.recalcNoMatchingRule</c>): кількість рядків
    /// і перші номери. Ключів рядків і значень комірок тут немає навмисно.
    /// </summary>
    /// <param name="unmatched">Рядки без правила за весь прогін.</param>
    private static JobProgressMessageEnvelope NoMatchingRuleEnvelope(List<UnmatchedRow> unmatched)
    {
        var shown = string.Join(
            ", ",
            unmatched.Take(NoMatchingRuleRowsShown).Select(r => r.RowNumber.ToString(CultureInfo.InvariantCulture)));

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["count"] = unmatched.Count.ToString(CultureInfo.InvariantCulture),
            ["rows"] = unmatched.Count > NoMatchingRuleRowsShown ? shown + ", …" : shown,
        };

        // AN-69: понад стелю на таблицю в `calc.CalculationIssue` потрапляє не все - повідомлення це каже.
        var truncated = TruncatedIssues(unmatched);
        if (truncated > 0)
        {
            parameters["truncated"] = truncated.ToString(CultureInfo.InvariantCulture);
        }

        return new JobProgressMessageEnvelope("jobs.recalcNoMatchingRule", parameters);
    }

    /// <summary>Скільки рядків без правила не збережено в <c>calc.CalculationIssue</c> через стелю на таблицю (AN-69).</summary>
    /// <param name="unmatched">Рядки без правила за весь прогін.</param>
    internal static int TruncatedIssues(IEnumerable<UnmatchedRow> unmatched)
        => unmatched
            .GroupBy(r => r.TableInstanceId)
            .Sum(g => Math.Max(0, g.Count() - Application.Ports.ICalculationIssueStore.MaxPerTable));

    /// <summary>
    /// Конверт «правило категорії відхилило рядки» (<c>jobs.recalcCategoryRuleRejected</c>, L2-6):
    /// кількість і перші номери. Ключів рядків, тексту правила й значень комірок тут немає навмисно.
    /// </summary>
    /// <param name="rejected">Відхилені рядки за весь прогін.</param>
    private static JobProgressMessageEnvelope CategoryRuleRejectedEnvelope(List<RejectedRow> rejected)
    {
        var shown = string.Join(
            ", ",
            rejected.Take(NoMatchingRuleRowsShown).Select(r => r.RowNumber.ToString(CultureInfo.InvariantCulture)));

        return new JobProgressMessageEnvelope(
            "jobs.recalcCategoryRuleRejected",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["count"] = rejected.Count.ToString(CultureInfo.InvariantCulture),
                ["rows"] = rejected.Count > NoMatchingRuleRowsShown ? shown + ", …" : shown,
            });
    }

    /// <summary>
    /// Конверт «рядкам бракує входів формул» (<c>jobs.recalcMissingInputs</c>, AN-180): кількість і перші номери.
    /// Ключів рядків, назв колонок і значень комірок тут немає навмисно — колонки називає банер над сіткою.
    /// </summary>
    /// <param name="rows">Рядки без значення через відсутні входи за весь прогін.</param>
    private static JobProgressMessageEnvelope MissingInputsEnvelope(List<RejectedRow> rows)
    {
        var shown = string.Join(
            ", ",
            rows.Take(NoMatchingRuleRowsShown).Select(r => r.RowNumber.ToString(CultureInfo.InvariantCulture)));

        return new JobProgressMessageEnvelope(
            "jobs.recalcMissingInputs",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["count"] = rows.Count.ToString(CultureInfo.InvariantCulture),
                ["rows"] = rows.Count > NoMatchingRuleRowsShown ? shown + ", …" : shown,
            });
    }

    /// <summary>
    /// Конверт «привʼязані методології без опублікованих версій пропущено» (<c>jobs.recalcMethodologyUnpublished</c>,
    /// G14): кількість і перші ідентифікатори методологій.
    /// </summary>
    /// <param name="methodologyIds">Пропущені методології за весь прогін.</param>
    private static JobProgressMessageEnvelope UnpublishedMethodologyEnvelope(SortedSet<int> methodologyIds)
    {
        var shown = string.Join(
            ", ",
            methodologyIds.Take(NoMatchingRuleRowsShown).Select(id => id.ToString(CultureInfo.InvariantCulture)));

        return new JobProgressMessageEnvelope(
            "jobs.recalcMethodologyUnpublished",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["count"] = methodologyIds.Count.ToString(CultureInfo.InvariantCulture),
                ["methodologies"] = methodologyIds.Count > NoMatchingRuleRowsShown ? shown + ", …" : shown,
            });
    }

    /// <summary>Розбирає завдання черги.</summary>
    /// <remarks>
    /// Payload приходить як анонімний об'єкт від use-case і як JSON із черги —
    /// обидва шляхи мусять читатися однаково, інакше задача працювала б
    /// у тесті й падала в проді.
    /// </remarks>
    private static RecalculationRequest Parse(object? payload)
    {
        if (payload is RecalculationRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload);

        return JsonSerializer.Deserialize<RecalculationRequest>(json, PayloadOptions)
               ?? throw new InvalidOperationException(
                   "Recalculation job cannot be parsed: unknown payload shape.");
    }

    /// <summary>
    /// ✎ PERF-05 (огляд M3): чи задача — перерахунок, який натиснула людина (є автор, не дитина розкладу, не прохід читача),
    /// — той самий поділ, що прохід «спершу ручні» черги в базі (<c>DbJobQueue.ManualFilter</c>).
    /// </summary>
    /// <param name="jobType">Тип задачі.</param>
    /// <param name="payload">Тіло задачі (JSON).</param>
    internal static bool IsManualPress(Type jobType, string? payload)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        if (!typeof(IRecalculationJob).IsAssignableFrom(jobType) || string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        try
        {
            return JsonSerializer.Deserialize<RecalculationRequest>(payload, PayloadOptions) is
                { TriggeredByUserId: not null, FanOutParentJobId: null or "", ForeignOwnerPass: false };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Чи задача — ДИТИНА розкладу перерахунку проєкту (<see cref="FanOutAsync"/>): документна задача з позначкою
    /// батька. Лише такі стають під межу <see cref="QuartzJobTypeLimiter.RecalcFanOutMaxConcurrency"/> (F1, WW-02).
    /// </summary>
    /// <param name="jobType">Тип реалізації задачі.</param>
    /// <param name="payload">Тіло задачі (JSON черги).</param>
    /// <returns><c>true</c> — дитина розкладу.</returns>
    /// <remarks>
    /// ⚠ Розбір толерантний: тіло, яке не розбирається, — не дитина (задача піде без межі й сама відмовить у
    /// <see cref="ExecuteAsync"/> зі своїм повідомленням), а не виняток у адаптері до старту задачі.
    /// </remarks>
    internal static bool IsFanOutChild(Type jobType, string? payload)
    {
        ArgumentNullException.ThrowIfNull(jobType);

        if (!typeof(IRecalculationJob).IsAssignableFrom(jobType) || string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        try
        {
            return JsonSerializer.Deserialize<RecalculationRequest>(payload, PayloadOptions) is
                { DocumentId: > 0, FanOutParentJobId: { Length: > 0 } };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Екземпляр таблиці документа разом із періодом, якому він належить.</summary>
    /// <remarks>
    /// ⚠ <paramref name="PeriodKeyValue"/> доданий не для зручності: без нього
    /// прив'язки не можна розкласти за періодами, а саме плаский набір
    /// прив'язок з одним спільним ключем періоду й був дефектом річного прогону.
    /// </remarks>
    /// <param name="Id">Ідентифікатор екземпляра.</param>
    /// <param name="TableDefId">Опис таблиці.</param>
    /// <param name="PeriodKeyValue">Період екземпляра.</param>
    /// <param name="SheetDefId">Аркуш, якому належить таблиця екземпляра.</param>
    private sealed record InstanceRow(long Id, int TableDefId, int PeriodKeyValue, int SheetDefId);

    /// <summary>Прив'язка методології до опису таблиці.</summary>
    internal sealed record BindingRow(int TableDefId, int MethodologyId);

    /// <summary>Прив'язка разом із періодом, у якому вона рахується.</summary>
    private sealed record PeriodBindingRow(int PeriodKeyValue, CalculationBindingRef Binding);

    /// <summary>Стан одного періоду — для гейту запису.</summary>
    /// <param name="PeriodKeyValue">Період.</param>
    /// <param name="State">Ефективний стан.</param>
    /// <param name="AwaitingOpen">✎ D-575: <c>Scheduled</c> АКТИВНОГО проєкту — ще не відкрито (у чернетці — ні).</param>
    /// <param name="Window">✎ recalc-window: чинний стан вікна проєкту (<see cref="RecalculationWritePolicy.WindowOf"/>).</param>
    private sealed record PeriodStateRow(
        int PeriodKeyValue, Domain.Enums.PeriodState State, bool AwaitingOpen = false,
        RecalculationWindowState Window = RecalculationWindowState.Open);

    /// <summary>
    /// Стеля вибірки періодів для гейту стану: проєкт — один рік, тобто щонайбільше 12 періодів
    /// (D-108), як і <c>PeriodStore.MaxPeriods</c>; межа — правило 6 <c>LayerRulesTests</c>.
    /// </summary>
    private const int MaxPeriods = 64;

    /// <summary>Правило ефективного стану — те саме, що в рішенні про запис (F-08).</summary>
    private static readonly Domain.Services.PeriodStateCalculator PeriodStates = new();

    /// <summary>
    /// X6-01: ЕФЕКТИВНИЙ стан періодів на <c>clock.UtcNow</c> — тим самим правилом, що й
    /// <c>AccessDecisionService</c> (F-08) і <c>IPeriodStore.FindPeriodStateAsync</c>.
    /// </summary>
    /// <param name="source">Періоди, стан яких потрібен.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Лише для АКТИВНОГО проєкту (`A7-25`): періоди чернетки за датами не просуваються.
    /// Ефективний стан — лише вперед від збереженого, тож закритого він не відкриває.
    /// </remarks>
    private async Task<List<PeriodStateRow>> EffectiveStatesAsync(
        IQueryable<Domain.Entities.Documents.Period> source, CancellationToken ct)
    {
        var rows = await (
                from p in source.AsNoTracking()
                join project in db.Projects.AsNoTracking() on p.ProjectId equals project.Id
                orderby p.PeriodKeyValue
                select new
                {
                    Period = p,
                    project.Status,
                    project.PeriodStart,
                    project.PeriodEnd,
                    project.WindowOffsetDays,
                    project.TimeZoneId,
                })
            .Take(MaxPeriods)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ project-window: системне типове — раз на виклик, лише коли хтось його успадковує; вікно — через резолвер.
        var systemDefault = rows.Exists(r => r.WindowOffsetDays is null)
            ? await Application.Projects.ProjectWindowResolution.SystemOffsetDaysAsync(windowDefaults, ct).ConfigureAwait(false)
            : ProjectWindowSettings.DefaultOffsetDays;
        var resolver = Application.Projects.ProjectWindowResolution.OrDefault(windowResolver);

        var now = clock.UtcNow;
        return [.. rows.Select(r =>
        {
            var active = r.Status == Domain.Enums.ProjectStatus.Active;

            // ✎ recalc-window: вікно ПРОЄКТУ — одне на рядок і для стану періоду, і для гейту перерахунку (чернетка й архів
            // вікна не мають: закритий період для них відмовляє, як доти).
            ProjectWindow? window = active
                ? resolver.Resolve(new ProjectWindowFacts(r.PeriodStart, r.PeriodEnd, r.WindowOffsetDays, r.TimeZoneId), systemDefault)
                : null;
            var state = window is { } own ? PeriodStates.Effective(r.Period, now, own.Grace) : r.Period.State;

            // ✎ D-575: те саме правило, що PeriodStore.FindEvaluationStateAsync (формули) — тут для методологій.
            return new PeriodStateRow(
                r.Period.PeriodKeyValue, state, active && state == Domain.Enums.PeriodState.Scheduled,
                window is { } known ? RecalculationWritePolicy.WindowOf(r.Status, known, now) : RecalculationWindowState.Ended);
        })];
    }

    /// <summary>
    /// Приймальна 08.11 (i): пари (документ, місяць) з ДІЮЧИМ на <c>clock.UtcNow</c> винятком «місяць відкрито лише для
    /// документа» (<c>doc.DocumentPeriodReopen</c>).
    /// </summary>
    /// <param name="documentIds">Документи.</param>
    /// <param name="periodKey">Місяць; <c>null</c> — усі.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task<HashSet<(long DocumentId, int PeriodKey)>> ReopenedPeriodsAsync(
        IReadOnlyCollection<long> documentIds, int? periodKey, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var rows = await db.DocumentPeriodReopens
            .AsNoTracking()
            .Where(x => documentIds.Contains(x.DocumentId)
                        && (periodKey == null || x.PeriodKeyValue == periodKey)
                        && x.ClosedAt == null
                        && x.OpenUntil > now)
            .OrderBy(x => x.DocumentId)
            .ThenBy(x => x.PeriodKeyValue)
            .Select(x => new { x.DocumentId, x.PeriodKeyValue })
            .Take(MaxPeriods * Math.Max(1, documentIds.Count))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => (r.DocumentId, r.PeriodKeyValue))];
    }

    /// <summary>
    /// ✎ L1b / D5: прибирання прогонів, які задача зняла з актуальності, — ПІСЛЯ лока документа (оголошується раніше за
    /// нього, тож <c>await using</c> звільняє його пізніше).
    /// </summary>
    /// <remarks>
    /// Задача воркера черги в базі — доручення воркеру після фіксації рядка (<see cref="IJobLeaseContext.TryRunAfterSettle"/>):
    /// до неї рядок <c>Running</c>, і claim не бере інших задач документа (PSS-04). Інакше (Quartz, без оренди) — тут же,
    /// одразу після лока; скасована задача не прибирає (лишає нічному проходу). Не кидає: збій — журнал, як і доти
    /// (<see cref="RunCalculationHandler.PurgeSupersededAsync"/>), і виняток задачі не підміняється.
    /// </remarks>
    private sealed class PurgeAfterDocumentLock(
        RunCalculationHandler runs,
        IJobLeaseContext? lease,
        List<SupersededRun> superseded,
        ILogger<RecalculationJob>? logger,
        CancellationToken ct) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (superseded.Count == 0)
            {
                return;
            }

            IReadOnlyList<SupersededRun> handed = [.. superseded];
            superseded.Clear();
            if (lease?.TryRunAfterSettle(token => runs.PurgeSupersededAsync(handed, token)) == true)
            {
                return;
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await runs.PurgeSupersededAsync(handed, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Прибирання після лока — не робота задачі: збій лише в журнал, решту доїсть нічний прохід.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogPurgeAfterLockFailed(logger ?? NullLogger<RecalculationJob>.Instance, handed.Count, ex);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "RecalculationJob: прибирання {Runs} прогон(ів), знятих з актуальності, після лока документа не вдалося; "
                  + "решту доїсть SupersededResultsSweepJob.")]
    private static partial void LogPurgeAfterLockFailed(ILogger logger, int runs, Exception exception);

    /// <summary>
    /// ✎ D-577 (огляд H2 (b)): є актуальний прогін документа за період (власний чи проєктний) і після нього входи не мінялись
    /// (той самий предикат застарілості, що картка, <see cref="StaleResultsByIdsQuery"/>).
    /// </summary>
    private async Task<bool> FreshAsync(int projectId, long documentId, int periodKey, CancellationToken ct)
    {
        int? key = periodKey;
        var hasCurrent = await db.CalculationRuns
            .AsNoTracking()
            .AnyAsync(r => r.ProjectId == projectId && r.PeriodKey == key && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus
                           && (r.DocumentId == documentId || r.DocumentId == null), ct)
            .ConfigureAwait(false);
        if (!hasCurrent)
        {
            return false;
        }

        // ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-2/LOW-6): «свіжо» — та сама функція, що в поданні, Issues і чипі (SheetMonthState).
        var freshness = await Ecr.Application.Documents.Issues.SheetMonthState
            .FreshnessAsync(new Persistence.MethodologyStore(db), documentId, periodKey, tableDefIds: null, ct)
            .ConfigureAwait(false);

        // ⛔ A run of one sheet is newer than the changes of the others: skipped for it, this run would leave them out of date, and who may
        // not recalculate has no other.
        return !freshness.MayHaveSheetBehind
               && Ecr.Application.Documents.Issues.SheetMonthState.Classify(freshness)
               == Ecr.Application.Documents.Issues.SheetMonthFreshness.Fresh;
    }

    /// <summary>
    /// ✎ PSS-04: прогрес кроку ланцюжка — його 0…100 у частці всього ланцюжка: крок <c>Done + 1</c> із
    /// <see cref="Total"/>, тож шкала рядка задачі не стрибає назад на кожному кроці.
    /// </summary>
    /// <remarks>
    /// ⛔ L1b / D3 (стенд Land 21.11): доти <see cref="Total"/> починався з <c>Done + 1</c> і ставав справжнім лише після
    /// перечитування скоупу — перші ~4 с кожного кроку рядок показував «Період k з k», а відсоток стрибав (42 → 75 → 48).
    /// Тепер загальна кількість іде з payload кроку (<see cref="RecalculationRequest.ChainTotal"/>, її кладе попередній
    /// крок); на першому кроці (скоуп ще не прочитано) звіт іде без обгортки «k з N» і без масштабу — це 0 % старту.
    /// </remarks>
    private sealed class ChainProgress(IJobProgress inner, int done, int? total) : IJobProgress
    {
        /// <summary>Ключ каталогу «період {step} з {total}: {message}» (огляд L2).</summary>
        public const string StepKey = "jobs.chainStep";

        /// <summary>Скільки періодів ланцюжок уже зробив до цього кроку.</summary>
        public int Done { get; } = done;

        /// <summary>Скільки періодів у ланцюжку разом; <c>null</c> — ще невідомо (перший крок до читання скоупу).</summary>
        public int? Total { get; set; } = total;

        /// <inheritdoc />
        /// <remarks>
        /// ✎ Огляд L2: повідомлення кроку — у конверті «період k з N» (рядок задачі не скидає відсоток на кожному кроці —
        /// claim кроку ланцюжка лишає <c>StartedAt</c> і <c>Percent</c>). Не вміщається в межу стовпця — як є.
        /// </remarks>
        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            if (Total is not { } known)
            {
                // Шкала ще невідома: без «k з N», щоб не показати «k з k»; відсоток — частка вже зробленого (на першому
                // кроці — як є).
                return inner.ReportAsync(((Done * 100) + Math.Clamp(percent, 0, 100)) / (Done + 1), message, ct);
            }

            var total = Math.Max(known, Done + 1);
            var wrapped = message;
            if (message is not null && JobProgressMessageCodec.TryDecode(message, out var decoded))
            {
                var step = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                    StepKey,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["step"] = (Done + 1).ToString(CultureInfo.InvariantCulture),
                        ["total"] = total.ToString(CultureInfo.InvariantCulture),
                    },
                    decoded));
                if (step.Length <= JobProgressMessageCodec.MaxEncodedLength)
                {
                    wrapped = step;
                }
            }

            return inner.ReportAsync(((Done * 100) + Math.Clamp(percent, 0, 100)) / total, wrapped, ct);
        }
    }

    /// <summary>Прогрес однієї фази: шкала зсунута й стиснута, повідомлення назване.</summary>
    /// <param name="inner">Канал прогресу задачі.</param>
    /// <param name="floor">Скільки відсотків уже пройдено до цієї фази.</param>
    /// <param name="ceiling">Скільки відсотків відведено на кінець цієї фази.</param>
    /// <param name="phaseKey">Ключ каталогу фази — обгортає кожне повідомлення (<c>Q-326</c>).</param>
    /// <remarks>
    /// ⛔ Голе «40 %» не означає нічого: у прогоні дві фази, і перше, на що
    /// дивиться той, хто розбирає повільний прогін, — у якій він саме зараз.
    /// Оркестратор методологій свого місця в загальній шкалі не знає і знати
    /// не має — переклад його 0…100 у <c>floor…ceiling</c> живе тут.
    /// <para>
    /// ⚠ Q-151/Q-162: один документ (<c>floor=0, ceiling=100</c>) дає той
    /// самий результат, що й раніше жорстко зашите <c>100</c>, — навмисно, щоб
    /// не зламати наявний тест точних відсотків. Кілька документів ділять
    /// шкалу на рівні відрізки <c>floor…ceiling</c> між собою.
    /// </para>
    /// <para>
    /// ⚠ Q-326: <paramref name="phaseKey"/> — ключ каталогу («Methodologies:
    /// {message}»), не готовий текст. Повідомлення оркестратора
    /// (<c>CalculationOrchestrator</c>, вже структурований конверт
    /// <c>jobs.batchProgress</c>) стає <see cref="JobProgressMessageEnvelope.Inner"/>
    /// нового конверта — той самий принцип композиції, що й
    /// <c>RecalculationJob.WithDocumentPrefix</c>, лише на іншому шарі.
    /// </para>
    /// </remarks>
    private sealed class PhaseProgress(IJobProgress inner, int floor, int ceiling, string phaseKey)
        : IJobProgress
    {
        /// <inheritdoc />
        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            var scaled = floor + (Math.Clamp(percent, 0, 100) * (ceiling - floor) / 100);

            // ⚠ `message` тут — ЗАВЖДИ структурований конверт: єдиний
            // викликач цього класу (`orchestrator.RunAsync`, тобто
            // `CalculationOrchestrator`) уже перейшов на `ReportKeyAsync`
            // (`Q-326`). `TryDecode` про всяк випадок захищає від
            // непередбаченого прямого виклику з готовим текстом — тоді
            // фазовий конверт лишається без `Inner`.
            var envelope = message is not null && JobProgressMessageCodec.TryDecode(message, out var decoded)
                ? new JobProgressMessageEnvelope(phaseKey, Inner: decoded)
                : new JobProgressMessageEnvelope(phaseKey);

            return inner.ReportAsync(scaled, JobProgressMessageCodec.Encode(envelope), ct);
        }
    }
}

/// <summary>Завдання на перерахунок.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentId">Документ; нуль — усі документи проєкту.</param>
/// <param name="PeriodKey">Період; <c>null</c> — повний рік.</param>
/// <param name="TriggeredByUserId">Хто запустив; <c>null</c> — за розкладом.</param>
/// <param name="SheetDefId">
/// Аркуш; <c>null</c> — увесь документ (поведінка до Q-331). Звужує лише те, ЩО
/// ЗАПИСУЄТЬСЯ (формули й методології, чиї цілі належать таблицям цього
/// аркуша) — входи, як і раніше, читаються з УСІХ таблиць документа: формула
/// цього аркуша має право читати сусідній (`ReferenceResolver.FindTable`
/// резолвить <c>[SheetCode].[TableCode]</c> у БУДЬ-ЯКИЙ аркуш документа), і
/// звузити читання означало б порахувати з частково застарілих входів —
/// тихо неправильне число замість «кнопка ширша за назву» (Q-327).
/// </param>
/// <param name="FanOutParentJobId">
/// Батьківська задача-розклад (P4): кладе <c>FanOutAsync</c> у дочірні, щоб статус
/// батька рахував їх (<c>IJobProgressStore.GetFanOutAsync</c>, JSON <c>fanOutParentJobId</c>).
/// </param>
/// <param name="RecalculateSubmitted">
/// ✎ B63: системний перерахунок залежних (RT-25, HSE400 3b, FLERT F6) пише й подані аркуші (журнал + позначка);
/// затверджені — ніколи. ✎ B83: так само автоперерахунок збору PI і синхронізації подій (<c>CalculationTrigger.RequestAsync</c>).
/// ✎ B79: на правило запису більше НЕ впливає — подані аркуші перераховує кожен прогін, і нічний розклад теж; позначку
/// ставить зміна чисел (<see cref="Ecr.Application.Recalculation.SubmittedSheetChanges"/>). Поле лишається в payload
/// заради задач, уже поставлених у чергу, і тих, хто його ще передає.
/// </param>
/// <param name="Year">
/// ✎ LAND-YEAR B59: лише з <paramref name="PeriodKey"/> = <c>null</c> — «увесь рік», звужений до ЦЬОГО календарного року
/// (кнопка «Перерахувати» документа річної розкладки: усі 12 місяців). <c>null</c> — усі періоди документа. ✎ PSS-15: нічний
/// розклад (<paramref name="Nightly"/>) — у дочірній задачі завжди явний рік: поточний рік проєкту чи попередній у його
/// пільговому строку (<c>Project.YearGraceOffsetDays</c>, <c>D-562</c>).
/// </param>
/// <param name="ForeignOwnerPass">
/// ✎ LAND-YEAR L2b: другий прохід читача результатів іншого періоду (ставить сам прогін після перемикання); нових проходів не ставить.
/// </param>
/// <param name="SourceHop">
/// B179 L2: ланка ланцюжка документів-джерел, з якою поставлено перерахунок залежного (<c>CalculationTrigger</c>); 0 —
/// будь-яка інша постановка. Хук завершення несе її далі.
/// </param>
/// <param name="IncludeApproved">
/// ✎ B80 N5 (D-554, рішення людини 19.11): ЯВНИЙ перерахунок і ЗАТВЕРДЖЕНИХ аркушів — лише адміністратор з правом
/// <c>Calculation.RecalculateApprovedDependents</c> (право перевіряє ендпоінт). Без нього затверджені пропускаються завжди
/// (D-493/D-510). Окрема ціль черги (<c>…-dependents-approved</c>): задача з перекриттям не зливається з задачею без нього.
/// </param>
/// <param name="OverrideUserId">Хто ввімкнув перекриття (для журналу записів аркушів).</param>
/// <param name="OverrideReason">Причина перекриття (обов'язкова; у журнал записів аркушів).</param>
/// <param name="OverrideConfirmedAt">
/// When the override was confirmed (<see cref="ApprovedRecalculationOverride.ConfirmedAt"/>): a month approved later stays as it is.
/// </param>
/// <param name="ChainAfter">
/// ✎ PSS-04 (<c>D-561</c>): крок ланцюжка (перерахунок документа за кілька періодів у черзі в базі) — останній уже
/// зроблений період; цей крок рахує ПЕРШИЙ період скоупу після нього. <c>null</c> — перший крок (чи не ланцюжок).
/// </param>
/// <param name="ChainDone">✎ PSS-04: періоди, які ланцюжок уже зробив актуальними (шкала прогресу «місяць k з N»).</param>
/// <param name="ChainElapsedMs">
/// ✎ Огляд M2: сума часу РОБОТИ зроблених кроків, мс (без очікувань у черзі між ними) — вимір ПРД-13 після останнього.
/// </param>
/// <param name="ChainTotal">
/// ✎ L1b / D3: скільки періодів у ланцюжку разом (зроблені + цей + решта), як їх побачив попередній крок, — шкала «період k
/// з N» відома з ПЕРШОГО звіту кроку, а не лише після перечитування скоупу. <c>null</c> — перший крок (чи не ланцюжок).
/// </param>
/// <param name="Nightly">
/// ✎ PSS-15 (<c>D-562</c>): задача нічного розкладу (<c>NightlyRecalculationScheduling</c>). Розклад проєкту без явного
/// <paramref name="Year"/> — поточний рік проєкту в його поясі і попередній, поки триває його пільговий строк
/// (<c>RecalculationJob.NightlyYears</c>), окремою документною задачею на рік; ставить лише документи, які треба рахувати
/// (<see cref="NightlySkipUnchanged"/>). Дочірні задачі несуть позначку далі (лише для діагностики).
/// </param>
/// <param name="NightlySkipUnchanged">
/// ✎ PSS-15: пропускати документи, входи яких не змінились після актуального прогону (<c>Jobs:NightlyRecalculation:SkipUnchanged</c>,
/// типово <c>true</c>). <c>false</c> — рахувати всі відкриті періоди років розкладу щоночі. Поза нічним розкладом не діє.
/// </param>
/// <param name="SkipUnchanged">
/// ✎ PERF-01 (<c>D-564a</c>): кнопка «Перерахувати» документа річної розкладки — лише місяці, чиї входи змінились після їхнього
/// актуального прогону (+ місяць на екрані, без актуального/з проваленим прогоном). Діє лише в ланцюжку черги в базі; Quartz —
/// увесь рік, як доти.
/// </param>
/// <param name="ForceFull">
/// ✎ PERF-01: «Повний перерахунок» (право <c>Calculation.Recalculate</c>, перевіряє обробник) — усі відкриті місяці, а злиття в
/// ланцюжок, що йде, починає його з першого місяця (як H1 до <c>D-564b</c>).
/// </param>
/// <param name="ScreenPeriods">✎ PERF-01: місяці на екрані натискань (злиття постановок — об'єднання): рахуються завжди.</param>
/// <param name="ChainPlan">
/// ✎ PERF-01/02: періоди, які ланцюжок ще має порахувати (з цим кроком), за зростанням; <c>null</c> — перший крок (рішення
/// ще не ухвалено) чи старий payload (усі відкриті після <see cref="ChainAfter"/>).
/// </param>
/// <param name="ChainSkipped">✎ PERF-01: місяці, пропущені як незмінні (підсумок задачі <c>jobs.recalcSkippedUnchanged</c>).</param>
/// <param name="ChainRecheck">
/// ✎ PERF-02 (<c>D-564b</c>): у ланцюжок злилося нове натискання — наступний крок перевіряє зроблені й пропущені місяці
/// детектором і дописує змінені (а не починає з першого місяця).
/// </param>
/// <param name="CascadePeriods">
/// ✎ PERF-06 (<c>D-566</c>, рішення людини 22.11): каскад від правки документа-джерела B179 — ЛИШЕ ці періоди року
/// споживача (ті, що читають змінені місяці джерела) і пізніші місяці, що читають їхні обчислені числа; постановки за вікно
/// каскаду зливаються об'єднанням (<c>CalculationTrigger.RequestSourceCascadeAsync</c>). <c>null</c> — не каскад.
/// </param>
/// <param name="CascadeAppend">
/// ✎ PERF-06 (<c>D-566</c>): періоди каскаду, що злилися в ланцюжок, який уже йде (між кроками чи позаду кроку), — наступний
/// крок дописує їх у план ЗАВЖДИ, і вже зроблені теж (джерело змінилося після їхнього кроку), без детектора й без повернення
/// на перший місяць.
/// </param>
/// <param name="CascadeSeeds">
/// ✎ PERF-06 (<c>D-566</c>, огляд F2): місяці каскаду, які САМІ не рахуються (їх уже покриває задача «з затвердженими»
/// <c>-dependents-approved</c> — надмножина роботи), але пізніші місяці, що читають їхні обчислені числа, — так: задача
/// названого періоду будить лише ранніших читачів. Злиття — об'єднанням.
/// </param>
/// <param name="SkipIfFresh">
/// ✎ D-577 (огляд H2 (b)): автоперерахунок після правки — нічого не рахувати, якщо актуальний прогін документа за період
/// новіший за останню зміну входів.
/// </param>
/// <param name="ApproverSheets">
/// ✎ M5 (D-442): аркуші правки погоджувача поточного кроку — без позначки «перераховано після подання».
/// </param>
/// <param name="SourceMonths">
/// ✎ PERF-06b (<c>D-572</c>): власний перерахунок (<c>-auto</c>) РІЧНОГО/КВАРТАЛЬНОГО документа-джерела після правки — місяці
/// правки (усі змінені колонки місячні). Успіх прогону передає їх хуку джерела, ЯКЩО методології й формули джерела не
/// переносять зміну в інші місяці (<c>SourceKeepsMonthsAsync</c>); інакше — увесь рік. Злиття — об'єднанням, постановка без
/// місяців знімає їх. <c>null</c> — увесь рік.
/// </param>
/// <param name="AdminClosedPeriods">
/// ✎ AC-45 (P-1130-ADMIN-LITERAL): закриті періоди, які адміністратор усього наказав рахувати без перевідкриття
/// (<see cref="AllowsClosed"/>); злиття постановок — об'єднанням.
/// </param>
/// <param name="ChainSheetLogged">
/// integ-recalc-atomic-visibility step 4: sheet-months ("period:sheet:copy") whose "recalculated after submission" entry an
/// earlier step of this chain already wrote; a later step does not write it again.
/// </param>
/// <param name="PersonEdit">
/// integ-recalc-queue: the change this job calculates comes from a person's edit; its cascade is a person's work for the queue
/// (<see cref="QueueYieldRule"/>). Merging: either one.
/// </param>
/// <param name="ChainRefused">
/// fx-closed-month-reason-in-job: months of the plan the chain could not calculate and why ("202605:closed"), for the summary of
/// the job (<c>jobs.recalcMonthsClosed</c>, <c>jobs.recalcMonthsApproved</c>).
/// </param>
/// <param name="SettingsChanged">
/// integ-recalc-queue (review H2): queued because a setting changed - a published methodology version, a document moved to another
/// template version, a registry, the state of a source - and not a number of a source document. No running chain may do its work:
/// it has read those settings already (<see cref="Ecr.Application.Ports.CascadeOrigins"/>). Merging: either one.
/// </param>
/// <param name="ChainLaterMonths">
/// perf-chain-only-months-that-read-changes: what watching has found for the months already calculated ("202604:right"), for the one log line
/// at the end of the chain (<see cref="RecalculationJob.UnreadChanges.Watch"/>).
/// </param>
/// <param name="ReaderPasses">
/// fx-year-needs-no-second-press: the passes of reader months that led to this job (<see cref="ReaderPassHistory"/>). Merging: union.
/// </param>
public sealed record RecalculationRequest(
    int ProjectId,
    long DocumentId,
    int? PeriodKey,
    int? TriggeredByUserId,
    int? SheetDefId = null,
    string? FanOutParentJobId = null,
    bool RecalculateSubmitted = false,
    int? Year = null,
    bool ForeignOwnerPass = false,
    int SourceHop = 0,
    bool IncludeApproved = false,
    int? OverrideUserId = null,
    string? OverrideReason = null,
    DateTime? OverrideConfirmedAt = null,
    int? ChainAfter = null,
    int[]? ChainDone = null,
    long? ChainElapsedMs = null,
    int? ChainTotal = null,
    bool Nightly = false,
    bool NightlySkipUnchanged = false,
    bool SkipUnchanged = false,
    bool ForceFull = false,
    int[]? ScreenPeriods = null,
    int[]? ChainPlan = null,
    int[]? ChainSkipped = null,
    bool ChainRecheck = false,
    int[]? CascadePeriods = null,
    int[]? CascadeAppend = null,
    int[]? CascadeSeeds = null,
    int[]? SourceMonths = null,
    bool SkipIfFresh = false,
    int[]? ApproverSheets = null,
    int[]? AdminClosedPeriods = null,
    string[]? ChainSheetLogged = null,
    bool PersonEdit = false,
    string[]? ChainRefused = null,
    bool SettingsChanged = false,
    string[]? ChainLaterMonths = null,
    int[]? ReaderPasses = null)
{
    /// <summary>
    /// ✎ AC-45 (P-1130-ADMIN-LITERAL): закриті періоди, які адміністратор усього наказав рахувати без перевідкриття
    /// (подія <c>AdminBypass</c> записана до постановки); діє лише для задачі ЦЬОГО документа. Архів — ніколи.
    /// </summary>
    /// <param name="periodKey">Період.</param>
    internal bool AllowsClosed(int periodKey) => DocumentId > 0 && AdminClosedPeriods?.Contains(periodKey) == true;

    /// <summary>
    /// ✎ B59: нижня межа ключа періоду скоупу (включно); без року — <see cref="int.MinValue"/>.
    /// ✎ PSS-04: крок ланцюжка — лише періоди ПІСЛЯ <see cref="ChainAfter"/>.
    /// </summary>
    /// <remarks>
    /// ✎ PERF-01/02 (<c>D-564a</c>/<c>D-564b</c>): ланцюжок із планом (<see cref="ChainPlan"/>) чи з перевіркою злиття
    /// (<see cref="ChainRecheck"/>) бачить усі відкриті періоди року — план може дописати й уже зроблений місяць.
    /// ✎ PERF-06 (<c>D-566</c>, огляд F3): так само ланцюжок зі злитими періодами каскаду (<see cref="CascadeAppend"/>, і
    /// старий payload без плану) — дописаний місяць може бути не пізнішим за <see cref="ChainAfter"/>.
    /// </remarks>
    internal int FromKey => PeriodKey is not null
        ? int.MinValue
        : Math.Max(
            Year is { } y ? y * 100 : int.MinValue,
            ChainAfter is { } after && ChainPlan is null && !ChainRecheck && CascadeAppend is null ? after + 1 : int.MinValue);

    /// <summary>✎ B59: верхня межа ключа періоду скоупу (включно); без року — <see cref="int.MaxValue"/>.</summary>
    internal int ToKey => PeriodKey is null && Year is { } y ? (y * 100) + 99 : int.MaxValue;
}

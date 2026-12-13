// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/CalcSubjectSyncHandler.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3, DESIGN calc-universal-pi §3): синк потоку — ID-звірка → дельта за водяним знаком → розпакування →
/// upsert рядків → постановка прогону змінених відкритих періодів задачею лейна recalc (<see cref="ICalcSubjectStreamRunJob"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Діапазон — обʼєднання періодів привʼязаних проєктів (<see cref="SyncRange"/>), рахується щоразу: новий проєкт чи
/// зміна періоду змінює діапазон сама; інший підпис діапазону — водяний знак скидається (повне читання).</item>
/// <item>⛔ Водяний знак рухається лише разом із записом рядків (<see cref="ICalcSubjectSyncStore.CommitSyncAsync"/>);
/// збій — стан <c>Failed</c>, водяний знак попередній.</item>
/// <item>⛔ Запобіжники видалення legacy — <see cref="SyncPlan.Reconcile"/>; погоджений період (B69) — лише проблема.</item>
/// <item>Права тут не перевіряються: їх перевіряє служба перед постановкою задачі (розклад — системний).</item>
/// </list>
/// </remarks>
public sealed partial class CalcSubjectSyncHandler(
    ICalcSubjectSyncStore store,
    IEnumerable<IExternalTableSource> tables,
    IEnumerable<IExternalEventIdSource> eventIds,
    IBackgroundJobScheduler jobs,
    IClock clock,
    ICalcSubjectRowSource? rules = null,
    ILogger<CalcSubjectSyncHandler>? logger = null,
    CalcSubjectSyncOptions? options = null,
    CalcSubjectSyncGate? gate = null,
    ICalcSubjectSourceLock? sourceLock = null)
{
    private readonly CalcSubjectSyncOptions settings = options ?? CalcSubjectSyncOptions.Default;

    /// <summary>
    /// ✎ огляд #1139 LOW: скільки після тайм-ауту шматка ще чекати, доки скасоване читання завершиться (черга джерела тримається
    /// весь цей час — наступний синк джерела не стартує поверх ще живого запиту); далі читання покидається, його помилку спостережено.
    /// </summary>
    private static readonly TimeSpan AbandonGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Стеля рядків дельти за інтервал; більше — синк невдалий, водяний знак не рухається. Для ID-звірки — та сама стеля:
    /// понад неї перелік неповний, і видалення пропускаються.
    /// </summary>
    public const int MaxDeltaRows = 200_000;

    /// <summary>
    /// ✎ integ-pi-sync-own-query: скільки рядків повних читань звірки тримається в памʼяті для дельти (щоб не читати той самий
    /// шматок удруге) — разом на синк, не більше за одне читання під стелею.
    /// </summary>
    public const int FullReadBudget = MaxDeltaRows;

    /// <summary>Ключ: потоку немає (або суб'єкт не потік).</summary>
    public const string NotStreamKey = "err.ECR-CALC-0404.calcSubjectStream";

    /// <summary>Ключ: дельта понад стелю.</summary>
    public const string DeltaTruncatedKey = "err.ECR-CALC-0422.calcSubjectSyncTruncated";

    /// <summary>Ключ: у результаті немає колонки потоку.</summary>
    public const string ColumnMissingKey = "err.ECR-CALC-0422.calcSubjectSyncColumn";

    /// <summary>
    /// ✎ fx-calc-streams-live-ready (AC-2): значення <c>@Modified</c> для читань без водяного знаку (ID-звірка, перегляд):
    /// запит, що фільтрує за <c>@Modified</c>, повертає всі рядки діапазону.
    /// </summary>
    public static readonly DateTime NoWatermark = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// ✎ pi-sql-local-time: мітка підпису діапазону транспорту, що переводить час драйвера в UTC (<see cref="IExternalTableSource.DriverZone"/>):
    /// водяний знак із підписом без неї записано до переведення — не діє.
    /// </summary>
    public const string UtcWatermarkMark = "tz=utc;";

    /// <summary>Параметри запиту потоку: межі інтервалу і, якщо задано, водяний знак.</summary>
    /// <param name="fromUtc">Початок (включно).</param>
    /// <param name="toUtc">Кінець (виключно).</param>
    /// <param name="modified">Водяний знак; <c>null</c> — без параметра <c>@Modified</c>.</param>
    public static Dictionary<string, object?> QueryParameters(DateTime fromUtc, DateTime toUtc, DateTime? modified)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["PeriodStart"] = fromUtc,
            ["PeriodEnd"] = toUtc,
        };
        if (modified is not null)
        {
            parameters["Modified"] = modified;
        }

        return parameters;
    }

    /// <summary>✎ fx-calc-streams-live-ready (AC-1): власний запит потоку читає обидві межі періоду.</summary>
    /// <param name="query">Текст запиту.</param>
    public static bool HasPeriodBounds(string query)
    {
        // ✎ огляд #1118 LOW-1: той самий розбір, що й в адаптера (SqlTextScanner) — @PeriodStart у коментарі чи літералі не рахується.
        var names = SqlTextScanner.Parameters(query).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("PeriodStart") && names.Contains("PeriodEnd");
    }

    /// <summary>Ціль злиття задачі синку.</summary>
    /// <param name="subjectId">Потік.</param>
    public static string TargetKey(int subjectId) => string.Create(CultureInfo.InvariantCulture, $"calc-subject-sync:{subjectId}");

    /// <summary>Синк потоку.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="userId">Хто запустив; <c>null</c> — розклад.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException">Потоку немає.</exception>
    /// <exception cref="BusinessRuleException">Потік вимкнено, немає адаптера, дельта понад стелю, немає колонки.</exception>
    public async Task<CalcSubjectSyncResult> SyncAsync(int subjectId, int? userId, CancellationToken ct)
    {
        var config = await store.FindStreamAsync(subjectId, ct).ConfigureAwait(false) ?? throw NotStream(subjectId);
        var subject = config.Subject;
        if (!subject.IsActive)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyConflict,
                $"Розрахунок {subject.Code} вимкнено.",
                new Dictionary<string, object?> { ["messageKey"] = RunCalcSubjectHandler.InactiveKey, ["code"] = subject.Code });
        }

        // ✎ integ-pi-sync-chunked: один синк за раз на джерело — синки інших потоків того ж джерела чекають у черзі.
        using var turn = await (gate ?? CalcSubjectSyncGate.Shared).EnterAsync(subject.DataSourceId, ct).ConfigureAwait(false);

        // ✎ integ-pi-sync-own-query (D-32, ≥2 інстанси): черга вище — лише в межах процесу. Між інстансами — лок бази на джерело;
        // зайнято іншим інстансом — задача відкладається (CalcSubjectSourceBusyException → виконавець повертає її в чергу), потік
        // не чекає. Береться ПІСЛЯ черги процесу й до блоку try: «зайнято» — не збій синку, стан потоку не чіпається.
        await using var held = sourceLock is null
            ? null
            : await sourceLock.TryEnterAsync(subject.DataSourceId, ct).ConfigureAwait(false)
              ?? throw new CalcSubjectSourceBusyException(subject.DataSourceId);
        try
        {
            return await SyncCoreAsync(config, userId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ✎ SRC-3 (аудит calc-perf): стан синку читає екран потоку — сирий текст довільного винятку (драйвер ODBC/PI з іменем
            // сервера, рядок підключення, фрагмент SQL) туди не йде. Власні винятки продукту (стеля дельти, немає колонки, немає
            // адаптера) — їхній текст як є; решта — код і кореляція, а повний виняток (очищений від секретів) — у журнал сервера
            // під тією самою кореляцією.
            var correlationId = SafeErrorText.NewCorrelationId();
            if (!SafeErrorText.IsOwn(ex) && logger is not null)
            {
                LogSyncFailed(logger, subjectId, correlationId, SafeLogException.Of(ex, null));
            }

            var text = SafeErrorText.For(ex, correlationId, "the stream sync");
            var message = text.Length <= CalcSubjectSyncState.MaxMessageLength ? text : text[..CalcSubjectSyncState.MaxMessageLength];
            await store.RecordSyncFailureAsync(subjectId, message, clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Синк потоку {CalcSubjectId} невдалий (кореляція {CorrelationId}): {Error}.")]
    private static partial void LogSyncFailed(ILogger logger, int calcSubjectId, string correlationId, SafeLogException error);

    private async Task<CalcSubjectSyncResult> SyncCoreAsync(CalcSubjectStreamConfig config, int? userId, CancellationToken ct)
    {
        var subject = config.Subject;
        var stream = config.Stream;

        // ✎ project-window (етап 4c, §7.4): архівний проєкт під новими правилами не читається й не звіряється (14-D) — його
        // прив'язки немає серед читаних; власник місяця й далі рахується серед УСІХ прив'язок (config.Projects).
        var readable = StreamFreeze.Readable(config.Projects);
        var intervals = SyncRange.Union(readable);
        // ✎ pi-sql-local-time (огляд #1126 MED): водяний знак, записаний до переведення часу драйвера, — місцевий час клієнта з
        // позначкою UTC; пішов би в запит зсунутим на пояс клієнта і загубив би зміни. Мітка в підписі діапазону — підпис
        // старого формату не збігається, перший синк читає повністю (одноразово, без міграції).
        // ✎ integ-pi-sync-own-query: підпис несе ще й відбиток конфігурації потоку (SyncSignature) — зміна запиту, колонок чи
        // розпакування так само скидає водяний знак; підпис без відбитка (записаний раніше) — одне повне читання.
        var setup = await SyncSignature.ForAsync(config, tables, eventIds, ct).ConfigureAwait(false);
        var mode = setup.Mode;
        var driverZone = setup.DriverZone;
        var signature = setup.Signature(intervals);
        var state = await store.FindSyncStateAsync(subject.Id, ct).ConfigureAwait(false);
        var watermark = state is not null && string.Equals(state.RangeSignature, signature, StringComparison.Ordinal)
            ? state.WatermarkModified
            : null;

        var heads = await store.ListRowHeadsAsync(subject.Id, ct).ConfigureAwait(false);
        var approvedOnly = await store.ApprovedPeriodsAsync(subject.Id, ct).ConfigureAwait(false);

        // ✎ project-window (етап 4c, §7.4): «заморожено» замість «погоджено» — погоджені ∪ місяці, чий власник поза вікном
        // проєкту ∪ місяці архівного власника. Проєкт заморожує лише під новими правилами (StreamEnforcement = 1); без
        // таких прив'язок множина дорівнює погодженим, як доти.
        var freeze = StreamFreeze.Of(config.Projects, clock.UtcNow);
        var approved = freeze.With(approvedOnly);
        var inRange = heads.Where(h => intervals.Any(i => i.Contains(h.SourceTime))).ToList();

        // review MED-4: відкладені зміни погодженого періоду водяний знак уже пройшов — коли період знову відкритий, діапазон
        // перечитується повністю (без водяного знаку), і відкладене знімається лише після запису.
        // ✎ етап 4c: те саме для розмороженого місяця (вікно проєкту продовжено).
        var reopened = (state?.DeferredPeriods ?? []).Where(p => !approved.Contains(p)).ToList();
        if (reopened.Count > 0)
        {
            watermark = null;
        }

        // ✎ project-window (етап 4d, §7.5 «поява власника»): місяць «є власник під новими правилами, вікно відкрите, є рядки,
        // немає жодного прогону» ставиться до перерахунку — рядки, збережені, поки місяць був без проєкту (чернетка, проєкт
        // прив'язано пізніше), у джерелі не змінюються, і дельта їх ніколи б не позначила (SyncPlan.Delta — «без змін»).
        // Лише під новими правилами: без таких прив'язок сховище не питається зовсім.
        var withRuns = config.Projects.Any(l => l.Enforced)
            ? await store.PeriodsWithRunsAsync(subject.Id, ct).ConfigureAwait(false)
            : null;
        List<int> appeared = withRuns is null
            ? []
            : [.. heads.Select(h => h.PeriodKey).Distinct()
                .Where(p => !withRuns.Contains(p) && !approved.Contains(p) && StreamOwner.OwnedAndOpen(p, config.Projects, clock.UtcNow))
                .Order()];

        if (intervals.Count == 0)
        {
            // Жодного проєкту: читати нічого, видаляти теж нічого — рядки лишаються «поза проєктами».
            var idle = await store.CommitSyncAsync(
                new CalcSubjectSyncWrite(subject.Id, [], [], [], signature, state?.WatermarkModified, false, 0, 0, 0,
                    "stream is linked to no project: nothing to read", clock.UtcNow) { Freeze = freeze }, ct).ConfigureAwait(false);
            var leftovers = await EnqueueDirtyAsync(subject, idle.DirtyPeriods, config.Projects, userId, ct).ConfigureAwait(false);
            return new CalcSubjectSyncResult(0, 0, 0, 0, 0, idle.Conflicts, 0, leftovers);
        }

        var table = tables.FirstOrDefault(t => t.Transport == subject.Transport) ?? throw NoAdapter(subject);
        var idSource = eventIds.FirstOrDefault(t => t.Transport == subject.Transport) ?? throw NoAdapter(subject);
        var rangeColumn = mode.RangeColumn;
        var queryKey = RunCalcSubjectHandler.QueryKeyPrefix + subject.Code;

        // ✎ fx-calc-streams-live-ready (AC-1): запит потоку — збережений у визначенні (SourceQuery); порожній — типовий запит
        // вʼюхи. Ключ налаштувань Sql:CalcSubject:<код> джерела адаптер ставить ПЕРЕД ним — лише перевизначення.
        var ownQuery = mode.OwnQuery;

        // ✎ PERF-3 / integ-pi-sync-chunked: типовий запит (межі — та сама колонка часу, «>= початок AND < кінець») ділиться на
        // місяці без втрат: кожна подія потрапляє рівно в один шматок. Власний запит і перевизначення сервера — ні: умова на
        // кшталт «StartTime >= @PeriodStart AND EndTime < @PeriodEnd» загубила б події на межі шматків, і звірка видалила б їх —
        // такий потік читається цілими інтервалами, як раніше.
        // ✎ integ-pi-sync-own-query-months (live b66: UNION 4 вʼюх одним запитом на 2 роки — 7 важких запитів PIFD, тайм-аут
        // 300 с): власний запит, чиї межі — лише «<колонка діапазону> >= @PeriodStart AND … < @PeriodEnd» у кожній гілці
        // (SyncQueryBounds), ділиться так само. Перевизначення сервера — ні: його текст тут невідомий.
        // ✎ integ-pi-sync-own-query: те саме рішення (SyncQueryBounds + перевизначення) — у StreamQueryMode: ним користується і стан
        // потоку (CalcSubjectStreamService), тож адміністратор бачить той самий режим читання, яким іде синк.
        var splittable = mode.Splittable;

        // ✎ integ-pi-sync-chunked: незавершений помісячний синк того ж діапазону продовжується з першого незаписаного шматка
        // дельти з тим самим знаком дельти. Виняток: період, повернений до відкритих після початку, потребує повного
        // перечитання — а записані шматки читались дельтою, тож синк починається спочатку.
        var progress = SyncProgress.Parse(state?.RangeSignature, signature);
        if (progress is not null && reopened.Count > 0 && progress.DeltaMark is not null)
        {
            progress = null;
        }

        var deltaMark = progress is not null ? progress.DeltaMark : watermark;
        var runningMark = progress is not null ? state!.WatermarkModified : watermark;
        var useModified = deltaMark is not null && stream.ModifiedColumn is not null;

        // ✎ integ-pi-sync-own-query: чи читання дельти справді вужче за повне. Власний запит без @Modified повертає ті самі
        // рядки з будь-яким знаком (дельту дає хеш рядка) — тоді читання звірки годиться і для дельти, без другого запиту.
        var deltaFiltered = useModified && mode.FiltersByModified;
        var fullQuery = ownQuery ?? idSource.ViewQuery(config.ViewName, rangeColumn, null);

        // ✎ PERF-3 (аудит calc-perf): повні рядки потрібні лише з дельти — звірка типового запиту читає ЛИШЕ колонку ID (адаптер,
        // що вміє, — IdQuery; той самий фільтр меж). Власний запит потоку не проєктується: колонку ID дає лише його результат
        // (псевдоніми, UNION). Помісячний синк читає ID і без водяного знаку: повні рядки місяця прочитає дельта.
        var idQuery = ownQuery is null && (useModified || splittable)
            ? idSource.IdQuery(config.ViewName, rangeColumn, stream.EventIdColumn)
            : null;

        // 1. ID-звірка — ПО ІНТЕРВАЛУ кожного проєкту (review HIGH-1): запобіжники рахуються на рядках саме цього інтервалу.
        // ✎ fx-calc-streams-live-ready (AC-2): тим самим запитом, що й читання (ті самі вʼюхи, фільтри й псевдоніми), без
        // водяного знаку, і за колонкою ID потоку з його результату: сира вʼюха сутності не знає псевдонімів (ID AS EFID) і
        // не бачить рядків інших вʼюх запиту (UNION ручних/добових), які інакше вважались би зниклими.
        // ⛔ Вимога власника: звірка читає ID за ВЕСЬ період кожного проєкту на КОЖНОМУ синку (події в джерелі видаляють) — її
        // можна лише здешевити, не рідше й не частково. ✎ integ-pi-sync-chunked: помісячно (і після «зараз»), кожен місяць — під
        // тайм-аутом шматка; продовжений синк теж звіряє весь період. Хоч один місяць обрізаний стелею — інтервал «обрізаний», і
        // його видалення пропускаються (SyncPlan.ReconcileIntervals): неповний перелік ID ніколи не стає видаленнями.
        // ✎ integ-pi-sync-own-query: повне читання інтервалу НЕДІЛИМОГО запиту тримається для дельти того самого інтервалу —
        // у межах стелі рядків (FullReadBudget), решта перечитується.
        var fullReads = new Dictionary<SyncInterval, ExternalTable>();
        var keptRows = 0;
        var idReads = new List<IntervalIds>();
        var monthIds = new List<(SyncInterval Month, HashSet<string> Ids, bool Truncated)>();
        var projectIntervals = ProjectIntervals(readable);
        var monthReads = new Dictionary<SyncInterval, (HashSet<string> Ids, bool Truncated)>();
        var cappedInterval = false;
        var reads = 0;
        foreach (var (interval, zone) in projectIntervals)
        {
            HashSet<string> ids;
            bool truncated;
            if (splittable)
            {
                ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                truncated = false;
                foreach (var month in SyncRange.Months(interval, zone))
                {
                    // ✎ integ-pi-sync-own-query: місяць, спільний для інтервалів кількох проєктів (хвости сусідніх років
                    // перекриваються), читається один раз — його ID і ознака обрізання служать обом інтервалам.
                    if (monthReads.TryGetValue(month, out var known))
                    {
                        ids.UnionWith(known.Ids);
                        truncated |= known.Truncated;
                        continue;
                    }

                    await PauseAsync(reads++, ct).ConfigureAwait(false);
                    var part = await ReadChunkAsync(table, subject, queryKey, idQuery ?? fullQuery, month, NoWatermark, ct).ConfigureAwait(false);
                    var partIds = EventIds(part, stream.EventIdColumn, subject.Code);
                    monthReads[month] = (partIds, part.Truncated);
                    ids.UnionWith(partIds);
                    // ✎ огляд fb14c5c18 LOW: ID у тій самій формі, що в нас (обрізаний до довжини колонки), — інакше задовгий ID
                    // ніколи не «наш» і щосинку тягнув би повне читання свого місяця.
                    monthIds.Add((month, [.. partIds.Select(id => Trim(id, CalcSubjectSourceRow.MaxEventIdLength))], part.Truncated));
                    truncated |= part.Truncated;

                    // ✎ integ-pi-sync-own-query-months: без проєкції ID (власний запит) і без водяного знаку місяць звірки — це
                    // рівно читання дельти того ж місяця: дельта бере його, а не читає джерело вдруге.
                    // ✎ integ-pi-sync-own-query: те саме — коли знак є, а власний запит за @Modified не фільтрує (deltaFiltered):
                    // читання зі знаком повертає ті самі рядки. У межах стелі рядків (FullReadBudget), решта перечитується.
                    if (idQuery is null && !deltaFiltered && keptRows + part.Rows.Count <= FullReadBudget)
                    {
                        fullReads[month] = part;
                        keptRows += part.Rows.Count;
                    }
                }
            }
            else
            {
                var all = await table
                    .ReadTableAsync(subject.DataSourceId, queryKey, idQuery ?? fullQuery, QueryParameters(interval.FromUtc, interval.ToUtc, NoWatermark), MaxDeltaRows, ct)
                    .ConfigureAwait(false);
                ids = EventIds(all, stream.EventIdColumn, subject.Code);
                truncated = all.Truncated;

                cappedInterval |= truncated;

                // ✎ PERF-3: повне читання тримається лише тоді, коли дельта його використає (те саме читання: без проєкції ID
                // і без фільтра знаку) і лише в межах стелі рядків; решта — лише ID, таблиця звільняється одразу.
                if (idQuery is null && !deltaFiltered && keptRows + all.Rows.Count <= FullReadBudget)
                {
                    fullReads[interval] = all;
                    keptRows += all.Rows.Count;
                }
            }

            idReads.Add(new IntervalIds(interval, ids, truncated));
        }

        var reconcile = SyncPlan.ReconcileIntervals(idReads, inRange, approved);
        idReads.Clear();

        // 2. Дельта: змінені після водяного знаку (без знаку — усе в діапазоні). ✎ integ-pi-sync-chunked: ділимий запит — помісячно
        // в місцевому часі обʼєкта і не далі за «зараз + запас» (SyncChunks), кожен місяць — свій запис.
        // ✎ integ-pi-sync-own-query: неділимий — по інтервалу КОЖНОГО проєкту, а не по злитому діапазону (два-три роки одним
        // читанням били б у стелю рядків); рядок із перекриття хвостів сусідніх інтервалів береться один раз (Overlap). Повне
        // читання звірки того ж шматка використовується ще раз, без другого запиту до джерела.
        var chunks = splittable
            ? SyncChunks.Plan(intervals, readable, clock.UtcNow + SyncChunks.FutureMargin)
                .Where(c => progress is null || c.ToUtc > progress.DoneUntilUtc)
                .ToList()
            : [.. projectIntervals.Select(p => p.Interval)];
        var deltaQuery = ownQuery ?? idSource.ViewQuery(config.ViewName, rangeColumn, useModified ? stream.ModifiedColumn : null);
        var sourceIds = monthIds.SelectMany(m => m.Ids).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var movedOut = new List<CalcSubjectRowHead>();
        var byKey = heads.ToDictionary(h => h.RowKey, StringComparer.Ordinal);
        var keysAfter = inRange.Select(h => h.RowKey).ToHashSet(StringComparer.Ordinal);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenRows = new Dictionary<string, (string Hash, DateTime? Modified)>(StringComparer.Ordinal);
        var eventsRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gone = new HashSet<string>(StringComparer.Ordinal);
        int read = 0, upserted = 0, deleted = 0, dropped = 0, withoutId = 0, unchanged = 0, conflictCount = 0, duplicates = 0;
        CalcSubjectSyncCommit? commit = null;

        for (var index = 0; index == 0 || index < chunks.Count; index++)
        {
            var last = index >= chunks.Count - 1;
            var chunk = chunks.Count == 0 ? null : chunks[index];
            var rows = new List<CalcSubjectRowWrite>();
            var newOnly = false;
            if (chunk is not null)
            {
                ExternalTable result;
                if (splittable)
                {
                    // ✎ огляд #1139 HIGH: подія, якої в нас ще немає (її ID звірка бачить у цьому місяці), читається без водяного
                    // знаку — хоч би яким старим був її час зміни. Читання обрізане до «зараз + доба», а водяний знак рухається за
                    // прочитаним: подія з майбутнім часом (10.01) і раннім часом зміни (01.12) стає видимою пізніше, коли знак уже
                    // пройшов її зміну, — і загубилась би.
                    // ✎ огляд fb14c5c18 MED: «наша» — подія з нашим рядком САМЕ в цьому шматку: відома подія, що переїхала сюди з
                    // іншого місяця (зокрема з-за межі «зараз + доба»), теж читається без знаку.
                    var months = monthIds.Where(m => m.Month.FromUtc < chunk.ToUtc && chunk.FromUtc < m.Month.ToUtc).ToList();
                    var chunkIds = months.SelectMany(m => m.Ids).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var here = heads.Where(h => chunk.Contains(h.SourceTime)).ToList();
                    var hereEvents = here.Select(h => h.EventId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    newOnly = useModified && chunkIds.Any(id => !hereEvents.Contains(id));

                    // ✎ огляд fb14c5c18 MED: наш рядок, чия подія є в джерелі, але вже НЕ в цьому місяці, — переїхав: старий слот
                    // видаляється з останнім шматком (якщо його ключ не прочитано знову). Зникла звідусіль подія — справа звірки
                    // (з її запобіжниками); обрізаний перелік ID місяця — нічого не видаляє.
                    if (months.Count > 0 && !months.Any(m => m.Truncated))
                    {
                        movedOut.AddRange(here.Where(h => !chunkIds.Contains(h.EventId) && sourceIds.Contains(h.EventId)));
                    }

                    if (!deltaFiltered && fullReads.Remove(chunk, out var month))
                    {
                        result = month;
                    }
                    else
                    {
                        await PauseAsync(reads++, ct).ConfigureAwait(false);
                        result = await ReadChunkAsync(
                            table, subject, queryKey, newOnly ? fullQuery : deltaQuery, chunk, useModified && !newOnly ? deltaMark : NoWatermark, ct)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    result = !deltaFiltered && fullReads.Remove(chunk, out var cached)
                        ? cached
                        : await table
                            .ReadTableAsync(
                                subject.DataSourceId, queryKey, deltaQuery, QueryParameters(chunk.FromUtc, chunk.ToUtc, useModified ? deltaMark : NoWatermark),
                                MaxDeltaRows, ct)
                            .ConfigureAwait(false);
                }

                if (result.Truncated)
                {
                    throw new BusinessRuleException(
                        ErrorCodes.MethodologyInvalid,
                        $"Потік {subject.Code}: понад {MaxDeltaRows} рядків за інтервал — синк неповний, водяний знак не зрушено."
                        + (splittable ? string.Empty : $" Запит читається цілими інтервалами проєктів, а не помісячно ({mode.NotSplittableReason})."),
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = DeltaTruncatedKey,
                            ["code"] = subject.Code,
                            ["max"] = MaxDeltaRows.ToString(CultureInfo.InvariantCulture),
                        });
                }

                var unpacked = Unpack(config, rangeColumn, driverZone, result, ref dropped, ref withoutId, ref duplicates);

                // ✎ integ-pi-sync-own-query: інтервали проєктів перекриваються хвостами — рядок, уже прочитаний попереднім
                // інтервалом, береться один раз; різні версії — пізніша за часом зміни.
                rows.AddRange(splittable ? unpacked : Overlap(unpacked, seenRows));
            }

            // Без водяного знаку прочитаний місяць — для нових подій; решта його рядків — як «>= @Modified» типового запиту.
            var deltaRows = newOnly
                ? rows.Where(r => !byKey.ContainsKey(r.RowKey) || (r.ModifiedAt is { } m && m >= deltaMark!.Value)).ToList()
                : rows;
            var delta = SyncPlan.Delta(deltaRows, byKey, approved);
            seenKeys.UnionWith(rows.Select(r => r.RowKey));

            // Подія прочитана цілком: її слоти, яких більше немає, — видалити (у погодженому періоді — проблема).
            // ✎ огляд #1139 MED: помісячно — лише наші рядки ЦЬОГО місяця: рядки тієї ж події в інших місяцях (багатодобова подія,
            // добові рядки) читає їхній власний місяць.
            var deltaKeys = deltaRows.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
            var deltaEvents = deltaRows.Select(r => r.EventId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // ✎ integ-pi-sync-own-query: неділимий запит по інтервалах проєктів — слоти події звіряються з прочитаним УСІМА
            // інтервалами, з останнім: рядок тієї ж події з іншого інтервалу прочитає його власне читання (інакше він видалявся б
            // першим інтервалом і вже не повертався: його хеш «без змін»). Один інтервал — як раніше.
            eventsRead.UnionWith(deltaEvents);
            List<CalcSubjectRowHead> stale = chunk is null
                ? []
                : splittable
                    ? [.. heads.Where(h => chunk.Contains(h.SourceTime) && deltaEvents.Contains(h.EventId) && !deltaKeys.Contains(h.RowKey))]
                    : last
                        ? [.. heads.Where(h => eventsRead.Contains(h.EventId) && !seenKeys.Contains(h.RowKey))]
                        : [];

            // Видалення ID-звірки — з останнім шматком: рядок, що переїхав в інший місяць, не видаляється (його прочитано).
            var deletes = (last ? reconcile.DeleteKeys.Concat(movedOut.Where(h => !approved.Contains(h.PeriodKey)).Select(h => h.RowKey)) : [])
                .Concat(stale.Where(h => !approved.Contains(h.PeriodKey)).Select(h => h.RowKey))
                .Where(k => !seenKeys.Contains(k) && !gone.Contains(k))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            gone.UnionWith(deletes);
            var conflicts = (last
                    ? reconcile.Conflicts.Concat(movedOut.Where(h => approved.Contains(h.PeriodKey) && !seenKeys.Contains(h.RowKey))
                        .Select(h => new CalcSubjectSyncConflict(h.RowKey, h.PeriodKey, SyncPlan.MissingAfterApprovalReason)))
                    : [])
                .Concat(delta.Conflicts)
                .Concat(stale.Where(h => approved.Contains(h.PeriodKey))
                    .Select(h => new CalcSubjectSyncConflict(h.RowKey, h.PeriodKey, SyncPlan.MissingAfterApprovalReason)))
                .GroupBy(c => c.RowKey, StringComparer.Ordinal)
                .Select(g => g.First())
                // ✎ етап 4c: причина й вид розбіжності — за тим, ЩО заморозило місяць (погодження, вікно); архівний місяць
                // розбіжностей не фіксує взагалі.
                .Select(c => freeze.Classify(
                    c.RowKey, c.PeriodKey, string.Equals(c.Reason, SyncPlan.MissingAfterApprovalReason, StringComparison.Ordinal),
                    approvedOnly.Contains(c.PeriodKey)))
                .OfType<CalcSubjectSyncConflict>()
                .ToList();

            runningMark = SyncPlan.Watermark(runningMark, rows);
            keysAfter.ExceptWith(deletes);
            keysAfter.UnionWith(delta.Upserts.Select(u => u.RowKey));
            read += rows.Count;
            upserted += delta.Upserts.Count;
            deleted += deletes.Count;
            unchanged += delta.Unchanged;

            // Змінені періоди: нові й старі періоди змінених рядків, періоди видалених. Сховище пише їх «брудними» в тій самій
            // транзакції (review MED-1) і відкидає погоджені (перевірка в транзакції, review LOW-2).
            var changed = delta.Upserts.Select(u => u.PeriodKey)
                .Concat(delta.Upserts.Select(u => byKey.GetValueOrDefault(u.RowKey)?.PeriodKey).OfType<int>())
                .Concat(deletes.Select(k => byKey[k].PeriodKey))
                .Concat(last ? appeared : [])
                .Where(p => !approved.Contains(p))
                .Distinct()
                .Order()
                .ToList();

            // ⛔ Кожен шматок — свій запис. Проміжний підпис несе межу записаного і знак дельти (SyncProgress): збій наступного
            // шматка не відкидає записане, повтор продовжує звідси. Чистий підпис, водяний знак і висновок звірки — лише з
            // останнім шматком.
            var stateSignature = last ? signature : InProgress(signature, chunk!.ToUtc, useModified ? deltaMark : null);
            var message = last
                ? Message(reconcile, withoutId, unchanged, duplicates, cappedInterval && !splittable ? mode.NotSplittableReason ?? "not analysed" : null)
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"in progress: {index + 1}/{chunks.Count} chunks written up to {chunk!.ToUtc:yyyy-MM-dd HH:mm}Z");
            commit = await store.CommitSyncAsync(
                new CalcSubjectSyncWrite(
                    subject.Id, delta.Upserts, deletes, conflicts, stateSignature, runningMark, last && reconcile.Reconciled, keysAfter.Count,
                    last ? reconcile.SkippedDeletes : 0, dropped, message, clock.UtcNow, changed, last ? reopened : null)
                {
                    Freeze = freeze,
                },
                ct).ConfigureAwait(false);
            conflictCount += commit.Conflicts;
        }

        // 3. Прогін брудних періодів (і цього синку, і не поставлених раніше) — задачею лейна recalc (ICalcSubjectStreamRunJob,
        // злиття «суб'єкт × період»): за Executor = Worker її виконує EcrWorker, за InProcess — Api, в обох — під стелею D-564c.
        // ✎ PERF-1: сам синк лишається в лейні default Api — читає PI адаптером, якого в процесах воркера немає.
        var enqueued = await EnqueueDirtyAsync(subject, commit!.DirtyPeriods, config.Projects, userId, ct).ConfigureAwait(false);

        return new CalcSubjectSyncResult(read, upserted, deleted, reconcile.SkippedDeletes, dropped, conflictCount, withoutId, enqueued);
    }

    /// <summary>Різні інтервали проєктів за зростанням, кожен — з поясом першого проєкту з цим інтервалом.</summary>
    private static List<(SyncInterval Interval, TimeZoneInfo Zone)> ProjectIntervals(IReadOnlyList<CalcSubjectProjectLink> projects)
        => [.. projects
            .GroupBy(SyncRange.Of)
            .Select(g => (Interval: g.Key, Zone: SyncRange.Zone(g.First().TimeZoneId)))
            .OrderBy(p => p.Interval.FromUtc)
            .ThenBy(p => p.Interval.ToUtc)];

    /// <summary>Пауза між читаннями помісячного синку (<see cref="CalcSubjectSyncOptions.ChunkPause"/>), крім першого.</summary>
    private Task PauseAsync(int readsBefore, CancellationToken ct)
        => readsBefore > 0 && settings.ChunkPause > TimeSpan.Zero ? Task.Delay(settings.ChunkPause, ct) : Task.CompletedTask;

    /// <summary>Підпис стану незавершеного синку; задовгий для колонки — чистий підпис без знаку (повтор почне спочатку).</summary>
    private static string InProgress(string signature, DateTime doneUntil, DateTime? deltaMark)
    {
        var text = new SyncProgress(doneUntil, deltaMark).ToSignature(signature);
        return text.Length <= CalcSubjectSyncState.MaxRangeSignatureLength ? text : string.Empty;
    }

    /// <summary>
    /// ✎ integ-pi-sync-chunked: читання одного шматка з власним тайм-аутом (<see cref="CalcSubjectSyncOptions.ChunkTimeout"/>) —
    /// на всі спроби адаптера разом. Скасування доходить до команди джерела; читання, що на нього не відповіло, покидається.
    /// </summary>
    /// <remarks>
    /// ✎ integ-pi-sync-own-query-months: шматок, що не вклався в тайм-аут, повторюється РІВНО один раз; другий тайм-аут —
    /// <see cref="SourceReadTimeoutException"/>, і фонова задача синку цілим потоком не повторюється (скасоване читання AF
    /// дочитує саме — live b66 — і повтори накопичували б запити на сервері AF).
    /// </remarks>
    /// <exception cref="SourceReadTimeoutException">Шматок не прочитано вчасно і після повтору (<see cref="ErrorCodes.SourceUnavailable"/>).</exception>
    private async Task<ExternalTable> ReadChunkAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, string query, SyncInterval chunk, DateTime? modified,
        CancellationToken ct)
    {
        try
        {
            return await ReadChunkOnceAsync(table, subject, queryKey, query, chunk, modified, ct).ConfigureAwait(false);
        }
        catch (SourceReadTimeoutException) when (!ct.IsCancellationRequested)
        {
            if (logger is not null)
            {
                LogChunkRetry(logger, subject.Code, chunk.FromUtc, chunk.ToUtc);
            }

            return await ReadChunkOnceAsync(table, subject, queryKey, query, chunk, modified, ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Потік {Code}: шматок {FromUtc:o}..{ToUtc:o} не прочитано вчасно — один повтор.")]
    private static partial void LogChunkRetry(ILogger logger, string code, DateTime fromUtc, DateTime toUtc);

    /// <summary>Одна спроба читання шматка під тайм-аутом шматка.</summary>
    private async Task<ExternalTable> ReadChunkOnceAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, string query, SyncInterval chunk, DateTime? modified,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(settings.ChunkTimeout);
        var token = timeout.Token;
        var read = Task.Run(
            () => table.ReadTableAsync(
                subject.DataSourceId, queryKey, query, QueryParameters(chunk.FromUtc, chunk.ToUtc, modified), MaxDeltaRows, token),
            token);
        try
        {
            return await read.WaitAsync(settings.ChunkTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested && (timeout.IsCancellationRequested || !read.IsCompleted))
        {
            // Власна помилка адаптера (і його TimeoutException) — як є; сюди — лише тайм-аут шматка.
            await timeout.CancelAsync().ConfigureAwait(false);

            // ✎ огляд #1139 LOW: черга джерела тримається, доки скасоване читання не завершиться (до AbandonGrace), а помилку
            // покинутого читання спостережено — не «необроблений виняток задачі».
            await Task.WhenAny(read, Task.Delay(AbandonGrace, CancellationToken.None)).ConfigureAwait(false);
            _ = read.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            // Власний виняток продукту (SafeErrorText показує його текст): у тексті лише код потоку й межі шматка.
            throw new SourceReadTimeoutException(
                ErrorCodes.SourceUnavailable,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Потік {subject.Code}: шматок {chunk.FromUtc:yyyy-MM-dd HH:mm}Z..{chunk.ToUtc:yyyy-MM-dd HH:mm}Z не прочитано за {settings.ChunkTimeout.TotalSeconds:0} с — записане раніше лишається, повтор продовжить із цього шматка."),
                new Dictionary<string, object?> { ["code"] = subject.Code });
        }
    }

    /// <summary>Розпаковує результат шматка в рядки до запису (місцевий час проєкту, хеші колишніх форм).</summary>
    private static List<CalcSubjectRowWrite> Unpack(
        CalcSubjectStreamConfig config, string rangeColumn, TimeZoneInfo? driverZone, ExternalTable result, ref int dropped, ref int withoutId,
        ref int duplicates)
    {
        var subject = config.Subject;
        var stream = config.Stream;
        var readRows = new List<CalcSubjectRowWrite>();
        var unpacked = RowUnpacker.Unpack(stream, subject.KeyColumns, config.Slots, result);
        dropped += unpacked.DroppedSlots;
        duplicates += unpacked.DuplicateKeys;
        foreach (var row in unpacked.Rows)
        {
            var values = RowUnpacker.Lookup(row.Values);
            var eventId = RuleMatcher.Text(Required(values, stream.EventIdColumn, subject.Code))?.Trim();
            if (string.IsNullOrEmpty(eventId))
            {
                withoutId++;
                continue;
            }

            var sourceTime = AsUtc(Required(values, rangeColumn, subject.Code), driverZone);
            if (sourceTime is null)
            {
                withoutId++;
                continue;
            }

            var modified = stream.ModifiedColumn is { } mc ? AsUtc(values.GetValueOrDefault(mc), driverZone) : null;
            // review MED-2: без колонки дати — пояс проєкту, що бачить рядок (як у ProjectScope), а не проєкту з меншим Id.
            var zone = SyncRange.Zone(ProjectScope.ZoneOf(sourceTime.Value, values, config.Projects));

            // ✎ fx-shadow-stream-binding: PI SQL віддає час у UTC, а стара система й методології працюють у місцевому часі
            // проєкту (місяць події = місцевий StartTime, «registry as of row.EndTime»). Тож рядок PI зберігається з
            // місцевим часом: інакше доба 00:00 Атирау (19:00 UTC попереднього дня) і подія 1 січня 02:00 лягають у
            // попередній день/місяць (live b64: тіньовий потік PI, період 202512 — «registry date 2026-01-01 outside the document
            // period»). Інші транспорти (старе SQL-джерело) уже віддають місцевий час — як є (огляд #1123 HIGH).
            var utcSource = UtcTimestamps(subject.Transport);
            var local = utcSource ? LocalValues(row.Values, zone) : row.Values;
            var localLookup = RowUnpacker.Lookup(local);
            var rowDate = subject.DateColumn is { } dc ? AsDate(localLookup.GetValueOrDefault(dc)) : null;
            var day = rowDate ?? TimeZoneInfo.ConvertTimeFromUtc(sourceTime.Value, zone);

            // ✎ project-window (етап 4b, §7.2): під новими правилами потоків місяць рядка — місцевий час ПОЧАТКУ події (колонка
            // діапазону), а колонка дати — лише дата «станом на» (RowDate, LocalDate — як доти). Транспорт із мітками UTC —
            // початок у поясі проєкту; решта вже віддає місцевий час — як є, без другого зсуву.
            var localStart = utcSource
                ? TimeZoneInfo.ConvertTimeFromUtc(sourceTime.Value, zone)
                : DateTime.SpecifyKind(sourceTime.Value, DateTimeKind.Unspecified);
            var json = CalcSubjectValues.ToJson(local);
            // Огляд #1123 MED2: хеш колишньої (UTC) форми — щоб погоджений період не отримав «змінено після погодження» лише
            // через перехід на місцевий час.
            var utcFormHash = utcSource ? CalcSubjectValues.Hash(CalcSubjectValues.ToJson(row.Values)) : null;
            readRows.Add(new CalcSubjectRowWrite(
                Trim(row.RowKey, CalcSubjectSourceRow.MaxRowKeyLength),
                Trim(eventId, CalcSubjectSourceRow.MaxEventIdLength),
                sourceTime.Value,
                StreamOwner.RowPeriodKey(localStart, day, config.Projects),
                rowDate,
                modified,
                json,
                CalcSubjectValues.Hash(json))
            {
                LocalDate = day.Date,
                PreviousFormHash = utcFormHash,
                LegacyFormHashes = utcSource && driverZone is not null ? LegacyHashes(row.Values, driverZone, zone) : [],
            });
        }

        return readRows;
    }

    /// <summary>
    /// review MED-1: ставить прогін кожного брудного періоду і знімає з брудних лише поставлені — збій постановки лишає період
    /// брудним до наступного синку.
    /// </summary>
    /// <remarks>✎ calc-pi-2b (AC-L): довідковий потік (без методології й правил рядка) не рахується — брудні періоди лише знімаються.</remarks>
    /// <remarks>
    /// ✎ project-window (етап 4d, §7.5): місяць «без проєкту» під новими правилами (<see cref="StreamOwner.WithoutProject"/>:
    /// немає власника або власник — чернетка) не ставиться й ЛИШАЄТЬСЯ брудним — коли власник з'явиться (проєкт активовано
    /// чи прив'язано), наступний синк поставить його сам.
    /// </remarks>
    private async Task<IReadOnlyList<int>> EnqueueDirtyAsync(
        CalcSubjectInfo subject, IReadOnlyList<int> dirty, IReadOnlyList<CalcSubjectProjectLink> links, int? userId, CancellationToken ct)
    {
        var subjectId = subject.Id;
        if (await IsReferenceAsync(subject, ct).ConfigureAwait(false))
        {
            await store.ClearDirtyPeriodsAsync(subjectId, dirty, CancellationToken.None).ConfigureAwait(false);
            return [];
        }

        var enqueued = new List<int>();
        try
        {
            foreach (var period in dirty)
            {
                if (StreamOwner.WithoutProject(period, links))
                {
                    continue;
                }

                await CalcSubjectRuns.EnqueueAsync(jobs, subjectId, isStream: true, period, userId, ct).ConfigureAwait(false);
                enqueued.Add(period);
            }
        }
        finally
        {
            await store.ClearDirtyPeriodsAsync(subjectId, enqueued, CancellationToken.None).ConfigureAwait(false);
        }

        return enqueued;
    }

    /// <summary>✎ calc-pi-2b (AC-L): довідковий потік — методології немає ні в потоку, ні в правилах рядка.</summary>
    private async Task<bool> IsReferenceAsync(CalcSubjectInfo subject, CancellationToken ct)
        => subject.MethodologyId is null
           && (rules is null || (await rules.ReadMethodologyRulesAsync(subject.Id, ct).ConfigureAwait(false)).Count == 0);

    /// <summary>ID подій з результату запиту потоку — за колонкою ID потоку (без регістру); немає колонки — відмова.</summary>
    private static HashSet<string> EventIds(ExternalTable table, string column, string code)
    {
        var index = -1;
        for (var i = 0; i < table.Columns.Count; i++)
        {
            if (string.Equals(table.Columns[i], column, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            _ = Required(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase), column, code);
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in table.Rows)
        {
            if (RuleMatcher.Text(row[index])?.Trim() is { Length: > 0 } id)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static object? Required(Dictionary<string, object?> values, string column, string code)
        => values.TryGetValue(column, out var value)
            ? value
            : throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Потік {code}: у результаті запиту немає колонки {column}.",
                new Dictionary<string, object?> { ["messageKey"] = ColumnMissingKey, ["code"] = code, ["column"] = column });

    /// <summary>Значення часу як UTC; текст — інваріантно.</summary>
    /// <param name="value">Значення.</param>
    /// <param name="textZone">
    /// ✎ pi-sql-local-time (огляд #1126 LOW): пояс, у якому драйвер віддає час ТЕКСТОМ без поясу (<see cref="IExternalTableSource.DriverZone"/>);
    /// <c>null</c> — текст без поясу вважається UTC.
    /// </param>
    public static DateTime? AsUtc(object? value, TimeZoneInfo? textZone = null) => value switch
    {
        DateTime t => t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc),
        DateTimeOffset o => o.UtcDateTime,
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var p)
            => p.Kind == DateTimeKind.Utc || textZone is null || textZone.IsInvalidTime(p)
                ? DateTime.SpecifyKind(p, DateTimeKind.Utc)
                : TimeZoneInfo.ConvertTimeToUtc(p, textZone),
        _ => null,
    };

    /// <summary>
    /// ✎ pi-sql-local-time (огляд #1126 HIGH): хеші значень у формах, записаних до переведення часу драйвера, — сирий час
    /// клієнта з позначкою UTC (до #1123) і він же, «переведений» у пояс проєкту (#1123). Збіг — у джерелі нічого не змінилось.
    /// </summary>
    /// <param name="values">Значення рядка в UTC.</param>
    /// <param name="driverZone">Пояс драйвера (клієнта).</param>
    /// <param name="zone">Пояс проєкту.</param>
    public static IReadOnlyList<string> LegacyHashes(
        IReadOnlyList<KeyValuePair<string, object?>> values, TimeZoneInfo driverZone, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(driverZone);
        IReadOnlyList<KeyValuePair<string, object?>> raw = [.. values.Select(v => v.Value is DateTime t && t.Kind != DateTimeKind.Local
            ? new KeyValuePair<string, object?>(
                v.Key, DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc), driverZone), DateTimeKind.Unspecified))
            : v)];
        return [CalcSubjectValues.Hash(CalcSubjectValues.ToJson(raw)), CalcSubjectValues.Hash(CalcSubjectValues.ToJson(LocalValues(raw, zone)))];
    }

    /// <summary>✎ fx-shadow-stream-binding: транспорт віддає мітки часу в UTC (PI SQL: кожна колонка DateTime — мітка AF у UTC).</summary>
    /// <remarks>
    /// ✎ pi-sql-local-time: UTC гарантує адаптер — драйвер віддає місцевий час машини-клієнта, і межа ODBC переводить його
    /// (Kind=Utc). Тут — рівно одне переведення UTC → пояс проєкту (<see cref="LocalValues"/>), без другого зсуву.
    /// </remarks>
    /// <param name="transport">Транспорт суб'єкта.</param>
    public static bool UtcTimestamps(ExternalTransport transport) => transport == ExternalTransport.PiSqlClient;

    /// <summary>
    /// ✎ fx-shadow-stream-binding: значення рядка джерела з мітками часу UTC (<see cref="UtcTimestamps"/>) — у місцевому часі
    /// поясу проєкту. Рішення за ТИПОМ значення (DateTime), не за часом доби: у PI SQL немає типу «лише дата», тож 00:00Z — теж
    /// мітка часу (огляд #1123 MED1). Значення з Kind=Local і решта — як є.
    /// </summary>
    /// <param name="values">Значення рядка.</param>
    /// <param name="zone">Пояс проєкту.</param>
    public static IReadOnlyList<KeyValuePair<string, object?>> LocalValues(
        IReadOnlyList<KeyValuePair<string, object?>> values, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(zone);
        return [.. values.Select(v => v.Value is DateTime t && t.Kind != DateTimeKind.Local
            ? new KeyValuePair<string, object?>(
                v.Key, DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc), zone), DateTimeKind.Unspecified))
            : v)];
    }

    private static DateTime? AsDate(object? value) => value switch
    {
        DateTime t => t.Date,
        DateTimeOffset o => o.Date,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var p) => p.Date,
        _ => null,
    };

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>
    /// ✎ integ-pi-sync-own-query: рядки читання інтервалу проєкту без уже взятих попередніми інтервалами цього синку (хвости
    /// інтервалів перекриваються): той самий рядок (ключ і хеш) — один раз; інша версія — пізніша за часом зміни (без часу
    /// зміни — пізніше прочитана).
    /// </summary>
    private static List<CalcSubjectRowWrite> Overlap(
        List<CalcSubjectRowWrite> rows, Dictionary<string, (string Hash, DateTime? Modified)> seen)
    {
        var fresh = new List<CalcSubjectRowWrite>(rows.Count);
        foreach (var row in rows)
        {
            if (seen.TryGetValue(row.RowKey, out var earlier)
                && (string.Equals(earlier.Hash, row.ValuesHash, StringComparison.Ordinal)
                    || (row.ModifiedAt is { } now && earlier.Modified is { } before && now < before)))
            {
                continue;
            }

            seen[row.RowKey] = (row.ValuesHash, row.ModifiedAt);
            fresh.Add(row);
        }

        return fresh;
    }

    /// <summary>Попередження стану: неділимий запит уперся в стелю рядків — видалення пропущено.</summary>
    /// <param name="reason">Чому запит не читається помісячно.</param>
    public static string CapWarning(string reason)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"warning: the source query is read in whole project intervals ({reason}) and an interval returned more than {MaxDeltaRows} rows - deletions are skipped until the query can be read month by month");

    private static string? Message(ReconcilePlan reconcile, int withoutId, int unchanged, int duplicates, string? cappedReason)
    {
        var parts = new List<string>();
        if (reconcile.SkipReason is { } reason)
        {
            parts.Add(reason);
        }

        if (cappedReason is not null)
        {
            parts.Add(CapWarning(cappedReason));
        }

        if (duplicates > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{duplicates} rows with a repeated row key merged (the last one kept)"));
        }

        if (withoutId > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{withoutId} rows without event ID or time skipped"));
        }

        if (unchanged > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{unchanged} rows unchanged"));
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static NotFoundException NotStream(int subjectId)
        => new(
            ErrorCodes.MethodologyVersionNotFound,
            $"Потоку розрахунку {subjectId} не існує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = NotStreamKey,
                ["calcSubjectId"] = subjectId.ToString(CultureInfo.InvariantCulture),
            });

    private static BusinessRuleException NoAdapter(CalcSubjectInfo subject)
        => new(
            ErrorCodes.SourceUnavailable,
            $"Немає адаптера транспорту {subject.Transport} для джерела {subject.DataSourceCode}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0503.queryNotConfigured",
                ["dataSource"] = subject.DataSourceCode,
                ["settingKey"] = RunCalcSubjectHandler.QueryKeyPrefix + subject.Code,
            });
}

/// <summary>Підсумок синку.</summary>
/// <param name="RowsRead">Прочитано рядків (після розпакування).</param>
/// <param name="RowsUpserted">Записано нових і змінених.</param>
/// <param name="RowsDeleted">Видалено.</param>
/// <param name="SkippedDeletes">Видалень пропущено запобіжником.</param>
/// <param name="DroppedSlots">Відкинуто слотів без роздільника.</param>
/// <param name="ApprovedConflicts">Змін у погоджених періодах (лише проблеми).</param>
/// <param name="RowsWithoutId">Рядків без ID події чи часу (пропущено).</param>
/// <param name="EnqueuedPeriods">Поставлено прогін періодів.</param>
public sealed record CalcSubjectSyncResult(
    int RowsRead, int RowsUpserted, int RowsDeleted, int SkippedDeletes, int DroppedSlots, int ApprovedConflicts, int RowsWithoutId,
    IReadOnlyList<int> EnqueuedPeriods);

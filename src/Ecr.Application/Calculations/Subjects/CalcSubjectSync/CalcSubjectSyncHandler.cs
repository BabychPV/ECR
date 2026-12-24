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
    ICalcSubjectSourceLock? sourceLock = null,
    SyncProbeMemory? probes = null)
{
    private readonly CalcSubjectSyncOptions settings = options ?? CalcSubjectSyncOptions.Default;

    /// <summary>✎ integ-pi-read-architecture: памʼять проби змін (спільна на процес, у тестах — своя).</summary>
    private SyncProbeMemory Probes => probes ?? SyncProbeMemory.Shared;

    /// <summary>Черга джерела і покинуті читання (спільна на процес, у тестах — своя).</summary>
    private CalcSubjectSyncGate Gate => gate ?? CalcSubjectSyncGate.Shared;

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

    /// <summary>Ключ: сутність джерела потоку вимкнено з інтерфейсу (fx-source-entity-active-toggle).</summary>
    public const string SourceEntityInactiveKey = "err.ECR-CALC-0409.calcSubjectSourceEntityInactive";

    /// <summary>Відмова: сутність джерела потоку вимкнено (409, <see cref="SourceEntityInactiveKey"/>).</summary>
    /// <param name="code">Код розрахунку.</param>
    /// <param name="entity">Сутність джерела (в'юха потоку).</param>
    /// <returns>Виняток для <c>throw</c>.</returns>
    public static BusinessRuleException SourceEntityInactive(string code, string entity)
        => new(
            ErrorCodes.MethodologyConflict,
            $"Сутність джерела {entity} розрахунку {code} вимкнено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = SourceEntityInactiveKey,
                ["code"] = code,
                ["entity"] = entity,
            });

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
    public Task<CalcSubjectSyncResult> SyncAsync(int subjectId, int? userId, CancellationToken ct)
        => SyncAsync(subjectId, userId, null, ct);

    /// <summary>Синк потоку з ходом задачі (✎ all1217-pi-data-flow: «чекає джерело (попереду N)» до входу в чергу).</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="userId">Хто запустив; <c>null</c> — розклад.</param>
    /// <param name="progress">Хід задачі; <c>null</c> — без звіту.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectSyncResult> SyncAsync(int subjectId, int? userId, IJobProgress? progress, CancellationToken ct)
    {
        var config = await store.FindStreamAsync(subjectId, ct).ConfigureAwait(false) ?? throw NotStream(subjectId);
        var subject = config.Subject;
        if (!subject.IsActive)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyConflict,
                $"Calculation {subject.Code} is disabled.",
                new Dictionary<string, object?> { ["messageKey"] = RunCalcSubjectHandler.InactiveKey, ["code"] = subject.Code });
        }

        // fx-source-entity-active-toggle: сутність джерела потоку вимкнено з інтерфейсу — не читаємо джерело й не чіпаємо стан
        // потоку (як і вимкнений розрахунок вище); дані повертаються ввімкненням сутності.
        if (!config.SourceEntityActive)
        {
            throw SourceEntityInactive(subject.Code, config.ViewName);
        }

        // ✎ integ-pi-sync-chunked: один синк за раз на джерело — синки інших потоків того ж джерела чекають у черзі.
        // ✎ integ-pi-read-architecture: синк, запущений людиною, — перед синками розкладу, що ще чекають.
        // ✎ all1217-pi-data-flow (AC-W): черга зайнята — «чекає джерело {source} (попереду N)», а не «running 0 %»; увійшли — знову «Starting».
        var ahead = progress is null ? null : Gate.Ahead(subject.DataSourceId, userId is not null);
        if (ahead is not null)
        {
            await CalcSubjectSyncProgressReport.WaitingAsync(progress!, subject.DataSourceCode, ahead, ct).ConfigureAwait(false);
        }

        using var turn = await Gate.EnterAsync(subject.DataSourceId, userId is not null, ct).ConfigureAwait(false);
        if (ahead is not null)
        {
            await CalcSubjectSyncProgressReport.StartingAsync(progress!, ct).ConfigureAwait(false);
        }

        // ✎ integ-pi-sync-own-query (D-32, ≥2 інстанси): черга вище — лише в межах процесу. Між інстансами — лок бази на джерело;
        // зайнято іншим інстансом — задача відкладається (CalcSubjectSourceBusyException → виконавець повертає її в чергу), потік
        // не чекає. Береться ПІСЛЯ черги процесу й до блоку try: «зайнято» — не збій синку, стан потоку не чіпається.
        await using var held = sourceLock is null
            ? null
            : await sourceLock.TryEnterAsync(subject.DataSourceId, ct).ConfigureAwait(false)
              ?? throw new CalcSubjectSourceBusyException(subject.DataSourceId);
        try
        {
            return await SyncCoreAsync(config, userId, progress, ct).ConfigureAwait(false);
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

            // ✎ integ-pi-sync-b71 (AC-2): власний виняток із конвертом ключа каталогу — у стан конверт (текст мовою читача дає стан
            // потоку), а не український текст винятку.
            var text = ex is EcrException { Details: { } details } && details.TryGetValue(StateMessageDetail, out var encoded) && encoded is string envelope
                ? envelope
                : SafeErrorText.For(ex, correlationId, "the stream sync");
            var message = text.Length <= CalcSubjectSyncState.MaxMessageLength ? text : text[..CalcSubjectSyncState.MaxMessageLength];
            await store.RecordSyncFailureAsync(subjectId, message, clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream {Code}: progress line not written, the sync goes on without progress: {Error}.")]
    private static partial void LogProgressNotWritten(ILogger logger, string code, SafeLogException error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Stream {CalcSubjectId} sync failed (correlation {CorrelationId}): {Error}.")]
    private static partial void LogSyncFailed(ILogger logger, int calcSubjectId, string correlationId, SafeLogException error);

    private async Task<CalcSubjectSyncResult> SyncCoreAsync(CalcSubjectStreamConfig config, int? userId, IJobProgress? jobProgress, CancellationToken ct)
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
        var legacyZone = setup.LegacyZone ?? driverZone;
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
        // з тим самим знаком дельти. Виняток: період, повернений до відкритих після початку, потребує повного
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

        // ✎ PERF-3 (аудит calc-perf): окреме читання ЛИШЕ колонки ID (адаптер, що вміє, — IdQuery; той самий фільтр меж) — лише
        // типовому запиту з водяним знаком: повні рядки тоді читає дельта зі знаком. Власний запит потоку не проєктується
        // (колонку ID дає лише його результат: псевдоніми, UNION); без знаку ID беруться з того самого читання повних рядків.
        var idQuery = ownQuery is null && useModified
            ? idSource.IdQuery(config.ViewName, rangeColumn, stream.EventIdColumn)
            : null;

        // ✎ integ-pi-sync-live-load (live b67): AF виконує гілки UNION ALL одного запиту паралельними запитами до своєї бази — 4
        // одночасні важкі запити на PIFD на кожен місяць. Безпечний власний запит читається гілками ПО ОДНІЙ.
        var branches = splittable && ownQuery is not null ? SyncQueryBounds.UnionAllBranches(ownQuery, rangeColumn) : null;

        // ✎ integ-pi-read-architecture (DESIGN §2): власний запит, чиї гілки складаються з підтримуваних виразів, — кожна таблиця
        // читається ОДИН раз за місяць (потрібні колонки, лише межі діапазону), гілки рахуються локально; читання таблиці спільне
        // для синків інших потоків того ж джерела (ProbeShareTtl). Інакше — гілки джерелом по одній, як раніше.
        var local = splittable && ownQuery is not null && settings.ProbeShareTtl > TimeSpan.Zero ? LocalPlan(idSource, ownQuery, rangeColumn) : null;
        var clampUtc = clock.UtcNow + SyncChunks.FutureMargin;

        // ✎ integ-pi-read-architecture (DESIGN §3): проба змін — для ділимого власного запиту з колонкою зміни: закритий місяць,
        // чиї «ID + час зміни» в таблицях гілок не змінились від останнього повного читання цим потоком (і воно не старше
        // ProbeFullRefresh), не перечитується. Власний запит без @Modified інакше читав увесь діапазон на кожному синку.
        var probeTexts = splittable && ownQuery is not null && reopened.Count == 0 ? ProbeTexts(idSource, ownQuery, rangeColumn, stream) : null;
        var skippedMonths = 0;

        // 1. Неподільний запит (небезпечна форма меж, перевизначення сервера): ID-звірка — ПО ІНТЕРВАЛУ кожного проєкту (review
        // HIGH-1: запобіжники рахуються на рядках саме цього інтервалу), цілим інтервалом і до дельти, як було.
        // ✎ fx-calc-streams-live-ready (AC-2): тим самим запитом, що й читання (ті самі вʼюхи, фільтри й псевдоніми), без
        // водяного знаку, і за колонкою ID потоку з його результату: сира вʼюха сутності не знає псевдонімів (ID AS EFID) і
        // не бачить рядків інших вʼюх запиту (UNION ручних/добових), які інакше вважались би зниклими.
        // ⛔ Неповний перелік ID ніколи не стає видаленнями (SyncPlan.ReconcileIntervals).
        // ✎ integ-pi-sync-own-query: повне читання інтервалу НЕДІЛИМОГО запиту тримається для дельти того самого інтервалу —
        // у межах стелі рядків (FullReadBudget), решта перечитується.
        ReconcilePlan? reconcile = null;
        var fullReads = new Dictionary<SyncInterval, ExternalTable>();
        var keptRows = 0;
        var projectIntervals = ProjectIntervals(readable);
        var cappedInterval = false;
        if (!splittable)
        {
            var idReads = new List<IntervalIds>();
            foreach (var (interval, _) in projectIntervals)
            {
                var all = await ReadWholeAsync(
                    table, subject, queryKey, idQuery ?? fullQuery, interval, NoWatermark, new SavedProgress(false, null), ct).ConfigureAwait(false);
                idReads.Add(new IntervalIds(interval, EventIds(all, stream.EventIdColumn, subject.Code), all.Truncated));

                cappedInterval |= all.Truncated;

                // ✎ PERF-3: повне читання тримається лише тоді, коли дельта його використає (те саме читання: без проєкції ID
                // і без фільтра знаку) і лише в межах стелі рядків; решта — лише ID, таблиця звільняється одразу.
                if (idQuery is null && !deltaFiltered && keptRows + all.Rows.Count <= FullReadBudget)
                {
                    fullReads[interval] = all;
                    keptRows += all.Rows.Count;
                }
            }

            reconcile = SyncPlan.ReconcileIntervals(idReads, inRange, approved);
        }

        // 2. ✎ integ-pi-sync-live-load (live b67: звірка читала 24 місяці, включно з 12 майбутніми, по 170–300 с, і лише ПОТІМ
        // писала; повтор починав з січня): помісячний синк — ОДИН прохід по місяцях місцевого часу обʼєкта до «зараз + доба»
        // (SyncChunks). Кожен місяць читається раз — його ID для звірки беруться з того самого читання — і одразу записується
        // (SyncProgress): збій не відкидає прочитане, повтор продовжує з невдалого місяця. Видалення ID-звірки — з останнім
        // місяцем, за ID усіх місяців цього проходу (DESIGN fx-pi-sync-reconcile-24-months).
        // ✎ integ-pi-sync-own-query: неділимий запит — по інтервалу КОЖНОГО проєкту, а не по злитому діапазону (два-три роки одним
        // читанням били б у стелю рядків); рядок із перекриття хвостів сусідніх інтервалів береться один раз (Overlap). Повне
        // читання звірки того ж шматка використовується ще раз, без другого запиту до джерела.
        var chunks = splittable
            ? SyncChunks.Plan(intervals, readable, clampUtc)
                .Where(c => progress is null || c.ToUtc > progress.DoneUntilUtc)
                .ToList()
            : [.. projectIntervals.Select(p => p.Interval)];
        var deltaQuery = ownQuery ?? idSource.ViewQuery(config.ViewName, rangeColumn, useModified ? stream.ModifiedColumn : null);
        var monthIds = new List<(SyncInterval Month, HashSet<string> Ids, bool Truncated)>();
        var movedCandidates = new List<CalcSubjectRowHead>();
        List<CalcSubjectRowHead> movedOut = [];
        var byKey = heads.ToDictionary(h => h.RowKey, StringComparer.Ordinal);
        var keysAfter = inRange.Select(h => h.RowKey).ToHashSet(StringComparer.Ordinal);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenRows = new Dictionary<string, (string Hash, DateTime? Modified)>(StringComparer.Ordinal);
        var eventsRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gone = new HashSet<string>(StringComparer.Ordinal);
        int read = 0, upserted = 0, deleted = 0, dropped = 0, withoutId = 0, unchanged = 0, conflictCount = 0, reads = 0, duplicates = 0;
        CalcSubjectSyncCommit? commit = null;
        var saved = new SavedProgress(progress is not null, progress?.DoneUntilUtc);
        var sizes = new SplitMemory();

        for (var index = 0; index == 0 || index < chunks.Count; index++)
        {
            var last = index >= chunks.Count - 1;
            var chunk = chunks.Count == 0 ? null : chunks[index];
            var rows = new List<CalcSubjectRowWrite>();
            var newOnly = false;
            var skipMonth = false;
            string? monthPrint = null;
            var probedAt = clock.UtcNow;
            if (chunk is not null)
            {
                // ✎ integ-pi-sync-b71 (огляд L): загальна межа читання синку — перед кожним місяцем (і перед кожним читанням частин).
                if (sizes.OverBudget(settings.ReadBudget))
                {
                    throw BudgetExceeded(subject, chunk, saved);
                }

                // debts-evidence-3 (AC-0/AC-P): "month N of M (yyyy-MM), R rows read so far" at the start of every chunk, from what the
                // loop already knows (chunk number, its start, the rows counter): no source or store query per step, one job-progress
                // write. Percent is the share of finished chunks (<= 99); the job writes 100 with the summary.
                // A progress line that cannot be written never fails the sync: log once, stop reporting, go on (cancellation still stops).
                if (jobProgress is not null)
                {
                    try
                    {
                        await CalcSubjectSyncProgressReport.StepAsync(jobProgress, index + 1, chunks.Count, read, chunk.FromUtc, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (logger is not null)
                        {
                            LogProgressNotWritten(logger, subject.Code, SafeLogException.Of(ex, null));
                        }

                        jobProgress = null;
                    }
                }

                ExternalTable result;
                if (splittable && probeTexts is not null && chunk.ToUtc + settings.ProbeSettle <= probedAt)
                {
                    monthPrint = await ProbeAsync(table, subject, queryKey, probeTexts, chunk, ct).ConfigureAwait(false);
                    skipMonth = monthPrint is not null
                                && Probes.Unchanged(subject.Id, signature, chunk, monthPrint, probedAt, settings.ProbeFullRefresh);
                }

                if (skipMonth)
                {
                    // Місяць без змін: ID для звірки — наші рядки цього місяця (нічого не зникло — відбиток той самий), рядків немає.
                    monthIds.Add((chunk, heads.Where(h => chunk.Contains(h.SourceTime)).Select(h => h.EventId)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase), false));
                    result = new ExternalTable([], [], false);
                    skippedMonths++;
                }
                else if (splittable)
                {
                    await PauseAsync(reads++, ct).ConfigureAwait(false);
                    var part = await ReadChunkAsync(
                            table, subject, queryKey, idQuery ?? fullQuery, idQuery is null ? branches : null, chunk, NoWatermark, saved, sizes, ct,
                            idQuery is null ? local : null,
                            // ✎ огляд L MED-1: спільне читання — лише з відбитком проби, знятої в цьому синку до читання; синк людини
                            // читає джерело.
                            userId is null ? monthPrint : null)
                        .ConfigureAwait(false);
                    var chunkIds = EventIds(part, stream.EventIdColumn, subject.Code);

                    // ✎ огляд fb14c5c18 LOW: ID у тій самій формі, що в нас (обрізаний до довжини колонки), — інакше задовгий ID
                    // ніколи не «наш».
                    var ownIds = chunkIds.Select(id => Trim(id, CalcSubjectSourceRow.MaxEventIdLength)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    monthIds.Add((chunk, ownIds, part.Truncated));

                    // ✎ огляд #1139 HIGH: подія, якої в нас ще немає (її ID є в цьому місяці), читається без водяного знаку — хоч
                    // би яким старим був її час зміни. ✎ огляд fb14c5c18 MED: «наша» — подія з нашим рядком САМЕ в цьому місяці.
                    // ✎ integ-pi-sync-live-load: власний запит прочитано без знаку — дельта береться з цього ж читання тим самим
                    // фільтром («нова подія або змінена не раніше знаку»), без другого запиту до джерела.
                    var here = heads.Where(h => chunk.Contains(h.SourceTime)).ToList();
                    var hereEvents = here.Select(h => h.EventId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    // ✎ integ-pi-sync-own-query: власний запит, що за @Modified не фільтрує (deltaFiltered = false), повертає ті
                    // самі рядки з будь-яким знаком — дельту дає хеш рядка, усі прочитані рядки йдуть у звірку дельти.
                    newOnly = useModified && (idQuery is null ? deltaFiltered : ownIds.Any(id => !hereEvents.Contains(id)));

                    // ✎ огляд fb14c5c18 MED: наш рядок, чия подія вже НЕ в цьому місяці, — кандидат на переїзд: видаляється з
                    // останнім місяцем, лише якщо подію прочитано в іншому місяці (зникла звідусіль — справа звірки з її
                    // запобіжниками); обрізаний перелік ID місяця — нічого не видаляє.
                    if (!part.Truncated)
                    {
                        movedCandidates.AddRange(here.Where(h => !ownIds.Contains(h.EventId)));
                    }

                    if (idQuery is null)
                    {
                        result = part;
                    }
                    else
                    {
                        await PauseAsync(reads++, ct).ConfigureAwait(false);
                        result = await ReadChunkAsync(
                                table, subject, queryKey, newOnly ? fullQuery : deltaQuery, null, chunk, newOnly ? NoWatermark : deltaMark, saved, sizes, ct)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    result = !deltaFiltered && fullReads.Remove(chunk, out var cached)
                        ? cached
                        : await ReadWholeAsync(
                            table, subject, queryKey, deltaQuery, chunk, useModified ? deltaMark : NoWatermark, saved, ct).ConfigureAwait(false);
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

                var unpacked = skipMonth ? new List<CalcSubjectRowWrite>() : Unpack(config, rangeColumn, driverZone, legacyZone, result, ref dropped, ref withoutId, ref duplicates);

                // ✎ integ-pi-sync-own-query: інтервали проєктів перекриваються хвостами — рядок, уже прочитаний попереднім
                // інтервалом, береться один раз; різні версії — пізніша за часом зміни.
                rows.AddRange(splittable ? unpacked : Overlap(unpacked, seenRows));
            }

            if (last && splittable)
            {
                // ⛔ Продовжений синк не звіряє ID: переліку ID записаних раніше місяців немає, а неповний перелік не стає
                // видаленнями — видалення зниклих подій робить наступний повний синк.
                reconcile = progress is not null
                    ? new ReconcilePlan([], [], 0, string.Create(
                        CultureInfo.InvariantCulture,
                        $"resumed after {progress.DoneUntilUtc:yyyy-MM-dd HH:mm}Z: ID reconcile (deletes) deferred to the next full sync"))
                    // ✎ project-window (етап 4c): звірка — лише по читаних прив'язках (архівний проєкт не читається й не звіряється).
                    : ReconcileRead(readable, clampUtc, monthIds, inRange, approved);
                var sourceIds = monthIds.SelectMany(m => m.Ids).ToHashSet(StringComparer.OrdinalIgnoreCase);
                movedOut = [.. movedCandidates.Where(h => sourceIds.Contains(h.EventId))];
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
            var deletes = (last ? reconcile!.DeleteKeys.Concat(movedOut.Where(h => !approved.Contains(h.PeriodKey)).Select(h => h.RowKey)) : [])
                .Concat(stale.Where(h => !approved.Contains(h.PeriodKey)).Select(h => h.RowKey))
                .Where(k => !seenKeys.Contains(k) && !gone.Contains(k))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            gone.UnionWith(deletes);
            var conflicts = (last
                    ? reconcile!.Conflicts.Concat(movedOut.Where(h => approved.Contains(h.PeriodKey) && !seenKeys.Contains(h.RowKey))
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
                ? Message(reconcile!, withoutId, unchanged, duplicates, cappedInterval && !splittable ? mode.NotSplittableReason ?? "not analysed" : null, skippedMonths)
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"in progress: {index + 1}/{chunks.Count} chunks written up to {chunk!.ToUtc:yyyy-MM-dd HH:mm}Z");
            commit = await store.CommitSyncAsync(
                new CalcSubjectSyncWrite(
                    subject.Id, delta.Upserts, deletes, conflicts, stateSignature, runningMark, last && reconcile!.Reconciled, keysAfter.Count,
                    last ? reconcile!.SkippedDeletes : 0, dropped, message, clock.UtcNow, changed, last ? reopened : null)
                {
                    Freeze = freeze,
                },
                ct).ConfigureAwait(false);
            conflictCount += commit.Conflicts;
            if (monthPrint is not null && !skipMonth)
            {
                // ⛔ Лише після запису місяця: відбиток проби, знятий ПЕРЕД повним читанням, — зміна між пробою і читанням дасть
                // інший відбиток наступного разу, тобто ще одне повне читання, а не пропуск.
                Probes.Remember(subject.Id, signature, chunk!, monthPrint, probedAt);
            }

            if (!last)
            {
                // Що скаже повідомлення про тайм-аут наступного місяця: задовгий проміжний підпис не зберігає межу — повтор спочатку.
                saved = new SavedProgress(true, stateSignature.Length > 0 ? chunk!.ToUtc : null);
            }
        }

        // 3. Прогін брудних періодів (і цього синку, і не поставлених раніше) — задачею лейна recalc (ICalcSubjectStreamRunJob,
        // злиття «суб'єкт × період»): за Executor = Worker її виконує EcrWorker, за InProcess — Api, в обох — під стелею D-564c.
        // ✎ PERF-1: сам синк лишається в лейні default Api — читає PI адаптером, якого в процесах воркера немає.
        var enqueued = await EnqueueDirtyAsync(subject, commit!.DirtyPeriods, config.Projects, userId, ct).ConfigureAwait(false);

        return new CalcSubjectSyncResult(read, upserted, deleted, reconcile!.SkippedDeletes, dropped, conflictCount, withoutId, enqueued);
    }

    /// <summary>
    /// ✎ integ-pi-read-architecture: тексти проби змін власного запиту (по одному на різну таблицю гілок); <c>null</c> — проба
    /// вимкнена, у потоку немає колонки зміни, запит не дає таблиць проби або адаптер проби не вміє.
    /// </summary>
    private IReadOnlyList<string>? ProbeTexts(IExternalEventIdSource idSource, string ownQuery, string rangeColumn, CalcSubjectStreamSettings stream)
    {
        if (settings.ProbeFullRefresh <= TimeSpan.Zero || stream.ModifiedColumn is null)
        {
            return null;
        }

        var sources = SyncQueryBounds.ChangeProbeSources(ownQuery, rangeColumn, stream.EventIdColumn, stream.ModifiedColumn);
        if (sources is null || sources.Count == 0)
        {
            return null;
        }

        var texts = new List<string>(sources.Count);
        foreach (var source in sources)
        {
            if (idSource.ProbeQuery(source.From, rangeColumn, source.IdColumn, source.ModifiedColumn) is not { } text)
            {
                return null;
            }

            texts.Add(text);
        }

        return [.. texts.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// ✎ integ-pi-read-architecture: відбиток проби змін місяця — по кожній таблиці (спільний із синками інших потоків того ж
    /// джерела до <see cref="CalcSubjectSyncOptions.ProbeShareTtl"/>); <c>null</c> — проба не вдалась чи обрізана (місяць читається
    /// повністю).
    /// </summary>
    private async Task<string?> ProbeAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, IReadOnlyList<string> texts, SyncInterval chunk, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var prints = new List<string>(texts.Count);
        foreach (var text in texts)
        {
            if (!Probes.TryShared(subject.DataSourceId, text, chunk, now, settings.ProbeShareTtl, out var print))
            {
                ExternalTable probe;
                try
                {
                    probe = await ReadChunkOnceAsync(table, subject, queryKey, text, chunk, NoWatermark, ct).ConfigureAwait(false);
                }
                catch (SourceReadTimeoutException error) when (!ct.IsCancellationRequested && !IsAbandoned(error))
                {
                    return null;
                }

                if (probe.Truncated)
                {
                    return null;
                }

                print = SyncProbeMemory.Fingerprint(probe);
                Probes.Share(subject.DataSourceId, text, chunk, print, now);
            }

            prints.Add(print);
        }

        return string.Join(';', prints);
    }

    /// <summary>✎ integ-pi-read-architecture: план локального виконання гілок і тексти читань таблиць; <c>null</c> — недоступно.</summary>
    private static LocalReads? LocalPlan(IExternalEventIdSource idSource, string ownQuery, string rangeColumn)
    {
        // Вʼюха з однією гілкою вигідніше читати з умовами гілки: AF відсікає події за умовою (live 18.12, потік 17, тиждень:
        // 4 гілки з умовами — 83 с, ті самі 4 вʼюхи лише за межами — 169 с). Локально — лише коли кожна вʼюха спільна для ≥ 2 гілок
        // (потоки 19/20: 4 і 12 гілок над FlareDailyReport_V — 30,2 → 8,6 с і 27,2 → 3,2 с, рядки ті самі).
        if (SyncQueryBounds.CompileLocal(ownQuery, rangeColumn) is not { } plan || plan.Tables.Any(t => plan.BranchesOver(t) < 2))
        {
            return null;
        }

        var texts = new Dictionary<string, (string Text, IReadOnlyList<string> Columns)>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in plan.Tables)
        {
            var columns = plan.ColumnsOf(t);
            if (idSource.TableQuery(t, rangeColumn, columns) is not { } text)
            {
                return null;
            }

            texts[t] = (text, columns);
        }

        return new LocalReads(plan, texts, rangeColumn);
    }

    /// <summary>План локального виконання і читання його таблиць.</summary>
    private sealed record LocalReads(LocalUnionPlan Plan, IReadOnlyDictionary<string, (string Text, IReadOnlyList<string> Columns)> Tables, string RangeColumn);

    /// <summary>
    /// ✎ integ-pi-read-architecture: місяць власного запиту — по одному читанню кожної таблиці (чи спільне читання іншого синку
    /// джерела), гілки — локально. <c>null</c> — локальне виконання не вдалося (колонки немає, тип поза підтримкою): гілки читаються
    /// джерелом. Тайм-аути й поділ шматка — ті самі, що в читання гілки.
    /// </summary>
    private async Task<ExternalTable?> ReadLocalAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, LocalReads local, SyncInterval chunk, DateTime? modified,
        SplitMemory sizes, string? sharePrint, CancellationToken ct)
    {
        var read = new Dictionary<string, ExternalTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, (text, columns)) in local.Tables)
        {
            var key = name + "|" + local.RangeColumn;
            if (!Probes.TryRead(subject.DataSourceId, key, chunk, columns, clock.UtcNow, settings.ProbeShareTtl, sharePrint, out var rows))
            {
                if (read.Count > 0)
                {
                    await PauseAsync(1, ct).ConfigureAwait(false);
                }

                rows = await ReadSplitAsync(table, subject, queryKey, text, chunk, modified, new TimeoutBudget(MaxChunkTimeouts), sizes, ct)
                    .ConfigureAwait(false);
                Probes.KeepRead(subject.DataSourceId, key, chunk, rows, clock.UtcNow, sharePrint);
            }

            read[name] = rows;
        }

        return local.Plan.Evaluate(read, MaxDeltaRows);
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

    /// <summary>
    /// ✎ integ-pi-sync-live-load: звірка помісячного проходу — по інтервалу кожного проєкту, обрізаному до «зараз + доба» (рядки
    /// після межі не читались і не видаляються), на ID місяців, що його перетинають; обрізаний місяць — інтервал «обрізаний».
    /// </summary>
    private static ReconcilePlan ReconcileRead(
        IReadOnlyList<CalcSubjectProjectLink> projects, DateTime clampUtc,
        List<(SyncInterval Month, HashSet<string> Ids, bool Truncated)> monthIds, List<CalcSubjectRowHead> inRange, IReadOnlySet<int> approved)
    {
        var reads = new List<IntervalIds>();
        foreach (var (interval, _) in ProjectIntervals(projects))
        {
            var clipped = new SyncInterval(interval.FromUtc, interval.ToUtc < clampUtc ? interval.ToUtc : clampUtc);
            if (clipped.FromUtc >= clipped.ToUtc)
            {
                continue;
            }

            var parts = monthIds.Where(m => m.Month.FromUtc < clipped.ToUtc && clipped.FromUtc < m.Month.ToUtc).ToList();
            reads.Add(new IntervalIds(
                clipped, parts.SelectMany(m => m.Ids).ToHashSet(StringComparer.OrdinalIgnoreCase), parts.Any(m => m.Truncated)));
        }

        return SyncPlan.ReconcileIntervals(reads, inRange, approved);
    }

    /// <summary>Підпис стану незавершеного синку; задовгий для колонки — чистий підпис без знаку (повтор почне спочатку).</summary>
    private static string InProgress(string signature, DateTime doneUntil, DateTime? deltaMark)
    {
        var text = new SyncProgress(doneUntil, deltaMark).ToSignature(signature);
        return text.Length <= CalcSubjectSyncState.MaxRangeSignatureLength ? text : string.Empty;
    }

    /// <summary>Що вже збережено синком: чи записано бодай щось і з якої межі продовжить повтор (<c>null</c> — спочатку).</summary>
    private readonly record struct SavedProgress(bool Written, DateTime? ResumeFromUtc);

    /// <summary>
    /// Найбільше тайм-аутів на місяць ОДНІЄЇ гілки запиту — далі синк невдалий. ✎ integ-pi-sync-b71: було 3 на місяць для всіх
    /// гілок разом (місяць, половина, чверть); 6 = шлях від місяця до шматка не довшого за добу (31 → 15,5 → 7,75 → 3,9 → 1,9 →
    /// 0,97 доби), решту шматків того самого розміру <see cref="SplitMemory"/> ділить заздалегідь, без нового тайм-ауту.
    /// </summary>
    private const int MaxChunkTimeouts = 6;

    /// <summary>
    /// ✎ integ-pi-sync-b71 (live b71: важкий травень потоку подій не встиг і чвертю; доба вʼюхи — 15–37 с): шматок не довший за добу
    /// далі не ділиться — його тайм-аут означає невдачу синку.
    /// </summary>
    private static readonly TimeSpan MinSplitLength = TimeSpan.FromDays(1);

    /// <summary>
    /// ✎ integ-pi-sync-b71: розмір шматка, що вже не встиг, — для кожної гілки запиту окремо, на один синк. Шматок тієї ж гілки
    /// не коротший за нього (решта місяця, наступні місяці) ділиться навпіл ОДРАЗУ, без читання: кожен тайм-аут на live — це
    /// <see cref="CalcSubjectSyncOptions.ChunkTimeout"/> покинутого запиту AF плюс охолодження.
    /// </summary>
    private sealed class SplitMemory
    {
        private readonly Dictionary<string, TimeSpan> tooLong = new(StringComparer.Ordinal);

        private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();

        /// <summary>✎ integ-pi-sync-b71 (огляд L): чи вичерпано загальну межу читання синку (від початку читань цього синку).</summary>
        public bool OverBudget(TimeSpan budget) => System.Diagnostics.Stopwatch.GetElapsedTime(started) >= budget;

        /// <summary>Чи ділити шматок <paramref name="length"/> гілки <paramref name="query"/> без читання.</summary>
        public bool ShouldSplit(string query, TimeSpan length) => tooLong.TryGetValue(query, out var limit) && length >= limit;

        /// <summary>Шматок <paramref name="length"/> гілки <paramref name="query"/> не встиг.</summary>
        public void TimedOut(string query, TimeSpan length)
            => tooLong[query] = tooLong.TryGetValue(query, out var limit) && limit < length ? limit : length;
    }

    /// <summary>
    /// ✎ integ-pi-sync-chunked: читання одного місяця з власним тайм-аутом (<see cref="CalcSubjectSyncOptions.ChunkTimeout"/>) на
    /// кожне читання. ✎ integ-pi-sync-live-load: гілки UNION ALL (<paramref name="branches"/>) — по одній, з паузою; місяць (чи
    /// половина), що не встиг, — не повтор того самого, а дві половини (✎ integ-pi-sync-b71: до доби, <see cref="MaxChunkTimeouts"/> тайм-аутів на гілку
    /// на місяць); кожне наступне читання — лише після скасування й охолодження попереднього.
    /// </summary>
    /// <remarks>
    /// Поділ інтервалу точний лише для безпечної форми меж (<see cref="SyncQueryBounds"/>) — сюди потрапляє лише вона. Останній
    /// тайм-аут — <see cref="SourceReadTimeoutException"/>, і фонова задача синку цілим потоком не повторюється.
    /// </remarks>
    /// <exception cref="SourceReadTimeoutException">Місяць не прочитано навіть частинами (<see cref="ErrorCodes.SourceUnavailable"/>).</exception>
    private async Task<ExternalTable> ReadChunkAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, string query, IReadOnlyList<string>? branches,
        SyncInterval chunk, DateTime? modified, SavedProgress saved, SplitMemory sizes, CancellationToken ct, LocalReads? local = null,
        string? sharePrint = null)
    {
        IReadOnlyList<string> texts = branches ?? [query];
        try
        {
            if (local is not null && await ReadLocalAsync(table, subject, queryKey, local, chunk, modified, sizes, sharePrint, ct).ConfigureAwait(false) is { } evaluated)
            {
                return evaluated;
            }

            ExternalTable? total = null;
            foreach (var text in texts)
            {
                if (total is not null)
                {
                    await PauseAsync(1, ct).ConfigureAwait(false);
                }

                // ✎ integ-pi-sync-b71: межа тайм-аутів — на гілку, не на місяць усіх гілок.
                var budget = new TimeoutBudget(MaxChunkTimeouts);
                var part = await ReadSplitAsync(table, subject, queryKey, text, chunk, modified, budget, sizes, ct).ConfigureAwait(false);
                total = total is null ? part : Append(total, part);
            }

            return total!;
        }
        catch (SourceReadTimeoutException error) when (!ct.IsCancellationRequested && IsBudget(error))
        {
            throw BudgetExceeded(subject, chunk, saved);
        }
        catch (SourceReadTimeoutException error) when (!ct.IsCancellationRequested)
        {
            // Власний виняток продукту (SafeErrorText показує його текст): лише код потоку, межі місяця і чесний стан записаного.
            var kept = saved.Written ? "записане раніше лишається" : "нічого не записано";
            var next = saved.ResumeFromUtc is { } from
                ? string.Create(CultureInfo.InvariantCulture, $"повтор продовжить із {from:yyyy-MM-dd HH:mm}Z")
                : "повтор почне з першого місяця";
            throw new SourceReadTimeoutException(
                ErrorCodes.SourceUnavailable,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Потік {subject.Code}: місяць {chunk.FromUtc:yyyy-MM-dd HH:mm}Z..{chunk.ToUtc:yyyy-MM-dd HH:mm}Z не прочитано за {settings.ChunkTimeout.TotalSeconds:0} с{(IsAbandoned(error) ? $", а скасоване читання джерела не завершилось за {settings.AbandonLimit.TotalSeconds:0} с — нового запиту не відкрито" : " навіть частинами")} — {kept}; {next}."),
                new Dictionary<string, object?>
                {
                    ["code"] = subject.Code,
                    [AbandonedKey] = IsAbandoned(error),
                    [StateMessageDetail] = Envelope(
                        IsAbandoned(error) ? AbandonedKeys : TimeoutKeys, subject.Code, chunk, saved),
                });
        }
    }

    /// <summary>
    /// A whole interval in one read (a query that cannot be split by months), with the time limit of a chunk: a part of it must not
    /// become the whole, its IDs decide what is deleted.
    /// </summary>
    /// <exception cref="SourceReadTimeoutException">The interval was not read in time; it is not read in parts.</exception>
    private async Task<ExternalTable> ReadWholeAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, string query, SyncInterval interval, DateTime? modified,
        SavedProgress saved, CancellationToken ct)
    {
        try
        {
            return await ReadChunkOnceAsync(table, subject, queryKey, query, interval, modified, ct).ConfigureAwait(false);
        }
        catch (SourceReadTimeoutException error) when (!ct.IsCancellationRequested)
        {
            throw new SourceReadTimeoutException(
                ErrorCodes.SourceUnavailable,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Stream {subject.Code}: the interval {interval.FromUtc:yyyy-MM-dd HH:mm}Z..{interval.ToUtc:yyyy-MM-dd HH:mm}Z was not read within {settings.ChunkTimeout.TotalSeconds:0} s; nothing of it is written, the next synchronisation reads it again."),
                new Dictionary<string, object?>
                {
                    ["code"] = subject.Code,
                    [AbandonedKey] = IsAbandoned(error),
                    [StateMessageDetail] = Envelope(IsAbandoned(error) ? AbandonedKeys : WholeTimeoutKeys, subject.Code, interval, saved),
                });
        }
    }

    /// <summary>Catalogue key of an interval that was not read in time and cannot be read in parts.</summary>
    private static readonly (string Resume, string Restart) WholeTimeoutKeys = ("extcalc.syncTimeout.whole", "extcalc.syncTimeout.whole");

    /// <summary>Ключі каталогу тайм-ауту місяця: (повтор продовжить із {resume}, повтор почне з першого місяця).</summary>
    private static readonly (string Resume, string Restart) TimeoutKeys = ("extcalc.syncTimeout.resume", "extcalc.syncTimeout.restart");

    /// <summary>Ключі каталогу покинутого читання, що не завершилось.</summary>
    private static readonly (string Resume, string Restart) AbandonedKeys = ("extcalc.syncAbandoned.resume", "extcalc.syncAbandoned.restart");

    /// <summary>Ключі каталогу загальної межі читання синку.</summary>
    private static readonly (string Resume, string Restart) BudgetKeys = ("extcalc.syncBudget.resume", "extcalc.syncBudget.restart");

    private const string BudgetKey = "readBudget";

    private static bool IsBudget(SourceReadTimeoutException error)
        => error.Details is { } d && d.TryGetValue(BudgetKey, out var v) && v is true;

    /// <summary>
    /// ✎ integ-pi-sync-b71 (огляд L): загальна межа читання синку вичерпана — зупинка з записаним (лок джерела звільняється, повтор
    /// продовжить із межі); у стан — ключ каталогу.
    /// </summary>
    private SourceReadTimeoutException BudgetExceeded(CalcSubjectInfo subject, SyncInterval chunk, SavedProgress saved)
        => new(
            ErrorCodes.SourceUnavailable,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Stream {subject.Code}: reading stopped after {settings.ReadBudget.TotalMinutes:0} min at {chunk.FromUtc:yyyy-MM-dd HH:mm}Z..{chunk.ToUtc:yyyy-MM-dd HH:mm}Z."),
            new Dictionary<string, object?>
            {
                ["code"] = subject.Code,
                [BudgetKey] = true,
                [StateMessageDetail] = Envelope(BudgetKeys, subject.Code, chunk, saved),
            });

    /// <summary>✎ integ-pi-sync-b71 (AC-2): конверт стану синку — ключ за тим, чи є записане, з параметрами місяця й меж.</summary>
    private string Envelope((string Resume, string Restart) keys, string code, SyncInterval chunk, SavedProgress saved)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["code"] = code,
            ["from"] = chunk.FromUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            ["to"] = chunk.ToUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            ["seconds"] = settings.ChunkTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture),
            ["abandon"] = settings.AbandonLimit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture),
            ["minutes"] = settings.ReadBudget.TotalMinutes.ToString("0", CultureInfo.InvariantCulture),
        };
        if (saved.ResumeFromUtc is { } resume)
        {
            parameters["resume"] = resume.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        return JobProgressMessageCodec.Encode(
            new JobProgressMessageEnvelope(saved.ResumeFromUtc is null ? keys.Restart : keys.Resume, parameters));
    }

    /// <summary>
    /// Читання частини місяця; тайм-аут — дві половини (див. <see cref="ReadChunkAsync"/>), до шматка не довшого за добу
    /// (<see cref="MinSplitLength"/>). Шматок, не коротший за той, що вже не встиг у цій гілці, ділиться без читання.
    /// </summary>
    private async Task<ExternalTable> ReadSplitAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, string query, SyncInterval part, DateTime? modified,
        TimeoutBudget budget, SplitMemory sizes, CancellationToken ct)
    {
        if (sizes.OverBudget(settings.ReadBudget))
        {
            // Повідомлення будує ReadChunkAsync (місяць і записане знає він).
            throw new SourceReadTimeoutException(
                ErrorCodes.SourceUnavailable, $"Stream {subject.Code}: read budget exceeded.", new Dictionary<string, object?> { [BudgetKey] = true });
        }

        var middle = Middle(part);
        if (middle is not null && sizes.ShouldSplit(query, part.ToUtc - part.FromUtc))
        {
            return await ReadHalvesAsync(table, subject, queryKey, query, part, middle.Value, modified, budget, sizes, ct).ConfigureAwait(false);
        }

        try
        {
            return await ReadChunkOnceAsync(table, subject, queryKey, query, part, modified, ct).ConfigureAwait(false);
        }
        catch (SourceReadTimeoutException error) when (!ct.IsCancellationRequested && !IsAbandoned(error))
        {
            if (--budget.Left <= 0 || middle is null)
            {
                throw;
            }

            sizes.TimedOut(query, part.ToUtc - part.FromUtc);
            if (logger is not null)
            {
                LogChunkSplit(logger, subject.Code, part.FromUtc, part.ToUtc, middle.Value);
            }

            return await ReadHalvesAsync(table, subject, queryKey, query, part, middle.Value, modified, budget, sizes, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Дві половини шматка підряд, з паузою між ними.</summary>
    private async Task<ExternalTable> ReadHalvesAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, string query, SyncInterval part, DateTime middle,
        DateTime? modified, TimeoutBudget budget, SplitMemory sizes, CancellationToken ct)
    {
        var first = await ReadSplitAsync(
            table, subject, queryKey, query, new SyncInterval(part.FromUtc, middle), modified, budget, sizes, ct).ConfigureAwait(false);
        await PauseAsync(1, ct).ConfigureAwait(false);
        var second = await ReadSplitAsync(
            table, subject, queryKey, query, new SyncInterval(middle, part.ToUtc), modified, budget, sizes, ct).ConfigureAwait(false);
        return Append(first, second);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream {Code}: chunk {FromUtc:o}..{ToUtc:o} not read in time - reading in two parts split at {MiddleUtc:o}.")]
    private static partial void LogChunkSplit(ILogger logger, string code, DateTime fromUtc, DateTime toUtc, DateTime middleUtc);

    /// <summary>Середина інтервалу на цілій хвилині; не довший за добу (<see cref="MinSplitLength"/>) — не ділиться.</summary>
    private static DateTime? Middle(SyncInterval part)
    {
        if (part.ToUtc - part.FromUtc <= MinSplitLength)
        {
            return null;
        }

        return part.FromUtc.AddMinutes(Math.Floor((part.ToUtc - part.FromUtc).TotalMinutes / 2));
    }

    /// <summary>
    /// Результати двох читань одного запиту чи двох гілок UNION ALL — разом: імена колонок першого (позиційна семантика UNION),
    /// стеля рядків — на суму.
    /// </summary>
    private static ExternalTable Append(ExternalTable first, ExternalTable second)
    {
        if (second.Columns.Count != first.Columns.Count)
        {
            throw new InvalidOperationException("UNION ALL branches of the stream query return different column counts.");
        }

        var rows = new List<IReadOnlyList<object?>>(first.Rows.Count + second.Rows.Count);
        rows.AddRange(first.Rows);
        rows.AddRange(second.Rows);
        var truncated = first.Truncated || second.Truncated || rows.Count > MaxDeltaRows;
        return new ExternalTable(first.Columns, rows.Count > MaxDeltaRows ? rows[..MaxDeltaRows] : rows, truncated);
    }

    /// <summary>Скільки ще тайм-аутів дозволено читанню одного місяця однієї гілки.</summary>
    private sealed class TimeoutBudget(int left)
    {
        public int Left { get; set; } = left;
    }

    /// <summary>Одна спроба читання під тайм-аутом шматка.</summary>
    /// <remarks>
    /// ✎ integ-pi-sync-live-load: після тайм-ауту токен скасовується (адаптер скасовує команду ODBC і під час читання рядків), синк
    /// чекає ФАКТИЧНОГО завершення покинутого читання (до <see cref="CalcSubjectSyncOptions.AbandonLimit"/>, далі — відмова без нового запиту) і витримує охолодження
    /// (<see cref="CalcSubjectSyncOptions.TimeoutCooldown"/>) — лише потім наступне читання цього джерела. Тайм-аут команди
    /// самого адаптера (нижчий за тайм-аут шматка) — той самий тайм-аут шматка (огляд #1149 LOW).
    /// </remarks>
    private async Task<ExternalTable> ReadChunkOnceAsync(
        IExternalTableSource table, CalcSubjectInfo subject, string queryKey, string query, SyncInterval chunk, DateTime? modified,
        CancellationToken ct)
    {
        await EnsureSourceIdleAsync(subject, ct).ConfigureAwait(false);
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(settings.ChunkTimeout);
        var token = timeout.Token;

        // ✎ fx-pi-sync-heavy-month-flake: Task.Run БЕЗ токена — інакше тайм-аут, що настав раніше, ніж потік пулу взяв читання
        // (навантаження), дає скасовану задачу без жодного виклику адаптера, і «покинуте читання» / поділ залежать від годинника.
        // Адаптер отримує скасований токен і завершується сам; живе читання (не чує скасування) — так само покинуте.
        var read = Task.Run(
            () => table.ReadTableAsync(
                subject.DataSourceId, queryKey, query, QueryParameters(chunk.FromUtc, chunk.ToUtc, modified), MaxDeltaRows, token),
            CancellationToken.None);
        try
        {
            // The token that cancels the read also gives it up, and it is asked again when the read has ended: a cancelled read may hold
            // a part of the rows only. ⛔ The outer wait is for a driver that never returns from its cancel call: that call runs inside
            // the cancellation of the token, before the inner wait is released. A cancelled sync is released at once.
            var result = await read.WaitAsync(token).WaitAsync(settings.ChunkTimeout + settings.CancelGrace, ct).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (SourceReadTimeoutException) when (!ct.IsCancellationRequested)
        {
            await CoolDownAsync(System.Diagnostics.Stopwatch.GetTimestamp(), ct).ConfigureAwait(false);
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested && (timeout.IsCancellationRequested || !read.IsCompleted))
        {
            // Власна помилка адаптера — як є; сюди — лише тайм-аут шматка.
            var timedOut = System.Diagnostics.Stopwatch.GetTimestamp();
            _ = timeout.CancelAsync(); // not awaited: the driver may never return from its cancel call

            // ✎ огляд #1171 M1: наступне читання джерела — лише після ФАКТИЧНОГО завершення скасованого (адаптер закрив команду й
            // з'єднання), а не за часом: інакше новий запит на новому з'єднанні накладається на ще живий. Не завершилось за
            // AbandonLimit — синк зупиняється без нового запиту, а черга джерела памʼятає покинуте читання (EnsureSourceIdleAsync),
            // доки воно не завершиться. Помилку покинутого читання спостережено — не «необроблений виняток задачі».
            _ = read.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            if (!await Gate.AbandonAsync(subject.DataSourceId, read, settings.AbandonLimit, ct).ConfigureAwait(false))
            {
                throw Abandoned(subject);
            }

            await CoolDownAsync(timedOut, ct).ConfigureAwait(false);

            throw new SourceReadTimeoutException(
                ErrorCodes.SourceUnavailable,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Потік {subject.Code}: шматок {chunk.FromUtc:yyyy-MM-dd HH:mm}Z..{chunk.ToUtc:yyyy-MM-dd HH:mm}Z не прочитано за {settings.ChunkTimeout.TotalSeconds:0} с."),
                new Dictionary<string, object?> { ["code"] = subject.Code });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !read.IsCompleted)
        {
            // ✎ debts-1216-pi: синк скасовано ззовні (скасування задачі, зупинка хоста) — `read.WaitAsync` кидає одразу, а читання
            // (драйвер PI SQL не чує SQLCancel) живе далі. Черга й лок джерела звільняються разом із цим методом, тож джерело
            // памʼятає читання: наступний синк того ж джерела не відкриє новий запит поверх живого (EnsureSourceIdleAsync).
            _ = read.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            Gate.Remember(subject.DataSourceId, read);
            throw;
        }
        finally
        {
            // After a cancellation of the sync itself the disposal would wait for the cancel call of the driver, which may never return.
            if (!ct.IsCancellationRequested)
            {
                timeout.Dispose();
            }
        }
    }

    /// <summary>Ключ деталей: тайм-аут, після якого скасоване читання не завершилось (не ділиться, не повторюється).</summary>
    private const string AbandonedKey = "abandonedRead";

    /// <summary>✎ integ-pi-sync-b71 (AC-2): ключ деталей винятку — конверт ключа каталогу для стану синку.</summary>
    public const string StateMessageDetail = "stateMessage";

    private static bool IsAbandoned(SourceReadTimeoutException error)
        => error.Details is { } d && d.TryGetValue(AbandonedKey, out var v) && v is true;

    private SourceReadTimeoutException Abandoned(CalcSubjectInfo subject)
        => new(
            ErrorCodes.SourceUnavailable,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Потік {subject.Code}: скасоване читання джерела {subject.DataSourceCode} не завершилось за {settings.AbandonLimit.TotalSeconds:0} с — нового запиту не відкрито."),
            new Dictionary<string, object?> { ["code"] = subject.Code, [AbandonedKey] = true });

    /// <summary>
    /// ✎ огляд #1171 M1: перед кожним читанням джерела — жодного покинутого (скасованого, але ще не завершеного) читання цього
    /// джерела в процесі; чекає його до <see cref="CalcSubjectSyncOptions.AbandonLimit"/>, далі — відмова без нового запиту.
    /// </summary>
    private async Task EnsureSourceIdleAsync(CalcSubjectInfo subject, CancellationToken ct)
    {
        if (!await Gate.WaitIdleAsync(subject.DataSourceId, settings.AbandonLimit, ct).ConfigureAwait(false))
        {
            throw Abandoned(subject);
        }
    }

    /// <summary>Охолодження після тайм-ауту: до <see cref="CalcSubjectSyncOptions.TimeoutCooldown"/> від моменту тайм-ауту.</summary>
    private Task CoolDownAsync(long timedOutAt, CancellationToken ct)
    {
        var rest = settings.TimeoutCooldown - System.Diagnostics.Stopwatch.GetElapsedTime(timedOutAt);
        return rest > TimeSpan.Zero ? Task.Delay(rest, ct) : Task.CompletedTask;
    }

    /// <summary>Розпаковує результат шматка в рядки до запису (місцевий час проєкту, хеші колишніх форм).</summary>
    private static List<CalcSubjectRowWrite> Unpack(
        CalcSubjectStreamConfig config, string rangeColumn, TimeZoneInfo? driverZone, TimeZoneInfo? legacyZone, ExternalTable result,
        ref int dropped, ref int withoutId,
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
                // fx-pisql-timezone-utc: old forms are in the client zone (legacyZone) even when the driver session is UTC.
                LegacyFormHashes = utcSource && legacyZone is not null ? LegacyHashes(row.Values, legacyZone, zone) : [],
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
    /// <remarks>
    /// ✎ sync-months-outside-project: the same for a month outside the dates of every linked project
    /// (<see cref="StreamOwner.OutsideProjects"/>), under any stream rules.
    /// </remarks>
    /// <remarks>
    /// integ-recalc-self-heal: the same for a month frozen by its project (<see cref="StreamFreeze.ByProject"/>: the window is closed or
    /// the project is archived). Its run would be refused; the first sync with the window open again queues it once.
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

        var frozen = StreamFreeze.Of(links, clock.UtcNow);
        var enqueued = new List<int>();
        try
        {
            foreach (var period in dirty)
            {
                // ✎ sync-months-outside-project (AC-1): a month outside the dates of every linked project (the read
                // margin of a neighbouring year) is not queued under any rules and stays dirty, like a month without a project.
                if (StreamOwner.OutsideProjects(period, links) || StreamOwner.WithoutProject(period, links) || frozen.ByProject(period))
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

    /// <summary>
    /// ✎ calc-pi-2b (AC-L): довідковий потік — методології немає ні в потоку, ні в правилах рядка. ✎ debts-1216 (огляд #1284
    /// MED): той самий предикат, що й прогін (<see cref="RuleMatcher.IsReference"/>) — правила без методології теж довідкові.
    /// </summary>
    private async Task<bool> IsReferenceAsync(CalcSubjectInfo subject, CancellationToken ct)
        => subject.MethodologyId is null
           && (rules is null || RuleMatcher.IsReference(
               await rules.ReadMethodologyRulesAsync(subject.Id, ct).ConfigureAwait(false), subject.MethodologyId, isStream: true));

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

    private static string? Message(ReconcilePlan reconcile, int withoutId, int unchanged, int duplicates, string? cappedReason, int skippedMonths = 0)
    {
        var parts = new List<string>();
        if (skippedMonths > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{skippedMonths} closed months unchanged by the change probe (not re-read)"));
        }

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

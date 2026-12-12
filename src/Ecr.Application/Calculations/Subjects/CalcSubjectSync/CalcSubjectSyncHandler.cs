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
    ILogger<CalcSubjectSyncHandler>? logger = null)
{
    /// <summary>
    /// Стеля рядків дельти за інтервал; більше — синк невдалий, водяний знак не рухається. Для ID-звірки — та сама стеля:
    /// понад неї перелік неповний, і видалення пропускаються.
    /// </summary>
    public const int MaxDeltaRows = 200_000;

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
        var intervals = SyncRange.Union(config.Projects);
        // ✎ pi-sql-local-time (огляд #1126 MED): водяний знак, записаний до переведення часу драйвера, — місцевий час клієнта з
        // позначкою UTC; пішов би в запит зсунутим на пояс клієнта і загубив би зміни. Мітка в підписі діапазону — підпис
        // старого формату не збігається, перший синк читає повністю (одноразово, без міграції).
        var driverZone = tables.FirstOrDefault(t => t.Transport == subject.Transport)?.DriverZone;
        var signature = SyncRange.Signature(intervals) + (driverZone is null ? string.Empty : UtcWatermarkMark);
        var state = await store.FindSyncStateAsync(subject.Id, ct).ConfigureAwait(false);
        var watermark = state is not null && string.Equals(state.RangeSignature, signature, StringComparison.Ordinal)
            ? state.WatermarkModified
            : null;

        var heads = await store.ListRowHeadsAsync(subject.Id, ct).ConfigureAwait(false);
        var approved = await store.ApprovedPeriodsAsync(subject.Id, ct).ConfigureAwait(false);
        var inRange = heads.Where(h => intervals.Any(i => i.Contains(h.SourceTime))).ToList();

        // review MED-4: відкладені зміни погодженого періоду водяний знак уже пройшов — коли період знову відкритий, діапазон
        // перечитується повністю (без водяного знаку), і відкладене знімається лише після запису.
        var reopened = (state?.DeferredPeriods ?? []).Where(p => !approved.Contains(p)).ToList();
        if (reopened.Count > 0)
        {
            watermark = null;
        }

        if (intervals.Count == 0)
        {
            // Жодного проєкту: читати нічого, видаляти теж нічого — рядки лишаються «поза проєктами».
            var idle = await store.CommitSyncAsync(
                new CalcSubjectSyncWrite(subject.Id, [], [], [], signature, state?.WatermarkModified, false, 0, 0, 0,
                    "stream is linked to no project: nothing to read", clock.UtcNow), ct).ConfigureAwait(false);
            var leftovers = await EnqueueDirtyAsync(subject, idle.DirtyPeriods, userId, ct).ConfigureAwait(false);
            return new CalcSubjectSyncResult(0, 0, 0, 0, 0, idle.Conflicts, 0, leftovers);
        }

        var table = tables.FirstOrDefault(t => t.Transport == subject.Transport) ?? throw NoAdapter(subject);
        var idSource = eventIds.FirstOrDefault(t => t.Transport == subject.Transport) ?? throw NoAdapter(subject);
        var rangeColumn = stream.RangeColumn ?? idSource.DefaultRangeColumn;
        var queryKey = RunCalcSubjectHandler.QueryKeyPrefix + subject.Code;

        // ✎ fx-calc-streams-live-ready (AC-1): запит потоку — збережений у визначенні (SourceQuery); порожній — типовий запит
        // вʼюхи. Ключ налаштувань Sql:CalcSubject:<код> джерела адаптер ставить ПЕРЕД ним — лише перевизначення.
        var ownQuery = string.IsNullOrWhiteSpace(subject.SourceQuery) ? null : subject.SourceQuery;

        // 1. ID-звірка — ПО ІНТЕРВАЛУ кожного проєкту (review HIGH-1): запобіжники рахуються на рядках саме цього інтервалу.
        // ✎ fx-calc-streams-live-ready (AC-2): тим самим запитом, що й читання (ті самі вʼюхи, фільтри й псевдоніми), без
        // водяного знаку, і за колонкою ID потоку з його результату: сира вʼюха сутності не знає псевдонімів (ID AS EFID) і
        // не бачить рядків інших вʼюх запиту (UNION ручних/добових), які інакше вважались би зниклими.
        // ⛔ Вимога власника: звірка читає ID за ВЕСЬ період кожного проєкту на КОЖНОМУ синку (події в джерелі видаляють) — її
        // можна лише здешевити, не рідше й не частково.
        var useModified = watermark is not null && stream.ModifiedColumn is not null;
        var fullQuery = ownQuery ?? idSource.ViewQuery(config.ViewName, rangeColumn, null);

        // ✎ PERF-3 (аудит calc-perf): з водяним знаком повні рядки потрібні лише з дельти — звірка типового запиту читає ЛИШЕ
        // колонку ID (адаптер, що вміє, — IdQuery; той самий фільтр меж). Раніше кожен синк тягнув з PI усі атрибути всіх подій
        // періоду (RTQP рахує кожен атрибут) і тримав таблиці всіх проєктів у пам'яті до кінця синку. Власний запит потоку не
        // проєктується: колонку ID дає лише його результат (псевдоніми, UNION).
        var idQuery = useModified && ownQuery is null ? idSource.IdQuery(config.ViewName, rangeColumn, stream.EventIdColumn) : null;

        // ✎ PERF-3: типовий запит (межі — та сама колонка часу, «>= початок AND < кінець») ділиться на місяці без втрат: кожна
        // подія потрапляє рівно в один шматок. Власний запит і перевизначення сервера — ні: умова на кшталт
        // «StartTime >= @PeriodStart AND EndTime < @PeriodEnd» загубила б події на межі шматків, і звірка видалила б їх.
        var splittable = idQuery is not null
                         && !await idSource.HasQueryOverrideAsync(subject.DataSourceId, queryKey, ct).ConfigureAwait(false);
        var fullReads = new Dictionary<SyncInterval, ExternalTable>();
        var idReads = new List<IntervalIds>();
        foreach (var interval in config.Projects.Select(SyncRange.Of).Distinct().OrderBy(i => i.FromUtc).ThenBy(i => i.ToUtc))
        {
            var all = await table
                .ReadTableAsync(subject.DataSourceId, queryKey, idQuery ?? fullQuery, QueryParameters(interval.FromUtc, interval.ToUtc, NoWatermark), MaxDeltaRows, ct)
                .ConfigureAwait(false);
            var ids = EventIds(all, stream.EventIdColumn, subject.Code);
            var truncated = all.Truncated;
            if (truncated && splittable)
            {
                // ✎ PERF-3: перелік обрізано стелею — перечитати помісячно, стеля діє на кожен шматок. Хоч один шматок обрізаний —
                // інтервал лишається «обрізаним», і його видалення пропускаються (SyncPlan.ReconcileIntervals): неповний перелік
                // ID ніколи не стає видаленнями.
                ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                truncated = false;
                foreach (var month in SyncRange.Months(interval))
                {
                    var part = await table
                        .ReadTableAsync(subject.DataSourceId, queryKey, idQuery!, QueryParameters(month.FromUtc, month.ToUtc, NoWatermark), MaxDeltaRows, ct)
                        .ConfigureAwait(false);
                    ids.UnionWith(EventIds(part, stream.EventIdColumn, subject.Code));
                    truncated |= part.Truncated;
                }
            }

            // ✎ PERF-3: повне читання тримається лише тоді, коли дельта його використає (без водяного знаку і той самий інтервал,
            // що інтервал діапазону); решта — лише ID, таблиця звільняється одразу.
            if (idQuery is null && !useModified && intervals.Contains(interval))
            {
                fullReads[interval] = all;
            }

            idReads.Add(new IntervalIds(interval, ids, truncated));
        }

        var reconcile = SyncPlan.ReconcileIntervals(idReads, inRange, approved);
        idReads.Clear();

        // 2. Дельта: змінені після водяного знаку (без знаку — усе в діапазоні; тоді повне читання звірки того ж інтервалу
        // використовується ще раз, без другого запиту до джерела).
        var query = ownQuery ?? idSource.ViewQuery(config.ViewName, rangeColumn, useModified ? stream.ModifiedColumn : null);
        var readRows = new List<CalcSubjectRowWrite>();
        var dropped = 0;
        var withoutId = 0;
        foreach (var interval in intervals)
        {
            var result = !useModified && fullReads.Remove(interval, out var cached)
                ? cached
                : await table
                    .ReadTableAsync(
                        subject.DataSourceId, queryKey, query, QueryParameters(interval.FromUtc, interval.ToUtc, useModified ? watermark : NoWatermark),
                        MaxDeltaRows, ct)
                    .ConfigureAwait(false);
            if (result.Truncated)
            {
                throw new BusinessRuleException(
                    ErrorCodes.MethodologyInvalid,
                    $"Потік {subject.Code}: понад {MaxDeltaRows} рядків за інтервал — синк неповний, водяний знак не зрушено.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = DeltaTruncatedKey,
                        ["code"] = subject.Code,
                        ["max"] = MaxDeltaRows.ToString(CultureInfo.InvariantCulture),
                    });
            }

            var unpacked = RowUnpacker.Unpack(stream, subject.KeyColumns, config.Slots, result);
            dropped += unpacked.DroppedSlots;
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
                var json = CalcSubjectValues.ToJson(local);
                // Огляд #1123 MED2: хеш колишньої (UTC) форми — щоб погоджений період не отримав «змінено після погодження» лише
                // через перехід на місцевий час.
                var utcFormHash = utcSource ? CalcSubjectValues.Hash(CalcSubjectValues.ToJson(row.Values)) : null;
                readRows.Add(new CalcSubjectRowWrite(
                    Trim(row.RowKey, CalcSubjectSourceRow.MaxRowKeyLength),
                    Trim(eventId, CalcSubjectSourceRow.MaxEventIdLength),
                    sourceTime.Value,
                    (day.Year * 100) + day.Month,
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
        }

        var byKey = heads.ToDictionary(h => h.RowKey, StringComparer.Ordinal);
        var delta = SyncPlan.Delta(readRows, byKey, approved);

        // Подія прочитана цілком: її слоти, яких більше немає, — видалити (у погодженому періоді — проблема).
        var readKeys = readRows.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
        var readEvents = readRows.Select(r => r.EventId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stale = heads.Where(h => readEvents.Contains(h.EventId) && !readKeys.Contains(h.RowKey)).ToList();
        var deletes = reconcile.DeleteKeys
            .Concat(stale.Where(h => !approved.Contains(h.PeriodKey)).Select(h => h.RowKey))
            .Where(k => !readKeys.Contains(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var conflicts = reconcile.Conflicts
            .Concat(delta.Conflicts)
            .Concat(stale.Where(h => approved.Contains(h.PeriodKey))
                .Select(h => new CalcSubjectSyncConflict(h.RowKey, h.PeriodKey, SyncPlan.MissingAfterApprovalReason)))
            .GroupBy(c => c.RowKey, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        var newWatermark = SyncPlan.Watermark(watermark, readRows);
        var keysAfter = inRange.Select(h => h.RowKey).ToHashSet(StringComparer.Ordinal);
        keysAfter.ExceptWith(deletes);
        keysAfter.UnionWith(delta.Upserts.Select(u => u.RowKey));
        var message = Message(reconcile, withoutId, delta.Unchanged);

        // Змінені періоди: нові й старі періоди змінених рядків, періоди видалених. Сховище пише їх «брудними» в тій самій
        // транзакції (review MED-1) і відкидає погоджені (перевірка в транзакції, review LOW-2).
        var changed = delta.Upserts.Select(u => u.PeriodKey)
            .Concat(delta.Upserts.Select(u => byKey.GetValueOrDefault(u.RowKey)?.PeriodKey).OfType<int>())
            .Concat(deletes.Select(k => byKey[k].PeriodKey))
            .Where(p => !approved.Contains(p))
            .Distinct()
            .Order()
            .ToList();
        var commit = await store.CommitSyncAsync(
            new CalcSubjectSyncWrite(
                subject.Id, delta.Upserts, deletes, conflicts, signature, newWatermark, reconcile.Reconciled, keysAfter.Count,
                reconcile.SkippedDeletes, dropped, message, clock.UtcNow, changed, reopened),
            ct).ConfigureAwait(false);

        // 3. Прогін брудних періодів (і цього синку, і не поставлених раніше) — задачею лейна recalc (ICalcSubjectStreamRunJob,
        // злиття «суб'єкт × період»): за Executor = Worker її виконує EcrWorker, за InProcess — Api, в обох — під стелею D-564c.
        // ✎ PERF-1: сам синк лишається в лейні default Api — читає PI адаптером, якого в процесах воркера немає.
        var enqueued = await EnqueueDirtyAsync(subject, commit.DirtyPeriods, userId, ct).ConfigureAwait(false);

        return new CalcSubjectSyncResult(
            readRows.Count, delta.Upserts.Count, deletes.Count, reconcile.SkippedDeletes, dropped, commit.Conflicts, withoutId, enqueued);
    }

    /// <summary>
    /// review MED-1: ставить прогін кожного брудного періоду і знімає з брудних лише поставлені — збій постановки лишає період
    /// брудним до наступного синку.
    /// </summary>
    /// <remarks>✎ calc-pi-2b (AC-L): довідковий потік (без методології й правил рядка) не рахується — брудні періоди лише знімаються.</remarks>
    private async Task<IReadOnlyList<int>> EnqueueDirtyAsync(CalcSubjectInfo subject, IReadOnlyList<int> dirty, int? userId, CancellationToken ct)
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

    private static string? Message(ReconcilePlan reconcile, int withoutId, int unchanged)
    {
        var parts = new List<string>();
        if (reconcile.SkipReason is { } reason)
        {
            parts.Add(reason);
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

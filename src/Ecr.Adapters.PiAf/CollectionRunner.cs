using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Виконує збір: ідемпотентно, з catch-up і журналом покриття (ФВ-11.3).
/// </summary>
/// <remarks>
/// Обслуговування AF відбуватиметься незалежно від нашої згоди, тому простій
/// джерела має бути **затримкою, а не втратою**. Ознака здоров'я — журнал
/// покриття, а не тиша: система, яка «нічого не повідомляє», і система, яка
/// «нічого не зібрала», ззовні виглядають однаково.
/// <para>
/// ⛔ Рівно одна відмова з цього правила випадає — <c>401</c>/<c>403</c>
/// (<c>H-20</c>). Вона не затримка: облікові дані не полагодяться самі, і
/// наздоганяння стукатиме в ті самі двері щоночі, щоразу рапортуючи успіх із
/// нулем рядків. Такий прогін обривається одразу, стає <c>Failed</c> і не
/// лишає по собі роботи в черзі.
/// </para>
/// </remarks>
public sealed partial class CollectionRunner(
    IEnumerable<IExternalDataSource> sources,
    SourceUnitConverter unitConverter,
    CatchUpPlanner catchUp,
    ICollectionStore store,
    TimeSpan? maxRunDuration = null,
    ILogger<CollectionRunner>? logger = null,
    int? maxPagesPerRead = null,
    CollectionRunnerOptions? options = null) : ICollectionRunner
{
    /// <summary>Нарізка на шматки й видалення зниклих точок (D-462); <c>null</c> — обидва вимкнені.</summary>
    /// <remarks>
    /// ⚠ Без параметра (прямий конструктор у тестах) — поведінка до D-462: інтервал читається цілком, сирі точки
    /// не видаляються. Контейнер передає налаштовані значення завжди (<c>AddPiAfAdapters</c>).
    /// </remarks>
    private readonly CollectionRunnerOptions settings = options ?? CollectionRunnerOptions.Off;

    /// <summary>Лог збоїв прогону; без реєстрації (тести) — порожній.</summary>
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Стеля точок на один запит до джерела.</summary>
    /// <remarks>
    /// PI AF на надмірний запит відповідає деградацією **всім** клієнтам,
    /// зокрема тим, що не наші. Батч обмежений з поваги до чужих клієнтів, а
    /// не з любові до сторінкування.
    /// </remarks>
    public const int MaxPointsPerRequest = 5_000;

    /// <summary>Стеля тривалості ОДНОГО прогону збору (Q-250).</summary>
    /// <remarks>
    /// ⚠ П'ятнадцять хвилин — не з довідника постачальника (задокументованого
    /// SLA відповіді PI Web API в цьому репозиторії немає), а практичний
    /// поріг: `GetAsync` у гіршому разі — це ~96 с на один запит
    /// (30-секундний таймаут HttpClient (`Q-250`, `DependencyInjection.cs`)
    /// плюс паузи ретраю 2 с і 4 с), а `RunAsync` іде по інтервалах
    /// наздоганяння (до 45 діб, див. <see cref="CatchUpLookback"/>) — без
    /// стелі «напівживе» джерело (відповідає, але повільно) тримало б воркер
    /// Quartz годинами замість хвилин.
    /// <para>
    /// ✎ P7: для PI Web API (адаптер з <see cref="IBatchCollectionSource"/>)
    /// читання тепер ГРУПОВЕ й паралельне — один <c>streamsets/recorded</c> на
    /// інтервал для всіх атрибутів, до <see cref="DefaultMaxParallelReads"/>
    /// інтервалів одночасно, тож за ліміт прогону вміщується наздоганяння на
    /// сотні інтервалів. Послідовно, по запиту на пару інтервал/атрибут, читає
    /// лише адаптер без цієї здатності (PiSqlClient) — для нього п'ятнадцять
    /// хвилин так само дають запас на кілька десятків повільних пар.
    /// </para>
    /// </remarks>
    public static TimeSpan DefaultMaxRunDuration => TimeSpan.FromMinutes(15);

    /// <summary>Тривалість цього прогону: параметр конструктора або дефолт.</summary>
    /// <remarks>
    /// ⚠ Необов'язковий параметр конструктора, а не мутабельне статичне поле:
    /// тести підставляють коротший ліміт, не ділячи один спільний стан між
    /// паралельними прогонами. DI (<c>AddScoped&lt;ICollectionRunner,
    /// CollectionRunner&gt;</c>) не знає типу <c>TimeSpan?</c> і підставляє
    /// значення параметра за замовчуванням — це штатна поведінка вбудованого
    /// контейнера, не обхідний прийом.
    /// </remarks>
    private readonly TimeSpan runDuration = maxRunDuration ?? DefaultMaxRunDuration;

    /// <summary>Стеля сторінок на одну пару інтервал/атрибут за прогін (аудит B3).</summary>
    /// <remarks>
    /// ⚠ Судження, не вимога: 200 сторінок по <see cref="MaxPointsPerRequest"/>
    /// — мільйон точок, тобто майже два роки хвилинного тега. Це запобіжник від
    /// джерела, що віддає нескінченно (тоді годинник прогону спрацював би
    /// значно пізніше), а не робочий режим: прочитане покривається, решту
    /// бере наздоганяння з місця зупинки.
    /// </remarks>
    public const int DefaultMaxPagesPerRead = 200;

    /// <summary>Стеля сторінок цього прогону: параметр конструктора (тести) або дефолт.</summary>
    private readonly int maxPages = maxPagesPerRead is > 0 ? maxPagesPerRead.Value : DefaultMaxPagesPerRead;

    /// <summary>
    /// Наскільки глибоко кожен прогін заглядає назад по прогалини.
    /// </summary>
    /// <remarks>
    /// ⚠ Сорок п'ять діб — це звітний місяць плюс пільговий строк. Дірка,
    /// старша за це, вже не наздоганяння: період за неї або закрито, або
    /// закривають зараз, і латати його мовчки фоновою задачею не можна —
    /// потрібна людина.
    /// </remarks>
    public static TimeSpan CatchUpLookback => TimeSpan.FromDays(45);

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>Джерело відмовило в автентифікації — не те саме, що недоступність (<c>H-20</c>).</summary>
    private const string AuthenticationRefused = "ECR-INT-0502";

    /// <inheritdoc />
    public async Task<CollectionRunSummary> RunAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var entity = await store.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(
                         $"Source entity {sourceEntityId} does not exist or is disabled: nothing to collect.",
                         sourceEntityId,
                         "err.ECR-INT-0503.sourceEntityUnavailable");

        var dataSource = await store.FindDataSourceAsync(entity.DataSourceId, ct).ConfigureAwait(false)
                         ?? throw Unavailable(
                             $"Джерело {entity.DataSourceId} не існує або вимкнене.",
                             sourceEntityId,
                             // Той самий ключ і те саме речення, що SqlDataSource.cs: той самий факт.
                             "err.ECR-INT-0503.sourceMissing",
                             ("dataSourceId", entity.DataSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        // ⚠ Транспорт — це НАЛАШТУВАННЯ, а не гілка коду (ФВ-11.2). Адаптер
        // обирається за Transport джерела; додати третій транспорт означає
        // зареєструвати ще одну реалізацію, а не правити цей метод.
        var adapter = sources.FirstOrDefault(s => s.Transport == dataSource.Transport)
                      ?? throw Unavailable(
                          $"Транспорт {dataSource.Transport} не зареєстровано.",
                          sourceEntityId,
                          "err.ECR-INT-0503.transportNotRegistered",
                          ("transport", dataSource.Transport.ToString()));

        var maps = await store.GetFieldMapsAsync(sourceEntityId, ct).ConfigureAwait(false);
        var units = await unitConverter.UnitsAsync(ct).ConfigureAwait(false);
        var window = new TimeInterval(fromUtc, toUtc);
        var (work, requested) = await PlanAsync(sourceEntityId, fromUtc, toUtc, ct).ConfigureAwait(false);

        // ⚠ Наздоганяння — це прогалини ПОЗА запитаним діапазоном, а не кількість інтервалів: запитаний діапазон
        // тепер іде шматками (D-462), і «більше одного інтервалу» вже не означає прогалин.
        var isCatchUp = work.Count > requested;

        var runId = await store
            .StartRunAsync(sourceEntityId, work.Min(w => w.FromUtc), toUtc, isCatchUp, null, ct)
            .ConfigureAwait(false);

        // ⛔ Огляд #1092: розгортання атрибута шаблону ходить у PI — тому ПІСЛЯ старту прогону і з тією самою обробкою
        // відмови, що й читання: недоступне джерело дає рядок прогону «Degraded» зі звичайним ключем, а не виняток
        // без журналу.
        List<string> paths;
        IReadOnlyDictionary<string, string> elementIds;
        try
        {
            (paths, elementIds) = await AddressesAsync(adapter, entity, maps, ct, store as ISourceElementKeyStore, sourceEntityId)
                .ConfigureAwait(false);

            // ✎ all1217-pi-data-flow: елементи за ID — одним запитом на прогін, до читання значень.
            if (elementIds.Count > 0 && adapter is IElementIdPrimingSource priming)
            {
                await priming.PrimeElementIdsAsync(entity.DataSourceId, [.. elementIds.Values.Distinct(StringComparer.OrdinalIgnoreCase)], ct)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, [], "Degraded", 0,
                    Encode(WithCode(SourceUnavailable, Reason("jobs.collectionCancelled"))),
                    ex)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var outcome = Refused(ex);
            if (outcome.Unauthorized)
            {
                throw await FailAuthenticationAsync(runId, sourceEntityId, entity.Code, [], 0, outcome.Message)
                    .ConfigureAwait(false);
            }

            await CloseAfterFailureAsync(
                    runId, sourceEntityId, [], "Degraded", 0,
                    Encode(WithCode(
                        outcome.ErrorCode ?? SourceUnavailable,
                        outcome.Reason ?? Reason("jobs.collectionSourceUnavailable"))),
                    ex)
                .ConfigureAwait(false);
            await progress
                .ReportKeyAsync(100, "jobs.collectionDonePartial", Params(("points", Number(0))), ct)
                .ConfigureAwait(false);

            return new CollectionRunSummary(fromUtc, 0, Degraded: true, ResumeFromUtc: null);
        }

        if (paths.Count == 0)
        {
            // ⛔ PI-FLOW-C: шаблон елементів, вʼюха, шаблон подій, атрибут шаблону подій без мапінгів (чи атрибут
            // шаблону без елементів) точками не збираються — рядок прогону «Succeeded», нуль точок і зрозуміла
            // причина, а не виняток.
            // ⛔ Огляд #1092: але нічого не прочитано — і watermark розкладу рухатися НЕ МАЄ (інакше збір, що тихо
            // втратив адреси, виглядав би зібраним «до» моменту). Підсумок `NothingRead`: задача фіксує прогін
            // розкладу без watermark; рядок прогону й прогрес лишаються чесними: джерело не відмовляло.
            await store.FinishRunAsync(runId, "Succeeded", 0, null, ct).ConfigureAwait(false);
            await progress
                .ReportKeyAsync(100, "jobs.collectionNothingToRead", Params(("kind", entity.Kind.ToString())), ct)
                .ConfigureAwait(false);

            return new CollectionRunSummary(fromUtc, 0, ResumeFromUtc: null, NothingRead: true);
        }

        var covered = new List<TimeInterval>();
        var retrieved = 0;

        // Найраніша мітка записаної точки (аудит I1-01): від неї задача ставить матеріалізацію.
        DateTime? earliestWritten = null;
        string? failureCode = null;

        // ⚠ U12: причина — конверт (ключ + параметри, `Q-326`), а не готове
        // речення: `ErrorMessage` прогону читають мовою ЧИТАЧА (шухляда
        // прогону, зведення), а мова в момент запису невідома.
        JobProgressMessageEnvelope? failureReason = null;
        var step = 0;

        // ⚠ «Джерело нас у цьому прогоні вже пускало». Саме цим відрізняється
        // прострочений квиток від неправильних облікових даних: перший
        // з'являється ПІСЛЯ успішних відповідей, другі — з першої ж.
        var accepted = false;

        // ⚠ Друга спроба на прогін одна. Без лічильника «перездобути квиток»
        // перетворилося б на нескінченний цикл рівно тоді, коли джерело
        // відмовляє стало.
        var reacquired = false;

        // ⚠ D-462: момент, з якого ПРОДОВЖИТИ запитаний діапазон, якщо прогін обірвав годинник (Q-250);
        // `null` — запитаний діапазон пройдено до кінця (або прогін обірвано не годинником).
        DateTime? resumeFrom = null;

        // Атрибути, чиї мапінги цей прогін поставив на паузу (ФВ-16.9).
        var pausedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ⚠ Інтервал, що читається зараз, і межа, до якої він прочитаний
        // ДОСТОВІРНО (усіма атрибутами). Потрібні, коли прогін обривається
        // посеред сторінкування (watchdog, скасування, збій): покриття
        // пишеться за фактично прочитане, і наздоганяння продовжує звідси, а
        // не з початку інтервалу (аудит B3).
        TimeInterval? inFlight = null;
        var inFlightReached = DateTime.MinValue;

        List<TimeInterval> CoveredWithInFlight()
            => inFlight is { } open && inFlightReached > open.FromUtc
                ? [.. covered, new TimeInterval(open.FromUtc, inFlightReached)]
                : covered;

        // ⚠ Годинник прогону (Q-250): рахує ЛИШЕ звідси, а не з початку
        // методу — підготовка вище (пошук сутності, мапінгів, планування)
        // у джерело не ходить і в цей ліміт не входить. Пов'язаний із
        // зовнішнім `ct`: скасування задачі ззовні (Quartz `Interrupt`)
        // скасовує й watchdog теж, і catch нижче навмисно відрізняє один
        // випадок від іншого за станом САМЕ зовнішнього токена.
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(runDuration);
        var runToken = watchdog.Token;

        // P7: адаптер, що читає атрибути пакетом, отримує один запит на
        // інтервал замість одного на атрибут, а наступні інтервали читаються
        // наперед (не більше MaxParallel джерела одночасно). Адаптер без цієї
        // здатності (PiSqlClient) читається, як і раніше, послідовно.
        var batch = adapter as IBatchCollectionSource;

        // Одна прочитана сторінка одного атрибута: зберегти прочитане й
        // вирішити, чи читати далі (true — є хвіст, курсор просунуто).
        // Спільна для послідовного й пакетного читання — B3 живе в одному місці.
        async Task<bool> ApplyPageAsync(PathCursor state, ReadOutcome outcome, TimeInterval interval)
        {
            if (outcome.Collected is not { } result)
            {
                failureCode ??= outcome.ErrorCode ?? SourceUnavailable;

                // ⚠ Відмова з кодом каталогу несе ВЛАСНИЙ ключ і параметри
                // адаптера (`Reason`); лише сирий виняток — речення як є.
                failureReason ??= outcome.Reason ?? SourceDetail(outcome.Message);

                if (IsDataRefusal(outcome))
                {
                    // ⛔ Застряглий інтервал видно в журналі покриття: джерело
                    // ВІДПОВІДАЄ, але цих даних не віддає, і наздоганяння
                    // стукатиме в них щоразу. Подія — не покриття: інтервал
                    // лишається прогалиною.
                    await store
                        .RecordCoverageEventAsync(
                            sourceEntityId,
                            state.Path,
                            state.Cursor,
                            interval.ToUtc,
                            CollectionCoverage.SourceDataRefused,
                            outcome.ErrorCode!,
                            Reason(
                                "coverageEvents.sourceDataRefused",
                                ("path", state.Path),
                                ("from", Instant(state.Cursor)),
                                ("to", Instant(interval.ToUtc))) with
                            {
                                Inner = WithCode(outcome.ErrorCode!, outcome.Reason!),
                            },
                            ct)
                        .ConfigureAwait(false);
                }

                return false;
            }

            accepted = true;

            // ✎ Аудит 31.10 (G5/G6): запасна адреса (може відставати) і відповідь, що не доводить відсутності.
            if (result.ServedBySecondary && !settings.DeleteMissingOnSecondary)
            {
                state.RemovalUnsafe ??= "secondary";
            }

            if (result.DeletionUnsafe)
            {
                state.RemovalUnsafe ??= "unreliable";
            }

            Track(state, result.Points, interval, window);

            // ⚠ Успішні точки зберігаються НАВІТЬ при частковій
            // відмові батча: викинути прочитане через те, що хвіст
            // діапазону не дався, означало б читати його вдруге —
            // і так до наступної відмови.
            var saved = await SaveAsync(
                    runId, sourceEntityId, Fresh(result.Points, state.Carried), maps, units, pausedPaths, ct)
                .ConfigureAwait(false);
            retrieved += saved.Written;

            if (saved.Earliest is { } earliest && (earliestWritten is null || earliest < earliestWritten))
            {
                earliestWritten = earliest;
            }
            state.Pages++;

            if (saved.UnitChange is { } change)
            {
                failureCode ??= SourceUnitConverter.UnitChangedCode;
                failureReason ??= change;
                return false;
            }

            if (result.ErrorCode is not null)
            {
                failureCode ??= result.ErrorCode;
                return false;
            }

            if (result.FailedIntervals.Count == 0)
            {
                state.Cursor = interval.ToUtc;

                // ⛔ D-462: атрибут прочитано в шматку ПОВНІСТЮ й без відмов — лише тепер відомо, яких точок у
                // джерелі за цей шматок більше немає.
                if (await RemoveMissingAsync(runId, sourceEntityId, state, interval, window, pausedPaths)
                        .ConfigureAwait(false) > 0
                    && (earliestWritten is null || interval.FromUtc < earliestWritten))
                {
                    // Видалене — теж зміна сирого шару: матеріалізація мусить її побачити.
                    earliestWritten = interval.FromUtc;
                }

                return false;
            }

            // Батч обрізано стелею: наступна сторінка — з першого
            // непрочитаного моменту. Адаптери віддають хвіст як
            // [мітка ОСТАННЬОЇ точки, кінець) — тобто межу ВКЛЮЧНО
            // (≥): точки з тією самою міткою, що не влізли в батч,
            // інакше загубилися б. Уже прочитані з цією міткою
            // наступна сторінка поверне вдруге — їх відкидає Fresh.
            var next = result.FailedIntervals.Min(i => i.FromUtc);

            if (next <= state.Cursor)
            {
                // Уся сторінка — одна мітка: ≥ не просуває курсора,
                // а > загубив би точки. Далі цей атрибут у цьому
                // інтервалі прочитати неможливо — так і пишемо.
                failureCode ??= SourceUnavailable;
                failureReason ??= Reason(
                    "jobs.collectionSameTimestamp",
                    ("path", state.Path),
                    ("limit", Number(MaxPointsPerRequest)),
                    ("cursor", Instant(state.Cursor)),
                    ("to", Instant(interval.ToUtc)));
                return false;
            }

            state.Carried = Carried(result.Points, next);
            state.Cursor = next;

            if (state.Pages >= maxPages)
            {
                failureCode ??= SourceUnavailable;
                failureReason ??= Reason(
                    "jobs.collectionPageLimit",
                    ("path", state.Path),
                    ("pages", Number(state.Pages)),
                    ("limit", Number(MaxPointsPerRequest)),
                    ("cursor", Instant(state.Cursor)),
                    ("to", Instant(interval.ToUtc)));
                return false;
            }

            return true;
        }

        // Пакетне читання інтервалу: раунд — одна сторінка кожного ще не
        // дочитаного атрибута; перший раунд уже запущено наперед. Повертає
        // межу, до якої інтервал прочитали ВСІ атрибути.
        async Task<DateTime> ReadBatchedAsync(
            TimeInterval interval, (List<PathCursor> Cursors, Task<IReadOnlyList<ReadOutcome>> Round) first)
        {
            // Атрибут на паузі (зокрема поставлений на неї вже ПІСЛЯ запуску
            // читання наперед) у цьому інтервалі не читається й тримає його
            // непокритим — як і в послідовному читанні.
            var floor = paths.Any(pausedPaths.Contains) ? interval.FromUtc : interval.ToUtc;
            var open = first.Cursors;
            var round = first.Round;

            DateTime Reached()
                => first.Cursors.Count == 0 ? floor : Min(floor, first.Cursors.Min(c => c.Cursor));

            while (open.Count > 0)
            {
                var outcomes = await round.ConfigureAwait(false);

                if (outcomes.Any(o => o.Unauthorized))
                {
                    // Та сама єдина друга спроба на прогін, що й у послідовному
                    // читанні (квиток міг протухнути), — для відмовлених атрибутів.
                    if ((accepted || outcomes.Any(o => o.Collected is not null)) && !reacquired)
                    {
                        reacquired = true;

                        var refused = Enumerable.Range(0, open.Count).Where(i => outcomes[i].Unauthorized).ToList();
                        var again = await ReadRoundAsync(
                                batch!, dataSource, sourceEntityId, [.. refused.Select(i => open[i])], interval.ToUtc, elementIds, runToken)
                            .ConfigureAwait(false);

                        var merged = outcomes.ToArray();

                        for (var k = 0; k < refused.Count; k++)
                        {
                            merged[refused[k]] = again[k];
                        }

                        outcomes = merged;
                    }

                    if (outcomes.FirstOrDefault(o => o.Unauthorized) is { } denied)
                    {
                        throw await FailAuthenticationAsync(
                                runId, sourceEntityId, entity.Code, CoveredWithInFlight(), retrieved, denied.Message)
                            .ConfigureAwait(false);
                    }
                }

                var unfinished = new List<PathCursor>();

                for (var i = 0; i < open.Count; i++)
                {
                    if (!pausedPaths.Contains(open[i].Path)
                        && await ApplyPageAsync(open[i], outcomes[i], interval).ConfigureAwait(false))
                    {
                        unfinished.Add(open[i]);
                    }
                }

                inFlightReached = Reached();
                open = unfinished;

                if (open.Count > 0)
                {
                    round = ReadRoundAsync(batch!, dataSource, sourceEntityId, open, interval.ToUtc, elementIds, runToken);
                }
            }

            return Reached();
        }

        try
        {
            await using var ahead = batch is null
                ? null
                : new ReadAhead(
                    work.Count,
                    ParallelReadsOf(dataSource),
                    (index, token) =>
                    {
                        List<PathCursor> cursors =
                        [
                            .. paths.Where(p => !pausedPaths.Contains(p))
                                .Select(p => new PathCursor(p, work[index].FromUtc)),
                        ];

                        return (cursors, ReadRoundAsync(
                            batch!, dataSource, sourceEntityId, cursors, work[index].ToUtc, elementIds, token));
                    },
                    runToken);

            foreach (var interval in work)
            {
                inFlight = interval;
                inFlightReached = interval.FromUtc;

                // Межа, до якої інтервал прочитали ВСІ вже пройдені атрибути.
                // `step` — порядковий номер цього інтервалу в `work`.
                var reachedAll = ahead is null
                    ? interval.ToUtc
                    : await ReadBatchedAsync(interval, ahead.Take(step)).ConfigureAwait(false);

                for (var index = 0; ahead is null && index < paths.Count; index++)
                {
                    var path = paths[index];
                    var lastPath = index == paths.Count - 1;

                    // Мапінг, поставлений на паузу через зміну одиниці, у
                    // цьому прогоні більше не читається; інтервал лишається
                    // непокритим лише в ЦЬОМУ прогоні. ⛔ X3-01: наздоганяння
                    // цю дірку НЕ забере — наступні прогони паузного шляху не
                    // читають і закривають покриття сутності за рештою
                    // атрибутів. Дочитування ставить рішення людини
                    // (`AcceptSourceUnitChangeHandler`, від моменту паузи).
                    if (pausedPaths.Contains(path))
                    {
                        reachedAll = interval.FromUtc;
                        continue;
                    }

                    // ⛔ Аудит B3: інтервал читається СТОРІНКАМИ до кінця, а не
                    // одним запитом зі стелею. Раніше хвіст понад
                    // MaxPointsPerRequest лише знімав покриття, і кожен прогін
                    // перечитував ті самі перші 5000 точок — решта не
                    // збиралася НІКОЛИ, а прогін ставав «Degraded» з
                    // неправдивим «джерело недоступне».
                    var state = new PathCursor(path, interval.FromUtc);

                    while (true)
                    {
                        var page = new TimeInterval(state.Cursor, interval.ToUtc);

                        var outcome = await ReadAsync(
                            adapter, dataSource.Id, sourceEntityId, path, page, elementIds, runToken).ConfigureAwait(false);

                        if (outcome.Unauthorized)
                        {
                            // ⚠ Єдиний виняток із заборони повторювати: квиток міг
                            // просто протухнути посеред довгого прогону. Запит
                            // адаптера перескладається з нуля — секрет читається на
                            // кожне звернення, — тож це справді ПЕРЕЗДОБУТТЯ, а не
                            // той самий заголовок удруге.
                            if (accepted && !reacquired)
                            {
                                reacquired = true;

                                outcome = await ReadAsync(
                                    adapter, dataSource.Id, sourceEntityId, path, page, elementIds, runToken)
                                    .ConfigureAwait(false);
                            }

                            if (outcome.Unauthorized)
                            {
                                // ⛔ Прогін обривається ТУТ. Решта інтервалів і
                                // атрибутів не читається: ті самі облікові дані
                                // дадуть ту саму відмову, а прогін від цього стане
                                // лише довшим (`H-20`).
                                throw await FailAuthenticationAsync(
                                    runId, sourceEntityId, entity.Code, CoveredWithInFlight(), retrieved,
                                    outcome.Message)
                                    .ConfigureAwait(false);
                            }
                        }

                        var more = await ApplyPageAsync(state, outcome, interval).ConfigureAwait(false);

                        if (lastPath)
                        {
                            inFlightReached = Min(reachedAll, state.Cursor);
                        }

                        if (!more)
                        {
                            break;
                        }
                    }

                    reachedAll = Min(reachedAll, state.Cursor);

                    if (lastPath)
                    {
                        inFlightReached = reachedAll;
                    }
                }

                // ⛔ Покриття пишеться ЛИШЕ за фактично прочитане ВСІМА
                // атрибутами. Записане наперед покриття — це дірка, яку більше
                // ніхто не знайде: наздоганяння шукає прогалини саме тут.
                if (reachedAll > interval.FromUtc)
                {
                    covered.Add(new TimeInterval(interval.FromUtc, reachedAll));
                }

                inFlight = null;

                step++;
                await progress
                    .ReportKeyAsync(
                        Percent(step, work.Count),
                        "jobs.collectionProgress",
                        Params(("points", Number(retrieved)), ("step", Number(step)), ("total", Number(work.Count))),
                        ct)
                    .ConfigureAwait(false);
            }
        }
        catch (BusinessRuleException ex)
        {
            // Правило, що зупиняє весь прогін: те, що вже прочитано,
            // лишається, покриття за незавершені інтервали — ні. (Зміна
            // одиниці сюди більше не доходить — вона ставить на паузу лише
            // свій мапінг, див. SaveAsync.)
            await store
                .WriteCoverageAsync(runId, sourceEntityId, CoveredWithInFlight(), CancellationToken.None)
                .ConfigureAwait(false);

            await store
                .FinishRunAsync(
                    runId,
                    "Failed",
                    retrieved,
                    Encode(RuleFailedReason(ex)),
                    CancellationToken.None)
                .ConfigureAwait(false);

            throw;
        }
        catch (OperationCanceledException) when (watchdog.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // ⚠ Це спрацював НАШ watchdog (Q-250), а не зовнішнє скасування
            // задачі: за зовнішнього скасування `ct.IsCancellationRequested`
            // теж було б true, і цей `when` навмисно не ловив би виняток —
            // він пройшов би далі так само, як і до цієї зміни, а не
            // прикидався б «Degraded» прогоном, що завершився сам.
            //
            // ⛔ Не rethrow. Джерело, що відповідає, але надто повільно, —
            // це затримка (ФВ-11.3), а не збій: непрочитане нижче піде в
            // ту саму гілку `Degraded`, що й звичайна відмова джерела, і
            // наздоганяння забере його наступного разу без втрати даних.
            // Прочитані до обриву сторінки інтервалу — теж покриття: інакше
            // наступний прогін почав би цей інтервал спочатку і знову вперся б
            // у той самий ліміт (аудит B3).
            covered = CoveredWithInFlight();

            // ⛔ D-462: запитаний діапазон, що не вклався в годинник, продовжується з ПЕРШОГО непрочитаного
            // шматка (з точністю до прочитаних сторінок), а не з початку — інакше довгий ручний збір щоразу
            // перечитував би ту саму голову й упирався в той самий ліміт. Шматки запитаного діапазону — перші
            // `requested` у `work`, тож `step` поза ними означає, що запитане вже пройдено.
            if (step < requested)
            {
                resumeFrom = inFlight is { } open && inFlightReached > open.FromUtc
                    ? inFlightReached
                    : work[step].FromUtc;
            }

            inFlight = null;

            failureCode ??= SourceUnavailable;
            failureReason ??= Reason(
                "jobs.collectionTimeout",
                ("minutes", runDuration.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)));
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // ⚠ Скасування ЗЗОВНІ (Quartz `Interrupt`, зупинка сервісу) —
            // не збій і не мовчанка (аудит B4). Прогін закривається як
            // «Degraded»: непрочитане лишилося без покриття і піде в
            // наздоганяння, як за відмови джерела. Окремого статусу
            // «Cancelled» журнал прогонів не знає
            // (`CollectionRunHandlers.KnownStates`), а вводити його — це вже
            // зміна контракту й екрана, не цього виправлення. Виняток іде
            // далі: задача мусить побачити, що її скасували.
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, CoveredWithInFlight(), "Degraded", retrieved,
                    Encode(WithCode(SourceUnavailable, Reason("jobs.collectionCancelled"))),
                    ex)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not SourceAuthenticationException)
        {
            // ⛔ Аудит B4: будь-що, крім правила й watchdog, — збій сховища
            // (`DbUpdateException`), прогресу, самого збирача — раніше вилітало
            // повз `WriteCoverageAsync`/`FinishRunAsync`, і `itg.CollectionRun`
            // лишався «Running» НАЗАВЖДИ, а покриття вже прочитаних інтервалів
            // губилося. Тепер: покриття — за повністю прочитане, прогін —
            // «Failed» із причиною, виняток — далі (не ковтаємо: задача має
            // стати невдалою, а причина — потрапити в журнал задачі).
            // Відмова в автентифікації сюди не йде: її прогін уже закрито
            // (`FailAuthenticationAsync`).
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, CoveredWithInFlight(), CollectionFailure.FailedStatus, retrieved,
                    Encode(FailureReason("jobs.collectionRunFailed", "jobs.collectionRunFailedInternal", ex, runId)),
                    ex)
                .ConfigureAwait(false);
            throw;
        }

        try
        {
            await store.WriteCoverageAsync(runId, sourceEntityId, covered, ct).ConfigureAwait(false);

            // ⚠ Відмова джерела — «Degraded», а не «Failed», і виняток НЕ
            // кидається: діапазон лишився непокритим, наздоганяння візьме його
            // наступного разу. Це затримка, а не збій.
            await store
                .FinishRunAsync(
                    runId,
                    failureCode is null ? "Succeeded" : "Degraded",
                    retrieved,
                    failureCode is null
                        ? null
                        : Encode(WithCode(failureCode, failureReason ?? Reason("jobs.collectionSourceUnavailable"))),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Те саме правило, що й вище: прогін не лишається «Running».
            // ⚠ Покриття вдруге НЕ пишеться (`[]`): якщо впав саме його запис,
            // повтор додав би ті самі інтервали ще раз поверх уже відстежених.
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, [], CollectionFailure.FailedStatus, retrieved,
                    Encode(FailureReason("jobs.collectionCloseFailed", "jobs.collectionCloseFailedInternal", ex, runId)),
                    ex)
                .ConfigureAwait(false);
            throw;
        }

        await progress
            .ReportKeyAsync(
                100,
                failureCode is null ? "jobs.collectionDone" : "jobs.collectionDonePartial",
                Params(("points", Number(retrieved))),
                ct)
            .ConfigureAwait(false);

        // ⛔ Аудит I1-01: від найранішої ЗАПИСАНОЇ точки, а не лише покритого інтервалу. Точки
        // пишуться й за непокритий хвіст (сторінки до обриву, атрибути, що встигли), тож у комірки
        // треба перенести все, що змінилося. Не від початку прогалини: прогалина, за яку джерело
        // нічого не дало, щопрогону ставила б матеріалізацію (і SkippedPeriodClosed) закритому місяцю.
        return new CollectionRunSummary(
            earliestWritten is { } changed && changed < fromUtc ? changed : fromUtc,
            retrieved,
            Degraded: failureCode is not null,
            ResumeFromUtc: resumeFrom);
    }

    /// <summary>Конверт причини (<c>Q-326</c>): ключ каталогу й параметри підстановки.</summary>
    private static JobProgressMessageEnvelope Reason(string key, params (string Name, string Value)[] parameters)
        => new(key, parameters.Length == 0 ? null : Params(parameters));

    /// <summary>Причина відмови з кодом попереду — та сама форма «код: причина», що й до U12.</summary>
    private static JobProgressMessageEnvelope WithCode(string code, JobProgressMessageEnvelope reason)
        => new("jobs.collectionRunReason", Params(("code", code)), reason);

    /// <summary>Текст відмови від адаптера; <c>null</c> — адаптер нічого не сказав.</summary>
    /// <remarks>
    /// ⚠ Сам текст — ДАНІ джерела (мова транспорту чи сервера PI), не наше
    /// формулювання: він іде параметром як є, перекладається лише рамка.
    /// </remarks>
    private static JobProgressMessageEnvelope? SourceDetail(string? detail)
        => string.IsNullOrWhiteSpace(detail) ? null : Reason("jobs.collectionSourceError", ("detail", Trim(detail)));

    private static Dictionary<string, string> Params(params (string Name, string Value)[] parameters)
        => parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

    private static string Encode(JobProgressMessageEnvelope envelope) => JobProgressMessageCodec.Encode(envelope);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Instant(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Вільний текст — не довший за <see cref="MaxDetailLength"/> (стовпець <c>nvarchar(2000)</c>).</summary>
    private static string Trim(string text) => JobProgressMessageCodec.Shorten(text, MaxDetailLength);

    /// <summary>
    /// Закриває прогін як невдалий через відмову в автентифікації і віддає
    /// виняток, яким його треба обірвати.
    /// </summary>
    /// <param name="runId">Прогін збору.</param>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="sourceCode">Код сутності — його шукатиме людина у зведенні.</param>
    /// <param name="covered">Інтервали, прочитані ПОВНІСТЮ до відмови.</param>
    /// <param name="retrieved">Скільки точок устигли записати.</param>
    /// <param name="detail">Текст відмови від адаптера; без стека (ФВ-6.11).</param>
    /// <returns>Виняток, який обриває прогін.</returns>
    /// <remarks>
    /// ⛔ Повертає виняток, а не кидає його сам: інакше компілятор не бачив би,
    /// що виконання далі не йде, і за викликом лишалася б гілка «збір триває»,
    /// яку ніхто ніколи не виконає, — а такі гілки згодом починають правити
    /// всерйоз.
    ///
    /// ⚠ Покриття за ПРОЧИТАНІ до відмови інтервали пишеться. Викидати його
    /// разом із прогоном означало б збирати їх удруге після того, як облікові
    /// дані полагодять.
    ///
    /// ⚠ <c>CancellationToken.None</c> навмисно: журнал прогону має закритися
    /// навіть тоді, коли задачу вже скасували, — інакше прогін лишиться
    /// «Running» назавжди, і його чекатимуть замість того, щоб дивитися на
    /// джерело.
    /// </remarks>
    private async Task<Exception> FailAuthenticationAsync(
        long runId,
        int sourceEntityId,
        string sourceCode,
        IReadOnlyList<TimeInterval> covered,
        int retrieved,
        string? detail)
    {
        var message = Compose(CollectionFailure.AuthenticationRefused(sourceCode), detail);

        await store
            .WriteCoverageAsync(runId, sourceEntityId, covered, CancellationToken.None)
            .ConfigureAwait(false);

        // ⚠ U12: у журнал прогону — конверт (ключ `jobs.collectionAuthRefused`),
        // його розпізнає CollectionFailure.IsAuthenticationRefusal за ключем.
        await store
            .FinishRunAsync(
                runId,
                CollectionFailure.FailedStatus,
                retrieved,
                CollectionFailure.AuthenticationRefusedReason(
                    sourceCode, string.IsNullOrWhiteSpace(detail) ? null : Trim(detail)),
                CancellationToken.None)
            .ConfigureAwait(false);

        return new SourceAuthenticationException(
            AuthenticationRefused,
            message,
            new Dictionary<string, object?>
            {
                // ⚠ Лише Details несе ключ — `message` (вище) лишається текстом:
                // він іде в негайний алерт (`CollectionJob.AlertAuthenticationAsync`)
                // і в журнал задачі, а messageKey впливає лише на Detail
                // http-відповіді (ResolveGenericMessageAsync), не на ex.Message.
                ["messageKey"] = "err.ECR-INT-0502.authenticationRefused",
                ["sourceEntityId"] = sourceEntityId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sourceCode"] = sourceCode,
            });
    }

    /// <summary>
    /// Закриває прогін після непередбаченого винятку: покриття за ПОВНІСТЮ
    /// прочитане, статус і причина — у <c>itg.CollectionRun</c>, сам виняток — у лог.
    /// </summary>
    /// <param name="runId">Прогін збору.</param>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="covered">Повністю прочитані інтервали; <c>[]</c> — покриття вже писали.</param>
    /// <param name="status">Статус закриття.</param>
    /// <param name="retrieved">Скільки точок устигли записати.</param>
    /// <param name="message">Причина для журналу прогону — без стека (ФВ-6.11).</param>
    /// <param name="cause">Виняток, що обірвав прогін; стек іде лише в лог.</param>
    /// <remarks>
    /// ⚠ <c>CancellationToken.None</c> — з тієї ж причини, що в
    /// <see cref="FailAuthenticationAsync"/>: журнал має закритися й тоді,
    /// коли задачу вже скасували.
    /// <para>
    /// ⛔ Власна відмова закриття (база лежить) лише логується і НЕ підміняє
    /// первинного винятку: викликач кидає далі саме причину, а не наслідок.
    /// </para>
    /// </remarks>
    private async Task CloseAfterFailureAsync(
        long runId,
        int sourceEntityId,
        IReadOnlyList<TimeInterval> covered,
        string status,
        int retrieved,
        string message,
        Exception cause)
    {
        LogRunFailed(log, runId, sourceEntityId, status, cause);

        try
        {
            await store
                .WriteCoverageAsync(runId, sourceEntityId, covered, CancellationToken.None)
                .ConfigureAwait(false);

            await store
                .FinishRunAsync(runId, status, retrieved, message, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception closeFailure)
        {
            LogRunNotClosed(log, runId, sourceEntityId, closeFailure);
        }
    }

    /// <summary>Тип і найглибше повідомлення винятку — без стека.</summary>
    /// <remarks>
    /// ⚠ Найглибше: у <c>DbUpdateException</c> власний текст — «див. внутрішній
    /// виняток», і саме внутрішній каже, ЯКЕ обмеження порушено.
    /// </remarks>
    private static string Describe(Exception ex, long runId)
        => SafeErrorText.IsOwn(ex)
            ? $"{ex.GetType().Name}: {ex.Message}"
            : $"{ex.GetType().Name} ({SafeErrorText.CodeOf(ex)}); the details are in the server log for run {runId.ToString(CultureInfo.InvariantCulture)}";

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId} обірвано винятком; закривається як {Status}.")]
    private static partial void LogRunFailed(
        ILogger logger, long runId, int sourceEntityId, string status, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId} не вдалося закрити після збою — лишається Running.")]
    private static partial void LogRunNotClosed(
        ILogger logger, long runId, int sourceEntityId, Exception exception);

    /// <summary>Скільки символів тексту від адаптера входить у журнал прогону.</summary>
    /// <remarks>
    /// <c>itg.CollectionRun.ErrorMessage</c> — <c>nvarchar(2000)</c>. Причина
    /// відмови має вміститися РАЗОМ із нашим формулюванням, інакше запис
    /// обрізала б база, і обрізала б саме те, що ми додали.
    /// </remarks>
    private const int MaxDetailLength = 900;

    /// <summary>Наше формулювання плюс причина від джерела.</summary>
    private static string Compose(string message, string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return message;
        }

        var trimmed = detail.Length > MaxDetailLength ? detail[..MaxDetailLength] : detail;

        return $"{message} Причина від джерела: {trimmed}";
    }

    /// <summary>Що читати: запитаний діапазон плюс давніші прогалини — шматками (D-462).</summary>
    /// <returns>Інтервали для читання і скільки перших із них — шматки запитаного діапазону.</returns>
    /// <remarks>
    /// ⛔ Аудит I1-04: запитаний діапазон йде ПЕРШИМ, прогалини — за ним (давнє
    /// першим уже серед них). Покриття пишеться на сутність, тож атрибут, що
    /// стабільно відмовляє (видалений в AF, <c>ECR-INT-0503</c>/<c>0422</c>),
    /// тримає прогалину до 45 діб відкритою, і кожен прогін перечитує її для
    /// всіх атрибутів. Коли свіжий діапазон стояв останнім, послідовний адаптер
    /// (PiSqlClient) вичерпував ліміт прогону (<see cref="DefaultMaxRunDuration"/>)
    /// на прогалині, і нові дані ВСІХ атрибутів сутності не надходили зовсім.
    /// Прогалина від порядку не страждає: прочитане до обриву покривається
    /// (аудит B3), і наступний прогін продовжує з місця зупинки.
    /// <para>
    /// ⛔ D-462: і запитаний діапазон, і прогалини ріжуться на шматки <see cref="CollectionRunnerOptions.ChunkSize"/>
    /// за зростанням часу. Послідовний адаптер читає інтервал атрибут за атрибутом, а покриття рахується лише
    /// за прочитане ВСІМА атрибутами — річний інтервал п'ятдесяти тегів не покривався жодною хвилиною, доки
    /// його не дочитано цілком, і обрив годинником губив усе. Шматок — одиниця покриття й продовження.
    /// </para>
    /// </remarks>
    private async Task<(List<TimeInterval> Work, int Requested)> PlanAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var gaps = await catchUp
            .PlanAsync(sourceEntityId, fromUtc - CatchUpLookback, ct)
            .ConfigureAwait(false);

        // Запитаний діапазон читається ЗАВЖДИ, навіть якщо покриття за нього
        // вже є: джерело переписує значення заднім числом, і «вже збирали» не
        // означає «те саме число».
        var work = Chunks(new TimeInterval(fromUtc, toUtc), settings.ChunkSize).ToList();
        var requested = work.Count;

        work.AddRange(gaps
            .Where(g => g.From < fromUtc)
            .Select(g => new TimeInterval(g.From, g.To < fromUtc ? g.To : fromUtc))
            .Where(g => g.ToUtc > g.FromUtc)
            .SelectMany(g => Chunks(g, settings.ChunkSize)));

        return (work, requested);
    }

    /// <summary>Ріже інтервал на шматки не довші за <paramref name="size"/>; <c>null</c> — інтервал цілком.</summary>
    /// <param name="interval">Інтервал.</param>
    /// <param name="size">Довжина шматка.</param>
    /// <returns>Шматки за зростанням часу, без проміжків і перекриттів.</returns>
    /// <remarks>
    /// ⚠ Межі шматків — від ПОЧАТКУ інтервалу, а не вирівняні на добу: продовження (D-462) стартує з довільної
    /// мітки, і вирівнювання дало б перший шматок-обрізок без жодної користі.
    /// </remarks>
    internal static IEnumerable<TimeInterval> Chunks(TimeInterval interval, TimeSpan? size)
    {
        if (size is not { } step || step <= TimeSpan.Zero || interval.ToUtc - interval.FromUtc <= step)
        {
            yield return interval;
            yield break;
        }

        for (var start = interval.FromUtc; start < interval.ToUtc; start += step)
        {
            var end = interval.ToUtc - start > step ? start + step : interval.ToUtc;
            yield return new TimeInterval(start, end);
        }
    }

    /// <summary>Запам'ятовує мітки сторінки, якщо шматок підлягає видаленню зниклих точок (D-462).</summary>
    /// <param name="state">Курсор атрибута в шматку.</param>
    /// <param name="points">Сира сторінка — разом із точками, які попередня сторінка вже віддала.</param>
    /// <param name="interval">Шматок.</param>
    /// <param name="window">Запитаний діапазон прогону.</param>
    private void Track(PathCursor state, IReadOnlyList<SourceDataPoint> points, TimeInterval interval, TimeInterval window)
    {
        if (!settings.DeleteMissingPoints || state.Untracked || !InWindow(interval, window))
        {
            return;
        }

        state.Seen ??= [];

        foreach (var point in points)
        {
            state.Seen.Add(point.Timestamp);

            // ⛔ Аудит 31.10 (G1): мітка ПОЗА запитаним шматком [from, to) — ознака, що джерело віддає час в іншій
            // шкалі (RTQP без поясу, переозначений як UTC, а насправді місцевий): тоді «чого немає серед міток» —
            // не те, чого немає в PI, і видалення стирало б незачеплену частину кожного шматка щопрогону. Саме
            // тлумачення поясу не змінюється — лише видалення за такий шматок не ведеться.
            if (point.Timestamp < interval.FromUtc || point.Timestamp >= interval.ToUtc)
            {
                state.RemovalUnsafe ??= "outOfChunk";
            }
        }

        // ⚠ Запобіжник пам'яті, а не правило: шматок, у якому атрибут має понад стелю міток, видаленню не
        // підлягає зовсім (краще зайва точка, ніж набір міток на сотні мегабайт).
        if (state.Seen.Count > CollectionRunnerOptions.MaxTrackedTimestamps)
        {
            state.Seen = null;
            state.Untracked = true;
        }
    }

    /// <summary>Шматок лежить у ЗАПИТАНОМУ діапазоні прогону (вікні), а не в прогалині наздоганяння.</summary>
    private static bool InWindow(TimeInterval interval, TimeInterval window)
        => interval.FromUtc >= window.FromUtc && interval.ToUtc <= window.ToUtc;

    /// <summary>
    /// Видаляє сирі точки атрибута, яких джерело за ПОВНІСТЮ прочитаний шматок вікна більше не віддає (D-462).
    /// </summary>
    /// <param name="runId">Прогін.</param>
    /// <param name="sourceEntityId">Сутність.</param>
    /// <param name="state">Курсор атрибута: шматок дочитано, мітки — у <see cref="PathCursor.Seen"/>.</param>
    /// <param name="interval">Шматок.</param>
    /// <param name="window">Запитаний діапазон прогону.</param>
    /// <param name="pausedPaths">Атрибути на паузі — їхніх точок цей прогін не писав і не видаляє.</param>
    /// <returns>Скільки точок видалено.</returns>
    /// <remarks>
    /// ⛔ Видаляється ЛИШЕ за шматок, який атрибут дочитав до кінця без жодної відмови (виклик — з гілки
    /// «хвоста немає»: жодної помилки транспорту, відмови, часткової відмови чи обриву годинником) і лише у вікні
    /// (запитаний діапазон). Успішна ПОРОЖНЯ відповідь — теж відповідь (рішення власника продукту, D-462):
    /// видаляються всі наші точки шматка, а кількість видаленого — у журнал (Information), щоб мовчазний збій
    /// архіву було видно. Помилка порожнечею не вважається ніколи — до цієї гілки вона не доходить.
    /// <para>
    /// ⚠ Наслідки — тим самим шляхом, що й будь-яка зміна сирого шару: матеріалізація перерахує період (вікно
    /// матеріалізації містить вікно збору), патчер не чіпає правок людини, закритих періодів і поданих аркушів, а
    /// перерахунок ставить <c>ICalculationTrigger</c>, лише якщо число в комірці справді змінилося.
    /// </para>
    /// </remarks>
    private async Task<int> RemoveMissingAsync(
        long runId, int sourceEntityId, PathCursor state, TimeInterval interval, TimeInterval window,
        HashSet<string> pausedPaths)
    {
        if (state.Seen is not { } seen || pausedPaths.Contains(state.Path) || !InWindow(interval, window))
        {
            return 0;
        }

        state.Seen = null;

        if (state.RemovalUnsafe is { } unsafeReason)
        {
            state.RemovalUnsafe = null;
            LogRemovalSkipped(log, runId, sourceEntityId, state.Path, unsafeReason, interval.FromUtc, interval.ToUtc);
            return 0;
        }

        // ⚠ Без токена прогону: видалення — одна коротка інструкція під локом таблиці, мітки вже прочитано, і
        // обрив посеред означав би лише повтор наступного разу.
        var removed = await store
            .DeleteMissingRawPointsAsync(
                sourceEntityId, state.Path, interval.FromUtc, interval.ToUtc, seen, CancellationToken.None)
            .ConfigureAwait(false);

        if (removed > 0)
        {
            LogPointsRemoved(log, runId, sourceEntityId, state.Path, removed, interval.FromUtc, interval.ToUtc);
        }

        return removed;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId}: зниклі точки атрибута {SourcePath} за [{FromUtc}, {ToUtc}) НЕ видалено — відповідь не доводить відсутності ({Reason}: outOfChunk — мітка поза шматком, ймовірно зсув поясу; secondary — запасна адреса, Collection:DeleteMissingOnSecondary; unreliable — пропущені чи лише помилкові елементи). Прочитане збережено (D-462, аудит 31.10).")]
    private static partial void LogRemovalSkipped(
        ILogger logger, long runId, int sourceEntityId, string sourcePath, string reason, DateTime fromUtc, DateTime toUtc);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId}: {Removed} сирих точок атрибута {SourcePath} видалено — джерело за [{FromUtc}, {ToUtc}) їх більше не віддає (D-462).")]
    private static partial void LogPointsRemoved(
        ILogger logger, long runId, int sourceEntityId, string sourcePath, int removed, DateTime fromUtc, DateTime toUtc);

    /// <summary>Читає один інтервал одного атрибута, перетворюючи відмову на результат.</summary>
    /// <remarks>
    /// ⚠ Виняток джерела гаситься тут і лише тут. Вище він означав би, що
    /// недоступність AF валить усю задачу — і разом із нею інтервали, які
    /// прочиталися.
    /// </remarks>
    private async Task<ReadOutcome> ReadAsync(
        IExternalDataSource adapter,
        int dataSourceId,
        int sourceEntityId,
        string path,
        TimeInterval interval,
        IReadOnlyDictionary<string, string> elementIds,
        CancellationToken ct)
    {
        var request = new CollectionRequest(
            dataSourceId, sourceEntityId, path, interval.FromUtc, interval.ToUtc, MaxPointsPerRequest)
        {
            ElementId = elementIds.GetValueOrDefault(path),
        };

        try
        {
            // ⛔ source-test-hang: драйвер ODBC (PI SQL Client) на напіввідкритому сокеті не виконує ні CommandTimeout,
            // ні скасування токена — без WaitAsync годинник прогону (watchdog, ліміт прогону) спрацьовував би, лише коли
            // стек TCP Windows закриє сокет (хвилини). Покинуте читання адаптер закриває сам: токен уже скасовано, і
            // з'єднання не повертається в оренду (ConnectionSlot).
            return new ReadOutcome(
                await adapter.ReadAsync(request, ct).WaitAsync(ct).ConfigureAwait(false), null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SourceAuthenticationException ex)
        {
            // ⛔ Відмова в автентифікації НЕ зводиться до «джерело недоступне»
            // (`H-20`). Саме тут її раніше й губили: гілка нижче гасила будь-який
            // виняток у звичайний збій, після якого прогін ішов у наздоганяння
            // і завершувався успішно.
            return new ReadOutcome(null, ex.ErrorCode, ex.Message, Unauthorized: true);
        }
        catch (Exception ex)
        {
            return Refused(ex);
        }
    }

    /// <summary>Відмова адаптера — результатом читання, з класифікацією за типом винятку.</summary>
    /// <remarks>
    /// ⛔ Виняток із кодом каталогу (<see cref="EcrException"/>,
    /// <see cref="DomainException"/>) зберігає ВЛАСНИЙ код, ключ
    /// (<c>Details["messageKey"]</c>) і параметри. Раніше будь-який виняток
    /// ставав <c>ECR-INT-0503</c> з реченням адаптера: «дані джерела
    /// нечитабельні» (<c>ECR-INT-0422</c> <c>.timestampUnreadable</c>, HSE301 A7)
    /// видавалося за «джерело недоступне», а причина йшла українським
    /// реченням на будь-якій мові інтерфейсу.
    /// <para>
    /// Лише сирі винятки транспорту (<see cref="HttpRequestException"/>,
    /// <c>SqlException</c>, тайм-аут тощо) — <c>ECR-INT-0503</c>, як і раніше.
    /// Текст — без стека (ФВ-6.11): він іде в <c>itg.CollectionRun</c>, а цей
    /// журнал видно в інтерфейсі обслуговування.
    /// </para>
    /// </remarks>
    private ReadOutcome Refused(Exception ex) => ex switch
    {
        SourceAuthenticationException auth => new ReadOutcome(null, auth.ErrorCode, auth.Message, Unauthorized: true),
        EcrException coded when IsCatalogCode(coded.ErrorCode)
            => new ReadOutcome(null, coded.ErrorCode, coded.Message, Reason: CodedReason(coded.Details, coded.Message)),
        DomainException coded when IsCatalogCode(coded.ErrorCode)
            => new ReadOutcome(null, coded.ErrorCode, coded.Message, Reason: CodedReason(coded.Details, coded.Message)),
        _ => UnexpectedSourceOutcome(ex),
    };

    /// <summary>
    /// Сирий виняток транспорту: <see cref="ReadOutcome.Message"/> лишається англійським текстом для журналу, а причина
    /// для читача — КЛЮЧ каталогу (b29, adapters-language): раніше цей текст їхав у <c>jobs.collectionSourceError</c>
    /// параметром <c>detail</c> як є, тобто англійською в російському чи казахському інтерфейсі.
    /// </summary>
    private ReadOutcome UnexpectedSourceOutcome(Exception ex)
    {
        var message = UnexpectedSourceFailure(ex, out var correlationId);

        // Власний виняток продукту (без коду каталогу) несе власний текст розробника — він іде як є (`SourceDetail`).
        JobProgressMessageEnvelope? reason = ex switch
        {
            HttpRequestException { StatusCode: { } status }
                => Reason("jobs.collectionSourceHttp", ("status", Number((int)status)), ("correlation", correlationId)),
            _ when SafeErrorText.IsOwn(ex) => null,
            _ when SafeErrorText.IsDatabaseError(ex)
                => Reason("jobs.collectionSourceDatabase", ("correlation", correlationId)),
            _ => Reason("jobs.collectionSourceUnexpected", ("code", SafeErrorText.CodeOf(ex)), ("correlation", correlationId)),
        };

        return new ReadOutcome(null, SourceUnavailable, message, Reason: reason);
    }

    /// <summary>
    /// Правило, що зупинило прогін: з ключем каталогу в <c>Details</c> — вкладена причина мовою читача
    /// (<c>jobs.collectionRuleFailedKeyed</c>); без ключа — речення винятку як є (<c>jobs.collectionRuleFailed</c>, старі рядки).
    /// </summary>
    private static JobProgressMessageEnvelope RuleFailedReason(BusinessRuleException ex)
        => ex.Details?.GetValueOrDefault("messageKey") is string { Length: > 0 }
            ? Reason("jobs.collectionRuleFailedKeyed", ("code", ex.ErrorCode)) with { Inner = CodedReason(ex.Details, ex.Message) }
            : Reason("jobs.collectionRuleFailed", ("code", ex.ErrorCode), ("error", Trim(ex.Message)));

    /// <summary>
    /// Причина збою прогону: власний виняток — його текст (<paramref name="ownKey"/>, параметр <c>error</c>); решта —
    /// ключ <paramref name="internalKey"/> із типом, кодом і номером прогону (текст винятку в журнал сервера, ФВ-6.11).
    /// </summary>
    private static JobProgressMessageEnvelope FailureReason(string ownKey, string internalKey, Exception ex, long runId)
        => SafeErrorText.IsOwn(ex)
            ? Reason(ownKey, ("error", Trim(Describe(ex, runId))))
            : Reason(
                internalKey, ("type", ex.GetType().Name), ("code", SafeErrorText.CodeOf(ex)),
                ("run", runId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Текст відмови сирого винятку транспорту — без його <c>Message</c>.</summary>
    /// <remarks>
    /// ⛔ SEC (TIER2): <c>Message</c> винятку транспорту (<c>HttpRequestException</c>,
    /// <c>SqlException</c>, <c>SocketException</c>) називає хост, порт, URL, сервер; він
    /// лягав у <c>itg.CollectionRun.ErrorMessage</c>, прогрес і далі до клієнта та
    /// сповіщень. Тепер: код відповіді HTTP (якщо є) або код каталогу плюс кореляція;
    /// повний виняток — у журналі сервера за тією ж кореляцією.
    /// </remarks>
    private string UnexpectedSourceFailure(Exception ex, out string correlationId)
    {
        correlationId = SafeErrorText.NewCorrelationId();
        LogSourceReadFailed(log, correlationId, ex);

        return ex is HttpRequestException { StatusCode: { } status }
            ? $"The source answered HTTP {(int)status} (correlation {correlationId})."
            : SafeErrorText.For(ex, correlationId, "the source request");
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CollectionRunner: джерело відмовило несподіваним винятком; кореляція {CorrelationId}.")]
    private static partial void LogSourceReadFailed(ILogger logger, string correlationId, Exception exception);

    /// <summary>Код каталогу помилок: <c>ECR-&lt;ОБЛАСТЬ&gt;-&lt;NNNN&gt;</c>.</summary>
    private static bool IsCatalogCode(string? code)
        => code is not null && CatalogCode().IsMatch(code);

    [System.Text.RegularExpressions.GeneratedRegex(@"^ECR-[A-Z]+-\d{4}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex CatalogCode();

    /// <summary>
    /// Причина відмови з кодом каталогу: ключ адаптера й підстановки; без ключа — речення як є.
    /// </summary>
    /// <remarks>
    /// ⚠ Параметри — рядками, кожен не довший за <see cref="MaxParamLength"/>:
    /// причина лягає і в <c>ErrorMessage</c> прогону, і в <c>Details</c> події
    /// (<c>nvarchar(1000)</c>).
    /// </remarks>
    private static JobProgressMessageEnvelope? CodedReason(IReadOnlyDictionary<string, object?>? details, string message)
    {
        if (details?.GetValueOrDefault("messageKey") is not string { Length: > 0 } key)
        {
            return SourceDetail(message);
        }

        var parameters = details
            .Where(d => d.Key != "messageKey" && d.Value is not null)
            .ToDictionary(
                d => d.Key,
                d => JobProgressMessageCodec.Shorten(
                    Convert.ToString(d.Value, CultureInfo.InvariantCulture) ?? string.Empty, MaxParamLength),
                StringComparer.Ordinal);

        return new JobProgressMessageEnvelope(key, parameters.Count == 0 ? null : parameters);
    }

    /// <summary>Стеля одного параметра причини від адаптера.</summary>
    private const int MaxParamLength = 200;

    /// <summary>
    /// Відмова ДАНИХ, а не джерела: код каталогу, що не є ні недоступністю
    /// (<c>0503</c>), ні автентифікацією (<c>0502</c>), і власна причина-ключ.
    /// </summary>
    /// <remarks>
    /// ⚠ Недоступне джерело — затримка (ФВ-11.3), вона минає сама й подією в
    /// журналі покриття не є; нечитабельні дані самі не минуть.
    /// </remarks>
    private static bool IsDataRefusal(ReadOutcome outcome)
        => outcome is { Collected: null, Unauthorized: false, Reason: not null, ErrorCode: { } code }
           && code != SourceUnavailable
           && code != AuthenticationRefused;

    /// <summary>
    /// Перевіряє одиниці й зберігає точки. Мапінг, чия одиниця змінилася,
    /// стає на паузу з позначкою, а його точки не пишуться (ФВ-16.9).
    /// </summary>
    /// <remarks>
    /// ⛔ Зупиняється МАПІНГ, а не прогін: раніше `ECR-INT-0422` валив увесь
    /// збір сутності, і атрибути з правильною одиницею теж лишалися без даних.
    /// Мовчазної конверсії як не було, так і немає — жодна точка зміненого
    /// атрибута не пишеться, доки людина не вирішить.
    /// </remarks>
    private async Task<SaveOutcome> SaveAsync(
        long runId,
        int sourceEntityId,
        IReadOnlyList<SourceDataPoint> points,
        IReadOnlyList<EntityFieldMap> maps,
        UnitCatalogSnapshot units,
        HashSet<string> pausedPaths,
        CancellationToken ct)
    {
        if (points.Count == 0)
        {
            return new SaveOutcome(0, null, null);
        }

        JobProgressMessageEnvelope? unitChange = null;

        foreach (var point in points)
        {
            var map = maps.FirstOrDefault(
                m => string.Equals(m.SourceField, point.SourcePath, StringComparison.OrdinalIgnoreCase));

            if (map is null
                || pausedPaths.Contains(map.SourceField)
                || SourceUnitConverter.IsDeclaredUnit(map.SourceUnitId, point.SourceUnitSymbol, units))
            {
                continue;
            }

            var actualCode = point.SourceUnitSymbol!;
            // ⛔ Z2-02: символ PI (`Sm3/d`) → одиниця довідника тим самим правилом, що й перевірка вище: інакше пауза
            // не знала б нової одиниці, і прийняти її без вибору вручну було б неможливо (`pendingUnitNotInCatalog`).
            int? actualId = BoundaryUnitConversion.ResolveSourceSymbol(actualCode, units)?.Id;

            await store
                .PauseForSourceUnitChangeAsync(map.Id, actualCode, actualId, ct)
                .ConfigureAwait(false);

            pausedPaths.Add(map.SourceField);
            unitChange ??= Reason(
                "jobs.collectionUnitChanged",
                ("path", map.SourceField),
                ("actual", actualCode),
                ("declared", map.SourceUnitId?.ToString(CultureInfo.InvariantCulture) ?? "—"));
        }

        var accepted = pausedPaths.Count == 0
            ? points
            : points.Where(p => !pausedPaths.Contains(p.SourcePath)).ToList();

        var written = accepted.Count == 0
            ? 0
            : await store.UpsertRawPointsAsync(runId, sourceEntityId, accepted, ct).ConfigureAwait(false);

        // Мітка — з того, що пішло в сховище; без записаного матеріалізувати нема чого.
        return new SaveOutcome(written, unitChange, written > 0 ? accepted.Min(p => p.Timestamp) : null);
    }

    /// <summary>
    /// Точки сторінки без тих, що попередня сторінка вже віддала (межа ≥).
    /// </summary>
    /// <param name="points">Сторінка в порядку джерела.</param>
    /// <param name="carried">Скільки точок з кожною міткою ≥ курсора вже прочитано.</param>
    /// <remarks>
    /// ⚠ Відкидається рівно стільки перших точок із міткою, скільки їх уже
    /// прочитано, — не «всі з цією міткою»: точки з однаковою міткою, що не
    /// влізли в попередній батч, ідуть після прочитаних і мають лишитися.
    /// </remarks>
    private static IReadOnlyList<SourceDataPoint> Fresh(
        IReadOnlyList<SourceDataPoint> points, Dictionary<DateTime, int> carried)
    {
        if (carried.Count == 0)
        {
            return points;
        }

        var left = new Dictionary<DateTime, int>(carried);
        var fresh = new List<SourceDataPoint>(points.Count);

        foreach (var point in points)
        {
            if (left.TryGetValue(point.Timestamp, out var skip) && skip > 0)
            {
                left[point.Timestamp] = skip - 1;
                continue;
            }

            fresh.Add(point);
        }

        return fresh;
    }

    /// <summary>Скільки точок із кожною міткою ≥ <paramref name="cursor"/> є на сторінці.</summary>
    /// <remarks>
    /// Рахується за СИРОЮ сторінкою, разом із відкинутими дублями: вони теж
    /// лежать у ≥ курсора і наступна сторінка поверне їх знову.
    /// </remarks>
    private static Dictionary<DateTime, int> Carried(IReadOnlyList<SourceDataPoint> points, DateTime cursor)
    {
        var carried = new Dictionary<DateTime, int>();

        foreach (var point in points)
        {
            if (point.Timestamp >= cursor)
            {
                carried[point.Timestamp] = carried.GetValueOrDefault(point.Timestamp) + 1;
            }
        }

        return carried;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    /// <summary>Підсумок збереження батча.</summary>
    /// <param name="Written">Скільки точок записано.</param>
    /// <param name="UnitChange">Причина-конверт про зміну одиниці; <c>null</c> — не було.</param>
    /// <param name="Earliest">Найраніша мітка записаних точок; <c>null</c> — нічого не записано.</param>
    private sealed record SaveOutcome(int Written, JobProgressMessageEnvelope? UnitChange, DateTime? Earliest);

    /// <summary>Атрибути, які читаємо для сутності.</summary>
    /// <remarks>
    /// Мапінги полів задають, ЩО саме читати. Якщо їх немає, читається сама
    /// сутність — це нормальний випадок для одноатрибутного тега.
    /// <para>
    /// ⛔ FEATURE-PI-DATA-FLOW §2.9: сутність, збережена пласким каталогом, має код <c>0001|Name_En</c> і шлях
    /// <c>0001</c> (ім'я елемента) — шлях давав пару (0001, 0001) → 0 точок. Шлях без <c>|</c>, що є префіксом
    /// коду до <c>|</c>, — це шлях елемента, а адреса атрибута — код.
    /// </para>
    /// <para>
    /// PI-FLOW-C: види, що не є атрибутами (шаблон елементів, вʼюха, шаблон подій, атрибут шаблону подій), БЕЗ
    /// мапінгів точками не збираються — порожньо. ⛔ Огляд #1092: мапінги — першими і за будь-якого виду: задача
    /// збору запускає цей прогін для шаблону подій саме тоді, коли мапінги Є, і вид перед ними губив точки мовчки.
    /// </para>
    /// <para>
    /// ⛔ Огляд #1092: шлях, що починається з <c>?</c>, — навігаційний токен каталогу (<c>?element=ID</c>,
    /// <c>?template=…</c>; <c>?</c> заборонений в іменах AF), а не адреса: його немає (рядки, збережені до
    /// виправлення клієнта, читаються за кодом — для елемента це його ім'я).
    /// </para>
    /// </remarks>
    internal static List<string> Paths(SourceEntity entity, IReadOnlyList<EntityFieldMap> maps)
    {
        if (maps.Count > 0)
        {
            return [.. maps.Select(m => m.SourceField)];
        }

        if (entity.Kind is SourceEntityKind.ElementTemplate or SourceEntityKind.TemplateView
            or SourceEntityKind.EventTemplate or SourceEntityKind.EventTemplateAttribute)
        {
            return [];
        }

        var entityPath = entity.EntityPath is { } raw && raw.StartsWith('?') ? null : entity.EntityPath;

        if (entityPath is { } path
            && !path.Contains('|', StringComparison.Ordinal)
            && entity.Code.StartsWith(path + "|", StringComparison.Ordinal))
        {
            return [entity.Code];
        }

        return [entityPath ?? entity.Code];
    }

    /// <summary>
    /// <see cref="Paths"/> + PI-FLOW-C (DESIGN §1a): атрибут шаблону без мапінгів (<c>шаблон|атрибут</c>) адаптер
    /// розгортає на <c>елемент|атрибут</c> кожного елемента шаблону; сирі ключі — <c>елемент|атрибут</c>.
    /// </summary>
    internal static async Task<List<string>> PathsAsync(
        IExternalDataSource adapter, SourceEntity entity, IReadOnlyList<EntityFieldMap> maps, CancellationToken ct)
        => (await AddressesAsync(adapter, entity, maps, ct).ConfigureAwait(false)).Paths;

    /// <summary>
    /// ✎ all1217-pi-data-flow: адреси збору + ID елемента AF кожної адреси (де відомий). Імена елементів AF НЕ унікальні
    /// (живе джерело: два «1300-EDV-001» у різних гілках) — адаптер читає за ID, коли він є
    /// (<see cref="CollectionRequest.ElementId"/>); ім'я в адресі лишається для показу й природного ключа точки.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>елемент / атрибут елемента з <see cref="SourceElementIdState.Resolved"/> — ID сутності для кожної адреси, чий
    /// елемент — <see cref="SourceEntity.ElementName"/>;</item>
    /// <item><see cref="SourceElementIdState.Ambiguous"/> — відмова <c>ECR-INT-0422</c> (<c>elementAmbiguous</c>): система не
    /// вгадує, котрий із однойменних елементів мався на увазі; адміністратор обирає в переліку звірки;</item>
    /// <item>атрибут шаблону — розгортання з ID кожного елемента; однойменні елементи шаблону отримують різні адреси
    /// <c>ім'я{ID}|атрибут</c> (<c>{}</c> заборонені в іменах AF — збігу зі справжнім ім'ям немає), а не зливаються в одну.</item>
    /// </list>
    /// </remarks>
    /// <param name="adapter">Адаптер джерела.</param>
    /// <param name="entity">Сутність збору.</param>
    /// <param name="maps">Мапінги сутності.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="keyStore">
    /// ✎ огляд L #1312 MED-2: пам'ять виданих адрес; <c>null</c> — без пам'яті (однойменні — усі <c>ім'я{ID}</c>).
    /// </param>
    /// <param name="sourceEntityId">Сутність, чиї адреси памʼятаються.</param>
    internal static async Task<(List<string> Paths, IReadOnlyDictionary<string, string> ElementIds)> AddressesAsync(
        IExternalDataSource adapter, SourceEntity entity, IReadOnlyList<EntityFieldMap> maps, CancellationToken ct,
        ISourceElementKeyStore? keyStore = null, int sourceEntityId = 0)
    {
        var paths = Paths(entity, maps);
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (entity.AddressesElement && entity.ElementIdState == SourceElementIdState.Ambiguous)
        {
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                $"Ім'я елемента «{entity.ElementName}» неоднозначне в джерелі: оберіть елемент у звірці ID.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ElementAmbiguousKey,
                    ["element"] = entity.ElementName,
                });
        }

        if (entity.Kind != SourceEntityKind.TemplateAttribute || maps.Count > 0)
        {
            if (entity.AddressesElement && entity.ElementIdState == SourceElementIdState.Resolved
                && entity.ExternalElementId is { } id)
            {
                foreach (var path in paths.Where(p => string.Equals(ElementOf(p), entity.ElementName, StringComparison.OrdinalIgnoreCase)))
                {
                    ids[path] = id;
                }
            }

            return (paths, ids);
        }

        // ✎ огляд L #1312 MED-2: видані адреси (адреса → ID елемента) — ключ точки не переїжджає, коли в AF зʼявляється
        // однойменний елемент; нові видачі запамʼятовуються до читання значень.
        IReadOnlyDictionary<string, string> owners = keyStore is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : await keyStore.GetElementKeysAsync(sourceEntityId, ct).ConfigureAwait(false);
        var issued = new List<SourceElementAddress>();

        var expanded = new List<string>();
        foreach (var path in paths)
        {
            var addresses = adapter is ITemplateElementExpansionSource withIds
                ? await withIds.ExpandTemplateAttributeElementsAsync(entity.DataSourceId, path, owners, ct).ConfigureAwait(false)
                : [.. (await adapter.ExpandTemplateAttributeAsync(entity.DataSourceId, path, ct).ConfigureAwait(false))
                    .Select(p => new SourceElementAddress(p, null))];

            issued.AddRange(addresses.Where(a => a.ElementId is not null && !owners.ContainsKey(a.Path)));

            foreach (var address in addresses)
            {
                if (expanded.Contains(address.Path, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                expanded.Add(address.Path);
                if (address.ElementId is { } elementId)
                {
                    ids[address.Path] = elementId;
                }
            }
        }

        if (keyStore is not null && issued.Count > 0)
        {
            await keyStore.AddElementKeysAsync(sourceEntityId, issued, ct).ConfigureAwait(false);
        }

        return (expanded, ids);
    }

    /// <summary>Ключ відмови: ім'я елемента неоднозначне (<see cref="SourceElementIdState.Ambiguous"/>).</summary>
    public const string ElementAmbiguousKey = "err.ECR-INT-0422.elementAmbiguous";

    /// <summary>Елемент адреси <c>елемент|атрибут</c> (або вся адреса без <c>|</c>).</summary>
    /// <remarks>
    /// ✎ огляд L #1312 MED-2 (аудит споживачів): суфікс <c>{ID}</c> тут НАВМИСНО не зрізається — адреса <c>ім'я{ID}|атрибут</c>
    /// несе власний ID (<c>PiSqlClientElementIds.RequestElementId</c>), і ID сутності не має його перекрити. Читання імені —
    /// <c>PiSqlClientDataSource.Split</c> / <c>ElementNameOf</c>.
    /// </remarks>
    private static string ElementOf(string path)
    {
        var split = path.IndexOf('|', StringComparison.Ordinal);
        return split > 0 ? path[..split] : path;
    }

    private static int Percent(int done, int total)
        => total <= 0 ? 100 : Math.Clamp(done * 100 / total, 0, 99);

    /// <summary>Джерело недоступне з однієї з трьох причин — кожна свій <c>messageKey</c>.</summary>
    /// <param name="message">Запасне речення сервера (журнал; резолвер підміняє його клієнту).</param>
    /// <param name="sourceEntityId">Сутність джерела, що запустила прогін.</param>
    /// <param name="messageKey">Ключ каталогу — той самий факт незалежно від того, ЩО саме недоступне.</param>
    /// <param name="extra">Додаткова підстановка (`dataSourceId`/`transport`) — сирим рядком.</param>
    private static BusinessRuleException Unavailable(
        string message, int sourceEntityId, string messageKey, (string Key, string Value)? extra = null)
    {
        var details = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["messageKey"] = messageKey,
            ["sourceEntityId"] = sourceEntityId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        if (extra is { } pair)
        {
            details[pair.Key] = pair.Value;
        }

        return new(SourceUnavailable, message, details);
    }

    /// <summary>Результат однієї спроби читання.</summary>
    /// <param name="Collected">Прочитане; <c>null</c> — джерело відмовило.</param>
    /// <param name="ErrorCode">Код відмови; <c>null</c> — відмови не було.</param>
    /// <param name="Message">Текст відмови — без стека (ФВ-6.11).</param>
    /// <param name="Unauthorized">
    /// <c>true</c> — джерело відмовило в автентифікації (<c>H-20</c>): такий
    /// збій не йде в наздоганяння і не повторюється.
    /// </param>
    /// <param name="Reason">
    /// Причина відмови з кодом каталогу — ключ і параметри адаптера
    /// (<see cref="CodedReason"/>); <c>null</c> — сирий виняток або відмови не було.
    /// </param>
    /// <remarks>
    /// ⚠ Поле зветься <c>Collected</c>, а не <c>Result</c>, свідомо:
    /// архітектурне правило 5 забороняє блокувальні <c>.Result</c> і шукає їх
    /// текстом. Властивість із такою назвою робила б правило шумним — а
    /// правило, яке звикли гасити винятками, перестає ловити справжні випадки.
    /// </remarks>
    private sealed record ReadOutcome(
        CollectionResult? Collected,
        string? ErrorCode,
        string? Message,
        bool Unauthorized = false,
        JobProgressMessageEnvelope? Reason = null);
}

using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using Quartz.Impl.Matchers;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Реалізація <see cref="IBackgroundJobScheduler"/> на Quartz (Apache-2.0).
/// </summary>
/// <remarks>
/// Порт існує саме для того, щоб заміна на Hangfire коштувала день, якщо ІБ
/// погодить LGPL (D-09). Тому специфіка Quartz не має протікати назовні.
///
/// ⚠ <paramref name="schedulerFactory"/> необов'язковий, і це не зручність.
/// Поки планувальник не піднято, реалізація має **існувати і бути
/// зареєстрованою**: без неї не резолвиться <c>RecalculateDocumentHandler</c>,
/// без нього не створюється <c>DocumentsController</c>, і <c>500</c>
/// отримують ВСІ його ендпоінти — включно з поданням, яке черги не потребує
/// взагалі. Одна відсутня реєстрація вимикала цілий контролер, і побачити це
/// можна було лише на живому запиті.
///
/// Тому без фабрики методи черги відмовляють зрозуміло — <c>ECR-SYS-0503</c>, —
/// а все, що черги не потребує, працює.
/// <para>
/// ⛔ <paramref name="scopes"/> (N-5) — КОРЕНЕВА фабрика scope. Планувальник у застосунку
/// scoped (прогрес живе на <c>DbContext</c> запиту), а відкладена перепостановка після
/// злиття спрацьовує, коли запит давно завершився і його scope знищено. Тому замикання
/// перепостановки бере СВІЙ scope, а не тримає планувальник запиту. Без фабрики (юніт-тести,
/// ручна збірка) — стара поведінка: замикання тримає цей екземпляр.
/// </para>
/// </remarks>
public sealed partial class QuartzJobScheduler(
    ISchedulerFactory? schedulerFactory = null,
    IJobProgressStore? progress = null,
    Ecr.Domain.Abstractions.IClock? clock = null,
    ICorrelationIdAccessor? correlation = null,
    Microsoft.Extensions.Logging.ILogger<QuartzJobScheduler>? logger = null,
    IServiceScopeFactory? scopes = null,
    QuartzDelayedJobStore? delayed = null) : IBackgroundJobScheduler
{
    private const string UnavailableCode = "ECR-SYS-0503";

    /// <summary>Fallback text of the refusal (the key <c>err.ECR-SYS-0503.schedulerNotConfigured</c> carries the sentence of the reader).</summary>
    private const string UnavailableMessage =
        "Background jobs are not configured yet: the scheduler is not started (D-09). The operation needs the queue and is unavailable.";

    /// <summary>
    /// Message of the job status while there is no scheduler: an envelope of a catalogue key, read in the language of the reader.
    /// </summary>
    private static readonly string UnavailableStatusMessage =
        Ecr.Application.Errors.StoredMessage.Encode("jobs.schedulerUnavailable");

    /// <summary>Ключ, під яким payload лежить у <c>JobDataMap</c>.</summary>
    /// <remarks>
    /// Payload кладеться **рядком JSON**, а не об'єктом: Quartz серіалізує
    /// <c>JobDataMap</c> у сховище, і довільний тип там або не серіалізується
    /// зовсім, або серіалізується так, що після оновлення збірки не читається.
    /// </remarks>
    public const string PayloadKey = "ecr.payload";

    /// <summary>Ключ коду задачі — за ним прогрес зіставляється з типом.</summary>
    public const string JobCodeKey = "ecr.jobCode";

    /// <summary>Мітка часу постановки в чергу, у тиках UTC (<c>ФВ-12.2</c>).</summary>
    public const string EnqueuedAtKey = "ecr.enqueuedAtTicks";

    /// <summary>
    /// Ключ лічильника спроб — у <c>JobDataMap</c> ТРИҐЕРА, не задачі (D-134,
    /// №11 T10 #40).
    /// </summary>
    /// <remarks>
    /// ⚠ Саме триґера. <see cref="QuartzJobAdapter"/> не позначений
    /// <c>[PersistJobDataAfterExecution]</c> — зміна <c>JobDetail.JobDataMap</c>
    /// усередині <c>Execute</c> ніде не зберігається, і наступний прогін читав
    /// би той самий «0» знову й знову. Дані триґера, навпаки, задаються ПРИ
    /// ЙОГО СТВОРЕННІ — новий триґер на ретрай несе вже інкрементоване
    /// значення.
    /// </remarks>
    public const string RetryAttemptKey = "ecr.retryAttempt";

    /// <summary>
    /// Ключ ознаки "поставлено через <see cref="ScheduleAsync{TJob}"/>" —
    /// за ним <see cref="QuartzJobAdapter"/> вирішує, чи брати
    /// міжінстансовий лок (Q-223, `Jobs`-секція).
    /// </summary>
    /// <remarks>
    /// ⚠ Саме тут, а не прапорцем від викликача: `ScheduleAsync` — ЄДИНИЙ
    /// метод цього класу з крон-виразом у сигнатурі, тобто єдиний, що
    /// реєструє job окремо на КОЖНОМУ інстансі під тим самим детермінованим
    /// ключем. `EnqueueAsync`/`EnqueueExclusiveAsync` ставлять job з
    /// унікальним (GUID) ключем у ВЛАСНИЙ `in-memory`-планувальник
    /// інстансу, що його викликав, — інші інстанси про неї не знають
    /// узагалі, тож координація там не потрібна.
    /// </remarks>
    public const string RecurringKey = "ecr.recurring";

    /// <summary>In the context of the scheduler: the service stops.</summary>
    private const string StoppingKey = "ecr.stopping";

    /// <summary>In the context of a running job: its row stays open when it is interrupted (<see cref="InterruptAllAsync(bool, CancellationToken)"/>).</summary>
    public const string StaysOpenKey = "ecr.staysOpen";

    /// <summary>
    /// Скільки тіл задач злиття, що впали остаточно, тримає процес для ручного перезапуску
    /// (огляд O1, косметика) — далі найстаріше забувається.
    /// </summary>
    public const int MaxFailedMergeBodies = 256;

    /// <inheritdoc />
    /// <remarks>⚠ Черга в пам'яті: постановка — лише ПІСЛЯ коміту викликача (MI-02 (в)).</remarks>
    public bool EnlistsInCallerTransaction => false;

    /// <inheritdoc />
    /// <remarks>✎ PERF-06b (<c>D-572</c>, live): злиття перерахунку документа об'єднує місяці (<see cref="QuartzSourceMonths"/>).</remarks>
    public bool MergesSourceMonths => true;

    /// <summary>Чи поставлена задача через <see cref="ScheduleAsync{TJob}"/> (крон).</summary>
    /// <param name="detail">Деталь задачі; <c>null</c> — задачі немає.</param>
    /// <remarks>
    /// ⚠ Одне визначення на адаптер і на скасування: розбіжність означала б,
    /// що одне місце вважає задачу розкладом, а інше — разовою і видаляє її.
    /// </remarks>
    public static bool IsRecurring(IJobDetail? detail)
        => detail is not null
           && detail.JobDataMap.ContainsKey(RecurringKey)
           && detail.JobDataMap.GetString(RecurringKey) == "1";

    /// <summary>Ім'я міжінстансового локу задачі (Q-223).</summary>
    /// <param name="jobId">Ідентифікатор (ім'я ключа) задачі.</param>
    public static string LockNameOf(string jobId) => $"Ecr.Job.{jobId}";

    /// <summary>
    /// Ім'я локу, який бере <see cref="QuartzJobAdapter"/> на тик розкладу
    /// <typeparamref name="TJob"/> з цим payload.
    /// </summary>
    /// <remarks>
    /// ⛔ Для викликів ПОЗА планувальником (стартове вирівнювання станів
    /// періодів): лок з іншою назвою не конкурував би з погодинним прогоном
    /// тієї самої задачі, і обидва бігли б паралельно.
    /// </remarks>
    public static string RecurringLockName<TJob>(object? payload)
        where TJob : IBackgroundJob
        => LockNameOf(RecurringJob<TJob>(payload).Key.Name);

    /// <summary>
    /// Ключ кореляції (BE-08): у даних задачі — від постановки, у даних
    /// триґера — від ручного перезапуску чи ретраю; триґер важить більше.
    /// </summary>
    public const string CorrelationKey = "ecr.correlationId";

    /// <summary>Кореляція запиту, що ставить задачу, або нова — поза запитом.</summary>
    private string NewCorrelationId()
        => correlation?.CorrelationId is { Length: > 0 } id ? id : Guid.NewGuid().ToString("N");

    /// <summary>Чи піднято планувальник.</summary>
    public bool IsConfigured => schedulerFactory is not null;

    /// <inheritdoc />
    public async Task<string> EnqueueAsync<TJob>(object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
    {
        var scheduler = Scheduler(typeof(TJob).Name);
        var instance = await scheduler.GetScheduler(ct).ConfigureAwait(false);

        // ⚠ Ключ унікальний на постановку, а не на тип задачі: два перерахунки
        // різних документів — це дві задачі, і спільний ключ зробив би другу
        // «вже запланованою».
        return await EnqueueCoreAsync<TJob>(
            instance, $"{typeof(TJob).Name}-{Guid.NewGuid():N}", payload, ct, createdByUserId)
            .ConfigureAwait(false);
    }

    /// <summary>Спільна частина постановки: запис прогресу і планування.</summary>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="instance">Планувальник.</param>
    /// <param name="jobId">Готовий ідентифікатор задачі.</param>
    /// <param name="payload">Завдання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="createdByUserId">Хто поставив задачу; <c>null</c> — системна (Q-156).</param>
    /// <param name="delay">✎ D-577: відкладений старт (вікно злиття); нуль — одразу.</param>
    /// <returns>Ідентифікатор задачі.</returns>
    /// <remarks>
    /// ⚠ Виділено тому, що постановок стало дві — звичайна і з витісненням
    /// (<c>H-23c</c>). Різняться вони лише тим, як складається ідентифікатор;
    /// друга копія решти рядків рано чи пізно забула б запис прогресу, і
    /// клієнт отримав би <c>404</c> на задачу, яку щойно прийняли.
    /// </remarks>
    private async Task<string> EnqueueCoreAsync<TJob>(
        IScheduler instance, string jobId, object? payload, CancellationToken ct, int? createdByUserId = null,
        TimeSpan delay = default)
        where TJob : IBackgroundJob
    {
        var correlationId = NewCorrelationId();
        var json = JsonSerializer.Serialize(payload, PayloadOptions);

        var builder = JobBuilder.Create<QuartzJobAdapter>()
            .WithIdentity(jobId)
            .UsingJobData(PayloadKey, json)
            .UsingJobData(JobCodeKey, typeof(TJob).FullName ?? typeof(TJob).Name)
            .UsingJobData(CorrelationKey, correlationId);

        // ✎ M11 (W15z): перерахунки документа стартують у порядку постановки (QuartzDocumentFifo, JQ-FIFO).
        var jobCode = typeof(TJob).FullName ?? typeof(TJob).Name;
        if (QuartzDocumentFifo.AppliesTo(jobCode) && DocumentIdOf(json) is { } fifoDocument && fifoDocument > 0)
        {
            builder = builder
                .UsingJobData(QuartzDocumentFifo.DocumentKey, fifoDocument)
                .UsingJobData(QuartzDocumentFifo.SequenceKey, QuartzDocumentFifo.NextSequence());
        }

        // ⚠ Мітка постановки (`ФВ-12.2`). У базі момент постановки Є —
        // `QueueAsync` нижче створює рядок зі станом `Queued`, — але він НЕ
        // ПЕРЕЖИВАЄ старту: `JobProgress.Begin` перезаписує `UpdatedAt`, а
        // `StartedAt` ставить уже на мить запуску. Тобто з бази затримку можна
        // взяти рівно в мить переходу і ніколи після неї.
        //
        // ⚠ Мітка в JobDataMap — судження, не безвихідь: так замір не додає
        // походу до СУБД на шлях, який сам і міряється, і не залежить від
        // сховища прогресу, яке для адаптера необов'язкове.
        //
        // ⛔ Без годинника мітки НЕМА, і запасного `DateTime.UtcNow` тут бути
        // не може: `ForbiddenApiTests` забороняє системний час поза
        // реалізацією `IClock`, і небезпідставно — замір, що бере час із двох
        // різних джерел, порівнював би непорівнюване. Немає годинника —
        // затримка просто не міряється (`QuartzJobAdapter` це передбачає).
        if (clock is not null)
        {
            builder = builder.UsingJobData(EnqueuedAtKey, clock.UtcNow.Ticks);
        }

        var detail = builder
            // ⚠ Дурабельна навмисно (D-134, №11 T10 #40/#50): задача, що
            // вичерпала ретраї, мусить пережити свій єдиний триґер, інакше
            // ручний перезапуск не мав би чого перезапускати. Успіх і
            // скасування прибирають деталь самі (QuartzJobAdapter.Execute) —
            // держати НАЗАВЖДИ лишається тільки те, що впало остаточно.
            .StoreDurably()
            .Build();

        // ✎ D-577 (Q2): відкладена постановка (вікно злиття) — старт через <paramref name="delay"/>; без годинника (ручна збірка в
        // тестах) — одразу, як доти. The trigger goes by the clock of the machine (QuartzMoment), the stored moment by the clock of the program.
        var delayedStart = delay > TimeSpan.Zero && clock is not null ? clock.UtcNow + delay : (DateTime?)null;
        var trigger = delayedStart is not null
            ? TriggerBuilder.Create()
                .WithIdentity($"{jobId}-trigger")
                .StartAt(QuartzMoment.After(delay))
                .Build()
            : TriggerBuilder.Create()
                .WithIdentity($"{jobId}-trigger")
                .StartNow()
                .Build();

        // ⚠ Запис прогресу створюється ДО постановки, а не при старті задачі.
        // Клієнт отримує 202 з jobId і одразу починає опитувати стан; без
        // цього рядка він отримав би 404 на задачу, яку щойно прийняли, і
        // вирішив би, що вона загубилася.
        if (progress is not null && clock is not null)
        {
            await progress
                .QueueAsync(
                    jobId, typeof(TJob).FullName ?? typeof(TJob).Name, clock.UtcNow, ct, createdByUserId,
                    correlationId, DocumentIdOf(json), FanOutParentOf(json))
                .ConfigureAwait(false);
        }

        // ✎ D-582: відкладена постановка лишає довговічний слід ДО триґера — черга Quartz у пам'яті, і процес, що зник у вікні
        // злиття, інакше забирав би її з собою (QuartzDelayedJobRecovery ставить її знову на старті).
        if (delayedStart is { } dueAt && delayed is not null)
        {
            await delayed.SaveAsync(jobId, jobCode, json, dueAt, createdByUserId, clock!.UtcNow, ct).ConfigureAwait(false);
        }

        // ⚠ Слухач злиття — ДО постановки: він має побачити старт кожної разової задачі,
        // інакше злиття з нею під час виконання не знало б, що вона жива.
        CoalescedRequeueListener.Of(instance, logger);

        // ✎ Огляд b11 (MEDIUM-3) / b11-2 (E): індекс черги документа (QuartzDocumentFifo) — ДО планування: інакше пізніша задача
        // могла стартувати раніше, ніж раніша потрапила в індекс. Збій планування — запис знімається.
        var generation = QuartzDocumentFifo.Track(instance.SchedulerName, detail);
        try
        {
            await instance.ScheduleJob(detail, trigger, ct).ConfigureAwait(false);
        }
        catch
        {
            QuartzDocumentFifo.ForgetIfGeneration(instance.SchedulerName, jobId, generation);
            if (delayedStart is not null && delayed is not null)
            {
                await delayed.DeleteAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        QuartzDocumentFifo.Scheduled(instance.SchedulerName, jobId, generation);

        return jobId;
    }

    /// <summary>Документ задачі — числова властивість <c>documentId</c> кореня payload (BE-08).</summary>
    /// <remarks>
    /// ⚠ Судження: з payload, а не новим параметром порту. Документні задачі
    /// (експорт, імпорт, перерахунок документа) вже несуть <c>DocumentId</c>
    /// у тілі, а параметр змусив би кожного викликача дублювати те саме число.
    /// </remarks>
    private static long? DocumentIdOf(string json)
    {
        using var doc = JsonDocument.Parse(json);

        return doc.RootElement.ValueKind == JsonValueKind.Object
               && doc.RootElement.TryGetProperty("documentId", out var id)
               && id.ValueKind == JsonValueKind.Number
               && id.TryGetInt64(out var value)
            ? value
            : null;
    }

    /// <summary>
    /// Батько розкладу — рядкова властивість <c>fanOutParentJobId</c> кореня payload (UAT recalc-progress, 08.11).
    /// </summary>
    /// <remarks>
    /// ⚠ Те саме правило, що в черзі в базі (там стовпець <c>FanOutParentJobId</c> обчислює база з payload):
    /// без нього дзеркало Quartz дитини не мало батька, і перерахунок проєкту «завершувався» за секунду.
    /// </remarks>
    internal static string? FanOutParentOf(string json)
    {
        using var doc = JsonDocument.Parse(json);

        return doc.RootElement.ValueKind == JsonValueKind.Object
               && doc.RootElement.TryGetProperty("fanOutParentJobId", out var parent)
               && parent.ValueKind == JsonValueKind.String
               && parent.GetString() is { Length: > 0 } value
            ? value
            : null;
    }

    /// <inheritdoc />
    public async Task<string> EnqueueExclusiveAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);

        var scheduler = Scheduler(typeof(TJob).Name);
        var instance = await scheduler.GetScheduler(ct).ConfigureAwait(false);

        // ⚠ Ціль входить у ключ, і саме тому попередню задачу над тією самою
        // ціллю можна знайти, нічого про неї не пам'ятаючи. Ідентифікатор
        // лишається унікальним (хвіст із GUID): якби ключ був сталим, запис
        // прогресу нової задачі затер би стан скасованої, і в журналі не
        // лишилося б сліду, що вона взагалі була.
        var prefix = TargetPrefixOf<TJob>(targetKey);

        // ⛔ Витіснення ПЕРЕД постановкою. У зворотному порядку між двома
        // прогонами існував би проміжок, у якому працюють обидва, — а вони
        // пишуть в одні й ті самі результати.
        var superseded = await instance
            .GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), ct)
            .ConfigureAwait(false);

        var replaced = superseded.Select(key => key.Name).Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var name in replaced)
        {
            await CancelAsync(name, ct).ConfigureAwait(false);
        }

        var queued = await EnqueueCoreAsync<TJob>(
            instance, prefix + Guid.NewGuid().ToString("N"), payload, ct, createdByUserId)
            .ConfigureAwait(false);
        if (progress is not null && replaced.Count > 0)
        {
            // Who asked for a job that is cancelled here follows the one that does its work.
            await progress.PassRequestsOnAsync(replaced, queued, CancellationToken.None).ConfigureAwait(false);
        }

        return queued;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Quartz у пам'яті не має бар'єра «Queued позаду Running», як черга в базі:
    /// поставлена поруч задача пішла б ПАРАЛЕЛЬНО з виконуваною й писала б в ті самі
    /// результати. Тому: є на ціль задача, що чекає (має триґер) або виконується в
    /// ЦЬОМУ планувальнику, — нічого не ставимо й нікого не перериваємо, повертаємо
    /// її ідентифікатор (задача, що чекає, має перевагу над виконуваною). Інакше —
    /// постановка з тим самим ключем, що в <see cref="EnqueueExclusiveAsync{TJob}"/>,
    /// але без витіснення.
    /// <para>
    /// ⛔ Злиття з ВИКОНУВАНОЮ задачею позначає її «брудною»
    /// (<see cref="CoalescedRequeueListener"/>): вона могла прочитати дані ДО нової
    /// зміни, тож коли завершиться будь-як (успіх, провал, скасування), задача на
    /// ціль ставиться ще раз — один раз на скільки завгодно злиттів. Перерахунок — зі злитим
    /// payload цих постановок (<see cref="QuartzRecalculationMerge"/>, автор — перша з них, як
    /// у черзі в базі), решта типів — з payload ОСТАННЬОЇ. Без цього свіжі дані матеріалізації лишалися б
    /// непорахованими до випадкової наступної постановки, а Quartz — типовий режим.
    /// Перед ретраєм позначка лишається: вона діє на завершення ретраю.
    /// </para>
    /// <para>
    /// ⚠ Дурабельна деталь задачі, що впала остаточно (без триґера й не
    /// виконується), злиттю не заважає — її вже ніхто не виконає.
    /// </para>
    /// <para>
    /// ⛔ Між інстансами застосунку дедупу немає — як і для Exclusive: черга кожного
    /// інстанса в його пам'яті, і задачу на ту саму ціль в іншому інстансі звідси
    /// не видно. Міжінстансова коалесценція — лише в режимі <c>Database</c>.
    /// </para>
    /// </remarks>
    public async Task<string> EnqueueCoalescedAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);

        var scheduler = Scheduler(typeof(TJob).Name);
        var instance = await scheduler.GetScheduler(ct).ConfigureAwait(false);

        if (JobPayloadMerge.ArrayPathOf(typeof(TJob).FullName) is { } mergePath)
        {
            return await MergeAsync<TJob>(instance, TargetPrefixOf<TJob>(targetKey), mergePath, payload, createdByUserId, ct)
                .ConfigureAwait(false);
        }

        return await CoalesceAsync<TJob>(
                instance, TargetPrefixOf<TJob>(targetKey), payload, createdByUserId, finishedJobId: null, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-577 (Q2, черга в пам'яті): відкладення в пам'яті — задача стартує не раніше <paramref name="delay"/> після ПЕРШОЇ
    /// постановки; наступні постановки на ту саму ціль, поки вона чекає, повертають її (злиття, <see cref="CoalesceAsync{TJob}"/>),
    /// тож масова вставка чи імпорт дає одну задачу, а вікно не подовжується. Постановка під час виконання — одна
    /// перепостановка після завершення (як без відкладення). Доти Quartz ставив одразу (типова реалізація порту).
    /// </remarks>
    public async Task<string> EnqueueCoalescedDelayedAsync<TJob>(
        string targetKey, object? payload, TimeSpan delay, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);

        if (JobPayloadMerge.ArrayPathOf(typeof(TJob).FullName) is not null || delay <= TimeSpan.Zero)
        {
            return await EnqueueCoalescedAsync<TJob>(targetKey, payload, ct, createdByUserId).ConfigureAwait(false);
        }

        var instance = await Scheduler(typeof(TJob).Name).GetScheduler(ct).ConfigureAwait(false);
        return await CoalesceAsync<TJob>(
                instance, TargetPrefixOf<TJob>(targetKey), payload, createdByUserId, finishedJobId: null, ct, delay)
            .ConfigureAwait(false);
    }

    /// <summary>Злиття з об'єднанням масиву payload (O1, <see cref="JobPayloadMerge"/>).</summary>
    /// <remarks>
    /// ⚠ Масив дописується в задачу, що ЧЕКАЄ (ще не взяла payload у
    /// <see cref="QuartzJobAdapter"/>, <see cref="QuartzPayloadMerges.Take"/>); та, що
    /// вже виконується, злиття не приймає — поруч ставиться нова. Паралельно з
    /// виконуваною вона однаково не рахує: лок документа (<see cref="RecalculationDocumentLock"/>).
    /// </remarks>
    private async Task<string> MergeAsync<TJob>(
        IScheduler instance, string prefix, string mergePath, object? payload, int? createdByUserId, CancellationToken ct)
        where TJob : IBackgroundJob
    {
        var json = JsonSerializer.Serialize(payload, PayloadOptions);
        var (jobId, created) = QuartzPayloadMerges.MergeOrOpen(
            instance.SchedulerName, prefix, mergePath, json, prefix + Guid.NewGuid().ToString("N"));

        if (!created)
        {
            return jobId;
        }

        try
        {
            return await EnqueueCoreAsync<TJob>(instance, jobId, payload, ct, createdByUserId).ConfigureAwait(false);
        }
        catch
        {
            QuartzPayloadMerges.Forget(jobId);
            throw;
        }
    }

    /// <summary>
    /// Перепостановка комірок задачі злиття, що вичерпала стелю відкладень (Д-1 огляду O1):
    /// та сама ціль, що в <paramref name="failedJobId"/>, звичайним злиттям — у задачу цілі,
    /// що чекає, або новою.
    /// </summary>
    /// <param name="instance">Планувальник задачі, що впала.</param>
    /// <param name="failedJobId">Задача злиття (<c>префікс цілі + GUID</c>).</param>
    /// <param name="payloadJson">Тіло перепостановки (<see cref="JobDeferral.RequeuePayload"/>).</param>
    /// <param name="createdByUserId">Автор задачі, що впала.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="jobCode">
    /// Код задачі, що впала; <c>null</c> чи задача злиття формул — злиття масиву. ⛔ AN-13 D4: перерахунок
    /// документа (<see cref="IRecalculationJob"/>) — злиття на ціль без витіснення (<see cref="CoalesceAsync{TJob}"/>),
    /// де щойно провалена задача не рахується «виконуваною».
    /// </param>
    /// <returns>Задача, що виконає комірки.</returns>
    internal async Task<string> RequeueDeferralExhaustedAsync(
        IScheduler instance, string failedJobId, string payloadJson, int? createdByUserId, CancellationToken ct,
        string? jobCode = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);

        if (TargetPrefixOfJobId(failedJobId) is not { } prefix)
        {
            throw new ArgumentException("Not a job identifier with a target.", nameof(failedJobId));
        }

        using var payload = JsonDocument.Parse(payloadJson);

        if (string.Equals(jobCode, JobListKinds.RecalculationJobCode, StringComparison.Ordinal))
        {
            return await CoalesceAsync<IRecalculationJob>(
                    instance, prefix, payload.RootElement.Clone(), createdByUserId, finishedJobId: failedJobId, ct)
                .ConfigureAwait(false);
        }

        return await MergeAsync<IFormulaRecalculationJob>(
                instance, prefix, FormulaRecalculationTarget.MergedArrayPath,
                payload.RootElement.Clone(), createdByUserId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Префікс цілі в ключі задачі (<c>Тип~ціль~</c>), що його ставлять <c>EnqueueExclusive</c>/<c>EnqueueCoalesced</c>;
    /// <c>null</c> — ключ без цілі.
    /// </summary>
    /// <param name="jobId">Ключ задачі Quartz.</param>
    internal static string? TargetPrefixOfJobId(string? jobId)
    {
        // Хвіст ідентифікатора задачі з ціллю — Guid "N" (EnqueueExclusiveAsync, CoalesceAsync, MergeAsync).
        if (jobId is not { Length: > GuidLength + 2 } || jobId[^(GuidLength + 1)] != TargetSeparator)
        {
            return null;
        }

        var prefix = jobId[..^GuidLength];

        return prefix.IndexOf(TargetSeparator, StringComparison.Ordinal) < prefix.Length - 1 ? prefix : null;
    }

    /// <summary>Злиття на ціль; <paramref name="finishedJobId"/> — задача, що щойно завершилась (не рахується).</summary>
    private async Task<string> CoalesceAsync<TJob>(
        IScheduler instance, string prefix, object? payload, int? createdByUserId, string? finishedJobId,
        CancellationToken ct, TimeSpan delay = default)
        where TJob : IBackgroundJob
    {
        // ✎ PERF-06b (D-572, live Quartz): перерахунок документа зливає місяці правки джерела (sourceMonths) об'єднанням —
        // спершу в задачу цілі, що чекає й зареєстрована (QuartzPayloadMerges, межа — взяття адаптером), як черга в базі.
        // A source change carries the confirmation of approved months too: a later one goes into the job that waits.
        var merge = MergeOf(typeof(TJob));
        var json = merge is not null ? JsonSerializer.Serialize(payload, PayloadOptions) : null;
        // ✎ Огляд M4/M5: і решта полів злиття (ланка джерел, звільнення погоджувача, «пропустити, якщо актуально») — як у базі.
        if (merge is not null && QuartzPayloadMerges.MergeOpen(
                instance.SchedulerName, prefix, json!, merge, out var merged, out var revision) is { } open)
        {
            await StartNowIfDelayedAsync(instance, open, delay, ct).ConfigureAwait(false);
            await PersistMergeAsync(open, merged, revision, delay, ct).ConfigureAwait(false);
            return open;
        }

        var listener = CoalescedRequeueListener.Of(instance, logger);

        var executing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var context in await instance.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false))
        {
            executing.Add(context.JobDetail.Key.Name);
        }

        string? running = null;

        foreach (var key in await instance.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), ct).ConfigureAwait(false))
        {
            if (!key.Name.StartsWith(prefix, StringComparison.Ordinal)
                || string.Equals(key.Name, finishedJobId, StringComparison.Ordinal))
            {
                continue;
            }

            if (executing.Contains(key.Name))
            {
                running ??= key.Name;
            }
            else if ((await instance.GetTriggersOfJob(key, ct).ConfigureAwait(false)).Count > 0)
            {
                await StartNowIfDelayedAsync(instance, key.Name, delay, ct).ConfigureAwait(false);
                await PersistMergeAsync(key.Name, null, 0, delay, ct).ConfigureAwait(false);
                return key.Name;
            }
        }

        // ⚠ Виконувана, чий ключ уже зник зі сховища (не-дурабельна), теж рахується.
        running ??= executing.FirstOrDefault(name => name.StartsWith(prefix, StringComparison.Ordinal)
                                                     && !string.Equals(name, finishedJobId, StringComparison.Ordinal));

        if (running is null)
        {
            var created = prefix + Guid.NewGuid().ToString("N");

            // ✎ PERF-06b: тіло перерахунку — відкрите для злиття наступних постановок, поки адаптер його не взяв (огляд M4/M5:
            // будь-яке, не лише з місяцями, — злиття полів ланки й звільнень, QuartzRecalculationMerge).
            if (merge is not null)
            {
                QuartzPayloadMerges.Open(instance.SchedulerName, prefix, json!, created);
            }

            try
            {
                return await EnqueueCoreAsync<TJob>(instance, created, payload, ct, createdByUserId, delay).ConfigureAwait(false);
            }
            catch
            {
                QuartzPayloadMerges.Forget(created);
                throw;
            }
        }

        // The body is passed in, not held here: the listener keeps the merged one together with the mark, so both go away at once.
        async Task<string> Requeue(string finished, string? body, int? author, TimeSpan pause, CancellationToken token)
            => await CoalesceAsync<TJob>(instance, prefix, BodyOf(body, payload), author, finished, token, pause).ConfigureAwait(false);

        // ⛔ N-5: замикання, що тримає this, пережило б scope запиту (див. <paramref name="scopes"/>).
        async Task<string> RequeueInOwnScope(string finished, string? body, int? author, TimeSpan pause, CancellationToken token)
        {
            using var scope = scopes!.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<QuartzJobScheduler>()
                .CoalesceAsync<TJob>(instance, prefix, BodyOf(body, payload), author, finished, token, pause)
                .ConfigureAwait(false);
        }

        // A job that queues itself again after a row being changed has to pause: at once it would only meet the same edit, over and over.
        var pauseAfter = typeof(TJob) == typeof(ISourceEventSyncJob) || typeof(TJob) == typeof(IMaterializeCollectedDataJob) ? delay : default;
        var requeue = new PendingRequeue(scopes is null ? Requeue : RequeueInOwnScope, json, createdByUserId, merge, pauseAfter);

        // ⚠ Слухач бачить лише задачі, що стартували ПІСЛЯ його реєстрації (а реєструється
        // він на кожній постановці). «Не жива» при виконуваній — стартувала раніше: беремо
        // під нагляд, якщо вона ще виконується; інакше вона вже завершилась, і позначку
        // ніхто б не зняв — ставимо самі.
        if (listener.MarkDirty(running, requeue, adoptRunning: false))
        {
            return running;
        }

        var stillExecuting = (await instance.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false))
            .Any(c => string.Equals(c.JobDetail.Key.Name, running, StringComparison.Ordinal));

        if (stillExecuting && listener.MarkDirty(running, requeue, adoptRunning: true))
        {
            return running;
        }

        // Виконувана вже завершилась — постановка йде новою.
        return await CoalesceAsync<TJob>(instance, prefix, payload, createdByUserId, running, ct, pauseAfter).ConfigureAwait(false);
    }

    /// <summary>
    /// The rule that makes one body of two requests for the same target, the same as in the queue in the database; <c>null</c> - the type has
    /// none, and the request that waits stays as it is.
    /// </summary>
    private static Func<string, string, string>? MergeOf(Type job)
    {
        if (job == typeof(IRecalculationJob) || job == typeof(IRegistryImpactRecalculationJob))
        {
            return QuartzRecalculationMerge.Merge;
        }

        return job == typeof(ISourceEventSyncJob) ? MergeEvents : null;
    }

    private static string MergeEvents(string waiting, string added)
        => JsonSerializer.Serialize(SourceEventSyncRequest.Parse(waiting).MergedWith(SourceEventSyncRequest.Parse(added)), PayloadOptions);

    private static object? BodyOf(string? merged, object? payload)
        => merged is null ? payload : JsonSerializer.Deserialize<JsonElement>(merged);

    /// <summary>
    /// ✎ D-582: злиття в задачу, що чекає вікна, — у її довговічний слід: нове тіло (номер злиття не дає старішому затерти
    /// новіше) і ранній старт для постановки без відкладення (як <see cref="StartNowIfDelayedAsync"/>). Задачі без сліду — без
    /// походу до бази.
    /// </summary>
    private async Task PersistMergeAsync(string jobId, string? merged, long revision, TimeSpan delay, CancellationToken ct)
    {
        if (delayed is null || !QuartzDelayedJobStore.IsTracked(jobId))
        {
            return;
        }

        var startNowAt = delay <= TimeSpan.Zero && clock is not null ? clock.UtcNow : (DateTime?)null;
        await delayed.UpdateAsync(jobId, merged, revision, startNowAt, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ Огляд L4 (D-577): постановка БЕЗ відкладення (хук джерела, збір, натискання), що злилася в задачу, яка ще чекає вікна
    /// відкладення, — та стартує одразу: злиття бере РАНІШИЙ старт, як черга в базі (<c>AvailableAt</c> — менший).
    /// </summary>
    private static async Task StartNowIfDelayedAsync(IScheduler instance, string jobId, TimeSpan delay, CancellationToken ct)
    {
        if (delay > TimeSpan.Zero)
        {
            return;
        }

        var now = SystemTime.UtcNow();
        foreach (var trigger in await instance.GetTriggersOfJob(new JobKey(jobId), ct).ConfigureAwait(false))
        {
            if (trigger.GetNextFireTimeUtc() is { } next && next > now.AddSeconds(1)
                && trigger.JobDataMap.Count == 0)
            {
                var earlier = TriggerBuilder.Create()
                    .WithIdentity(trigger.Key)
                    .ForJob(trigger.JobKey)
                    .StartNow()
                    .Build();
                await instance.RescheduleJob(trigger.Key, earlier, ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ Огляд H2 (a): задача цілі, що ЧЕКАЄ в цьому планувальнику (є триґер, не виконується), знімається: деталь, індекс
    /// порядку документа, тіло злиття, стан <c>Cancelled</c> у прогресі. Виконувану не чіпаємо. Між інстансами — лише своя
    /// черга (як і злиття).
    /// </remarks>
    public async Task<bool> CancelQueuedAsync<TJob>(string targetKey, string? coveredByJobId, CancellationToken ct)
        where TJob : IBackgroundJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);

        var instance = await Scheduler(typeof(TJob).Name).GetScheduler(ct).ConfigureAwait(false);
        var prefix = TargetPrefixOf<TJob>(targetKey);
        var executing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var context in await instance.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false))
        {
            executing.Add(context.JobDetail.Key.Name);
        }

        var cancelled = false;
        foreach (var key in await instance.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), ct).ConfigureAwait(false))
        {
            if (!key.Name.StartsWith(prefix, StringComparison.Ordinal) || executing.Contains(key.Name)
                || (await instance.GetTriggersOfJob(key, ct).ConfigureAwait(false)).Count == 0)
            {
                continue;
            }

            await instance.DeleteJob(key, ct).ConfigureAwait(false);
            QuartzDocumentFifo.Forget(instance.SchedulerName, key.Name);
            QuartzPayloadMerges.Forget(key.Name);
            // The job that covers this target covers what arrived during an earlier attempt too.
            CoalescedRequeueListener.Of(instance, logger).TakeDirty(key.Name);
            if (delayed is not null)
            {
                await delayed.DeleteAsync(key.Name, ct).ConfigureAwait(false);
            }

            if (progress is not null && clock is not null)
            {
                await progress.CancelActiveAsync(key.Name, clock.UtcNow, ct).ConfigureAwait(false);
            }

            cancelled = true;
        }

        return cancelled;
    }

    /// <summary>
    /// Слухач Quartz, що перепоставляє задачу на ціль після завершення «брудної»
    /// виконуваної — див. <see cref="EnqueueCoalescedAsync{TJob}"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ Слухач, а не <see cref="QuartzJobAdapter"/>: адаптер створюється фабрикою задач
    /// і не бачить стану планувальника без нової DI-реєстрації, а слухач живе рівно
    /// там, де й черга, — у пам'яті цього <see cref="IScheduler"/>. І він чує
    /// завершення будь-якої гілки адаптера (успіх, провал, скасування), бо Quartz кличе
    /// <see cref="JobWasExecuted"/> після кожного прогону.
    /// </remarks>
    private sealed class CoalescedRequeueListener : IJobListener
    {
        private const string ListenerName = "ecr.coalesced-requeue";

        private static readonly Lock Registration = new();

        private readonly Lock gate = new();

        /// <summary>Задачі, що виконуються зараз (від старту до завершення прогону).</summary>
        private readonly HashSet<string> live = new(StringComparer.Ordinal);

        /// <summary>
        /// «Брудні» виконувані: перепостановка зі злитим тілом. At most one per job; it leaves when it is queued, when queueing it
        /// failed for good, and when the job is taken out of the queue (<see cref="TakeDirty"/>).
        /// </summary>
        private readonly Dictionary<string, PendingRequeue> dirty = new(StringComparer.Ordinal);

        /// <summary>Журнал служби (L2-10); <c>null</c> — поки жодна постановка з логером не прийшла.</summary>
        private Microsoft.Extensions.Logging.ILogger? log;

        public string Name => ListenerName;

        /// <summary>Слухач цього планувальника — один на екземпляр, реєструється за першої потреби.</summary>
        public static CoalescedRequeueListener Of(IScheduler instance, Microsoft.Extensions.Logging.ILogger? logger)
        {
            lock (Registration)
            {
                // ⚠ GetJobListener(name) на відсутньому кидає KeyNotFoundException — шукаємо в переліку.
                if (instance.ListenerManager.GetJobListeners()
                        .OfType<CoalescedRequeueListener>()
                        .FirstOrDefault() is { } existing)
                {
                    existing.log ??= logger;
                    return existing;
                }

                var created = new CoalescedRequeueListener { log = logger };
                instance.ListenerManager.AddJobListener(created, EverythingMatcher<JobKey>.AllJobs());

                return created;
            }
        }

        /// <summary>✎ Огляд b11-2 (H): перепостановка, що чекає завершення задачі; <c>null</c> — задача не брудна.</summary>
        public PendingRequeue? PeekDirty(string jobId)
        {
            lock (gate)
            {
                return dirty.GetValueOrDefault(jobId);
            }
        }

        /// <summary>Знімає позначку, якщо це та сама перепостановка (нове злиття за цей час лишається).</summary>
        public void ClearDirty(string jobId, PendingRequeue requeue)
        {
            lock (gate)
            {
                if (dirty.TryGetValue(jobId, out var current) && ReferenceEquals(current, requeue))
                {
                    dirty.Remove(jobId);
                }
            }
        }

        /// <summary>Takes the requeue of a job that will not end by itself any more; <c>null</c> - it has none.</summary>
        public PendingRequeue? TakeDirty(string jobId)
        {
            lock (gate)
            {
                return dirty.Remove(jobId, out var pending) ? pending : null;
            }
        }

        /// <summary>How many requeues are held now.</summary>
        public int DirtyCount
        {
            get
            {
                lock (gate)
                {
                    return dirty.Count;
                }
            }
        }

        /// <summary>Журнал слухача.</summary>
        public Microsoft.Extensions.Logging.ILogger? Log => log;

        /// <summary>Позначає виконувану задачу брудною; <c>false</c> — слухач її не бачить живою.</summary>
        public bool MarkDirty(string jobId, PendingRequeue requeue, bool adoptRunning)
        {
            lock (gate)
            {
                if (!live.Contains(jobId))
                {
                    if (!adoptRunning)
                    {
                        return false;
                    }

                    live.Add(jobId);
                }

                // Кілька злиттів за прогін — одна перепостановка.
                dirty[jobId] = dirty.TryGetValue(jobId, out var earlier) ? requeue.After(earlier) : requeue;
                return true;
            }
        }

        public Task JobToBeExecuted(IJobExecutionContext context, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                live.Add(context.JobDetail.Key.Name);
            }

            return Task.CompletedTask;
        }

        public Task JobExecutionVetoed(IJobExecutionContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public async Task JobWasExecuted(
            IJobExecutionContext context, JobExecutionException? jobException, CancellationToken cancellationToken = default)
        {
            var jobId = context.JobDetail.Key.Name;

            try
            {
                // ⚠ Ретрай (новий триґер тієї самої задачі) — ще не завершення: позначка
                // лишається до кінця ретраю, а в паузі ретраю злиття бере саму задачу як ту, що чекає.
                var retryPending = (await context.Scheduler
                        .GetTriggersOfJob(context.JobDetail.Key, CancellationToken.None)
                        .ConfigureAwait(false))
                    .Any(t => !t.Key.Equals(context.Trigger.Key));

                PendingRequeue? requeue = null;

                lock (gate)
                {
                    live.Remove(jobId);

                    if (!retryPending && dirty.Remove(jobId, out var pending))
                    {
                        requeue = pending;
                    }
                }

                if (requeue is not null)
                {
                    await RequeueWithRetryAsync(jobId, requeue, log, cancellationToken).ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // ⛔ Виняток зі слухача Quartz зриває закриття триґера задачі.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // ⛔ L2-10: не Trace (слухачів Trace у застосунку немає) — журнал служби. Зміна,
                // прийнята під час прогону, інакше губилась би без жодного сліду.
                if (log is not null)
                {
                    LogCoalescedRequeueFailed(log, jobId, ex);
                }
                else
                {
                    System.Diagnostics.Trace.TraceError(
                        "Перепостановка після злиття для задачі {0} не вдалася: {1}", jobId, ex.Message);
                }
            }
        }
    }

    /// <summary>
    /// ✎ Огляд b11-2 (H): перепостановка злитої під час прогону роботи — ДО того, як адаптер запише задачі кінцевий стан
    /// (<c>Succeeded</c>/<c>Cancelled</c>/<c>Failed</c>). Доти її ставив слухач ПІСЛЯ запису стану — мілісекунди без жодної живої
    /// задачі документа, і ворота F5 відпускали рік. Збій — позначка лишається, слухач спробує знову після прогону.
    /// </summary>
    /// <param name="instance">Планувальник задачі.</param>
    /// <param name="jobId">Задача, що завершується.</param>
    internal static async Task RequeueDirtyBeforeFinishAsync(IScheduler instance, string jobId)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var listener = CoalescedRequeueListener.Of(instance, null);
        if (listener.PeekDirty(jobId) is not { } requeue)
        {
            return;
        }

        try
        {
            await requeue.RunAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            listener.ClearDirty(jobId, requeue);
        }
#pragma warning disable CA1031 // Слухач повторить перепостановку після прогону (RequeueWithRetryAsync).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (listener.Log is { } log)
            {
                LogCoalescedRequeueRetry(log, jobId, 0, ex);
            }
        }
    }

    /// <summary>
    /// What a finished run leaves to do: the merged body of the requests that arrived while it ran and how to queue it.
    /// </summary>
    /// <param name="Enqueue">Queues it: the finished job, the body, the person.</param>
    /// <param name="Body">Merged body; <c>null</c> - the type has no merge rules, the last payload is queued.</param>
    /// <param name="Author">Who asked first: the body starts from that request.</param>
    /// <param name="Merge">The rule of the type for two bodies.</param>
    /// <param name="Pause">How long the job waits after the run; the shortest of all requests.</param>
    private sealed record PendingRequeue(
        Func<string, string?, int?, TimeSpan, CancellationToken, Task<string>> Enqueue, string? Body, int? Author,
        Func<string, string, string>? Merge, TimeSpan Pause)
    {
        public Task<string> RunAsync(string finishedJobId, CancellationToken ct) => Enqueue(finishedJobId, Body, Author, Pause, ct);

        /// <summary>This request after <paramref name="earlier"/>, by the rules of a job that waits.</summary>
        public PendingRequeue After(PendingRequeue earlier)
        {
            var pause = Pause < earlier.Pause ? Pause : earlier.Pause;
            return Body is null || earlier.Body is null || Merge is null
                ? this with { Pause = pause }
                : this with { Body = Merge(earlier.Body, Body), Author = earlier.Author, Pause = pause };
        }
    }

    /// <summary>How many merged bodies this scheduler holds for the jobs that run or wait for their next attempt.</summary>
    /// <param name="instance">The scheduler.</param>
    internal static int HeldRequeues(IScheduler instance) => CoalescedRequeueListener.Of(instance, null).DirtyCount;

    /// <summary>
    /// The job was taken out of the queue between two attempts, so no end of a run will queue what arrived during the first one:
    /// queue it here, as for a job cancelled while it runs. A failure goes to the log.
    /// </summary>
    private async Task RequeueOfRemovedAsync(IScheduler instance, string jobId)
    {
        var listener = CoalescedRequeueListener.Of(instance, logger);
        if (listener.TakeDirty(jobId) is not { } requeue)
        {
            return;
        }

        try
        {
            await RequeueWithRetryAsync(jobId, requeue, listener.Log, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The cancellation itself is done; the log says that the change was not queued.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (listener.Log is { } log)
            {
                LogCoalescedRequeueFailed(log, jobId, ex);
            }
        }
    }

    /// <summary>A job of formulas was cancelled before it ran: the months that read the edit are marked (<see cref="FailedFormulaJobMarks"/>).</summary>
    private async Task MarkReadersOfRemovedAsync(string jobId, string? body)
    {
        if (scopes is null)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService(typeof(FailedFormulaJobMarks)) is FailedFormulaJobMarks marks)
        {
            await marks.OnNotDoneAsync(jobId, body, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Скільки разів пробуємо перепостановку, перш ніж визнати зміну непорахованою.</summary>
    private const int RequeueAttempts = 3;

    /// <summary>Пауза після першого збою; після другого — подвійна.</summary>
    private static readonly TimeSpan RequeueRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Виконує перепостановку; транзієнтний збій (база, мережа) повторюється обмежено.</summary>
    /// <remarks>
    /// ⚠ Рішення N-5: позначка з <c>dirty</c> уже знята, тож без повтору один збій губив би зміну
    /// назавжди. Повтор тут же (а не повернення позначки), бо після завершення задачі ніщо
    /// інше цю ціль не розбудить. Остання спроба кидає виняток — його логує <see cref="CoalescedRequeueListener"/>.
    /// Пауза коротка: слухач тримає потік Quartz, 100 мс + 200 мс у найгіршому разі.
    /// </remarks>
    private static async Task RequeueWithRetryAsync(
        string jobId, PendingRequeue requeue,
        Microsoft.Extensions.Logging.ILogger? log, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await requeue.RunAsync(jobId, CancellationToken.None).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // Повторюємо будь-який збій постановки, остання спроба кидає далі.
            catch (Exception ex) when (attempt < RequeueAttempts)
#pragma warning restore CA1031
            {
                if (log is not null)
                {
                    LogCoalescedRequeueRetry(log, jobId, attempt, ex);
                }

                await Task.Delay(RequeueRetryDelay * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Перепостановка після злиття для задачі {JobId} не вдалася (спроба {Attempt}), повторюю.")]
    private static partial void LogCoalescedRequeueRetry(Microsoft.Extensions.Logging.ILogger logger, string jobId, int attempt, Exception ex);

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "Перепостановка після злиття для задачі {JobId} не вдалася: зміну, прийняту під час прогону, не буде пораховано.")]
    private static partial void LogCoalescedRequeueFailed(Microsoft.Extensions.Logging.ILogger logger, string jobId, Exception ex);

    /// <summary>
    /// Префікс ідентифікатора задачі на ціль — ОДИН для Exclusive і Coalesced,
    /// інакше вони не бачили б задач одне одного.
    /// </summary>
    private static string TargetPrefixOf<TJob>(string targetKey)
        where TJob : IBackgroundJob
        => TargetPrefixOf(typeof(TJob).Name, targetKey);

    /// <summary>The same by the name of the job type.</summary>
    /// <remarks>
    /// The id has a column of its own (<see cref="JobProgress.MaxJobIdLength"/>), shorter than the target's: a target that does
    /// not fit keeps its beginning, for a person, and the rest is a hash of the whole. The same target always gives the same
    /// prefix, two targets different ones; without this the row of the job is refused and the work is lost.
    /// </remarks>
    /// <param name="jobType">Name of the job type.</param>
    /// <param name="targetKey">The target.</param>
    internal static string TargetPrefixOf(string jobType, string targetKey)
    {
        const int HashLength = 16;
        var target = Sanitize(targetKey);
        var room = JobProgress.MaxJobIdLength - GuidLength - jobType.Length - 2;
        if (target.Length > room)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target)));
            target = $"{target[..(room - HashLength - 1)]}-{hash[..HashLength]}";
        }

        return $"{jobType}{TargetSeparator}{target}{TargetSeparator}";
    }

    /// <summary>The tail of an id with a target: a <c>Guid</c> in the format N.</summary>
    private const int GuidLength = 32;

    /// <summary>Роздільник між типом задачі, ціллю і хвостом ідентифікатора.</summary>
    /// <remarks>
    /// ⚠ Не дефіс: дефіс уже вживається всередині <c>Guid</c>-подібних хвостів
    /// і в кодах цілей, і пошук за префіксом ловив би зайве.
    ///
    /// ⛔ І НЕ <c>#</c>, як тут стояло. Ідентифікатор задачі — це СЕГМЕНТ
    /// ШЛЯХУ в <c>GET /api/v1/jobs/{jobId}</c>, а <c>#</c> в URL починає
    /// фрагмент: усе після нього до сервера не доїжджає взагалі. Клієнт
    /// застосунку рятував себе сам (<c>encodeURIComponent</c> у всіх дев'яти
    /// місцях), і тому з інтерфейсу дефект був невидимий — але будь-який
    /// інший споживач отримував <c>404</c> на щойно прийняту задачу.
    ///
    /// ⚠ Це не здогад. <c>tools/smoke.ps1</c> — єдина перевірка продукту «як
    /// у користувача» — падала на кроці 17 саме цим:
    /// <c>GET /api/v1/jobs/IRecalculationJob#doc1-p202609#46fec230…</c>
    /// повернув <c>404</c>, очікувалося 200. Шістнадцять кроків до нього
    /// проходили.
    ///
    /// ⚠ <c>~</c> обраний тому, що він <b>unreserved</b> за RFC 3986, тобто в
    /// сегменті шляху не потребує кодування взагалі, і водночас неможливий у
    /// коді цілі (<c>EcrCode</c> — латиниця, цифри, підкреслення) та в
    /// <c>Guid("N")</c>. Кодування (<c>%23</c>) полагодило б рівно тих
    /// клієнтів, які й так не ламалися, лишивши ідентифікатор ворожим до
    /// решти.
    /// </remarks>
    private const char TargetSeparator = '~';

    /// <summary>Прибирає з цілі символи, які ламають пошук за префіксом.</summary>
    private static string Sanitize(string targetKey)
        => targetKey.Replace(TargetSeparator, '_');

    /// <inheritdoc />
    public async Task ScheduleAsync<TJob>(string cronExpression, object? payload, CancellationToken ct)
        where TJob : IBackgroundJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cronExpression);

        // ⛔ ДО звернення до Quartz: той кинув би FormatException уже після
        // DeleteJob — тобто невалідна правка знімала б чинний розклад.
        if (!IsValidCron(cronExpression, out var cronError))
        {
            throw new ArgumentException(
                $"Invalid cron expression '{cronExpression}': {cronError}", nameof(cronExpression));
        }

        var scheduler = Scheduler(typeof(TJob).Name);
        var instance = await scheduler.GetScheduler(ct).ConfigureAwait(false);

        var (key, json) = RecurringJob<TJob>(payload);
        await instance.DeleteJob(key, ct).ConfigureAwait(false);

        var detail = JobBuilder.Create<QuartzJobAdapter>()
            .WithIdentity(key)
            .UsingJobData(PayloadKey, json)
            .UsingJobData(JobCodeKey, typeof(TJob).FullName ?? typeof(TJob).Name)
            .UsingJobData(RecurringKey, "1")
            .Build();

        var trigger = TriggerBuilder.Create()
            .WithIdentity($"{key.Name}-trigger")
            .WithCronSchedule(cronExpression)
            .Build();

        await instance.ScheduleJob(detail, trigger, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> UnscheduleAsync<TJob>(object? payload, CancellationToken ct)
        where TJob : IBackgroundJob
    {
        var scheduler = Scheduler(typeof(TJob).Name);
        var instance = await scheduler.GetScheduler(ct).ConfigureAwait(false);

        // DeleteJob прибирає й тригери задачі; false — задачі не було.
        return await instance.DeleteJob(RecurringJob<TJob>(payload).Key, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    bool IBackgroundJobScheduler.IsValidCron(string expression, out string? error)
        => IsValidCron(expression, out error);

    /// <inheritdoc />
    TimeSpan? IBackgroundJobScheduler.ShortestCronInterval(string expression)
        => ShortestInterval(expression, DateTimeOffset.UtcNow);

    /// <summary>Скільки найближчих спрацювань переглядає <see cref="ShortestInterval"/>.</summary>
    public const int IntervalSamples = 1000;

    /// <summary>
    /// SRC-5: найкоротший проміжок між сусідніми спрацюваннями серед <see cref="IntervalSamples"/> найближчих після
    /// <paramref name="from"/>; <c>null</c> — вираз невалідний або спрацьовує не більше одного разу.
    /// </summary>
    /// <param name="expression">Cron-вираз Quartz.</param>
    /// <param name="from">Звідки рахувати спрацювання.</param>
    /// <param name="zone">Пояс розкладу; <c>null</c> — локальний, як у тригера.</param>
    /// <remarks>
    /// Вибірка, а не аналіз полів: «щосекунди лише о 03:00» (<c>* * 3 * * ?</c>) середній проміжок має добу, а
    /// найкоротший — секунду; вибірка ловить таке з першого ж спрацювання. Пояс — той, яким Quartz ставить тригер
    /// (<c>WithCronSchedule</c> без поясу = локальний), щоб перехід на літній час не дав іншої картини.
    /// </remarks>
    public static TimeSpan? ShortestInterval(string expression, DateTimeOffset from, TimeZoneInfo? zone = null)
    {
        if (!IsValidCron(expression, out _))
        {
            return null;
        }

        var cron = new CronExpression(expression) { TimeZone = zone ?? TimeZoneInfo.Local };
        TimeSpan? shortest = null;
        var previous = cron.GetTimeAfter(from);

        for (var i = 0; previous is { } at && i < IntervalSamples; i++)
        {
            var next = cron.GetTimeAfter(at);
            if (next is null)
            {
                break;
            }

            var gap = next.Value - at;
            if (shortest is null || gap < shortest)
            {
                shortest = gap;
            }

            previous = next;
        }

        return shortest;
    }

    /// <summary>Перевіряє cron-вираз Quartz (6–7 полів, напр. <c>0 15 2 * * ?</c>).</summary>
    /// <param name="expression">Вираз.</param>
    /// <param name="error">Текст помилки розбору; <c>null</c>, коли вираз валідний.</param>
    public static bool IsValidCron(string expression, out string? error)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            error = "the expression is empty";
            return false;
        }

        try
        {
            CronExpression.ValidateExpression(expression);
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Ключ і тіло періодичної задачі — ОДНЕ місце для постановки і зняття.</summary>
    /// <remarks>
    /// ⛔ Два окремі обчислення розійшлися б мовчки: зняття рахувало б інший
    /// ключ, повертало <c>false</c>, а «вимкнений» розклад збирав би далі.
    /// </remarks>
    private static (JobKey Key, string Json) RecurringJob<TJob>(object? payload)
        where TJob : IBackgroundJob
    {
        var json = RecurringPayload(payload);

        // ⚠ Ключ СТАЛИЙ — ім'я типу плюс відбиток payload. Сталість робить
        // розклад ідемпотентним: повторний старт застосунку не плодить
        // дванадцять копій нічної перевірки, які всі прокинуться об одній
        // годині.
        //
        // ⚠ Payload входить у ключ, і це не деталь: збір за розкладом
        // ставиться ОКРЕМО на кожну сутність джерела, і спільний ключ на тип
        // лишив би одну задачу з останнім payload — решта джерел мовчки
        // ніколи не збиралася б.
        //
        // ⛔ Відбиток — SHA-256, а не GetHashCode: той рандомізований на
        // кожен запуск процесу, і «сталий» ключ мінявся б при кожному
        // рестарті, накопичуючи задачі-двійники.
        return (new JobKey(RecurringJobId<TJob>(payload)), json);
    }

    /// <summary>Id of a scheduled job, the same in <c>itg.JobProgress</c>: its type and a fingerprint of its payload.</summary>
    /// <typeparam name="TJob">Job.</typeparam>
    /// <param name="payload">Payload of the schedule.</param>
    internal static string RecurringJobId<TJob>(object? payload)
        where TJob : IBackgroundJob
        => $"{typeof(TJob).Name}:{Fingerprint(RecurringPayload(payload))}";

    /// <summary>The payload of a schedule as text.</summary>
    /// <param name="payload">Payload of the schedule.</param>
    internal static string RecurringPayload(object? payload) => JsonSerializer.Serialize(payload, PayloadOptions);

    /// <inheritdoc />
    public async Task CancelAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        var scheduler = Scheduler(jobId);
        var instance = await scheduler.GetScheduler(ct).ConfigureAwait(false);

        // ⚠ Задачі, що вже виконується, надсилається СКАСУВАННЯ, а не
        // переривання потоку: убитий посеред пакета перерахунок лишив би
        // половину результатів записаними, і жоден статус про це не сказав би.
        var executingHere = false;

        foreach (var executing in await instance.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false))
        {
            if (string.Equals(executing.JobDetail.Key.Name, jobId, StringComparison.Ordinal))
            {
                executingHere = true;
                await instance.Interrupt(executing.JobDetail.Key, ct).ConfigureAwait(false);
            }
        }

        // ⛔ Розклад НЕ знімається: скасування через API — прохання зупинити
        // поточний прогін, а прогрес розкладу пишеться під його ключем, тож
        // погодинну задачу в стані Running видно в `/jobs` і її можна скасувати.
        // DeleteJob тут зняв би крон-тригер до рестарту. Зняття розкладу —
        // окремий метод (UnscheduleAsync).
        var jobKey = new JobKey(jobId);
        var detail = await instance.GetJobDetail(jobKey, ct).ConfigureAwait(false);
        if (!IsRecurring(detail))
        {
            var waited = !executingHere && detail is not null && FailedFormulaJobMarks.IsCandidate(detail.JobDataMap.GetString(JobCodeKey))
                         && (await instance.GetTriggersOfJob(jobKey, ct).ConfigureAwait(false)).Count > 0;
            await instance.DeleteJob(jobKey, ct).ConfigureAwait(false);
            var body = waited ? QuartzPayloadMerges.Peek(jobId) ?? detail!.JobDataMap.GetString(PayloadKey) : null;
            QuartzDocumentFifo.Forget(instance.SchedulerName, jobId);

            // Знята з черги задача злиття більше не приймає масивів — наступна постановка стане новою.
            if (!executingHere)
            {
                QuartzPayloadMerges.Forget(jobId);
            }

            // ✎ D-582: знята задача не відновлюється після перезапуску.
            if (delayed is not null)
            {
                await delayed.DeleteAsync(jobId, ct).ConfigureAwait(false);
            }

            // Before the row becomes Cancelled, so the document is never without a live job (as RequeueDirtyBeforeFinishAsync).
            if (!executingHere)
            {
                await RequeueOfRemovedAsync(instance, jobId).ConfigureAwait(false);
            }

            if (waited)
            {
                await MarkReadersOfRemovedAsync(jobId, body).ConfigureAwait(false);
            }
        }

        // ⛔ U3: стан пишеться ТУТ, а не лише адаптером. Адаптер ставить
        // `Cancelled` тільки задачі, що ВИКОНУЄТЬСЯ (гілка
        // `OperationCanceledException`); задача в черзі чи в паузі ретраю
        // (`Running` між спробами) просто зникала з планувальника, а рядок
        // лишався `Queued`/`Running` НАЗАВЖДИ — і для перевірки узгодженості
        // ще й блокував кнопку запуску (409, `RunConsistencyCheckHandler`).
        //
        // ⚠ Запис умовний (лише активний рядок):
        // - задача в черзі чи в паузі ретраю цього інстанса — щойно знята, це
        //   єдиний, хто запише її стан;
        // - задача ІНШОГО інстанса (його черга в пам'яті, звідси недосяжна) —
        //   цей рядок і є сигналом: її биття побачить неактивний рядок і
        //   скасує задачу, а постановка з черги не стартує (`QuartzJobAdapter`);
        // - розклад, чий тик іде деінде, — те саме; сам розклад лишається.
        //
        // ⚠ Задачу, що виконується ТУТ, не чіпаємо: вона ще добігає пакет, і
        // `Cancelled` запише адаптер у мить, коли справді зупиниться. Ранній
        // запис показав би «скасовано» роботі, яка ще пише результати.
        if (!executingHere && progress is not null && clock is not null)
        {
            await progress.CancelActiveAsync(jobId, clock.UtcNow, ct).ConfigureAwait(false);

            // F372: a job that waits for a person lies in the database only.
            if (delayed is not null)
            {
                await delayed.DiscardAsync(jobId, clock.UtcNow, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Підтверджує в <c>itg.JobProgress</c>, що задачі з локальної черги
    /// цього процесу ще живі (U4).
    /// </summary>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки активних рядків підтверджено.</returns>
    /// <remarks>
    /// ⛔ Без цього періодичне прибирання позначало б <c>Failed</c> задачі, які
    /// просто довго чекають вільного потоку чи ретраю: у черзі биття не б'є
    /// ніхто. Розклади сюди не входять — їхній рядок б'є лише прогін, що йде.
    /// <para>
    /// F372: a job without a trigger that does not run is over, also when its end could not be written: nobody confirms it, so its row is closed like any
    /// abandoned one and a person can start it again. The pause before the next attempt and a manual start have a trigger. A waiting job whose row another
    /// server has closed meanwhile gets it back.
    /// </para>
    /// </remarks>
    public async Task<int> KeepAliveLocalJobsAsync(CancellationToken ct)
    {
        if (schedulerFactory is null || progress is null || clock is null)
        {
            return 0;
        }

        var instance = await schedulerFactory.GetScheduler(ct).ConfigureAwait(false);
        if (instance.IsShutdown)
        {
            return 0;
        }

        var held = new List<string>();
        var idle = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in await instance.GetJobKeys(GroupMatcher<JobKey>.AnyGroup(), ct).ConfigureAwait(false))
        {
            if (IsRecurring(await instance.GetJobDetail(key, ct).ConfigureAwait(false)))
            {
                continue;
            }

            if ((await instance.GetTriggersOfJob(key, ct).ConfigureAwait(false)).Count > 0)
            {
                held.Add(key.Name);
            }
            else
            {
                idle.Add(key.Name);
            }
        }

        // After the triggers: one that has fired in between is seen here.
        held.AddRange((await instance.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false)).Select(e => e.JobDetail.Key.Name).Where(idle.Contains));
        if (held.Count == 0)
        {
            return 0;
        }

        var reopened = 0;
        if (delayed is not null)
        {
            foreach (var stored in held.Where(QuartzDelayedJobStore.IsTracked).Chunk(ReopenChunk))
            {
                reopened += await delayed.ReopenAsync(stored, Persistence.JobProgressStore.CurrentInstanceId, clock.UtcNow, ct).ConfigureAwait(false);
            }

            if (reopened > 0 && logger is not null)
            {
                LogReopened(logger, reopened);
            }
        }

        return await progress.KeepAliveAsync(held, clock.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>So many jobs in one statement (<see cref="QuartzDelayedJobStore.ReopenAsync"/>).</summary>
    private const int ReopenChunk = 500;

    [Microsoft.Extensions.Logging.LoggerMessage(
        Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "{Count} waiting jobs were closed as those of a process that is gone, but they wait here. Their rows are open again.")]
    private static partial void LogReopened(Microsoft.Extensions.Logging.ILogger logger, int count);

    /// <summary>Whether the service stops (<see cref="StandbyAsync"/>). A scheduler that is paused or not started for another reason is not meant.</summary>
    /// <param name="scheduler">The scheduler of the job.</param>
    internal static bool IsStopping(IScheduler? scheduler) => scheduler?.Context?.ContainsKey(StoppingKey) == true;

    /// <summary>
    /// The service stops: no job of this process starts from now on. Before the running ones get their cancellation, or one that starts after
    /// it would get none and be cut off with the process.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StandbyAsync(CancellationToken ct)
    {
        if (schedulerFactory is null)
        {
            return;
        }

        var instance = await schedulerFactory.GetScheduler(ct).ConfigureAwait(false);
        if (!instance.IsShutdown)
        {
            // The mark first: a trigger that has fired already is seen by the interrupt, or it sees the mark.
            instance.Context[StoppingKey] = true;
            await instance.Standby(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether this process will still run the job, or runs it now.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="ct">Cancellation.</param>
    internal async Task<bool> HoldsAsync(string jobId, CancellationToken ct)
    {
        if (schedulerFactory is null)
        {
            return false;
        }

        var instance = await schedulerFactory.GetScheduler(ct).ConfigureAwait(false);
        return !instance.IsShutdown
               && ((await instance.GetTriggersOfJob(new JobKey(jobId), ct).ConfigureAwait(false)).Count > 0
                   || (await instance.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false)).Any(e => string.Equals(e.JobDetail.Key.Name, jobId, StringComparison.Ordinal)));
    }

    /// <summary>
    /// F372: a job that is not queued again by itself (<see cref="QuartzDelayedJobRecovery.ProcessEndsTooOftenKey"/>) lies in the database only: the process
    /// that had it is gone. A person starts it, and it is the same job.
    /// </summary>
    /// <returns><c>false</c> - there is no such job.</returns>
    private async Task<bool> TakeStoredAsync(IScheduler instance, string jobId, CancellationToken ct)
    {
        if (delayed is null || await delayed.GivenUpAsync(jobId, ct).ConfigureAwait(false) is not { } stored)
        {
            return false;
        }

        var detail = JobBuilder.Create<QuartzJobAdapter>()
            .WithIdentity(jobId)
            .UsingJobData(PayloadKey, QuartzDelayedJobRecovery.WithProcessEnds(stored.Payload, 0))
            .UsingJobData(JobCodeKey, stored.JobCode)
            .UsingJobData(CorrelationKey, NewCorrelationId())
            .StoreDurably()
            .Build();
        CoalescedRequeueListener.Of(instance, logger);
        await instance.AddJob(detail, replace: true, ct).ConfigureAwait(false);
        QuartzDelayedJobStore.Take(jobId);
        return true;
    }

    /// <summary>
    /// Надсилає скасування КОЖНІЙ задачі, що зараз виконується в цьому процесі (U8).
    /// </summary>
    /// <param name="recalculationsStored">
    /// Whether the recalculations of this process are stored for the next one. <c>false</c> - the storing failed: the row of an interrupted
    /// recalculation stays open. It is all that is left of the work, and the next start finds it as it finds one of a process that crashed.
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки задач отримали сигнал.</returns>
    /// <remarks>
    /// ⛔ Для зупинки хоста. <c>WaitForJobsToComplete</c> лише ЧЕКАЄ задачі, а
    /// сигналу їм не дає (<c>interruptJobsOnShutdown</c> у Quartz за
    /// замовчуванням вимкнено): довгий перерахунок обривався разом із процесом
    /// після <c>ShutdownTimeout</c>, і рядок лишався <c>Running</c>. Зі
    /// скасуванням задача встигає вийти через свою гілку
    /// <c>OperationCanceledException</c> і записати <c>Cancelled</c>.
    /// </remarks>
    public async Task<int> InterruptAllAsync(bool recalculationsStored, CancellationToken ct)
    {
        if (schedulerFactory is null)
        {
            return 0;
        }

        var instance = await schedulerFactory.GetScheduler(ct).ConfigureAwait(false);
        if (instance.IsShutdown)
        {
            return 0;
        }

        var interrupted = 0;

        foreach (var executing in await instance.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false))
        {
            if (!recalculationsStored && LostRecalculations.IsRecalculation(executing.JobDetail.JobDataMap.GetString(JobCodeKey)))
            {
                executing.Put(StaysOpenKey, true);
            }

            if (await instance.Interrupt(executing.JobDetail.Key, ct).ConfigureAwait(false))
            {
                interrupted++;
            }
        }

        return interrupted;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Планується НОВИЙ одноразовий триґер на ТОЙ САМИЙ <c>JobKey</c>, а не
    /// новий запис черги: клієнт, що вже показує <c>jobId</c> провальної
    /// задачі, має побачити той самий ідентифікатор знову «у черзі», а не
    /// отримати другий, про який нічого не знає.
    /// <para>
    /// Лічильник ретраїв скидається в нуль явно (<see cref="RetryAttemptKey"/>
    /// у даних нового триґера): ручний перезапуск — це нова спроба людини, а
    /// не продовження вичерпаної автоматичної серії.
    /// </para>
    /// </remarks>
    public async Task<bool> RestartAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        var scheduler = Scheduler(jobId);
        var instance = await scheduler.GetScheduler(ct).ConfigureAwait(false);

        var jobKey = new JobKey(jobId);
        if (!await instance.CheckExists(jobKey, ct).ConfigureAwait(false) && !await TakeStoredAsync(instance, jobId, ct).ConfigureAwait(false))
        {
            return false;
        }

        var trigger = TriggerBuilder.Create()
            .ForJob(jobKey)
            .WithIdentity($"{jobId}-restart-{Guid.NewGuid():N}-trigger")
            .UsingJobData(RetryAttemptKey, "0")
            .UsingJobData(CorrelationKey, NewCorrelationId())
            .StartNow()
            .Build();

        // ✎ Огляд b11-2 (E): у індекс — ДО триґера, нове покоління (перевірка голови не викине повернену задачу).
        // ✎ Огляд b11 №3 (LOW): збій планування повертає ПОПЕРЕДНІЙ запис точно, а не знімає задачу з індексу.
        var previous = QuartzDocumentFifo.EntryOf(instance.SchedulerName, jobId);
        var generation = await instance.GetJobDetail(jobKey, ct).ConfigureAwait(false) is { } restarted
            ? QuartzDocumentFifo.Track(instance.SchedulerName, restarted)
            : 0;
        try
        {
            await instance.ScheduleJob(trigger, ct).ConfigureAwait(false);
        }
        catch
        {
            QuartzDocumentFifo.RollbackIfGeneration(instance.SchedulerName, jobId, generation, previous);
            throw;
        }

        QuartzDocumentFifo.Scheduled(instance.SchedulerName, jobId, generation);

        if (progress is not null && clock is not null)
        {
            await progress.RestartAsync(jobId, clock.UtcNow, ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Читає з <c>itg.JobProgress</c>, а не з внутрішнього стану Quartz.
    /// Інстансів застосунку кілька, і клієнт, що опитує прогрес, потрапляє не
    /// обов'язково на той, який задачу виконує: стан у пам'яті планувальника
    /// відповів би «немає такої».
    /// <para>
    /// Єдиний метод, що без планувальника **не кидає**: питання «як там
    /// задача» має отримати відповідь, а не помилку — інакше екран прогресу
    /// ламається на порожньому місці.
    /// </para>
    /// </remarks>
    public async Task<JobStatus> GetStatusAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        if (progress is null)
        {
            return new JobStatus(jobId, "Unavailable", 0, UnavailableStatusMessage, UnavailableCode);
        }

        return await progress.FindAsync(jobId, ct).ConfigureAwait(false)
               ?? new JobStatus(jobId, "Unknown", 0, null, null);
    }

    /// <inheritdoc />
    /// <remarks>✎ BL-4: payload із деталі задачі (<see cref="PayloadKey"/>) — та сама деталь, яку повторює <see cref="RestartAsync"/>.</remarks>
    public async Task<string?> GetPayloadJsonAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        var instance = await Scheduler(jobId).GetScheduler(ct).ConfigureAwait(false);
        var detail = await instance.GetJobDetail(new JobKey(jobId), ct).ConfigureAwait(false);
        if (detail is null)
        {
            // F372: a job that waits for a person lies in the database only.
            return delayed is not null && await delayed.GivenUpAsync(jobId, ct).ConfigureAwait(false) is { } stored
                ? QuartzDelayedJobRecovery.WithProcessEnds(stored.Payload, 0)
                : null;
        }

        return detail.JobDataMap.ContainsKey(PayloadKey) ? detail.JobDataMap.GetString(PayloadKey) : null;
    }

    /// <inheritdoc />
    public async Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        return progress is null
            ? null
            : await progress.GetCreatedByUserIdAsync(jobId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task MarkAskedAsync(string jobId, int? userId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        // The job is queued: a browser that has gone in the meantime must not leave it without its record.
        return progress is null || userId is not { } person ? Task.CompletedTask : progress.MarkAskedAsync(jobId, person, CancellationToken.None);
    }

    /// <inheritdoc />
    public Task PassRequestsOnAsync(string fromJobId, string toJobId, CancellationToken ct)
        => progress is null ? Task.CompletedTask : progress.PassRequestsOnAsync([fromJobId], toJobId, CancellationToken.None);

    /// <inheritdoc />
    public Task<bool> WasAskedByAsync(string jobId, int userId, CancellationToken ct)
        => progress is null ? Task.FromResult(false) : progress.WasAskedByAsync(jobId, userId, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobSummary>> ListRecentAsync(
        JobListFilter filter, int limit, CancellationToken ct)
        => progress is null
            ? []
            : await progress.ListRecentAsync(filter, limit, ct).ConfigureAwait(false);

    /// <summary>Налаштування серіалізації payload; спільні на всі виклики.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions PayloadOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>Скільки символів відбитка входить у ключ.</summary>
    /// <remarks>
    /// Шістнадцять шістнадцяткових символів — це 64 біти. Колізія на десятках
    /// розкладів неможлива практично, а повний хеш зробив би ключ довшим за
    /// обмеження імені задачі й нечитабельним у журналі.
    /// </remarks>
    internal const int FingerprintLength = 16;

    /// <summary>Сталий відбиток payload.</summary>
    private static string Fingerprint(string json)
        => System.Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(json)))[..FingerprintLength];

    /// <summary>Фабрика планувальника або зрозуміла відмова.</summary>
    private ISchedulerFactory Scheduler(string what)
        => schedulerFactory
           ?? throw new BusinessRuleException(
               UnavailableCode, UnavailableMessage, new Dictionary<string, object?>
               {
                   ["messageKey"] = "err.ECR-SYS-0503.schedulerNotConfigured",
                   ["job"] = what,
               });
}

/// <summary>
/// Payload задач злиття Quartz (O1, <see cref="JobPayloadMerge"/>): актуальне тіло
/// задачі живе тут, а не в <c>JobDataMap</c>, доки задачу не взяв адаптер.
/// </summary>
/// <remarks>
/// ⛔ Межа злиття — <see cref="Take"/> під тим самим замком, що й злиття: або масив
/// потрапив у тіло ДО старту задачі (і вона його порахує), або задача вже стартувала
/// й відчеплена від цілі — і нова постановка стає новою задачею. Перевірка «чи є в
/// задачі триґер» такої межі не дає: триґер спрацьовує незалежно від неї.
/// <para>
/// ⚠ Статичне сховище, ключ — ім'я планувальника й ціль: <c>JobId</c> із GUID
/// унікальний між планувальниками, а черга Quartz однаково в пам'яті процесу.
/// </para>
/// </remarks>
internal static class QuartzPayloadMerges
{
    private static readonly Lock Gate = new();

    private static readonly Dictionary<string, Entry> ByJob = new(StringComparer.Ordinal);

    /// <summary>Ціль → задача, що приймає злиття (щонайбільше одна).</summary>
    private static readonly Dictionary<string, string> OpenByTarget = new(StringComparer.Ordinal);

    /// <summary>Тіла задач, що впали остаточно, від найстарішого (<see cref="MarkFailed"/>).</summary>
    private static readonly LinkedList<string> FailedOrder = new();

    private static readonly Dictionary<string, LinkedListNode<string>> FailedById = new(StringComparer.Ordinal);

    /// <summary>
    /// Задача злиття впала остаточно: тіло лишається для ручного перезапуску, але не вічно —
    /// понад <see cref="QuartzJobScheduler.MaxFailedMergeBodies"/> найстаріше забувається.
    /// </summary>
    /// <remarks>
    /// ⚠ Без межі сховище росло б на кожну Failed задачу формул до рестарту процесу (огляд O1,
    /// косметика). Забуте тіло не ламає перезапуск: адаптер бере payload першої постановки
    /// з <c>JobDataMap</c>, а комірки вичерпаної стелі вже перепоставлено (Д-1).
    /// </remarks>
    public static void MarkFailed(string jobId)
    {
        lock (Gate)
        {
            if (!ByJob.ContainsKey(jobId) || FailedById.ContainsKey(jobId))
            {
                return;
            }

            FailedById[jobId] = FailedOrder.AddLast(jobId);

            while (FailedOrder.Count > QuartzJobScheduler.MaxFailedMergeBodies)
            {
                var oldest = FailedOrder.First!.Value;
                ForgetLocked(oldest);
            }
        }
    }

    /// <summary>Зливає масив у задачу цілі, що чекає, або реєструє <paramref name="newJobId"/>.</summary>
    /// <returns>Задача, що виконає роботу; <c>Created</c> — її треба поставити в Quartz.</returns>
    public static (string JobId, bool Created) MergeOrOpen(
        string scope, string prefix, string path, string json, string newJobId)
    {
        var target = $"{scope}|{prefix}";

        lock (Gate)
        {
            if (OpenByTarget.TryGetValue(target, out var openId)
                && ByJob.TryGetValue(openId, out var open)
                && !open.Taken)
            {
                if (JobPayloadMerge.Merge(open.Payload, json, path, out var fresh) is { } merged)
                {
                    open.Payload = merged;
                    open.Fresh |= fresh;
                    return (openId, false);
                }

                // Не вміщається — наявна лишається як є, ціль переходить до нової.
                OpenByTarget.Remove(target);
            }

            ByJob[newJobId] = new Entry(target) { Payload = json };
            OpenByTarget[target] = newJobId;
            return (newJobId, true);
        }
    }

    /// <summary>
    /// ✎ PERF-06b: зливає тіло <paramref name="json"/> у задачу цілі, що ЧЕКАЄ (зареєстровану й ще не взяту адаптером),
    /// функцією <paramref name="merge"/>; <c>null</c> — такої задачі немає.
    /// </summary>
    /// <param name="scope">Ім'я планувальника.</param>
    /// <param name="prefix">Префікс цілі.</param>
    /// <param name="json">Тіло постановки.</param>
    /// <param name="merge">Злиття (тіло задачі, тіло постановки) → нове тіло.</param>
    public static string? MergeOpen(string scope, string prefix, string json, Func<string, string, string> merge)
        => MergeOpen(scope, prefix, json, merge, out _, out _);

    /// <summary>
    /// ✎ D-582: <see cref="MergeOpen(string, string, string, Func{string, string, string})"/>, що повертає й злите тіло з
    /// номером злиття (зростає під тим самим замком) — для довговічного сліду задачі, що чекає.
    /// </summary>
    /// <param name="scope">Ім'я планувальника.</param>
    /// <param name="prefix">Префікс цілі.</param>
    /// <param name="json">Тіло постановки.</param>
    /// <param name="merge">Злиття.</param>
    /// <param name="merged">Злите тіло; <c>null</c> — задачі немає.</param>
    /// <param name="revision">Номер злиття.</param>
    public static string? MergeOpen(
        string scope, string prefix, string json, Func<string, string, string> merge, out string? merged, out long revision)
    {
        ArgumentNullException.ThrowIfNull(merge);
        var target = $"{scope}|{prefix}";

        lock (Gate)
        {
            if (OpenByTarget.TryGetValue(target, out var openId)
                && ByJob.TryGetValue(openId, out var open)
                && !open.Taken)
            {
                open.Payload = merge(open.Payload, json);
                merged = open.Payload;
                revision = ++mergeRevision;
                return openId;
            }

            merged = null;
            revision = 0;
            return null;
        }
    }

    /// <summary>Лічильник злиттів (під <see cref="Gate"/>).</summary>
    private static long mergeRevision;

    /// <summary>✎ PERF-06b: реєструє тіло нової задачі цілі як відкрите для злиття (<see cref="MergeOpen(string, string, string, Func{string, string, string})"/>).</summary>
    /// <param name="scope">Ім'я планувальника.</param>
    /// <param name="prefix">Префікс цілі.</param>
    /// <param name="json">Тіло.</param>
    /// <param name="jobId">Нова задача.</param>
    public static void Open(string scope, string prefix, string json, string jobId)
    {
        var target = $"{scope}|{prefix}";

        lock (Gate)
        {
            ByJob[jobId] = new Entry(target) { Payload = json };
            OpenByTarget[target] = jobId;
        }
    }

    /// <summary>Адаптер бере тіло задачі на старті; далі злиття в неї не йде.</summary>
    /// <returns><c>null</c> — задача не злиття (тіло — у <c>JobDataMap</c>).</returns>
    /// <param name="jobId">Задача.</param>
    /// <param name="fresh">
    /// Від попереднього взяття в тіло злито НОВІ комірки (Д-1 огляду O1): відлік стелі
    /// відкладень, що живе в триґері, для цього прогону починається заново.
    /// </param>
    public static string? Take(string jobId, out bool fresh)
    {
        lock (Gate)
        {
            fresh = false;
            if (!ByJob.TryGetValue(jobId, out var entry))
            {
                return null;
            }

            fresh = entry.Fresh;
            entry.Fresh = false;
            entry.Taken = true;
            Revive(jobId);
            if (OpenByTarget.TryGetValue(entry.Target, out var open) && string.Equals(open, jobId, StringComparison.Ordinal))
            {
                OpenByTarget.Remove(entry.Target);
            }

            return entry.Payload;
        }
    }

    /// <summary>What the job is asked for now; <c>null</c> - it has ended, or its type has no rule of merging.</summary>
    /// <param name="jobId">Job.</param>
    public static string? BodyOf(string jobId)
    {
        lock (Gate)
        {
            return ByJob.GetValueOrDefault(jobId)?.Payload;
        }
    }

    /// <summary>Задача знову чекає (відкладення, ретрай): приймає злиття, якщо ціль вільна.</summary>
    public static void Reopen(string jobId)
    {
        lock (Gate)
        {
            if (ByJob.TryGetValue(jobId, out var entry) && !OpenByTarget.ContainsKey(entry.Target))
            {
                entry.Taken = false;
                OpenByTarget[entry.Target] = jobId;
            }
        }
    }

    /// <summary>Merged body of the job; <c>null</c> - it has none.</summary>
    public static string? Peek(string jobId)
    {
        lock (Gate)
        {
            return ByJob.TryGetValue(jobId, out var entry) ? entry.Payload : null;
        }
    }

    /// <summary>Задача завершилась або знята — тіло більше не потрібне.</summary>
    public static void Forget(string jobId)
    {
        lock (Gate)
        {
            ForgetLocked(jobId);
        }
    }

    /// <summary>Знімає позначку «впала остаточно» (перезапуск: задача знову жива).</summary>
    private static void Revive(string jobId)
    {
        if (FailedById.Remove(jobId, out var node))
        {
            FailedOrder.Remove(node);
        }
    }

    private static void ForgetLocked(string jobId)
    {
        Revive(jobId);

        if (ByJob.Remove(jobId, out var entry)
            && OpenByTarget.TryGetValue(entry.Target, out var open)
            && string.Equals(open, jobId, StringComparison.Ordinal))
        {
            OpenByTarget.Remove(entry.Target);
        }
    }

    private sealed class Entry(string target)
    {
        public string Target { get; } = target;

        public required string Payload { get; set; }

        public bool Taken { get; set; }

        /// <summary>Злиття додало нові комірки після останнього <see cref="Take"/>.</summary>
        public bool Fresh { get; set; }
    }
}

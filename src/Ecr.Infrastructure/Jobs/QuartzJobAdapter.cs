using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Місток між Quartz і <see cref="IBackgroundJob"/>.
/// </summary>
/// <remarks>
/// ⚠ Існує саме щоб специфіка Quartz **не протікала в задачі**. Порт
/// <c>IBackgroundJobScheduler</c> уведений заради того, щоб заміна
/// планувальника коштувала день (D-09); якби кожна задача реалізовувала
/// <c>IJob</c>, заміна означала б переписати їх усі.
/// <para>
/// Задача створюється в СВОЄМУ scope: вона працює з <c>DbContext</c>, а той
/// scoped. Виконання в кореневому провайдері дало б один контекст на всі
/// прогони — і перший же паралельний прогін зіпсував би стан другого.
/// </para>
/// </remarks>
[DisallowConcurrentExecution]
public sealed partial class QuartzJobAdapter(
    IServiceProvider services, ILogger<QuartzJobAdapter> logger) : IJob
{
    /// <summary>
    /// Скільки РЕТРАЇВ (не спроб) дозволено після першого провалу (D-134, №11
    /// T10 #40) — <see cref="JobRetryPolicy.MaxRetryAttempts"/>.
    /// </summary>
    public const int MaxRetryAttempts = JobRetryPolicy.MaxRetryAttempts;

    /// <summary>Базова затримка відступу — <see cref="JobRetryPolicy.RetryBaseDelay"/>.</summary>
    public static readonly TimeSpan RetryBaseDelay = JobRetryPolicy.RetryBaseDelay;

    /// <summary>Стан скасованої задачі в <c>itg.JobProgress</c>.</summary>
    private const string CancelledState = "Cancelled";

    /// <summary>✎ D-582: знімає довговічний слід відкладеної постановки (<see cref="QuartzDelayedJobStore"/>), якщо він є.</summary>
    private static async Task ForgetDelayedAsync(IServiceProvider provider, string jobId)
    {
        if (QuartzDelayedJobStore.IsTracked(jobId) && provider.GetService<QuartzDelayedJobStore>() is { } delayed)
        {
            await delayed.DeleteAsync(jobId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task Execute(IJobExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var started = false;
        try
        {
            await RunAsync(context, () => started = true).ConfigureAwait(false);
        }
        catch (Exception ex) when (!started)
        {
            if (!await ComesBackAsync(context, ex).ConfigureAwait(false))
            {
                throw;
            }
        }
    }

    private async Task RunAsync(IJobExecutionContext context, Action started)
    {
        var jobId = context.JobDetail.Key.Name;
        var typeName = context.JobDetail.JobDataMap.GetString(QuartzJobScheduler.JobCodeKey);

        // The service stops: its running jobs get their cancellation once, and one that starts now would get none. Its row stays as it is,
        // and the next start does with it what it does with every job that was still waiting.
        if (QuartzJobScheduler.IsStopping(context.Scheduler))
        {
            LogNotStartedWhileStopping(logger, jobId, typeName ?? "—");
            return;
        }

        // What this method itself asks of the database: short statements, but the stop must not wait for one either.
        using var stop = new OffThreadCancellation(jobId, logger, context.CancellationToken);

        // ⚠ O1: задача злиття (IFormulaRecalculationJob) несе актуальне тіло в
        // QuartzPayloadMerges — з масивами постановок, злитих, поки вона чекала.
        // Д-1: `freshCells` — з минулого прогону злито нові комірки, відлік стелі з триґера не діє.
        var payload = QuartzPayloadMerges.Take(jobId, out var freshCells)
                      ?? context.JobDetail.JobDataMap.GetString(QuartzJobScheduler.PayloadKey);

        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;

        var job = Resolve(provider, typeName);
        if (job is null)
        {
            // ⛔ Невідома задача — гучна відмова, не тиша. Запис у черзі, який
            // нікому виконувати, інакше просто зникав би: клієнт бачив би
            // «виконується» вічно.
            LogUnknownJob(logger, typeName ?? "—", jobId);
            throw new JobExecutionException($"Job '{typeName}' is not registered.");
        }

        var progress = provider.GetService<IJobProgressStore>();
        var clock = provider.GetRequiredService<IClock>();

        // ✎ P3 (вікно обслуговування, §10.3): на паузі задача не стартує — повторна перевірка через хвилину, спробу не
        // зараховано, час паузи в стелю відкладень не йде. Перевірка ПЕРША: задача на паузі не займає ні місця FIFO
        // документа, ні місця межі типу, ні лока розкладу.
        if (await DeferForMaintenanceAsync(context, provider, job, jobId, typeName, clock, stop.Token).ConfigureAwait(false))
        {
            QuartzPayloadMerges.Reopen(jobId);
            return;
        }

        // ✎ M11 (W15z, JQ-FIFO у Quartz): раніше поставлений перерахунок того самого документа ще чекає чи виконується —
        // ця задача стає за ним (відкладення без відліку стелі, як очікування місця нижче), а не обганяє його, коли лок
        // документа звільнився в мить її триґера. Натискання людини не стоїть за системними (прохід «спершу ручні»).
        // ✎ integ-recalc-coalesce: номер звільнення лока документа — ДО перевірки черги: задача, що стала за ранішою, будиться
        // її звільненням лока (повтор черги — лише запобіжник).
        var fifoDocument = QuartzDocumentFifo.DocumentOf(context.JobDetail);
        var fifoGeneration = fifoDocument is { } fd ? DocumentRecalcWaiters.Generation(fd) : 0;
        if (QuartzDocumentFifo.AppliesTo(typeName)
            && !RecalculationJob.IsManualPress(job.GetType(), payload)
            && await QuartzDocumentFifo.EarlierPendingAsync(context.Scheduler, context.JobDetail, stop.Token)
                .ConfigureAwait(false) is { } ahead)
        {
            var fifoDelay = provider.GetService<QuartzDocumentFifoSettings>()?.RetryDelay ?? QuartzDocumentFifo.DefaultRetryDelay;
            LogDocumentFifoWait(logger, jobId, ahead, fifoDelay);
            var fifoTrigger = await ScheduleDeferredAsync(context, CorrelationOf(context), fifoDelay, DeferredSince(context))
                .ConfigureAwait(false);
            QuartzPayloadMerges.Reopen(jobId);
            if (fifoDocument is { } waitingDocument)
            {
                Park(context.Scheduler, fifoTrigger, waitingDocument, fifoGeneration);
            }

            return;
        }

        // ⛔ AN-116 (P1-06): межа за ТИПОМ — експорт/імпорт Excel не більше `Jobs:Excel:MaxConcurrency`
        // одночасно. Понад межу задача не чекає на потоці пулу (тримала б його, як лок у I2), а отримує
        // одноразовий триґер через відступ — і рядок лишається Queued. Перевірка ДО виміру затримки старту:
        // відкладена задача ще не взята виконавцем. Порт необов'язковий, як і решта нижче.
        //
        // ⛔ Z5-04 / R2-03: (1) черга чекаючих - FIFO (`TryEnter(тип, jobId)`): вільне місце дістається тій, що чекає
        // найдовше, а не тій, чий триґер відкладення спрацював першим; (2) очікування місця НЕ запускає відлік стелі
        // відкладень (30 хв, `JobDeferral.MaxDeferral`): вона міряє лок ресурсу, а не чергу за потоком Excel. Доти
        // триґер очікування ніс «момент першого відкладення» = вхід у чергу, і книга, що простояла в черзі довго,
        // першим же відкладенням за ЛОКОМ була вже «вичерпаною» й закривалася Failed. Тут лишається лише той відлік,
        // що вже був (задача могла відкладатись за локом до цього).
        var limiter = provider.GetService<QuartzJobTypeLimiter>();
        //
        // ⛔ F1 (WW-02): ту саму межу з FIFO мають ДІТИ розкладу перерахунку проєкту (`fanOutParentJobId` у тілі) -
        // не більше `Jobs:Recalculation:FanOutMaxConcurrency` одночасно; ручний перерахунок документа й
        // інкрементний після PATCH під неї не потрапляють.
        var fanOutChild = limiter is not null && RecalculationJob.IsFanOutChild(job.GetType(), payload);

        // ✎ PERF-05 (D-564c, огляд M3): глобальна стеля перерахунків, останнє місце — натисканню людини.
        var manualPress = limiter is not null && RecalculationJob.IsManualPress(job.GetType(), payload);

        // ✎ CALC-ENGINE-PERF (крок 1): номер звільнення місця — ДО спроби: звільнення між відмовою і паркуванням не губиться.
        var limiterGeneration = limiter?.ReleaseGeneration ?? 0;
        // ✎ CALC-ENGINE-PERF (крок 4): автоперерахунок після правки — інтерактивний лише з резервом (Jobs:Recalculation:InteractiveReserved ≥ 1).
        var afterEdit = limiter is { InteractiveReserved: > 0 }
                        && QuartzJobTypeLimiter.IsAfterEditTarget(QuartzJobScheduler.TargetPrefixOfJobId(jobId));
        using var typeSlot = limiter?.TryEnter(job.GetType(), jobId, fanOutChild, manualPress, afterEdit);
        if (limiter is not null && typeSlot is null)
        {
            LogJobTypeLimitReached(
                logger, jobId, typeName ?? "—",
                fanOutChild ? limiter.RecalcFanOutMaxConcurrency : limiter.ExcelMaxConcurrency, limiter.RetryDelay);
            var limitTrigger = await ScheduleDeferredAsync(
                    context, CorrelationOf(context), limiter.RetryDelay, DeferredSince(context))
                .ConfigureAwait(false);

            // Тіло злиття (O1), якщо було, лишається задачі до наступного триґера.
            QuartzPayloadMerges.Reopen(jobId);

            // ✎ CALC-ENGINE-PERF (крок 1): звільнення місця будить голову черги — триґер лише запобіжник. Паркування —
            // ОСТАННІМ: розбуджена задача мусить застати відкрите злиття й свій триґер.
            var scheduler = context.Scheduler;
            limiter.Park(jobId, limiterGeneration, () => WakeAsync(scheduler, limitTrigger));
            return;
        }

        // ⚠ Затримка старту (`ФВ-12.2`, `tz/08` §8.3) — ТУТ, а не після
        // блокування нижче: задача вже взята виконавцем, і все, що йде далі, —
        // це вже її робота, а не чекання в черзі. Міряти після лока означало б
        // домішувати до затримки конкуренцію інстансів.
        //
        // ⚠ Порт НЕОБОВ'ЯЗКОВИЙ (`GetService`, не `GetRequiredService`), як і
        // `IJobProgressStore` вище: у прогонах без метрик задачі мусять
        // виконуватись, а не падати на відсутньому спостерігачі.
        RecordStartLatency(
            provider.GetService<IJobStartMetrics>(),
            context.JobDetail.JobDataMap,
            clock,
            typeName);

        // ⛔ Q-223 (`Jobs`-секція): job поставлена через ScheduleAsync (крон) —
        // той самий детермінований ключ зареєстрований на КОЖНОМУ інстансі
        // окремо, тож без координації N інстансів виконали б її N разів на
        // один тик. Лок — негайна спроба, без очікування: якщо інший
        // інстанс уже виконує цю саму job, цей тик просто пропускається, а
        // не чекає й не дублює роботу пізніше.
        var isRecurring = QuartzJobScheduler.IsRecurring(context.JobDetail);

        await using var distributedLock = isRecurring
            ? await SqlDistributedLock.TryAcquireAsync(
                    provider.GetRequiredService<EcrDbContext>().Database.GetConnectionString()
                        ?? throw new InvalidOperationException("The context has no connection string."),
                    QuartzJobScheduler.LockNameOf(jobId), stop.Token)
                .ConfigureAwait(false)
            : null;

        if (isRecurring && distributedLock is null)
        {
            LogJobSkippedElsewhere(logger, jobId, typeName ?? "—");
            return;
        }

        // BE-08: спроба від 1 (ретраї Quartz рахуються від 0), кореляція — та,
        // що вже в логах запиту-постановника; scope несе її в УСІ рядки логу
        // задачі (MEL-scope спільний для всіх логерів цього async-потоку).
        var attemptNumber = CurrentAttempt(context) + 1;
        var correlationId = CorrelationOf(context);
        using var logScope = logger.BeginScope(
            new Dictionary<string, object> { ["CorrelationId"] = correlationId });
        using var jobCorrelation = JobCorrelation.Begin(correlationId);

        // ⛔ Скасовану задачу з черги не запускаємо. Скасування з ІНШОГО
        // інстанса не може зняти задачу з цієї черги (вона в пам'яті цього
        // процесу) — воно лишає рядок `Cancelled` (`QuartzJobScheduler.CancelAsync`),
        // і саме тут це стає відмовою від старту. Без перевірки `Begin`
        // переписав би `Cancelled` на `Running`, і скасування мовчки не діяло б.
        // Розклад не перевіряється: `Cancelled` його рядка — це про МИНУЛИЙ тик.
        if (!isRecurring && progress is not null
            && await progress.FindAsync(jobId, stop.Token).ConfigureAwait(false)
                is { State: CancelledState })
        {
            LogJobSkippedCancelled(logger, jobId, typeName ?? "—");
            await MarkReadersOfNotDoneAsync(jobId, typeName, payload).ConfigureAwait(false);
            await context.Scheduler.DeleteJob(context.JobDetail.Key, CancellationToken.None).ConfigureAwait(false);
            QuartzPayloadMerges.Forget(jobId);
            QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);
            await ForgetDelayedAsync(provider, jobId).ConfigureAwait(false);
            return;
        }

        // F372: another server has queued the job while the database was away here. What was asked of the job here since then is only here: then it runs.
        if (!isRecurring
            && string.Equals(payload, context.JobDetail.JobDataMap.GetString(QuartzJobScheduler.PayloadKey), StringComparison.Ordinal)
            && await IsLeftToAnotherAsync(context, jobId, typeName).ConfigureAwait(false))
        {
            return;
        }

        // ✎ D-582: the next process repeats a recalculation by its open row (LostRecalculations). F372: nothing else repeats any other job, so its
        // stored row stays until the run is over.
        if (LostRecalculations.IsRecalculation(typeName))
        {
            await ForgetDelayedAsync(provider, jobId).ConfigureAwait(false);
        }

        await StartAsync(progress, jobId, typeName!, attemptNumber, correlationId, clock, stop.Token)
            .ConfigureAwait(false);
        started();

        // ⚠ Власний токен задачі — зв'язаний із токеном Quartz. Quartz скасовує
        // свій на `Interrupt` (скасування на цьому інстансі, зупинка хоста), а
        // цей додатково скасовує биття серця, коли рядок закрили ЗЗОВНІ —
        // скасуванням з іншого інстанса.
        using var interrupted = new OffThreadCancellation(jobId, logger, context.CancellationToken);
        var jobCancel = interrupted.Source;

        // ⛔ Биття серця на весь час виконання. Прибирання покинутих
        // (`IJobProgressStore.FailStaleAsync`) відрізняє покинуту задачу від
        // чужої живої саме за ним; без биття довга задача, яка не звітує
        // відсотків (імпорт великого файлу), через п'ять хвилин виглядала б
        // покинутою — і перезапуск сусіднього інстанса вбивав би її так само,
        // як до виправлення. Насос живе в СВОЄМУ scope: `DbContext` scoped і
        // не потокобезпечний, а задача в цю мить користується своїм.
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = HeartbeatLoopAsync(jobId, typeName, jobCancel, heartbeatStop.Token);

        try
        {
            await job.ExecuteAsync(
                payload,
                new StoreJobProgress(progress, jobId, clock),
                jobCancel.Token).ConfigureAwait(false);

            // ✎ Огляд b11-2 (H): злита під час прогону робота — у чергу ДО кінцевого стану (без шпарини для F5).
            await QuartzJobScheduler.RequeueDirtyBeforeFinishAsync(context.Scheduler, jobId).ConfigureAwait(false);
            if (await IsTakenAsync(jobId, typeName).ConfigureAwait(false))
            {
                LogTaken(logger, jobId, typeName ?? "—");
            }
            else
            {
                await FinishAsync(progress, jobId, "Succeeded", null, clock, stop.Token)
                    .ConfigureAwait(false);
            }

            await RunIsOverAsync(jobId).ConfigureAwait(false);

            // ⚠ Дурабельність (QuartzJobScheduler.EnqueueCoreAsync) існує
            // ЛИШЕ заради ручного перезапуску провалу — успіх її не потребує,
            // і держати деталь задачі в пам'яті планувальника навічно означало
            // б повільну витік пам'яті на кожен успішний прогін.
            //
            // ⛔ Лише РАЗОВА. У розкладу ключ той самий, що в крон-тригера, а
            // DeleteJob знімає задачу разом із тригерами: сховище в пам'яті,
            // розклади ставляться тільки на старті — тож задача за розкладом
            // відпрацьовувала б рівно один раз до наступного рестарту.
            if (!isRecurring)
            {
                await context.Scheduler.DeleteJob(context.JobDetail.Key, CancellationToken.None)
                    .ConfigureAwait(false);
                QuartzPayloadMerges.Forget(jobId);
                QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || jobCancel.IsCancellationRequested)
        {
            // Скасування — не провал: його попросили. Але й не успіх, і стан
            // мусить це розрізняти.
            // ⛔ An interrupted command of the database ends with a SqlException, not with a cancellation. Repeated, it would run although it
            // was cancelled; when the service stops, no attempt follows, and a row left open looks like a job lost by a crash.
            // ⛔ Only an interrupted job: one that ends by itself while the service stops stays open, or it is not stored for the next process.
            if (ex is not OperationCanceledException)
            {
                provider.GetService<EcrDbContext>()?.ChangeTracker.Clear();
                LogJobInterrupted(logger, jobId, typeName ?? "—", ex);
            }

            await QuartzJobScheduler.RequeueDirtyBeforeFinishAsync(context.Scheduler, jobId).ConfigureAwait(false);
            await MarkReadersOfNotDoneAsync(jobId, typeName, payload).ConfigureAwait(false);
            if (context.Get(QuartzJobScheduler.StaysOpenKey) is true
                || (QuartzJobScheduler.IsStopping(context.Scheduler) && QuartzDelayedJobStore.IsTracked(jobId)))
            {
                LogRowStaysOpen(logger, jobId, typeName ?? "—");
                throw;
            }

            await FinishAsync(progress, jobId, CancelledState, null, clock, CancellationToken.None)
                .ConfigureAwait(false);
            await RunIsOverAsync(jobId).ConfigureAwait(false);

            // ⛔ Скасовано ПОТОЧНИЙ прогін, а не розклад — див. гілку успіху.
            if (!isRecurring)
            {
                await context.Scheduler.DeleteJob(context.JobDetail.Key, CancellationToken.None)
                    .ConfigureAwait(false);
                QuartzPayloadMerges.Forget(jobId);
                QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);
            }

            throw;
        }
        catch (JobDeferredException deferred)
        {
            if (await IsLeftToAnotherAsync(context, jobId, typeName).ConfigureAwait(false))
            {
                return;
            }

            // ⛔ O1 (I2 ФВ-9.8): ресурс зайнятий — новий триґер через відступ з ТИМ
            // САМИМ лічильником спроби, і потік пулу вільний одразу. Очікування лока
            // всередині задачі тримало б потік: у I2 так стояли всі 10 потоків Quartz.
            // ⛔ Д-1 (огляд O1): свіжа дельта — нова серія, а не чужий відлік з триґера.
            var since = freshCells ? null : DeferredSince(context);
            var now = clock.UtcNow;

            // ⛔ Стеля (борг O1): лок, що не звільняється, — Failed, а не вічні триґери.
            // AN-13 D4: стеля — з конфігурації (`JobWorkerOptions` реєструє й режим Quartz), а не константа.
            var maxDeferral = provider.GetService<JobWorkerOptions>()?.MaxDeferral ?? JobDeferral.MaxDeferral;
            if (JobDeferral.IsExhausted(since, now, maxDeferral))
            {
                var waited = now - since!.Value;
                LogDeferralExhausted(logger, jobId, typeName ?? "—", deferred.Resource ?? deferred.ExhaustedKey ?? "—", JobDeferral.Format(waited));
                Observability.InfrastructureMetrics.RecordJobFailed(typeName, "deferral_exhausted");

                // ✎ Огляд b11 №3 (LOW): злиття, що прийшли під час виконання, і комірки самої задачі — у чергу ДО запису
                // Failed: інакше між Failed і перепостановкою ворота F5 не бачили б живої задачі документа.
                await QuartzJobScheduler.RequeueDirtyBeforeFinishAsync(context.Scheduler, jobId).ConfigureAwait(false);
                await RequeueExhaustedAsync(context, jobId, typeName, payload, progress, clock).ConfigureAwait(false);
                await MarkReadersOfNotDoneAsync(jobId, typeName, payload).ConfigureAwait(false);

                await StopHeartbeatAsync(heartbeatStop, heartbeat).ConfigureAwait(false);
                await FailedAsync(
                        provider,
                        jobId,
                        async () =>
                        {
                            if (progress is not null)
                            {
                                await progress.ReportAsync(
                                        jobId, 0, JobDeferral.Envelope(deferred, waited), now, CancellationToken.None)
                                    .ConfigureAwait(false);
                            }

                            await FinishAsync(
                                    progress, jobId, "Failed",
                                    JobDeferral.ErrorText(deferred, waited),
                                    clock, CancellationToken.None)
                                .ConfigureAwait(false);
                        })
                    .ConfigureAwait(false);

                QuartzPayloadMerges.MarkFailed(jobId);
                QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);

                // ⚠ Деталь лишається (дурабельна) — для ручного перезапуску, як у провалу нижче.
                throw new JobExecutionException(deferred, refireImmediately: false);
            }

            // ✎ integ-recalc-coalesce (рішення людини 17.12): лок документа зайнятий — не фіксовані 5 с, а паркування до його
            // звільнення (DocumentRecalcWaiters); триґер — лише запобіжник 1 → 2 → 4 → 5 с (власник лока в іншому процесі).
            var parkDocument = deferred.DocumentId;
            var delay = parkDocument is null
                ? deferred.Delay
                : RecalculationDocumentLock.ParkBackstopAfter(since is { } first ? now - first : TimeSpan.Zero);
            LogJobDeferred(logger, jobId, typeName ?? "—", delay);
            var deferredTrigger = await ScheduleDeferredAsync(context, correlationId, delay, since ?? now)
                .ConfigureAwait(false);

            // Задача чекає в черзі, а не виконується: стан — Queued до наступного триґера.
            if (progress is not null)
            {
                await WriteProgressAsync(
                        jobId,
                        () => progress.QueueAsync(jobId, typeName!, now, CancellationToken.None, correlationId: correlationId))
                    .ConfigureAwait(false);
            }

            // Задача знову чекає — злиття масиву йде в неї (O1).
            QuartzPayloadMerges.Reopen(jobId);

            // ⚠ Паркування — ОСТАННІМ: розбуджена задача мусить застати свій стан Queued і відкрите злиття.
            if (parkDocument is { } waitingDocument)
            {
                Park(context.Scheduler, deferredTrigger, waitingDocument, deferred.ReleaseGeneration);
            }
        }
        catch (Exception ex)
        {
            // ⛔ RC15 (RACE-FIRST-COLLECT): сховище прогресу ділить із задачею ОДИН контекст. Збій задачі
            // лишає в трекері додані, але не збережені сутності (напр. рядок, що програв UQ_TableRow_Key), і
            // запис `Failed` падав на тому самому дублікаті - задача лишалась `Running` назавжди. Після збою
            // незбережені зміни задачі не потрібні нікому: скидаємо трекер до запису статусу.
            provider.GetService<EcrDbContext>()?.ChangeTracker.Clear();
            if (await IsLeftToAnotherAsync(context, jobId, typeName).ConfigureAwait(false))
            {
                return;
            }

            var attempt = CurrentAttempt(context);

            if (JobRetryPolicy.ShouldRetry(attempt, ex))
            {
                // ⚠ Ретрай — НЕ Failed. Клієнт, що опитує стан, має й далі
                // бачити задачу «у виконанні», а не короткий спалах «провалу»,
                // який за кілька секунд сам собою стає «виконується» знову.
                LogJobRetrying(logger, jobId, typeName ?? "—", ex);
                await ScheduleRetryAsync(context, attempt, correlationId, progress, clock, ex).ConfigureAwait(false);

                // У паузі ретраю задача знову чекає — злиття йде в неї (O1).
                QuartzPayloadMerges.Reopen(jobId);
                return;
            }

            await QuartzJobScheduler.RequeueDirtyBeforeFinishAsync(context.Scheduler, jobId).ConfigureAwait(false);
            await MarkReadersOfNotDoneAsync(jobId, typeName, payload).ConfigureAwait(false);

            // ⚠ Текст помилки в прогрес — БЕЗ стека (ФВ-6.11, D-11): стек
            // виносить назовні шляхи, імена і подекуди значення.
            //
            // ⚠ І вкорочений до межі стовпця: `Error` тримає 2000 символів, а
            // `ex.Message` не обмежений нічим.
            // The heartbeat first: it opens a row that somebody else has closed, and must not see this one closed.
            await StopHeartbeatAsync(heartbeatStop, heartbeat).ConfigureAwait(false);
            await FailedAsync(
                    provider,
                    jobId,
                    () => FinishAsync(
                        progress,
                        jobId,
                        "Failed",
                        // ⛔ V-03: текст винятку БАЗИ (імена об'єктів, значення
                        // ключа) у `/jobs` не йде — лише в журнал рядком нижче.
                        JobRetryPolicy.FailureText(ex, correlationId),
                        clock,
                        CancellationToken.None,
                        JobRetryPolicy.ErrorCodeOf(ex),
                        JobRetryPolicy.FailureDetails(ex)))
                .ConfigureAwait(false);

            LogJobFailed(logger, jobId, typeName ?? "—", ex);
            Observability.InfrastructureMetrics.RecordJobFailed(typeName, "error");

            // Тіло задачі злиття — для ручного перезапуску, але в межах (огляд O1, косметика).
            QuartzPayloadMerges.MarkFailed(jobId);
            QuartzDocumentFifo.Forget(context.Scheduler.SchedulerName, jobId);

            // ⛔ Деталь задачі НЕ видаляється тут. Дурабельна саме на цей
            // випадок (QuartzJobScheduler.EnqueueCoreAsync): без неї
            // IBackgroundJobScheduler.RestartAsync не мав би що перезапускати
            // — Quartz прибрав би задачу сам одразу після цього прогону.
            throw new JobExecutionException(ex, refireImmediately: false);
        }
        finally
        {
            // ⚠ Саме `finally`, а не зупинка в кожній гілці: гілок чотири
            // (успіх, скасування, ретрай, остаточний провал), і та, яку
            // забули б додати п'ятою, лишила б насос бити по задачі, що вже
            // завершилася. Пізнє биття саме по собі нешкідливе
            // (`HeartbeatAsync` фільтрує за станом), але вічний таймер на
            // кожен прогін — це витік.
            await StopHeartbeatAsync(heartbeatStop, heartbeat).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The job ends without its result: the months that read what it had to work out are marked before its row says so, that is while the
    /// submission still waits for it. Also when the service stops, though the job is stored for the next process then: the storing may fail,
    /// and the run that follows takes the mark away.
    /// </summary>
    private async Task MarkReadersOfNotDoneAsync(string jobId, string? typeName, string? payload)
    {
        if (!FailedFormulaJobMarks.IsCandidate(typeName))
        {
            return;
        }

        try
        {
            await using var scope = services.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<FailedFormulaJobMarks>() is { } marks)
            {
                await marks.OnNotDoneAsync(jobId, payload, CancellationToken.None).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The job is over with or without the marks: its row must be closed.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogReadersNotMarked(logger, jobId, ex);
        }
    }

    /// <summary>Зупиняє насос биття і дочікується його завершення.</summary>
    private static async Task StopHeartbeatAsync(CancellationTokenSource stop, Task loop)
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
    }

    /// <summary>
    /// Поки задача виконується — підтверджує сховищу, що вона жива.
    /// </summary>
    /// <remarks>
    /// ⚠ Цикл НЕ кидає: його дочікуються у <c>finally</c>, і виняток звідти
    /// підмінив би справжню причину провалу задачі биттям серця. Пропущений
    /// удар не є втратою — межа застарілості
    /// (<see cref="IJobProgressStore.StaleAfter"/>) удесятеро більша за
    /// інтервал, тож збій БД мусить тривати п'ять хвилин поспіль, щоб
    /// вплинути хоч на щось. Помилка не ковтається мовчки: вона йде в лог.
    /// </remarks>
    /// <param name="jobId">Задача.</param>
    /// <param name="typeName">Its type, for the log.</param>
    /// <param name="jobCancel">Токен задачі — скасовується, коли рядок закрили ззовні як <c>Cancelled</c>.</param>
    /// <param name="ct">Зупинка самого насоса.</param>
    private async Task HeartbeatLoopAsync(string jobId, string? typeName, CancellationTokenSource jobCancel, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(
            services.GetService<JobHeartbeatSettings>()?.Interval ?? IJobProgressStore.HeartbeatInterval);

        // ⚠ Зупинка через Dispose, а не через токен у WaitForNextTickAsync:
        // токен змусив би метод кинути OperationCanceledException рівно в
        // `finally`, а Dispose просто повертає false — цикл виходить негайно
        // й тихо, не чекаючи решти тридцяти секунд.
        using var stop = ct.Register(timer.Dispose);

        while (await timer.WaitForNextTickAsync(CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                using var scope = services.CreateScope();

                var store = scope.ServiceProvider.GetService<IJobProgressStore>();
                if (store is null)
                {
                    return;
                }

                var alive = await store.HeartbeatAsync(
                        jobId,
                        scope.ServiceProvider.GetRequiredService<IClock>().UtcNow,
                        CancellationToken.None)
                    .ConfigureAwait(false);

                // ⚠ Рядок уже не активний — його закрили ЗЗОВНІ. Лише
                // `Cancelled` означає «зупинись» (скасування з іншого інстанса,
                // де цієї задачі в пам'яті немає). `Failed` від прибирання після
                // довгого збою БД — не прохання: задача жива, доробить і
                // запише справжній результат.
                if (alive)
                {
                    continue;
                }

                if (await store.FindAsync(jobId, CancellationToken.None).ConfigureAwait(false)
                        is { State: CancelledState })
                {
                    LogJobCancelledElsewhere(logger, jobId);
                    await jobCancel.CancelAsync().ConfigureAwait(false);
                    return;
                }

                // F372: closed by another server, which would queue it again after a longer silence.
                await IsTakenAsync(jobId, typeName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogHeartbeatFailed(logger, jobId, ex);
            }
        }
    }

    /// <summary>Скільки РЕТРАЇВ уже було — з даних триґера, що щойно відпрацював.</summary>
    private static int CurrentAttempt(IJobExecutionContext context)
    {
        var map = context.Trigger?.JobDataMap;

        return map is not null
               && map.ContainsKey(QuartzJobScheduler.RetryAttemptKey)
               && int.TryParse(
                   map.GetString(QuartzJobScheduler.RetryAttemptKey), out var attempt)
            ? attempt
            : 0;
    }

    /// <summary>Момент першого відкладення з триґера; <c>null</c> — прогін не з відкладення.</summary>
    private static DateTime? DeferredSince(IJobExecutionContext context)
    {
        var map = context.Trigger?.JobDataMap;

        return map is not null
               && map.ContainsKey(JobDeferral.QuartzSinceKey)
               && long.TryParse(
                   map.GetString(JobDeferral.QuartzSinceKey), NumberStyles.Integer, CultureInfo.InvariantCulture,
                   out var ticks)
               && ticks > 0 && ticks <= DateTime.MaxValue.Ticks
            ? new DateTime(ticks, DateTimeKind.Utc)
            : null;
    }

    /// <summary>
    /// Кореляція прогону: триґер (ретрай, ручний перезапуск) → задача
    /// (постановка) → нова (розклад: нічний прогін не має запиту-причини).
    /// </summary>
    private static string CorrelationOf(IJobExecutionContext context)
    {
        foreach (var map in new[] { context.Trigger?.JobDataMap, context.JobDetail.JobDataMap })
        {
            if (map is not null
                && map.ContainsKey(QuartzJobScheduler.CorrelationKey)
                && map.GetString(QuartzJobScheduler.CorrelationKey) is { Length: > 0 } id)
            {
                return id;
            }
        }

        return Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// Планує новий одноразовий триґер того самого <c>JobKey</c> з
    /// експоненційним відступом і пише в прогрес, ЩО задача повторює спробу.
    /// </summary>
    private async Task ScheduleRetryAsync(
        IJobExecutionContext context, int attempt, string correlationId, IJobProgressStore? progress,
        IClock clock, Exception ex)
    {
        var jobId = context.JobDetail.Key.Name;
        var nextAttempt = attempt + 1;

        // 30 с, 60 с, 120 с — JobRetryPolicy.DelayBefore (спільно з JobWorker).
        var delay = JobRetryPolicy.DelayBefore(nextAttempt);

        var trigger = TriggerBuilder.Create()
            .ForJob(context.JobDetail.Key)
            .WithIdentity($"{jobId}-retry{nextAttempt}-{Guid.NewGuid():N}-trigger")
            .UsingJobData(QuartzJobScheduler.RetryAttemptKey, nextAttempt.ToString(CultureInfo.InvariantCulture))
            // Повтор — та сама задача, отже та сама кореляція (і для розкладу теж).
            .UsingJobData(QuartzJobScheduler.CorrelationKey, correlationId)
            .StartAt(QuartzMoment.After(delay))
            .Build();

        await context.Scheduler.ScheduleJob(trigger, CancellationToken.None).ConfigureAwait(false);

        if (progress is not null)
        {
            // ⚠ Q-326: той самий структурований конверт, що й у решти задач —
            // цей виклик пише напряму в `IJobProgressStore` (не через
            // `IJobProgress`/`ReportKeyAsync`), тож конверт кодується вручну.
            // `ex.Message` лишається НЕ перекладеним параметром (дані, як
            // `run.Status` в `ArchiveJob`) — текст винятку вже такий, яким
            // його сформував код, що його кинув, а не готовий UI-рядок.
            var message = JobRetryPolicy.RetryScheduledMessage(nextAttempt, delay, ex, correlationId);

            // ⛔ Саме тут жила найдорожча частина дефекту, знайденого наскрізною
            // перевіркою (`tools/smoke.ps1`, крок 23). `ex.Message` ішов у
            // конверт як є; українське повідомлення в JSON екранується по шість
            // символів на літеру, тож конверт легко переростав `nvarchar(400)`,
            // і SQL Server відповідав `Msg 2628`. Виняток летів із блоку
            // `catch`: стан НІКОЛИ не ставав `Failed` (клієнт вічно бачив
            // «виконується»), а триґер ретраю вже був поставлений рядком вище —
            // задача мовчки перезапускалася кожні 30/60 с і падала знову.
            // Разом із записом губився й текст причини — тобто рівно те, що не
            // влізло.
            await WriteProgressAsync(
                    jobId,
                    () => progress.ReportAsync(
                        jobId,
                        0,
                        message,
                        clock.UtcNow,
                        CancellationToken.None))
                .ConfigureAwait(false);
        }
    }

    /// <summary>Ключ <c>JobDataMap</c> триґера повторної перевірки паузи вікна обслуговування (P3).</summary>
    public const string MaintenancePausedKey = "ecr.maintenancePaused";

    /// <summary>
    /// ✎ P3: ворота паузи вікна обслуговування. <c>true</c> — задача не стартує (перепланована або вже чекає паузу
    /// іншим триґером); <c>false</c> — паузи немає або задача з білого списку (<see cref="RunsDuringMaintenanceAttribute"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Триґер повторної перевірки — той самий <see cref="ScheduleDeferredAsync"/>: лічильник спроби ТОЙ САМИЙ, а момент
    /// першого відкладення зсувається на затримку (<see cref="JobDeferral.ExcludePause"/>) — пауза не їсть стелю.
    /// <para>
    /// ⛔ Одна перевірка на задачу: розклад, що тікає частіше за хвилину, інакше щотику додавав би ще один ланцюг
    /// перевірок, і після паузи задача виконалась би стільки разів, скільки тиків пропущено. Тик, для якого вже є
    /// триґер паузи, просто пропускається — після паузи задача виконається один раз.
    /// </para>
    /// </remarks>
    private async Task<bool> DeferForMaintenanceAsync(
        IJobExecutionContext context, IServiceProvider provider, IBackgroundJob job, string jobId, string? typeName,
        IClock clock, CancellationToken ct)
    {
        if (provider.GetService<IMaintenanceWindow>() is not { } window
            || await window.ReadAsync(ct).ConfigureAwait(false) is not { } status)
        {
            return false;
        }

        var now = clock.UtcNow;
        if (!status.IsPausedAt(now))
        {
            return false;
        }

        if (MaintenancePause.IsExempt(job.GetType()))
        {
            LogRunsDuringMaintenance(logger, jobId, typeName ?? "—", status.Year);
            return false;
        }

        var current = context.Trigger?.Key;
        var waiting = await context.Scheduler.GetTriggersOfJob(context.JobDetail.Key, CancellationToken.None)
            .ConfigureAwait(false);
        if ((waiting ?? []).Any(t => !Equals(t.Key, current) && t.JobDataMap.ContainsKey(MaintenancePausedKey)))
        {
            LogMaintenanceTickSkipped(logger, jobId, typeName ?? "—", status.Year);
            return true;
        }

        var delay = MaintenancePause.RecheckAfter(status, now);
        await ScheduleDeferredAsync(
                context, CorrelationOf(context), delay,
                JobDeferral.ExcludePause(DeferredSince(context), now, now + delay), maintenancePause: true)
            .ConfigureAwait(false);

        // Перша зустріч задачі з паузою — Information; повторні перевірки щохвилини — Debug (журнал не засипається).
        if (context.Trigger?.JobDataMap?.ContainsKey(MaintenancePausedKey) == true)
        {
            LogMaintenanceRecheck(logger, jobId, typeName ?? "—", status.Year, delay);
        }
        else
        {
            LogMaintenancePaused(logger, jobId, typeName ?? "—", status.Year, status.ExpiresAtUtc, delay);
        }

        return true;
    }

    /// <summary>
    /// Відкладення (<see cref="JobDeferredException"/>): одноразовий триґер того
    /// самого <c>JobKey</c> через <paramref name="delay"/> з ТИМ САМИМ
    /// <see cref="QuartzJobScheduler.RetryAttemptKey"/> — спроба не рахується.
    /// </summary>
    /// <returns>Поставлений триґер (розбудження — <see cref="Park"/>).</returns>
    private static async Task<ITrigger> ScheduleDeferredAsync(
        IJobExecutionContext context, string correlationId, TimeSpan delay, DateTime? since,
        bool maintenancePause = false)
    {
        var jobId = context.JobDetail.Key.Name;

        var builder = TriggerBuilder.Create()
            .ForJob(context.JobDetail.Key)
            .WithIdentity($"{jobId}-{(maintenancePause ? "paused" : "deferred")}-{Guid.NewGuid():N}-trigger")
            .UsingJobData(
                QuartzJobScheduler.RetryAttemptKey, CurrentAttempt(context).ToString(CultureInfo.InvariantCulture))
            .UsingJobData(QuartzJobScheduler.CorrelationKey, correlationId);

        if (maintenancePause)
        {
            builder.UsingJobData(MaintenancePausedKey, "1");
        }

        // Момент ПЕРШОГО відкладення - далі з триґера в триґер (стеля, борг O1). `null` - відліку немає (очікування
        // місця в межі типу його не починає, Z5-04): ключ не пишеться.
        if (since is { } first)
        {
            builder.UsingJobData(JobDeferral.QuartzSinceKey, first.Ticks.ToString(CultureInfo.InvariantCulture));
        }

        var trigger = builder
            .StartAt(QuartzMoment.After(delay))
            .Build();

        await context.Scheduler.ScheduleJob(trigger, CancellationToken.None).ConfigureAwait(false);
        return trigger;
    }

    /// <summary>
    /// ✎ integ-recalc-coalesce: паркує відкладену задачу до звільнення лока документа — розбудження переносить її триґер
    /// на «зараз» (ті самі дані триґера: спроба, кореляція, момент першого відкладення).
    /// </summary>
    /// <param name="scheduler">Планувальник задачі.</param>
    /// <param name="trigger">Триґер-запобіжник.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="generation">Номер звільнення, прочитаний до спроби лока.</param>
    internal static void Park(IScheduler scheduler, ITrigger trigger, long documentId, long generation)
        => DocumentRecalcWaiters.Park(documentId, generation, () => WakeAsync(scheduler, trigger));

    /// <summary>Переносить триґер-запобіжник на «зараз»; <c>false</c> — триґера вже немає (спрацював чи скасований).</summary>
    private static async Task<bool> WakeAsync(IScheduler scheduler, ITrigger trigger)
        => await scheduler
               .RescheduleJob(trigger.Key, trigger.GetTriggerBuilder().StartNow().Build(), CancellationToken.None)
               .ConfigureAwait(false)
           is not null;

    /// <summary>
    /// Стелю вичерпала задача злиття (Д-1 огляду O1): її комірки перепоставляються на
    /// ту саму ціль раз (<see cref="JobDeferral.RequeuePayload"/>), а сама вона — <c>Failed</c>.
    /// </summary>
    /// <remarks>⚠ Збій перепостановки — у журнал: задача однаково Failed з конвертом.</remarks>
    private async Task RequeueExhaustedAsync(
        IJobExecutionContext context, string jobId, string? typeName, string? payload, IJobProgressStore? progress,
        IClock clock)
    {
        // Ціль у Quartz — префікс ключа задачі (`IRecalculationJob~ціль~guid`); поштучна задача її не має.
        if (!JobDeferral.RequeuesOnExhaustion(typeName, QuartzJobScheduler.TargetPrefixOfJobId(jobId))
            || JobDeferral.RequeuePayload(payload) is not { } again)
        {
            return;
        }

        try
        {
            var author = progress is null
                ? null
                : (await progress.FindAsync(jobId, CancellationToken.None).ConfigureAwait(false))?.CreatedByUserId;
            var requeued = await new QuartzJobScheduler(progress: progress, clock: clock)
                .RequeueDeferralExhaustedAsync(context.Scheduler, jobId, again, author, CancellationToken.None, typeName)
                .ConfigureAwait(false);
            LogDeferralRequeued(logger, jobId, requeued);
        }
#pragma warning disable CA1031 // Перепостановка — страховка; провал задачі вже записано.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogDeferralRequeueFailed(logger, jobId, ex);
        }
    }

    /// <summary>
    /// Виконує запис у сховище прогресу так, щоб ЙОГО власний збій не підмінив
    /// собою результат задачі.
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі — для журналу.</param>
    /// <param name="write">Сам запис.</param>
    /// <remarks>
    /// ⛔ Прогрес — це РОЗПОВІДЬ про задачу, а не сама задача. Виняток звідси
    /// раніше підміняв справжню причину провалу (і скасовував перехід у
    /// <c>Failed</c>) — той самий принцип, що вже діє для насоса биття серця й
    /// для резолву повідомлення (<c>JobProgressMessageResolver</c>): збій
    /// спостерігача йде в журнал, а не в результат.
    ///
    /// ⚠ Ковтається саме ЗАПИС, не задача: <c>JobExecutionException</c> нижче
    /// кидається в будь-якому разі, тож Quartz і ручний перезапуск бачать
    /// провал так само, як бачили.
    /// </remarks>
    private async Task WriteProgressAsync(string jobId, Func<Task> write)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Причина — у ⛔ вище: результат задачі важливіший за запис про нього.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogProgressWriteFailed(logger, jobId, ex);
        }
    }

    /// <summary>Знаходить задачу за повним іменем типу.</summary>
    /// <summary>Фіксує затримку «постановка → старт», якщо мітка є (<c>ФВ-12.2</c>).</summary>
    /// <remarks>
    /// ⚠ Мітки немає у ДВОХ законних випадках, і обидва — не помилка: задача
    /// за розкладом (її ніхто не «ставив», момент задає крон) і деталь,
    /// збережена до появи цього ключа. Тоді нічого не пишемо: нуль у
    /// гістограмі був би не «швидко», а вигадкою.
    ///
    /// ⚠ Від'ємне значення відкидається так само. Воно можливе, коли годинники
    /// інстанса-постановника й інстанса-виконавця розійшлися; від'ємна
    /// затримка в метриці не означає нічого, крім зіпсованого перцентиля.
    /// </remarks>
    private static void RecordStartLatency(
        IJobStartMetrics? metrics, JobDataMap data, IClock clock, string? typeName)
    {
        if (metrics is null || !data.ContainsKey(QuartzJobScheduler.EnqueuedAtKey))
        {
            return;
        }

        var elapsed = clock.UtcNow - new DateTime(
            data.GetLongValue(QuartzJobScheduler.EnqueuedAtKey), DateTimeKind.Utc);

        if (elapsed < TimeSpan.Zero)
        {
            return;
        }

        metrics.RecordStartLatency(elapsed.TotalMilliseconds, typeName ?? "—");
    }

    /// <summary>Знаходить задачу за повним іменем типу (спільно з <c>JobWorker</c>).</summary>
    internal static IBackgroundJob? Resolve(IServiceProvider provider, string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        var type = Type.GetType(typeName)
                   ?? AppDomain.CurrentDomain.GetAssemblies()
                       .Select(a => a.GetType(typeName))
                       .FirstOrDefault(t => t is not null);

        return type is null ? null : provider.GetService(type) as IBackgroundJob;
    }

    private static Task StartAsync(
        IJobProgressStore? store, string jobId, string code, int attempt, string correlationId, IClock clock,
        CancellationToken ct)
        => store is null
            ? Task.CompletedTask
            : store.StartAsync(jobId, code, clock.UtcNow, ct, attempt, correlationId);

    private static Task FinishAsync(
        IJobProgressStore? store, string jobId, string state, string? error, IClock clock, CancellationToken ct,
        string? errorCode = null, string? errorDetails = null)
        => store is null ? Task.CompletedTask : store.FinishAsync(jobId, state, error, clock.UtcNow, ct, errorCode, errorDetails);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({TypeName}) waits: {Limit} jobs of this type are already running; retry in {Delay}.")]
    private static partial void LogJobTypeLimitReached(ILogger logger, string jobId, string typeName, int limit, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} waits: the earlier-enqueued recalculation {AheadJobId} of the same document has not finished; retry in {Delay}.")]
    private static partial void LogDocumentFifoWait(ILogger logger, string jobId, string aheadJobId, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({TypeName}) did not start: maintenance window pause (year {Year} transfer, state valid until {ExpiresAtUtc:o}); recheck in {Delay}, the attempt is not counted, the deferral ceiling is not spent.")]
    private static partial void LogMaintenancePaused(ILogger logger, string jobId, string typeName, int year, DateTime expiresAtUtc, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Job {JobId} ({TypeName}) is still paused by the maintenance window (year {Year}); recheck in {Delay}.")]
    private static partial void LogMaintenanceRecheck(ILogger logger, string jobId, string typeName, int year, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tick of job {JobId} ({TypeName}) skipped: it already waits for the maintenance window pause to end (year {Year}) and will run once after it.")]
    private static partial void LogMaintenanceTickSkipped(ILogger logger, string jobId, string typeName, int year);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({TypeName}) runs despite the maintenance window pause (year {Year}): it is allow-listed.")]
    private static partial void LogRunsDuringMaintenance(ILogger logger, string jobId, string typeName, int year);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} ({TypeName}) was interrupted by the stop of the service and is not stored: its row stays open, and the next start queues it again.")]
    private static partial void LogRowStaysOpen(ILogger logger, string jobId, string typeName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({TypeName}) does not start: the service is stopping. The next start does a recalculation; a schedule runs at its next time.")]
    private static partial void LogNotStartedWhileStopping(ILogger logger, string jobId, string typeName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} ({TypeName}) was interrupted.")]
    private static partial void LogJobInterrupted(ILogger logger, string jobId, string typeName, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId} ended without a result, and the months that read the edit could not be marked: their results look valid and are not.")]
    private static partial void LogReadersNotMarked(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {TypeName} ({JobId}) is not registered.")]
    private static partial void LogUnknownJob(ILogger logger, string typeName, string jobId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId} ({TypeName}) finished with an error.")]
    private static partial void LogJobFailed(ILogger logger, string jobId, string typeName, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({TypeName}) deferred by {Delay}: resource busy; the attempt is not counted.")]
    private static partial void LogJobDeferred(ILogger logger, string jobId, string typeName, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId} ({TypeName}) was deferred for {Waited} waiting for resource {Resource}; deferral ceiling exhausted, state Failed.")]
    private static partial void LogDeferralExhausted(ILogger logger, string jobId, string typeName, string resource, string waited);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cells of job {JobId}, which exhausted the deferral ceiling, were re-enqueued as job {RequeuedJobId}.")]
    private static partial void LogDeferralRequeued(ILogger logger, string jobId, string requeuedJobId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not re-enqueue cells of job {JobId}, which exhausted the deferral ceiling.")]
    private static partial void LogDeferralRequeueFailed(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} ({TypeName}) failed; a retry is scheduled.")]
    private static partial void LogJobRetrying(ILogger logger, string jobId, string typeName, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Задача {JobId} ({TypeName}) пропущена: інший інстанс уже виконує її зараз.")]
    private static partial void LogJobSkippedElsewhere(ILogger logger, string jobId, string typeName);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Задача {JobId} ({TypeName}) не запущена: її скасовано, поки вона стояла в черзі.")]
    private static partial void LogJobSkippedCancelled(ILogger logger, string jobId, string typeName);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Задачу {JobId} скасовано з іншого інстанса; зупиняю її тут.")]
    private static partial void LogJobCancelledElsewhere(ILogger logger, string jobId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Не вдалося записати биття серця задачі {JobId}; наступна спроба за інтервал.")]
    private static partial void LogHeartbeatFailed(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Не вдалося записати прогрес задачі {JobId}; на результат самої задачі це не впливає.")]
    private static partial void LogProgressWriteFailed(ILogger logger, string jobId, Exception exception);
}

/// <summary>Перевизначення інтервалу биття серця задачі.</summary>
/// <param name="Interval">Інтервал.</param>
/// <remarks>
/// ⚠ Лише для тестів: у застосунку не реєструється, і діє
/// <see cref="IJobProgressStore.HeartbeatInterval"/>. Параметр через DI, а не
/// статичне поле, щоб паралельні прогони не ділили один стан.
/// </remarks>
public sealed record JobHeartbeatSettings(TimeSpan Interval);

/// <summary>Прогрес, що пишеться у сховище.</summary>
/// <remarks>
/// Прогрес живе в базі, а не в пам'яті: інстансів застосунку кілька, і
/// клієнт, що опитує прогрес, потрапляє не обов'язково на той, який задачу
/// виконує.
/// </remarks>
internal sealed class StoreJobProgress(IJobProgressStore? store, string jobId, IClock clock) : IJobProgress, IJobIdentity
{
    /// <inheritdoc />
    public string JobId => jobId;

    /// <inheritdoc />
    public Task ReportAsync(int percent, string? message, CancellationToken ct)
        => store is null
            ? Task.CompletedTask
            : store.ReportAsync(jobId, percent, message, clock.UtcNow, ct);
}

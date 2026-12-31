using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Api.Startup;

/// <summary>
/// Ставить постійні розклади після того, як застосунок піднявся.
/// </summary>
/// <remarks>
/// ⚠ Саме <b>hosted service</b>, а не крок послідовності старту. Планувальник
/// Quartz піднімається власним hosted service і стає придатним лише після
/// <c>ApplicationStarted</c>; звернення до <c>ISchedulerFactory</c> раніше
/// відбувається на провайдері, який тестовий хост уже встиг закрити, і падає
/// <c>ObjectDisposedException</c> — тобто застосунок не стартує взагалі.
/// <para>
/// ⛔ Помилка постановки розкладів <b>валить старт</b>. Розклад — не
/// оптимізація: без нього вночі мовчазно не відбувається жодна перевірка, і
/// дізнаються про це через місяць по відсутніх зрізах. Застосунок, який
/// піднявся без розкладів, гірший за той, що не піднявся.
/// </para>
/// </remarks>
public sealed partial class RecurringScheduleService(
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    ILogger<RecurringScheduleService> logger,
    IConfiguration configuration) : IHostedService, IDisposable
{
    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Ідемпотентний: контейнер може звільнити сервіс до чи після <c>StopAsync</c>
    /// (диспоз тестового хоста), і другий виклик не має кидати.
    /// </remarks>
    public void Dispose()
    {
        lock (sweepGate)
        {
            if (disposed)
            {
                return;
            }

            // ⚠ Спершу скасувати: цикл тримає токен, а звільнений без скасування
            // CTS його вже ніколи не скасує — StopAsync після цього чекав би вічно.
            sweepStop.Cancel();
            sweepStop.Dispose();
            disposed = true;
        }
    }

    /// <summary>
    /// Усі дії з <c>sweepStop</c> (скасування, токен, звільнення) — під одним замком:
    /// паралельні <c>Cancel</c> і <c>Dispose</c> гублять реєстрації токена, і цикл
    /// лишався нескасованим (StopAsync висів до наступного тіку хвилину).
    /// </summary>
    private readonly object sweepGate = new();

    /// <summary><c>true</c> — <c>sweepStop</c> уже звільнено.</summary>
    private bool disposed;

    /// <summary>Скасовує цикл прибирання; після звільнення — нічого не робить.</summary>
    private void CancelSweep()
    {
        lock (sweepGate)
        {
            if (!disposed)
            {
                sweepStop.Cancel();
            }
        }
    }

    /// <summary>Токен циклу прибирання; <c>false</c> — сервіс уже звільнено.</summary>
    private bool TryGetSweepToken(out CancellationToken token)
    {
        lock (sweepGate)
        {
            token = disposed ? CancellationToken.None : sweepStop.Token;
            return !disposed;
        }
    }

    /// <summary>Cron нічних перевірок: 02:15, поза вікном роботи людей.</summary>
    public const string NightlyCron = "0 15 2 * * ?";

    /// <summary>
    /// ✎ project-window (етап 7, порція 2, P7a): cron нічного перенесення в архів — оголошення о 03:45 (пояс сервера); пауза
    /// через <c>ArchiveTransferTiming.AnnounceLead</c> (04:00), очікування задач до 04:30 (рішення власника П3).
    /// </summary>
    public const string ArchiveTransferCron = "0 45 3 * * ?";

    /// <summary>Cron погодинних задач: на 5-й хвилині кожної години.</summary>
    public const string HourlyCron = "0 5 * * * ?";

    /// <summary>
    /// Cron стану періодів: кожні 10 хв (хх:02, хх:12, …), не збігається з погодинними хх:05.
    /// Слово людини 08.11: «це завдання має спрацьовуватти частіше раз в 10 хв».
    /// </summary>
    public const string TenMinuteCron = "0 2/10 * * * ?";

    /// <summary>Як часто прибирати покинуту роботу (U4, U11).</summary>
    /// <remarks>
    /// ⚠ Удесятеро частіше за межу застарілості
    /// (<see cref="IJobProgressStore.StaleAfter"/>, 5 хв): підтвердження
    /// локальної черги мусить устигати задовго до того, як сусідній інстанс
    /// визнає її рядки покинутими. Хвилина — це «покинута задача зникає за
    /// ~6 хв після зупинки процесу» замість «до наступного довгого перезапуску».
    /// </remarks>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    /// <summary>Як часто виконувати ретенцію завершених записів прогресу (аудит P2).</summary>
    public static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    /// <summary>Скільки чекати, поки задачі отримають сигнал зупинки.</summary>
    private static readonly TimeSpan InterruptWait = TimeSpan.FromSeconds(10);

    /// <summary>Зупинка циклу прибирання.</summary>
    private readonly CancellationTokenSource sweepStop = new();

    /// <summary>Цикл прибирання; <c>null</c> — ще не запущено.</summary>
    private Task? sweepLoop;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Постановка відкладається до ApplicationStarted: до цього моменту
        // планувальник ще не піднято, а решта hosted-сервісів ще стартує.
        lifetime.ApplicationStarted.Register(() =>
        {
            _ = ScheduleSafelyAsync();

            // Хост міг бути зупинено раніше, ніж спрацював ApplicationStarted.
            if (TryGetSweepToken(out var sweepToken))
            {
                sweepLoop = SweepLoopAsync(sweepToken);
            }
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ U8: сигнал скасування задачам, що виконуються. Без нього задача про
    /// зупинку не дізнавалася зовсім: її обривав кінець процесу по
    /// <c>ShutdownTimeout</c>, а рядок лишався <c>Running</c>. Із сигналом вона
    /// виходить через свою гілку скасування й пише <c>Cancelled</c>.
    /// <para>
    /// ⚠ Саме тут і саме ДО Quartz: hosted services зупиняються у ЗВОРОТНОМУ
    /// порядку реєстрації, а Quartz реєструється раніше (<c>AddEcrInfrastructure</c>
    /// у <c>Program.cs</c> іде перед цим сервісом). Тобто цей <c>StopAsync</c>
    /// відпрацьовує раніше, ніж <c>QuartzHostedService</c> почне
    /// <c>Shutdown(waitForJobsToComplete: true)</c>, і тому Quartz дочікується вже
    /// задач, які зупиняються, а не тих, що рахують далі.
    /// </para>
    /// </remarks>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CancelSweep();

        // ⛔ First: what has not started is stored with the waiting ones below, and nothing starts after the signal.
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(InterruptWait);
            await using var scope = services.CreateAsyncScope();
            if (LocalQuartz(scope.ServiceProvider) is { } quartz)
            {
                await quartz.StandbyAsync(wait.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            LogStandbyFailed(logger, ex.Message);
        }

        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(InterruptWait);
            await using var scope = services.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<Infrastructure.Jobs.QuartzDelayedJobStore>() is { } delayed)
            {
                await delayed.StoppingAsync(JobProgressStore.CurrentInstanceId, wait.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            LogStopNotStored(logger, ex.Message);
        }

        var stored = false;

        // ⛔ Before the signal: a job that ends by it writes «Cancelled», and the next start cannot tell it from one a person has cancelled.
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(InterruptWait);
            await StoreRunningRecalculationsAsync(wait.Token).ConfigureAwait(false);
            stored = true;
        }
        catch (Exception ex)
        {
            LogRecalculationsNotStored(logger, ex.Message);
        }

        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(InterruptWait);

            var interrupted = await InterruptRunningJobsAsync(services, stored, wait.Token).ConfigureAwait(false);
            if (interrupted > 0)
            {
                LogJobsInterrupted(logger, interrupted);
            }
        }
        catch (Exception ex)
        {
            // ⚠ Зупинка не має зависнути чи впасти через планувальник, який уже
            // недоступний: без сигналу задачі однаково дочекається Quartz.
            LogInterruptFailed(logger, ex.Message);
        }

        if (sweepLoop is not null)
        {
            await sweepLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Надсилає скасування всім задачам, що виконуються в цьому процесі (U8).
    /// </summary>
    /// <param name="provider">Кореневий провайдер застосунку.</param>
    /// <param name="recalculationsStored"><c>false</c> - the next process knows the recalculations only by their open rows.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки задач отримали сигнал.</returns>
    public static async Task<int> InterruptRunningJobsAsync(IServiceProvider provider, bool recalculationsStored, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);

        await using var scope = provider.CreateAsyncScope();

        return LocalQuartz(scope.ServiceProvider) is { } quartz
            ? await quartz.InterruptAllAsync(recalculationsStored, ct).ConfigureAwait(false)
            : 0;
    }

    /// <summary>Queue in memory: the recalculations that the end of this process cancels are left to the next one.</summary>
    /// <param name="ct">Cancellation token.</param>
    private async Task StoreRunningRecalculationsAsync(CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<Infrastructure.Jobs.LostRecalculations>() is not { } lost)
        {
            return;
        }

        var me = JobProgressStore.CurrentInstanceId;

        // The waiting ones too: one that starts before the signal is cancelled by it, and the next start would not see it.
        var left = scope.ServiceProvider.GetRequiredService<EcrDbContext>().JobProgresses
            .Where(j => (j.State == "Running" || j.State == "Queued") && j.InstanceId == me);
        await lost.StoreAsync(left, ending: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Quartz цього процесу — за конкретним типом, а не через порт.
    /// </summary>
    /// <remarks>
    /// ⛔ L2-02: у режимі <c>Database</c> порт <see cref="IBackgroundJobScheduler"/> — це
    /// <c>DbBackgroundJobScheduler</c>, а задачі за розкладом (збір, нічні перевірки,
    /// <c>PeriodStateJob</c>) однаково виконує Quartz усередині Api. Перевірка через порт
    /// мовчки не надсилала їм скасування на зупинці (регресія U8).
    /// </remarks>
    private static Infrastructure.Jobs.QuartzJobScheduler? LocalQuartz(IServiceProvider provider)
        => provider.GetService<Infrastructure.Jobs.QuartzJobScheduler>()
           ?? provider.GetService<IBackgroundJobScheduler>() as Infrastructure.Jobs.QuartzJobScheduler;

    /// <summary>Періодичне прибирання, поки застосунок живий.</summary>
    private async Task SweepLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        DateTime? lastPurge = null;

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await using var scope = services.CreateAsyncScope();
                    var now = scope.ServiceProvider.GetRequiredService<Domain.Abstractions.IClock>().UtcNow;
                    var purge = lastPurge is null || now - lastPurge >= PurgeInterval;

                    var outcome = await SweepOnceAsync(scope.ServiceProvider, purge, ct).ConfigureAwait(false);

                    // ✎ integ-job-windows-screen: час задач, змінений на екрані іншого вузла, — сюди за строком кешу.
                    await ReconcileJobWindowsAsync(scope.ServiceProvider, ct).ConfigureAwait(false);

                    if (purge)
                    {
                        lastPurge = now;
                    }

                    if (outcome.Any)
                    {
                        LogSwept(logger, outcome.Jobs, outcome.CollectionRuns, outcome.MaintenanceRuns, outcome.Purged, outcome.LogsPurged);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // ⚠ Прохід, що впав, не зупиняє цикл: наступний за хвилину
                    // спробує знову, а мовчки загублений цикл — це рівно та
                    // сама «вічна Running», яку він прибирає.
                    LogSweepFailed(logger, ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Зупинка застосунку — штатний вихід із циклу.
        }
    }

    /// <summary>
    /// ✎ integ-job-windows-screen: переставляє розклади задач, час яких змінено на екрані (на цьому чи іншому вузлі), — без
    /// перезапуску. До першої постановки на старті нічого не робить.
    /// </summary>
    /// <param name="provider">Провайдер області проходу.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<int> ReconcileJobWindowsAsync(IServiceProvider provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.GetService<IJobWindowRescheduler>() is not { } windows
            || provider.GetService<IBackgroundJobScheduler>() is not { } scheduler)
        {
            return 0;
        }

        return await windows.ApplyAsync(scheduler, force: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Один прохід: підтвердити локальну чергу, потім прибрати покинуте.
    /// </summary>
    /// <param name="provider">Провайдер області проходу.</param>
    /// <param name="purge">Чи виконувати ретенцію завершених записів прогресу.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ Порядок значущий: спершу підтвердження СВОЄЇ черги, потім прибирання.
    /// У зворотному порядку задача, що просто довго стоїть у черзі цього ж
    /// інстанса, була б визнана покинутою його ж проходом.
    /// </remarks>
    public static async Task<Infrastructure.Jobs.SweepOutcome> SweepOnceAsync(
        IServiceProvider provider, bool purge, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);

        if (LocalQuartz(provider) is { } quartz)
        {
            await quartz.KeepAliveLocalJobsAsync(ct).ConfigureAwait(false);
        }

        // ✎ fx-startup-air-types-retry: the deployment a start could not finish.
        await AirTypeStartupStep.RetryAsync(provider, ct).ConfigureAwait(false);
        await LeftBehindJobsStartupStep.RetryAsync(provider, ct).ConfigureAwait(false);
        await ReadersStartupStep.RetryAsync(provider, ct).ConfigureAwait(false);

        if (provider.GetService<IJobProgressStore>() is not { } progress)
        {
            return new Infrastructure.Jobs.SweepOutcome(0, 0, 0, 0);
        }

        var sweeper = new Infrastructure.Jobs.AbandonedWorkSweeper(
            provider.GetRequiredService<EcrDbContext>(),
            progress,
            provider.GetService<ILoggerFactory>()?.CreateLogger<Infrastructure.Jobs.AbandonedWorkSweeper>(),
            provider.GetService<Infrastructure.Jobs.LostRecalculations>());

        var outcome = await sweeper
            .SweepAsync(
                Infrastructure.Jobs.AbandonedWorkSweeper.AbandonedJobReason,
                provider.GetRequiredService<Domain.Abstractions.IClock>().UtcNow,
                purge,
                ct)
            .ConfigureAwait(false);
        if (outcome.Jobs > 0)
        {
            await LeftBehindJobsStartupStep.QueueClosedAsync(provider, ct).ConfigureAwait(false);
        }

        return outcome;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Прибирання: задач позначено Failed — {Jobs}; прогонів збору закрито — {CollectionRuns}; "
            + "прогонів обслуговування закрито — {MaintenanceRuns}; завершених записів прогресу видалено — {Purged}; "
            + "рядків технічних журналів видалено за строком зберігання — {LogsPurged}.")]
    private static partial void LogSwept(
        ILogger logger, int jobs, int collectionRuns, int maintenanceRuns, int purged, int logsPurged);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Прибирання покинутих задач не вдалося ({Reason}); наступна спроба за інтервал.")]
    private static partial void LogSweepFailed(ILogger logger, string reason);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Stopping: the schedules could not be paused ({Reason}); a job that starts now is cut off with the process.")]
    private static partial void LogStandbyFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The jobs this stop interrupts could not be marked: {Reason}. The next start takes each for one that ended the process.")]
    private static partial void LogStopNotStored(ILogger logger, string reason);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Stopping: the running recalculations could not be stored ({Reason}); their rows stay open, and the next start queues them again.")]
    private static partial void LogRecalculationsNotStored(ILogger logger, string reason);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Зупинка: сигнал скасування надіслано задачам, що виконуються, — {Count}.")]
    private static partial void LogJobsInterrupted(ILogger logger, int count);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Зупинка: не вдалося надіслати задачам сигнал скасування ({Reason}).")]
    private static partial void LogInterruptFailed(ILogger logger, string reason);

    /// <summary>
    /// Ставить розклади і <b>зупиняє застосунок</b>, якщо не вдалося.
    /// </summary>
    /// <remarks>
    /// ⛔ Виняток тут не можна ані проковтнути, ані лишити незавершеною
    /// задачею. Постановка йде з коллбека <c>ApplicationStarted</c>, який
    /// нічого не чекає: невдача перетворилася б на unobserved task, застосунок
    /// працював би далі — і вночі мовчазно не відбувалася б жодна перевірка.
    /// Дізналися б про це через місяць по відсутніх зрізах.
    /// <para>
    /// Тому провал зупиняє застосунок: він одразу видимий і не дає працювати
    /// системі, у якої половина механізмів вимкнена без попередження.
    /// </para>
    /// </remarks>
    private async Task ScheduleSafelyAsync()
    {
        try
        {
            await ScheduleAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogSchedulesFailed(logger, ex.Message);
            lifetime.StopApplication();
        }
    }

    /// <summary>
    /// ✎ P7a: розклад нічного диригента перенесення року в архів (<see cref="ArchiveTransferCron"/>). Наздоганяння пропущеної
    /// ночі (<c>NightlyCatchUp</c>) для нього немає свідомо: оголошення й пауза серед робочого дня — гірше за добу затримки.
    /// </summary>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="ct">Скасування.</param>
    public static Task ScheduleArchiveTransferAsync(IBackgroundJobScheduler scheduler, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        return scheduler.ScheduleAsync<Infrastructure.Jobs.ArchiveTransferJob>(ArchiveTransferCron, null, ct);
    }

    /// <summary>
    /// Ставить постійні розклади.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>ArchiveJob</c> (перенесення одного проєкту) сюди НЕ входить свідомо. ✎ P7a: за розкладом рік переносить лише
    /// диригент <see cref="ScheduleArchiveTransferAsync"/> — і лише рік, де КОЖЕН проєкт заархівований і готовий (рішення
    /// власника 15.12, П2: «коли приходить час після зміщення, механізм спрацьовує»; вимикає перемикач
    /// <c>Projects.Archive.Transfer.Enabled</c> = 0).
    /// </remarks>
    private async Task ScheduleAsync()
    {
        await using var scope = services.CreateAsyncScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>();

        await ScheduleNightlyMaintenanceAsync(
                scheduler, configuration, CancellationToken.None,
                scope.ServiceProvider.GetService<IJobWindowRescheduler>())
            .ConfigureAwait(false);

        // D-610 (людина 24.11): щоденного синку FLERT більше немає — склад газу належить ECR, FLERT читається разово
        // кнопкою «Імпортувати з FLERT» (FlertCompositionSyncJob без розкладу).


        await scheduler
            .ScheduleAsync<Infrastructure.Jobs.PeriodStateJob>(TenMinuteCron, null, CancellationToken.None)
            .ConfigureAwait(false);

        // ✎ integ-flert-ui (AC-4): розрахунки-суб'єкти (факели), чий склад газу змінився, перераховуються самі — будь-яким шляхом
        // правки довідника (екран складу, імпорт FLERT, редактор довідників); погоджені періоди не чіпаються.
        await scheduler
            .ScheduleAsync<Infrastructure.Jobs.CalcSubjectCompositionJob>(TenMinuteCron, null, CancellationToken.None)
            .ConfigureAwait(false);

        // ✎ integ-calc-pi-1 (AC-3): синк потоків розрахунку з PI — розклад кожного активного потоку (cron з конфігурації);
        // невалідний cron — у журнал і пропуск, решта ставиться.
        await ScheduleCalcSubjectStreamsAsync(scope.ServiceProvider, scheduler, logger).ConfigureAwait(false);

        // ⛔ І ОДИН РАЗ ОДРАЗУ. Стан періоду — функція від дати, а не подія:
        // поки задача не спрацювала вперше, кожен період лишається в стані, у
        // якому його створили. Після розгортання це означало, що система до
        // години показує «період ще не відкрито» на кожну комірку — тобто не
        // дає працювати, і причина, яку вона називає, неправдива (`A7-24`).
        //
        // ⚠ Те саме стосується будь-якого перезапуску посеред доби: пропущену
        // межу періоду ніхто не наздоганяє, бо cron не має пам'яті.
        await RunPeriodStateOnceAsync(scope.ServiceProvider, logger).ConfigureAwait(false);

        await scheduler
            .ScheduleAsync<Infrastructure.Jobs.NotificationJob>(HourlyCron, null, CancellationToken.None)
            .ConfigureAwait(false);

        // fx-notify-outbox-retry: лист із NextAttemptAt ≤ now іде без нової події. Інтервал — Jobs:OutboxRetry:IntervalMinutes (0 — вимкнено).
        if (Infrastructure.Jobs.OutboxRetryJob.CronFrom(configuration) is { } outboxCron)
        {
            await scheduler
                .ScheduleAsync<Infrastructure.Jobs.OutboxRetryJob>(outboxCron, null, CancellationToken.None)
                .ConfigureAwait(false);
        }

        // HSE301 A1: повтор підтягування вікон рядків за пізніми даними PI (§4.4).
        await scheduler
            .ScheduleAsync<Infrastructure.Jobs.RowWindowRefetchJob>(HourlyCron, null, CancellationToken.None)
            .ConfigureAwait(false);

        // ✎ integ-source-delete-cascade: щогодинний прохід кошика — прострочені й обірвані стирання (порціями, з місця обриву).
        await scheduler
            .ScheduleAsync<Application.Sources.Deletion.ISourceDeletionPurgeJob>(HourlyCron, null, CancellationToken.None)
            .ConfigureAwait(false);

        // ✎ project-window (етап 5b, §8.3): чернетки проєктів наступного року, нагадування, «дані PI без активного
        // проєкту». Перемикач — `Projects.Rollover.Enabled` і колонка проєкту; cron — константа (не ключ конфігурації).
        await scheduler
            .ScheduleAsync<Infrastructure.Jobs.ProjectRolloverJob>(HourlyCron, null, CancellationToken.None)
            .ConfigureAwait(false);

        // ✎ project-window (етап 7, §10.1): автоматична позначка «заархівовано». Перемикач `Projects.Archive.AutoMark`
        // (типово увімкнено, рішення власника 15.12; «0» вимикає). Дані не переносить — це робить диригент уночі.
        await scheduler
            .ScheduleAsync<Infrastructure.Jobs.ProjectAutoArchiveJob>(HourlyCron, null, CancellationToken.None)
            .ConfigureAwait(false);

        await ScheduleArchiveTransferAsync(scheduler, CancellationToken.None).ConfigureAwait(false);

        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();

        // ⛔ Аудит live 12.11: cron не має пам'яті — ніч, коли застосунок не працював о 02:15, просто зникала
        // (`NightlyCatchUp`). Невдача тут старт НЕ валить: розклади вже стоять, наступна ніч усе одно пройде.
        await CatchUpNightlyAsync(db, scheduler, scope.ServiceProvider).ConfigureAwait(false);

        // ⛔ Прогалини 4+5 директиви паритету зі старою системою (Q-327 →
        // Q-331): нічний перерахунок. ✎ PSS-15 (D-562, рішення людини 21.11):
        // УВІМКНЕНИЙ за замовчуванням (`NightlyRecalculationScheduling.EnabledKey`,
        // вимикає лише явне `false`), о 00:30 — до вікна прибирання замінених
        // прогонів; рахує поточний рік (і попередній у пільговому строку проєкту)
        // і лише документи зі зміненими входами.
        var nightlyRecalcCount = await NightlyRecalculationScheduling
            .ScheduleAsync(configuration, db, scheduler, CancellationToken.None)
            .ConfigureAwait(false);

        // ⚠ Збір ставиться ОКРЕМО на кожну сутність джерела, з її власним
        // cron: у розкладі саме сутність, а не «інтеграція взагалі». Спільна
        // задача на всі джерела означала б, що недоступність одного затримує
        // решту.
        // ⚠ З відстеженням: постановка лишає на розкладі стан (`LastError`),
        // і зберігається він одним `SaveChanges` після циклу — лише змінені рядки.
        // ⛔ No limit: a schedule left out was shown as switched on and never ran.
        var schedules = await EnabledCollectionSchedules(db)
            .OrderBy(s => s.Id)
            .ToListAsync()
            .ConfigureAwait(false);

        var localSourceEntityIds = await LocalSourceEntityIdsAsync(db, CancellationToken.None).ConfigureAwait(false);

        var applied = await ApplyCollectionSchedulesAsync(
                schedules,
                localSourceEntityIds,
                scheduler,
                scope.ServiceProvider.GetRequiredService<Application.Integration.CollectionScheduleApplier>(),
                logger,
                scope.ServiceProvider.GetRequiredService<Domain.Abstractions.IClock>().UtcNow,
                CancellationToken.None)
            .ConfigureAwait(false);

        await SaveCollectionScheduleStateAsync(db, logger, CancellationToken.None).ConfigureAwait(false);

        LogSchedulesDone(logger, applied, nightlyRecalcCount);
    }

    /// <summary>
    /// Нічні задачі обслуговування: перевірки й ретенції на <see cref="NightlyCron"/> (02:15), прибирання прогонів — розкладом
    /// нічного вікна (<see cref="ScheduleSupersededSweepAsync"/>).
    /// </summary>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="configuration">Конфігурація.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ✎ integ-job-windows-screen (рішення людини 17.12): час кожної нічної задачі — з екрана «Фонові задачі»
    /// (<see cref="Application.Health.JobWindows.JobWindowCatalog"/>, <c>sys_ecr.SystemSetting</c>); конфігурація — лише
    /// початкове значення, без неї — колишні 02:15 (<see cref="NightlyCron"/>) і вікно прибирання.
    /// </remarks>
    /// <param name="windows">Звірник розкладів; <c>null</c> — лише з конфігурації (без бази).</param>
    public static async Task ScheduleNightlyMaintenanceAsync(
        IBackgroundJobScheduler scheduler, IConfiguration configuration, CancellationToken ct,
        IJobWindowRescheduler? windows = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(configuration);

        if (windows is not null)
        {
            await windows.ApplyAsync(scheduler, force: true, ct).ConfigureAwait(false);
            return;
        }

        await Infrastructure.Jobs.JobWindowRescheduler
            .ScheduleFromConfigurationAsync(scheduler, definition => configuration[definition.ConfigKey], ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Розклад нічного прибирання прогонів: тік на початку нічного вікна і щогодини в ньому
    /// (<see cref="SupersededPurgeOptions.NightWindowCron"/>), у поясі сервера — тому ж, що й перевірка вікна задачі.
    /// </summary>
    /// <remarks>
    /// ✎ fx-calc-purge-schedule (live 17.12, b82): жорсткий <see cref="NightlyCron"/> (02:15) не стежив за вікном, а ніч,
    /// коли служба не працювала о 02:15, не повторювалась у вікні — видалення не було, наздоганяння вранці лише лічило.
    /// </remarks>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="configuration">Конфігурація.</param>
    /// <param name="ct">Скасування.</param>
    public static Task ScheduleSupersededSweepAsync(
        IBackgroundJobScheduler scheduler, IConfiguration configuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(configuration);
        return scheduler.ScheduleAsync<Infrastructure.Jobs.SupersededResultsSweepJob>(
            SupersededPurgeOptions.Read(configuration).NightWindowCron, null, ct);
    }

    /// <summary>Ставить у чергу нічні задачі, пропущені, поки застосунок не працював (<see cref="NightlyCatchUp"/>).</summary>
    private async Task CatchUpNightlyAsync(EcrDbContext db, IBackgroundJobScheduler scheduler, IServiceProvider provider)
    {
        if (!NightlyCatchUp.IsEnabled(configuration))
        {
            return;
        }

        try
        {
            var lastRuns = await NightlyCatchUp.LastRunsAsync(db, CancellationToken.None).ConfigureAwait(false);
            var utcNow = provider.GetRequiredService<Domain.Abstractions.IClock>().UtcNow;
            var windows = provider.GetService<IJobWindowSettings>();
            var night = await SupersededPurgeOptions.Read(configuration)
                .WithLiveWindowAsync(windows, CancellationToken.None).ConfigureAwait(false);
            var check = Application.Health.JobWindows.JobWindowCatalog.Find(Infrastructure.Jobs.ConsistencyCheckJob.Code)!;
            var checkTime = windows is null
                ? Application.Health.JobWindows.JobWindowCatalog.Resolve(check, null, configuration[check.ConfigKey])
                : await windows.GetAsync(check, CancellationToken.None).ConfigureAwait(false);
            var missed = await NightlyCatchUp
                .EnqueueMissedAsync(
                    lastRuns, scheduler, utcNow, CancellationToken.None, night, TimeZoneInfo.Local, checkTime.Window)
                .ConfigureAwait(false);

            if (lastRuns.TryGetValue(check.Code, out var lastCheck) && utcNow - lastCheck > NightlyCatchUp.MaxAge
                && !missed.Contains(check.Code))
            {
                var next = checkTime.Window.NextRunUtc(utcNow, TimeZoneInfo.Local);
                LogCheckLeftToSchedule(logger, lastCheck, next);
            }

            if (missed.Count > 0)
            {
                LogNightlyCaughtUp(logger, string.Join(", ", missed));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogNightlyCatchUpFailed(logger, ex.Message);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Старт: нічні задачі пропущено (застосунок не працював о 02:15) — поставлено в чергу зараз: {Codes}.")]
    private static partial void LogNightlyCaughtUp(ILogger logger, string codes);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Start: the last consistency check began at {Last:u}; it starts by itself only at night, next at {Next:u}.")]
    private static partial void LogCheckLeftToSchedule(ILogger logger, DateTime last, DateTime next);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Старт: наздогнати пропущені нічні задачі не вдалося ({Reason}); наступна ніч пройде за розкладом.")]
    private static partial void LogNightlyCatchUpFailed(ILogger logger, string reason);

    /// <summary>
    /// Зберігає стан постановки (<c>LastError</c>), який лишив цикл.
    /// </summary>
    /// <remarks>
    /// ⚠ Збій запису старту НЕ валить: розклади вже стоять у планувальнику, а
    /// стан — лише підказка для інтерфейсу. Але й не мовчить — помилка в журналі.
    /// Конфлікт версії рядка (розклад саме правлять) — той самий випадок.
    /// </remarks>
    public static async Task SaveCollectionScheduleStateAsync(EcrDbContext db, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            LogCollectionStateNotSaved(logger, ex.InnerException?.Message ?? ex.Message);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Старт: стан постановки розкладів збору (LastError) НЕ збережено: {Reason}. "
            + "Розклади поставлено; в інтерфейсі стан може бути застарілим.")]
    private static partial void LogCollectionStateNotSaved(ILogger logger, string reason);

    /// <summary>
    /// Розклади збору, які старт ставить у планувальник: увімкнені й лише АКТИВНИХ сутностей (fx-source-entity-active-toggle:
    /// сутність, вимкнену з інтерфейсу, розклад не збирає; сам розклад лишається в базі й повертається її ввімкненням).
    /// </summary>
    /// <param name="db">Контекст бази (з відстеженням: старт лишає на розкладі <c>LastError</c>).</param>
    public static IQueryable<Domain.Entities.External.CollectionSchedule> EnabledCollectionSchedules(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        return db.CollectionSchedules
            .Where(s => s.IsEnabled && db.SourceEntities.Any(e => e.Id == s.SourceEntityId && e.IsActive));
    }

    /// <summary>
    /// Текст <c>LastError</c> пропущеного розкладу власної форми (ФВ-12.8).
    /// </summary>
    /// <remarks>
    /// ⚠ Сирий текст, а не ключ каталогу — як і решта <c>LastError</c>: вкладка
    /// розкладу показує його в <c>Code</c> під заголовком «не поставлено».
    /// </remarks>
    public const string LocalEntityScheduleSkipped =
        "Сутність — власна форма ECR (SourceKind = Local): розклад збору для неї заборонено (ФВ-12.8), "
        + "у планувальник не поставлено. Вимкніть або видаліть розклад.";

    /// <summary>
    /// Сутності джерела-власні форми ECR (<see cref="Domain.Enums.RegistrySourceKind.Local"/>),
    /// які мають увімкнений розклад збору.
    /// </summary>
    /// <param name="db">Контекст бази.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Окремим запитом, а не приєднанням до переліку розкладів: внутрішнє
    /// приєднання мовчки викинуло б розклад без рядка сутності, і той перестав
    /// би бути видимим навіть як пропущений.
    /// </remarks>
    public static async Task<IReadOnlySet<int>> LocalSourceEntityIdsAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        var ids = await db.SourceEntities
            .AsNoTracking()
            .Where(e => e.SourceKind == Domain.Enums.RegistrySourceKind.Local
                        && db.CollectionSchedules.Any(s => s.IsEnabled && s.SourceEntityId == e.Id))
            .Select(e => e.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return ids.ToHashSet();
    }

    /// <summary>
    /// Ставить розклади збору; повертає, скільки поставлено.
    /// </summary>
    /// <remarks>
    /// ⛔ Невалідний cron ОДНОГО розкладу старту НЕ валить: розклад
    /// пропускається з помилкою в журналі, решта ставляться. Відколи cron
    /// редагується з інтерфейсу, інакше одна описка була б «кнопкою зламати
    /// прод із затримкою» — до найближчого перезапуску. Збій САМОГО
    /// планувальника — як і раніше виняток, і старт він валить.
    /// <para>
    /// ⚠ Метод лишає стан НА СУТНОСТЯХ (пропущений — <c>MarkInvalid</c>,
    /// поставлений — <c>ClearError</c>); зберігає його той, хто викликав.
    /// </para>
    /// <para>
    /// ⛔ ФВ-12.8: розклад власної форми (<paramref name="localSourceEntityIds"/>),
    /// заведений ДО заборони, у планувальник НЕ ставиться — але й не вимикається
    /// та не видаляється: це рішення людини. Пропуск не мовчазний — причина в
    /// <c>LastError</c> (її бачить вкладка розкладу) і <c>Warning</c> у журналі.
    /// </para>
    /// </remarks>
    public static async Task<int> ApplyCollectionSchedulesAsync(
        IReadOnlyList<Domain.Entities.External.CollectionSchedule> schedules,
        IReadOnlySet<int> localSourceEntityIds,
        IBackgroundJobScheduler scheduler,
        Application.Integration.CollectionScheduleApplier applier,
        ILogger logger,
        DateTime utcNow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        ArgumentNullException.ThrowIfNull(localSourceEntityIds);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(applier);

        var applied = 0;

        foreach (var schedule in schedules)
        {
            if (schedule.IsEnabled && localSourceEntityIds.Contains(schedule.SourceEntityId))
            {
                LogCollectionLocalEntitySkipped(logger, schedule.Id, schedule.SourceEntityId);
                schedule.MarkInvalid(LocalEntityScheduleSkipped, utcNow);
                continue;
            }

            if (!scheduler.IsValidCron(schedule.CronExpression, out var cronError))
            {
                LogCollectionCronInvalid(
                    logger, schedule.SourceEntityId, schedule.CronExpression, cronError ?? string.Empty);

                // Журнал читає оператор, а cron правив адміністратор інтеграції:
                // без стану в рядку пропущений розклад з інтерфейсу не видно.
                schedule.MarkInvalid(
                    string.IsNullOrWhiteSpace(cronError) ? "Invalid cron expression." : cronError, utcNow);
                continue;
            }

            // ⛔ Q-235: тут мав бути порт `ICollectionJob`, а не конкретний
            // клас `Infrastructure.Jobs.CollectionJob`. DI реєструє задачу
            // ЛИШЕ під портом (`DependencyInjection.cs`:
            // `services.AddScoped<ICollectionJob, Jobs.CollectionJob>()`) —
            // так само, як і ручний запуск «зібрати зараз»
            // (`IntegrationHandlers.cs`: `EnqueueAsync<ICollectionJob>`).
            // `QuartzJobAdapter.Resolve` бере код задачі з
            // `typeof(TJob).FullName` і питає ним контейнер: конкретний клас,
            // не зареєстрований сам собою, контейнер не віддає — `Resolve`
            // мовчки повертає `null`, і `Execute` падає РАНІШЕ, ніж встигає
            // хоч раз записати щось у `itg.JobProgress`. Тому щотиковий збір
            // за розкладом (crontab на кожну `ext.CollectionSchedule`) не
            // відбувався ЖОДНОГО разу: ні ретраїв, ні `itg.CollectionRun`, ні
            // рядка в зведенні `NotificationJob` — збір мовчав місяцями, а не
            // «затримувався» (ФВ-11.3 порушено найгіршим способом: тиша
            // замість затримки). Тепер тип і payload знає лише
            // `CollectionScheduleApplier` — той самий, що його кличе редагування.
            await applier.ApplyAsync(schedule, ct).ConfigureAwait(false);
            schedule.ClearError();
            applied++;
        }

        return applied;
    }

    /// <summary>✎ integ-calc-pi-1: розклади синку потоків (ключ — завдання з Id потоку, тож кожен потік — свій тригер).</summary>
    /// <param name="provider">Область служб старту.</param>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="logger">Журнал.</param>
    /// <returns>Скільки поставлено.</returns>
    internal static async Task<int> ScheduleCalcSubjectStreamsAsync(IServiceProvider provider, IBackgroundJobScheduler scheduler, ILogger logger)
    {
        var streams = await provider.GetRequiredService<Application.Ports.ICalcSubjectSyncStore>()
            .ListScheduledAsync(CancellationToken.None).ConfigureAwait(false);
        var applied = 0;
        foreach (var (subjectId, cron) in streams)
        {
            if (!scheduler.IsValidCron(cron, out var cronError))
            {
                LogCalcSubjectCronInvalid(logger, subjectId, cron, cronError ?? string.Empty);
                continue;
            }

            await scheduler
                .ScheduleAsync<Application.Calculations.Subjects.ICalcSubjectSyncJob>(
                    cron, new Application.Calculations.Subjects.CalcSubjectSyncRequest(subjectId), CancellationToken.None)
                .ConfigureAwait(false);
            applied++;
        }

        return applied;
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Старт: розклад синку потоку розрахунку {CalcSubjectId} ПРОПУЩЕНО — невалідний cron «{CronExpression}»: {CronError}.")]
    private static partial void LogCalcSubjectCronInvalid(ILogger logger, int calcSubjectId, string cronExpression, string cronError);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Старт: розклад збору сутності {SourceEntityId} ПРОПУЩЕНО — невалідний cron "
            + "«{CronExpression}»: {CronError}. Збір за ним не відбувається, доки cron не виправлять.")]
    private static partial void LogCollectionCronInvalid(
        ILogger logger, int sourceEntityId, string cronExpression, string cronError);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Старт: розклад збору {CollectionScheduleId} сутності {SourceEntityId} ПРОПУЩЕНО — "
            + "сутність є власною формою ECR (SourceKind = Local), розклад для неї заборонено (ФВ-12.8). "
            + "Розклад не вимкнено й не видалено: це рішення людини.")]
    private static partial void LogCollectionLocalEntitySkipped(
        ILogger logger, int collectionScheduleId, int sourceEntityId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Старт: стани періодів вирівняно за датами.")]
    private static partial void LogPeriodStateAligned(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Старт: вирівняти стани періодів не вдалося ({Reason}); повторить погодинна задача.")]
    private static partial void LogPeriodStateFailed(ILogger logger, string reason);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Старт: вирівнювання станів періодів пропущено — інший інстанс уже виконує його зараз.")]
    private static partial void LogPeriodStateSkippedElsewhere(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Старт: постійні розклади поставлено, зокрема збору: {Count}; "
            + "нічного перерахунку (00:30, поточний рік + пільговий строк попереднього, пропуск незмінних — D-562): {NightlyRecalcCount} проєктів "
            + "(0 — вимкнено ключем Jobs:NightlyRecalculation:Enabled=false або немає активних проєктів).")]
    private static partial void LogSchedulesDone(ILogger logger, int count, int nightlyRecalcCount);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Старт: постійні розклади НЕ поставлено ({Reason}); застосунок зупиняється.")]
    private static partial void LogSchedulesFailed(ILogger logger, string reason);
    /// <summary>
    /// Виконує вирівнювання станів періодів негайно, у цьому ж процесі.
    /// </summary>
    /// <param name="provider">Область служб старту.</param>
    /// <param name="logger">Журнал старту.</param>
    /// <remarks>
    /// ⚠ Не через планувальник, а прямим викликом: постановка «виконати зараз»
    /// у Quartz — це ще один тригер, який треба чистити, і він виконався б уже
    /// після того, як перший користувач відкрив документ.
    ///
    /// ⚠ Невдача тут НЕ валить старт, на відміну від постановки розкладів.
    /// Різниця по суті: розклад, якого немає, мовчки не працює вічно; а це
    /// разове вирівнювання, яке за годину повторить сама задача.
    ///
    /// ⛔ Q-223 (`Jobs`-секція): виклик прямий, тобто НЕ проходить через
    /// <see cref="Infrastructure.Jobs.QuartzJobAdapter"/> і не бере
    /// міжінстансовий лок автоматично. Якщо кілька інстансів стартують
    /// близько одне до одного (типово при rolling-розгортанні), кожен
    /// намагається вирівняти ті самі періоди одночасно — той самий лок тут
    /// узято явно, тим самим ресурсом, яким узяв би собі
    /// <see cref="Infrastructure.Jobs.QuartzJobScheduler.ScheduleAsync{TJob}"/>
    /// для цієї ж задачі.
    /// </remarks>
    public static async Task RunPeriodStateOnceAsync(IServiceProvider provider, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            var connectionString = provider.GetRequiredService<EcrDbContext>().Database.GetConnectionString()
                ?? throw new InvalidOperationException("The context has no connection string.");

            await using var distributedLock = await Infrastructure.Jobs.SqlDistributedLock
                .TryAcquireAsync(
                    connectionString,
                    // ⛔ Та сама назва, що бере адаптер на погодинний тик (payload
                    // `null` — як у постановці розкладу вище). Окрема назва
                    // (`…:startup`) не конкурувала з тиком, і обидва бігли паралельно.
                    Infrastructure.Jobs.QuartzJobScheduler.RecurringLockName<Infrastructure.Jobs.PeriodStateJob>(null),
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (distributedLock is null)
            {
                LogPeriodStateSkippedElsewhere(logger);
                return;
            }

            var job = provider.GetRequiredService<Infrastructure.Jobs.PeriodStateJob>();

            await job.ExecuteAsync(null, new NullProgress(), CancellationToken.None).ConfigureAwait(false);

            LogPeriodStateAligned(logger);
        }
        catch (Exception ex)
        {
            LogPeriodStateFailed(logger, ex.Message);
        }
    }

    /// <summary>Прогрес, який нікуди не пише: разовий старт нікого не цікавить.</summary>
    private sealed class NullProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

}

// src/Ecr.Infrastructure/Jobs/JobWorker.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Налаштування <see cref="JobWorker"/>.</summary>
public sealed record JobWorkerOptions
{
    /// <summary>Ключ каталогу причини «перевищено найдовшу тривалість» (<see cref="MaxDuration"/>).</summary>
    public const string MaxDurationKey = "jobs.maxDurationExceeded";

    /// <summary>Лейни, які опитує воркер (<see cref="JobLaneMap.ApiLanes"/> для Api).</summary>
    public required IReadOnlyList<string> Lanes { get; init; }

    /// <summary>
    /// Роль процесу в <c>InstanceId</c> (P3): Api — <see cref="JobProgressStore.RoleApi"/>,
    /// окремий воркер-процес — <see cref="JobProgressStore.RoleWorker"/>.
    /// </summary>
    public string Role { get; init; } = JobProgressStore.RoleApi;

    /// <summary>Типове <see cref="MaxConcurrency"/> (воркер Api).</summary>
    public const int DefaultMaxConcurrency = 4;

    /// <summary>
    /// ✎ PERF-04 (аудит PERF1000 21.11, <c>D-564d</c>): спільні місця воркера Api (лейни interactive, default і — при
    /// <c>InProcess</c> — recalc). Типово <see cref="DefaultMaxConcurrency"/>; розмір на вузол — runbook §4.4.
    /// </summary>
    public const string ApiMaxConcurrencyKey = "Jobs:Api:MaxConcurrency";

    /// <summary>
    /// ✎ PERF-04: власні місця лейна interactive (перерахунок формул після правки) понад спільні. Типово 1 (як доти). Кожне
    /// місце — ≈ 1 задача формул за секунду (стенд: середнє 1,0 с), тож ФВ-12.2 (&lt; 10 с) тримається приблизно до
    /// 15 × (місця) редакторів, що друкують одночасно, на вузол (аудит PERF1000 §2.3).
    /// </summary>
    public const string InteractiveReservedConcurrencyKey = "Jobs:Interactive:ReservedConcurrency";

    /// <summary>✎ PERF-04: <see cref="ApiMaxConcurrencyKey"/>; не задано чи недійсне — <see cref="DefaultMaxConcurrency"/>.</summary>
    /// <param name="configuration">Конфігурація.</param>
    /// <remarks>Недійсне значення старт зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>).</remarks>
    public static int ReadApiMaxConcurrency(Microsoft.Extensions.Configuration.IConfiguration configuration)
        => ReadPositive(configuration, ApiMaxConcurrencyKey, DefaultMaxConcurrency);

    /// <summary>✎ PERF-04: <see cref="InteractiveReservedConcurrencyKey"/>; не задано чи недійсне — 1.</summary>
    /// <param name="configuration">Конфігурація.</param>
    /// <remarks>Недійсне значення старт зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>).</remarks>
    public static int ReadInteractiveReservedConcurrency(Microsoft.Extensions.Configuration.IConfiguration configuration)
        => ReadPositive(configuration, InteractiveReservedConcurrencyKey, 1);

    private static int ReadPositive(Microsoft.Extensions.Configuration.IConfiguration configuration, string key, int fallback)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return int.TryParse(
                   configuration[key], System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= 1
            ? value
            : fallback;
    }

    /// <summary>Скільки задач виконується одночасно.</summary>
    public int MaxConcurrency { get; init; } = DefaultMaxConcurrency;

    /// <summary>
    /// Лейни з власними місцями понад <see cref="MaxConcurrency"/> (P1-06, AN-109): задачі, на які чекає людина,
    /// не стоять у черзі за довгими фоновими. Діють лише ті, що є і в <see cref="Lanes"/>; порожньо — резерву немає.
    /// </summary>
    public IReadOnlyList<string> ReservedLanes { get; init; } = [];

    /// <summary>Скільки місць резерву для <see cref="ReservedLanes"/>.</summary>
    public int ReservedConcurrency { get; init; } = 1;

    /// <summary>
    /// Лейни, які бере ЛИШЕ окремий цикл з власними <see cref="SeparateConcurrency"/> місцями (AN-116): основний
    /// цикл їх не опитує, тож ці задачі не займають ні <see cref="MaxConcurrency"/>, ні резерву
    /// <see cref="ReservedLanes"/>. Діють лише ті, що є і в <see cref="Lanes"/>; порожньо — окремого циклу немає.
    /// </summary>
    public IReadOnlyList<string> SeparateLanes { get; init; } = [];

    /// <summary>Скільки місць окремого циклу <see cref="SeparateLanes"/> (<c>Jobs:Excel:MaxConcurrency</c> в Api).</summary>
    public int SeparateConcurrency { get; init; } = JobLaneMap.DefaultExcelMaxConcurrency;

    /// <summary>
    /// Запасне опитування черги, коли роботи немає (<see cref="PollIntervalMsKey"/>, типово 1 с). ✎ CALC-ENGINE-PERF (черга
    /// в БД): цикл будять постановка (<see cref="JobQueueSignal"/>, B125) і завершення задачі цього процесу — опитування
    /// лишається для того, чого сигнал не бачить (інший процес, настання <c>AvailableAt</c> відкладеної задачі).
    /// </summary>
    public TimeSpan PollInterval { get; init; } = DefaultPollInterval;

    /// <summary>Типове <see cref="PollInterval"/>.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>✎ CALC-ENGINE-PERF (черга в БД): ключ запасного опитування черги в мілісекундах (Api і дочірній воркер).</summary>
    public const string PollIntervalMsKey = "Jobs:Queue:PollIntervalMs";

    /// <summary>✎ CALC-ENGINE-PERF: <see cref="PollIntervalMsKey"/>; не задано чи недійсне — <see cref="DefaultPollInterval"/>.</summary>
    /// <param name="configuration">Конфігурація.</param>
    /// <remarks>Недійсне значення старт зупиняє раніше (<c>EcrConfigurationValidation.Integers</c>).</remarks>
    public static TimeSpan ReadPollInterval(Microsoft.Extensions.Configuration.IConfiguration configuration)
        => TimeSpan.FromMilliseconds(ReadPositive(configuration, PollIntervalMsKey, (int)DefaultPollInterval.TotalMilliseconds));

    /// <summary>Оренда задачі (<c>D-208</c>).</summary>
    public TimeSpan Lease { get; init; } = JobQueueLimits.DefaultLease;

    /// <summary>Подовження оренди.</summary>
    public TimeSpan RenewInterval { get; init; } = JobQueueLimits.RenewInterval;

    /// <summary>Закриття простроченого, яке claim уже не переклеймить (<see cref="IJobQueue.ExpireAsync"/>).</summary>
    public TimeSpan ExpireInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Пауза після «черга непридатна» (RCSI вимкнено).</summary>
    public TimeSpan RcsiBackoff { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Пауза після іншої помилки захоплення (база недоступна).</summary>
    public TimeSpan ErrorBackoff { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Затримка перед ретраєм N (від 1); лише тести підміняють.</summary>
    public Func<int, TimeSpan> RetryDelay { get; init; } = JobRetryPolicy.DelayBefore;

    /// <summary>
    /// Найдовше виконання однієї задачі (<c>Jobs:Workers:MaxDuration</c>, I1);
    /// <c>null</c> — без межі (Api). Задача, що перевищила межу, скасовується і
    /// закривається <c>Failed</c> з конвертом <see cref="MaxDurationKey"/>.
    /// </summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Пільга після <see cref="MaxDuration"/> для задачі, що не стежить за токеном (L2-03):
    /// минула — оренду більше не подовжують, і рядок переклеймить інший процес
    /// (з <c>ReclaimCount</c>), як після падіння.
    /// </summary>
    public TimeSpan HangGrace { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Що зробити з процесом, коли задача зависла понад <see cref="MaxDuration"/> +
    /// <see cref="HangGrace"/> (L2-03). Дочірній воркер завершується
    /// (<see cref="ExitJobHung"/>) — наглядач перезапускає слот; <c>null</c> — процес
    /// живе далі (Api: слот зайнятий до рестарту, але оренда вже не тримається).
    /// </summary>
    public Action? OnHang { get; init; }

    /// <summary>
    /// Asked once for every claimed job, before it begins: whether this process must end first, because it stands on settings that no longer
    /// count (F433). The job goes back untouched and the next process takes it. Services of the process come with the question. <c>null</c> - never.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, Task<bool>>? MustEndBeforeJob { get; init; }

    /// <summary>Код виходу дочірнього воркера, чия задача зависла (L2-03).</summary>
    public const int ExitJobHung = 6;

    /// <summary>
    /// Стеля сумарного відкладення однієї задачі від першого (борг O1,
    /// <see cref="JobDeferral.MaxDeferral"/>): перевищила — <c>Failed</c> з конвертом
    /// <see cref="JobDeferral.ExhaustedKey"/>, без ретраю.
    /// </summary>
    public TimeSpan MaxDeferral { get; init; } = JobDeferral.MaxDeferral;

    /// <summary>
    /// Відступ перед n-м повтором завершальної дії власника (Complete/Fail/Requeue…) після
    /// транзієнтного збою бази (L2-07): 1/2/4 с.
    /// </summary>
    public Func<int, TimeSpan> SettleRetryDelay { get; init; } = n => TimeSpan.FromSeconds(1 << (n - 1));

    /// <summary>Скільки повторів завершальної дії після транзієнтного збою (L2-07).</summary>
    public int SettleRetries { get; init; } = 3;

    /// <summary>
    /// Опитування черги в режимі <c>Quartz</c>, де воркер лише доробляє залишки після
    /// перемикання з <c>Database</c> (L2-04).
    /// </summary>
    public static readonly TimeSpan QuartzModeDrainPollInterval = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Виконавець черги задач у базі (MI-02, <c>D14-01</c>, <c>D-208</c>).
/// </summary>
/// <remarks>
/// ⚠ Виконання задачі — тим самим шляхом, що в <see cref="QuartzJobAdapter"/>:
/// той самий резолв за повним іменем типу, payload рядком JSON, прогрес через
/// <see cref="StoreJobProgress"/>, кореляція в scope журналу, ретраї — одна
/// <see cref="JobRetryPolicy"/>. Відмінне лише те, що дає черга: оренда з
/// токеном замість процесу-власника.
/// <para>
/// ⛔ Кожна задача — СВІЙ DI-scope з прив'язаною орендою
/// (<see cref="JobLeaseContext"/>): fencing видимості читає її звідти. Дії з
/// орендою (подовження, завершення) — у ВЛАСНИХ коротких scope: <c>DbContext</c>
/// задачі не потокобезпечний і в цю мить зайнятий нею самою.
/// </para>
/// <para>
/// ⛔ Втрачена оренда — нічого не писати: рядок уже належить іншому виконавцю.
/// Усі записи власника (<c>Complete</c>/<c>Fail</c>/<c>Requeue</c>) і так
/// звірені з токеном у SQL, тож пізній запис не зашкодить — але й не потрібен.
/// </para>
/// </remarks>
public sealed partial class JobWorker(
    IServiceScopeFactory scopes,
    JobWorkerOptions options,
    JobQueueSignal signal,
    ILogger<JobWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, Task> running = new();

    /// <summary>One cleanup after a job at a time: it must not take the disk from the jobs people wait for.</summary>
    private readonly SemaphoreSlim cleanupGate = new(1, 1);

    /// <summary>Cleanups that run or wait without a place; at most <see cref="JobWorkerOptions.MaxConcurrency"/>.</summary>
    private int cleanupsOutsidePlaces;

    // ✎ P3: межі паузи вікна обслуговування, які бачив цей виконавець (MaintenancePausedAsync).
    private readonly object pauseGate = new();
    private DateTime? pausedSince;
    private (DateTime From, DateTime Until)? lastPause;

    /// <summary>
    /// Reason for the rows of the previous process of this machine and role. An envelope of a catalogue key
    /// (<c>jobs.workerRestarted</c>): <c>itg.JobProgress.Error</c> is read in the language of the reader.
    /// </summary>
    private static readonly string PreviousInstanceReason = Ecr.Application.Errors.StoredMessage.Encode("jobs.workerRestarted");

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // ⛔ P3: роль — ДО першої задачі. Перше читання CurrentInstanceId фіксує
        // її, і рядки воркера з роллю api закривав би старт Api цієї машини.
        JobProgressStore.UseRole(options.Role);
        var owner = JobProgressStore.CurrentInstanceId;

        await CloseOwnPreviousInstanceAsync(owner).ConfigureAwait(false);

        // ⛔ Семафори живуть до кінця `finally` нижче: задача звільняє місце (`RunAsync`) і після зупинки циклу.
        using var slots = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);

        // ⛔ P1-06 (AN-109): лейни, на які чекає людина (`ReservedLanes`, у Api — `interactive`), мають ВЛАСНІ
        // місця понад `MaxConcurrency`. Спільні місця беруть усі лейни (по черзі — J1-04, `Rotate`), але
        // чотири довгі фонові задачі займають їх усі — і перерахунок формул після PATCH стояв би за ними FIFO.
        var reserved = options.ReservedLanes.Where(l => options.Lanes.Contains(l, StringComparer.Ordinal)).ToArray();
        var reservedCount = reserved.Length > 0 ? Math.Max(0, options.ReservedConcurrency) : 0;
        using var reservedSlots = new SemaphoreSlim(Math.Max(1, reservedCount), Math.Max(1, reservedCount));

        // ⛔ AN-116: експорт/імпорт Excel (`SeparateLanes`, у Api — `excel`) — довгі книги з ВЛАСНОЮ межею. Основний
        // цикл ці лейни НЕ опитує (інакше книги знову займали б спільні місця), резервний — і так лише свої.
        // Окремий цикл без основних лейнів не має сенсу: тоді все лишається основному (дренаж режиму Quartz).
        var separate = options.SeparateLanes
            .Where(l => options.Lanes.Contains(l, StringComparer.Ordinal) && !reserved.Contains(l, StringComparer.Ordinal))
            .ToArray();
        var primaryLanes = options.Lanes.Except(separate, StringComparer.Ordinal).ToArray();
        if (primaryLanes.Length == 0)
        {
            separate = [];
            primaryLanes = [.. options.Lanes];
        }

        var separateCount = separate.Length > 0 ? Math.Max(0, options.SeparateConcurrency) : 0;
        if (separateCount == 0)
        {
            primaryLanes = [.. primaryLanes, .. separate];
            separate = [];
        }

        using var separateSlots = new SemaphoreSlim(Math.Max(1, separateCount), Math.Max(1, separateCount));

        try
        {
            // ⛔ J1-04: основний цикл чергує лейни на кожному claim, ЛИШЕ коли interactive має власні
            // місця (резервний цикл): тоді перерахунок формул не втрачає гарантії старту, а `default`
            // (матеріалізація, синк подій, знімки звітів) не голодує під сталим потоком PATCH.
            List<Task> loops =
                [PollAsync(
                    owner, primaryLanes, slots, options.MaxConcurrency, primary: true, rotateLanes: reservedCount > 0,
                    stoppingToken)];
            if (reservedCount > 0)
            {
                loops.Add(PollAsync(
                    owner, reserved, reservedSlots, Math.Max(1, reservedCount), primary: false, rotateLanes: false, stoppingToken));
            }

            if (separate.Length > 0)
            {
                loops.Add(PollAsync(
                    owner, separate, separateSlots, Math.Max(1, separateCount), primary: false, rotateLanes: false, stoppingToken));
            }

            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            // Зупинка хоста: задачі отримали скасування і повертаються в чергу (RunAsync).
            await Task.WhenAll(running.Values).ConfigureAwait(false);
        }
    }

    /// <summary>Цикл захоплення: бере задачі з <paramref name="lanes"/>, доки є вільне місце в <paramref name="slots"/>.</summary>
    /// <param name="owner">Власник оренди.</param>
    /// <param name="lanes">Лейни цього циклу.</param>
    /// <param name="slots">Місця цього циклу.</param>
    /// <param name="capacity">Скільки місць у <paramref name="slots"/> (L1b / D2: резерв останнього місця).</param>
    /// <param name="primary">
    /// Основний цикл: лише він закриває прострочене (<see cref="ExpireAsync"/>) і чекає сигналу постановки.
    /// Резервний/окремий цикл спільного сигналу не бере: той будить ОДНОГО (<see cref="JobQueueSignal"/>), і такий
    /// цикл, «з'ївши» його заради чужого лейна, відклав би звичайну задачу основного циклу до наступного опитування.
    /// ✎ B85: натомість він має власну підписку на свої лейни (<c>JobQueueSignal.Subscribe</c>) і прокидається на
    /// постановку в них; <see cref="JobWorkerOptions.PollInterval"/> лишається запасним опитуванням.
    /// </param>
    /// <param name="rotateLanes">Чергувати порядок лейнів на кожному claim (<see cref="Rotate"/>, J1-04).</param>
    /// <param name="stopping">Зупинка хоста.</param>
    private async Task PollAsync(
        string owner,
        string[] lanes,
        SemaphoreSlim slots,
        int capacity,
        bool primary,
        bool rotateLanes,
        CancellationToken stopping)
    {
        var lastExpire = 0L;
        var turn = 0;
        var queueUnusableReported = false;
        var reserveLastSlot = ReservesLastSlot(lanes, capacity);

        // B85: окремий/резервний цикл чекає ВЛАСНОЇ підписки на свої лейни, а не спить PollInterval наосліп.
        using var wake = primary ? null : signal.Subscribe(lanes);

        while (!stopping.IsCancellationRequested)
        {
            if (primary && (lastExpire == 0 || Stopwatch.GetElapsedTime(lastExpire) >= options.ExpireInterval))
            {
                lastExpire = Stopwatch.GetTimestamp();
                await ExpireAsync().ConfigureAwait(false);
            }

            await slots.WaitAsync(stopping).ConfigureAwait(false);

            // ✎ L1b / D2 (стенд Land 21.11, D-561): ОСТАННЄ вільне місце циклу, що бере лейн перерахунку, дітям розкладу не
            // віддається. Доти межа дітей (FanOutMaxConcurrency = 4) дорівнювала місцям виконавця (MaxConcurrency = 4):
            // чотири діти займали всі, і ручний перерахунок чекав 4 хв 39 с, автоперерахунок — 71 с, вплив довідника (default)
            // — до кінця дитини, хоча D-561 каже «ручні й авто обганяють дітей». Обігнати можна лише маючи вільне місце.
            // Резерв — у виконавці, а не зменшенням межі в базі: межа рахує весь пул (дочірні процеси по одному місцю, де
            // резерв неможливий і не потрібен — місця дає кількість процесів), а місце тримає й задача після свого рядка
            // (прибирання після кроку, D5). Сам claim атомарний, тож «останнє» тут — за семафором цього циклу.
            var exceptFanOut = reserveLastSlot && slots.CurrentCount == 0;

            ClaimedJob? job = null;
            TimeSpan? backoff = null;
            var claimStarted = 0L;

            try
            {
                var claimLanes = rotateLanes ? Rotate(lanes, turn) : lanes;
                turn = (turn + 1) % Math.Max(1, lanes.Length);
                claimStarted = Stopwatch.GetTimestamp();
                job = await ClaimAsync(owner, claimLanes, exceptFanOut).ConfigureAwait(false);
                queueUnusableReported = false;
            }
            catch (InvalidOperationException ex) when (ex.GetType() == typeof(InvalidOperationException))
            {
                // ⛔ «RCSI вимкнено» (DbJobQueue.EnsureRcsiAsync) — стан бази, не збій
                // дороги: щосекундний повтор лише засипав би журнал тим самим
                // рядком. Critical ОДИН раз на епізод, далі — пауза хвилинами;
                // стан і так Unhealthy (DatabaseHealthCheck).
                if (!queueUnusableReported)
                {
                    LogQueueUnusable(logger, options.RcsiBackoff, ex);
                    queueUnusableReported = true;
                }

                backoff = options.RcsiBackoff;
            }
#pragma warning disable CA1031 // Цикл воркера не падає від збою бази: пауза і наступна спроба.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogClaimFailed(logger, options.ErrorBackoff, ex);
                backoff = options.ErrorBackoff;
            }

            if (job is null)
            {
                slots.Release();

                // ⚠ Сигнал постановки будить лише зі звичайного очікування: у
                // паузі після відмови кожна постановка інакше знову будила б цикл.
                if (backoff is { } pause)
                {
                    await Task.Delay(pause, stopping).ConfigureAwait(false);
                }
                else if (primary)
                {
                    await signal.WaitAsync(options.PollInterval, stopping).ConfigureAwait(false);
                }
                else
                {
                    await wake!.WaitAsync(options.PollInterval, stopping).ConfigureAwait(false);
                }

                continue;
            }

            // ⛔ The stop came while the claim was on its way (the claim itself is not cancelled, see ClaimAsync). A job begun now would do its first
            // step and be returned again, and the stop would wait for it: given back untouched, the next process takes it at once.
            if (stopping.IsCancellationRequested)
            {
                await ReturnUnbegunAsync(job).ConfigureAwait(false);
                slots.Release();
                break;
            }

            if (await MustEndAsync(stopping).ConfigureAwait(false))
            {
                await ReturnUnbegunAsync(job).ConfigureAwait(false);
                slots.Release();
                break;
            }

            Prune();
            var phases = new JobPhaseClock { ClaimStarted = claimStarted, Claimed = Stopwatch.GetTimestamp() };
            running[job.Claim.Token] = RunAsync(job, phases, slots, stopping);
        }
    }

    /// <summary>
    /// Порядок лейнів для claim номер <paramref name="turn"/>: зсув по колу (J1-04).
    /// </summary>
    /// <param name="lanes">Лейни циклу в базовому порядку.</param>
    /// <param name="turn">Номер claim циклу.</param>
    /// <returns>Ті самі лейни, починаючи з <c>turn mod N</c>.</returns>
    /// <remarks>
    /// ⚠ Порожній лейн не коштує claim: черга переходить до наступного в тому самому запиті,
    /// тож чергування діє лише тоді, коли задачі є в кількох лейнах одночасно.
    /// </remarks>
    internal static string[] Rotate(string[] lanes, int turn)
    {
        ArgumentNullException.ThrowIfNull(lanes);

        if (lanes.Length < 2)
        {
            return lanes;
        }

        var start = (int)((uint)turn % (uint)lanes.Length);
        return [.. lanes.Skip(start), .. lanes.Take(start)];
    }

    private async Task<bool> MustEndAsync(CancellationToken stopping)
    {
        if (options.MustEndBeforeJob is not { } mustEnd)
        {
            return false;
        }

        await using var scope = scopes.CreateAsyncScope();
        return await mustEnd(scope.ServiceProvider, stopping).ConfigureAwait(false);
    }

    /// <summary>Puts a job that was claimed but not begun back into the queue; the stop goes on also when that fails.</summary>
    /// <remarks>Without the return the job is free again when its lease ends.</remarks>
    private async Task ReturnUnbegunAsync(ClaimedJob job)
    {
        try
        {
            await SettleAsync(job.Claim.JobId, q => q.ReleaseAsync(job.Claim, CancellationToken.None)).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The other jobs of the stopping worker are still waited for.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogWorkerFault(logger, job.Claim.JobId, ex);
        }
    }

    private void Prune()
    {
        foreach (var (token, task) in running)
        {
            if (task.IsCompleted)
            {
                running.TryRemove(token, out _);
            }
        }
    }

    private async Task<ClaimedJob?> ClaimAsync(string owner, IReadOnlyCollection<string> lanes, bool exceptFanOut)
    {
        await using var scope = scopes.CreateAsyncScope();

        // ✎ P3 (вікно обслуговування, §10.3): на паузі черга задач не видає — вони лишаються Queued без зміни спроби й
        // оренди і стартують, щойно паузу знято (кеш стану ~5 с). Тип задачі до claim невідомий (claim — за лейнами), тому
        // білий список (RunsDuringMaintenance) діє в Quartz: розклад — завжди там, і диригент перенесення теж.
        if (await MaintenancePausedAsync(scope.ServiceProvider).ConfigureAwait(false))
        {
            return null;
        }

        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();

        // ⚠ CancellationToken.None: скасований посеред UPDATE…OUTPUT claim міг би
        // закомітити захоплення, а задачу ніхто б не отримав — до кінця оренди.
        return await (exceptFanOut
                ? queue.ClaimExceptFanOutAsync(lanes, owner, options.Lease, CancellationToken.None)
                : queue.ClaimAsync(lanes, owner, options.Lease, CancellationToken.None))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ P3: чи черга на паузі вікна обслуговування; переходи «пауза почалась / знята» — у журнал і в
    /// <see cref="lastPause"/> (виключення часу паузи зі стелі відкладень, <see cref="ExcludeLastPause"/>).
    /// </summary>
    /// <param name="provider">Область claim.</param>
    /// <remarks>Порт необов'язковий (як решта спостерігачів): без нього — паузи немає ніколи.</remarks>
    private async Task<bool> MaintenancePausedAsync(IServiceProvider provider)
    {
        if (provider.GetService<IMaintenanceWindow>() is not { } window)
        {
            return false;
        }

        var status = await window.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var now = provider.GetRequiredService<IClock>().UtcNow;
        var paused = status is not null && status.IsPausedAt(now);

        lock (pauseGate)
        {
            if (paused && pausedSince is null)
            {
                pausedSince = now;
                LogQueuePaused(logger, status!.Year, status.ExpiresAtUtc);
            }
            else if (!paused && pausedSince is { } from)
            {
                pausedSince = null;
                lastPause = (from, now);
                LogQueueResumed(logger, now - from);
            }
        }

        return paused;
    }

    /// <summary>✎ P3: момент першого відкладення без часу останньої паузи, яку бачив цей виконавець.</summary>
    /// <param name="since">Момент з payload.</param>
    /// <remarks>
    /// ⚠ Межі паузи — те, що бачив ЦЕЙ процес (перезапуск посеред паузи їх губить, і тоді діє звичайна стеля): payload
    /// задач, що чекають у черзі, під час паузи не переписується — це був би масовий UPDATE саме тоді, коли база зайнята
    /// перенесенням.
    /// </remarks>
    private DateTime? ExcludeLastPause(DateTime? since)
    {
        lock (pauseGate)
        {
            return lastPause is { } pause ? JobDeferral.ExcludePause(since, pause.From, pause.Until) : since;
        }
    }

    /// <summary>
    /// ✎ L1b / D2: чи цикл тримає останнє місце для задач, що не є дітьми розкладу: він бере лейн перерахунку і має понад
    /// одне місце (з одним місцем резерв означав би «дітей ніколи»; паралелізм пулу — кількість процесів).
    /// </summary>
    internal static bool ReservesLastSlot(IReadOnlyCollection<string> lanes, int capacity)
        => capacity > 1 && lanes.Contains(JobLanes.Recalc, StringComparer.Ordinal);

    private async Task ExpireAsync()
    {
        try
        {
            var marked = await MarkExpiringAsync().ConfigureAwait(false);
            IReadOnlyList<string> ended;
            await using (var scope = scopes.CreateAsyncScope())
            {
                ended = await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                    .ExpireEndedAsync(JobQueueLimits.MaxReclaims, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            // B80 N5: системне закриття (отруйна, скасована з мертвим власником) «залежних з затвердженими» —
            // покрита ними звичайна робота повертається.
            await MarkReadersAsync([.. ended.Except(marked, StringComparer.Ordinal)]).ConfigureAwait(false);
            await ReturnCoveredAsync(ended).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Прибирання — не робота воркера: збій іде в журнал, цикл живе.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogExpireFailed(logger, ex);
        }
    }

    /// <summary>
    /// Старт окремого воркер-процесу закриває рядки ПОПЕРЕДНЬОГО процесу цієї
    /// машини й ролі (P3). Api це вже робить у <c>StartupSequence</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Лише рядки дзеркала Quartz (<c>Lane IS NULL</c>, правка Г): рядки черги
    /// закриває прострочена оренда — їх перехопить і довиконає інший виконавець.
    /// </remarks>
    private async Task CloseOwnPreviousInstanceAsync(string owner)
    {
        if (string.Equals(options.Role, JobProgressStore.RoleApi, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetService<IJobProgressStore>();
            if (store is not null)
            {
                await store.FailPreviousInstanceAsync(
                        JobProgressStore.CurrentHostName, JobProgressStore.CurrentRole, owner, PreviousInstanceReason,
                        scope.ServiceProvider.GetRequiredService<IClock>().UtcNow, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Прибирання чужих рядків не зупиняє виконання нових задач.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogPreviousInstanceFailed(logger, ex);
        }
    }

    private async Task RunAsync(ClaimedJob job, JobPhaseClock phases, SemaphoreSlim slots, CancellationToken stopping)
    {
        var released = false;
        try
        {
            // Свій потік: задача не займає цикл захоплення навіть до першого await.
            await Task.Run(() => ExecuteClaimedAsync(job, phases, ReleasePlace, stopping), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Збій одного виконання не зупиняє воркер; причина — у журналі.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogWorkerFault(logger, job.Claim.JobId, ex);
        }
        finally
        {
            ReleasePlace();
        }

        // Once: before the cleanup, or at the end when there is none or it has to keep the place.
        void ReleasePlace()
        {
            if (released)
            {
                return;
            }

            released = true;
            LogPhases(job, phases);
            slots.Release();

            // ✎ CALC-ENGINE-PERF (черга в БД): завершена задача звільняє не лише місце цього циклу (його бере `slots`), а й
            // те, на що claim інших циклів повертав null: стелю важких перерахунків (PERF-05), документ (PSS-04), ціль
            // (Running тієї ж цілі), межу дітей розкладу. Доти цикл, що мав вільне місце, спав PollInterval (1 с) — під
            // стелею меншою за місця кожне звільнення стелі коштувало до секунди простою. Сигнал — у спільний канал і
            // підписки лейна задачі; зайвий сигнал коштує один порожній claim.
            signal.Notify(job.Lane);
        }
    }

    /// <summary>
    /// B85: один рядок Debug на задачу з часом фаз поза тілом — черга (AvailableAt → claim, годинник СУБД),
    /// claim, передача в потік, підготовка (scope, резолв, оренда), тіло, зупинка подовження + фіксація, разом
    /// (від початку claim до кінця фіксації). Фаза, до якої задача не дійшла, — 0.
    /// </summary>
    private void LogPhases(ClaimedJob job, JobPhaseClock phases)
    {
        if (!logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var ended = Stopwatch.GetTimestamp();
        var bodyStarted = phases.BodyStarted == 0 ? ended : phases.BodyStarted;
        var bodyEnded = phases.BodyEnded == 0 ? bodyStarted : phases.BodyEnded;
        var started = phases.Started == 0 ? bodyStarted : phases.Started;
        var claimMs = Ms(phases.ClaimStarted, phases.Claimed);
        var dispatchMs = Ms(phases.Claimed, started);
        var setupMs = Ms(started, bodyStarted);
        var bodyMs = Ms(bodyStarted, bodyEnded);
        var settled = phases.Settled == 0 ? ended : phases.Settled;
        var settleMs = Ms(bodyEnded, settled);
        var afterSettleMs = Ms(settled, ended);
        var totalMs = Ms(phases.ClaimStarted, ended);
        var queueWaitMs = job.QueueWaitMs ?? -1;

        LogJobPhases(
            logger, job.Claim.JobId, job.JobCode, job.Lane, queueWaitMs, claimMs, dispatchMs, setupMs, bodyMs, settleMs,
            afterSettleMs, totalMs);

        static long Ms(long from, long to) => to <= from ? 0 : (long)Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;
    }

    /// <summary>B85: мітки <see cref="Stopwatch.GetTimestamp"/> фаз однієї задачі; 0 — фази не було.</summary>
    private sealed class JobPhaseClock
    {
        public long ClaimStarted { get; init; }

        public long Claimed { get; init; }

        public long Started { get; set; }

        public long BodyStarted { get; set; }

        public long BodyEnded { get; set; }

        /// <summary>The row of the job is closed; what follows holds the place only when too many cleanups wait.</summary>
        public long Settled { get; set; }
    }

    private async Task ExecuteClaimedAsync(ClaimedJob job, JobPhaseClock phases, Action releasePlace, CancellationToken stopping)
    {
        phases.Started = Stopwatch.GetTimestamp();
        var claim = job.Claim;
        var correlationId = job.CorrelationId is { Length: > 0 } id ? id : Guid.NewGuid().ToString("N");

        // Кореляція постановника — у КОЖНОМУ рядку журналу задачі (BE-08), як у Quartz.
        using var logScope = logger.BeginScope(
            new Dictionary<string, object> { ["CorrelationId"] = correlationId, ["JobId"] = claim.JobId });
        using var jobCorrelation = JobCorrelation.Begin(correlationId);

        await using var scope = scopes.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var leaseContext = provider.GetRequiredService<JobLeaseContext>();
        leaseContext.Bind(claim);

        try
        {
            await ExecuteInScopeAsync(job, phases, provider, correlationId, stopping).ConfigureAwait(false);
            phases.Settled = Stopwatch.GetTimestamp();

            // ⛔ B80 N5: «залежні з затвердженими» покривала звичайний перерахунок залежних того самого документа й
            // періоду (CalculationTrigger). Закінчилась Failed/Cancelled (провал, межа тривалості чи відкладень, скасування
            // людиною виконуваної) — покрита робота повертається. Стан читається з бази після фіксації: відкладена,
            // повернута в чергу чи втрачена оренда — не кінець, і повернення не буде.
            // ✎ B80-N5f: ціль NULL (знята чергою) — за payload.
            if (ApprovedDependentsFallback.IsCandidate(job.JobCode, job.TargetKey, job.PayloadJson))
            {
                await ReturnCoveredAsync([job.Claim.JobId]).ConfigureAwait(false);
            }
        }
        finally
        {
            // ✎ L1b / D5: робота «після фіксації» (прибирання прогонів, що їх замінив крок перерахунку) — коли рядок задачі
            // уже не Running (документ вільний для claim, PSS-04) і лок документа знято.
            if (phases.Settled == 0)
            {
                phases.Settled = Stopwatch.GetTimestamp();
            }

            await CleanUpAsync(claim.JobId, leaseContext, releasePlace, stopping).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// perf-queue-cleanup-outside-place: the cleanup handed over by the job gives the place back first; on a project it took 27 % of the
    /// time of all places. The backlog is bounded: with as many cleanups waiting as there are places, the job keeps its place until its
    /// own is done, so results cannot be replaced faster than they are removed. The scope of the job lives until then.
    /// </summary>
    private async Task CleanUpAsync(string jobId, JobLeaseContext leaseContext, Action releasePlace, CancellationToken stopping)
    {
        var work = leaseContext.TakeAfterSettle();
        if (work.Count == 0)
        {
            return;
        }

        // The clean-up is long statements as well: the stop must not wait for one.
        using var interrupted = new OffThreadCancellation(jobId, logger, stopping);
        var outside = Interlocked.Increment(ref cleanupsOutsidePlaces) <= options.MaxConcurrency;
        try
        {
            if (outside)
            {
                releasePlace();
            }

            await cleanupGate.WaitAsync(interrupted.Token).ConfigureAwait(false);
            try
            {
                await RunAfterSettleAsync(jobId, work, interrupted.Token).ConfigureAwait(false);
            }
            finally
            {
                cleanupGate.Release();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The worker stops: the nightly pass removes what is left.
        }
        finally
        {
            Interlocked.Decrement(ref cleanupsOutsidePlaces);
        }
    }

    /// <summary>✎ L1b / D5: доручена задачею робота після фіксації її рядка (<see cref="IJobLeaseContext.TryRunAfterSettle"/>).</summary>
    /// <remarks>Збій — лише журнал: рядок уже зафіксовано, а робота (прибирання) має страховку — нічний прохід.</remarks>
    private async Task RunAfterSettleAsync(
        string jobId, IReadOnlyList<Func<CancellationToken, Task>> handed, CancellationToken stopping)
    {
        foreach (var work in handed)
        {
            try
            {
                await work(stopping).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Робота після фіксації не валить воркер і не змінює долю вже зафіксованої задачі.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogAfterSettleFailed(logger, jobId, ex);
            }
        }
    }

    private async Task ExecuteInScopeAsync(
        ClaimedJob job, JobPhaseClock phases, IServiceProvider provider, string correlationId, CancellationToken stopping)
    {
        var claim = job.Claim;

        // ⛔ L2-07: помилка DI (відсутня залежність задачі) — гучний Failed одразу, а не
        // виняток повз виконавця: рядок лишався б Running, тричі переклеймлювався і
        // закривався хибною причиною jobs.leaseLostTooOften.
        IBackgroundJob? instance;
        try
        {
            instance = QuartzJobAdapter.Resolve(provider, job.JobCode);
        }
#pragma warning disable CA1031 // Будь-який збій резолву — провал задачі, а не воркера.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogJobResolveFailed(logger, job.JobCode, claim.JobId, ex);
            await MarkLostFormulasAsync(job).ConfigureAwait(false);
            await SettleAsync(claim.JobId, q => q.FailAsync(
                    claim, Ecr.Application.Errors.StoredMessage.Encode("jobs.notResolvable", ("jobCode", job.JobCode)), ErrorCodes.Internal, CancellationToken.None))
                .ConfigureAwait(false);
            return;
        }

        if (instance is null)
        {
            // ⛔ Невідома задача — гучна відмова, не вічне «виконується».
            LogUnknownJob(logger, job.JobCode, claim.JobId);
            await MarkLostFormulasAsync(job).ConfigureAwait(false);
            await SettleAsync(claim.JobId, q => q.FailAsync(
                    claim, Ecr.Application.Errors.StoredMessage.Encode("jobs.notRegistered", ("jobCode", job.JobCode)), ErrorCodes.Internal, CancellationToken.None))
                .ConfigureAwait(false);
            return;
        }

        var clock = provider.GetRequiredService<IClock>();

        // ФВ-12.2: скільки задача чекала в черзі до початку виконання (від AvailableAt, годинник
        // СУБД). Метрики в процесі може не бути (дочірній воркер) — тоді просто пропуск.
        if (job.QueueWaitMs is { } waitedMs)
        {
            provider.GetService<IJobStartMetrics>()?.RecordStartLatency((double)waitedMs, job.JobCode, job.Lane);
        }

        var lease = new LeaseWatch();

        using var interrupted = new OffThreadCancellation(claim.JobId, logger, stopping);
        var jobCancel = interrupted.Source;
        using var renewStop = new CancellationTokenSource();
        var renew = RenewLoopAsync(claim, lease, interrupted, renewStop.Token);

        // ⛔ I1: межа тривалості — скасуванням токена задачі, як і запит скасування.
        // Процес живе далі й бере наступну задачу; оренда без межі подовжувалася б
        // вічно, і зависла задача тримала б місце пулу назавжди.
        using var overtime = new CancellationTokenSource();
        using var overtimeHook = overtime.Token.Register(() =>
        {
            lease.TimedOut = true;
            interrupted.Cancel();
        });
        if (options.MaxDuration is { } maxDuration)
        {
            overtime.CancelAfter(maxDuration);
        }

        // ⛔ L2-03 (аудит 2026-10-03): межа вище лише ПРОСИТЬ зупинитися. Задача, що
        // токен ігнорує (процесорна фаза), тримала б оренду вічно: подовження
        // зупиняється лише в `finally`, тобто після її повернення. Через пільгу —
        // кидаємо оренду (переклейм іншим процесом, як після падіння) і, якщо
        // задано, завершуємо процес: наглядач перезапустить слот.
        using var hang = new CancellationTokenSource();
        using var hangHook = hang.Token.Register(() =>
        {
            lease.Abandoned = true;
            LogJobHung(logger, claim.JobId, job.JobCode);
            options.OnHang?.Invoke();
        });
        if (options.MaxDuration is { } hangAfter)
        {
            hang.CancelAfter(hangAfter + options.HangGrace);
        }

        Exception? failure = null;
        JobDeferredException? deferred = null;
        JobContinuedException? continued = null;
        var cancelled = false;
        var runStarted = Stopwatch.GetTimestamp();
        phases.BodyStarted = runStarted;

        try
        {
            await instance.ExecuteAsync(
                    job.PayloadJson,
                    new StoreJobProgress(provider.GetService<IJobProgressStore>(), claim.JobId, clock),
                    jobCancel.Token)
                .ConfigureAwait(false);
        }
        catch (JobDeferredException ex)
        {
            deferred = ex;
        }
        catch (JobContinuedException ex)
        {
            // ✎ PSS-04: крок зроблено й закомічено ДО винятку — продовження, а не провал. Навіть якщо токен уже
            // скасовано (межа тривалості спрацювала після кінця кроку): фіксуємо зроблене нижче.
            continued = ex;
        }
        // ⛔ L2-01: скасування — за станом ВЛАСНОГО токена, а не за типом винятку. Драйвер
        // посеред запиту кидає SqlException «Operation cancelled by user», а не OCE; як
        // провал він ішов би в ретрай, і claim стирав би запит скасування.
#pragma warning disable CA1031 // Будь-який провал задачі класифікує JobRetryPolicy нижче.
        catch (Exception ex) when (jobCancel.IsCancellationRequested && ex is not JobLeaseLostException)
        {
            cancelled = true;
        }
        // OCE не від нашого токена (таймаут HttpClient тощо) — провал нижче, а не «Cancelled».
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = ex;
        }
        finally
        {
            phases.BodyEnded = Stopwatch.GetTimestamp();

            // ⛔ Сторож зависання — лише на час ExecuteAsync. Спрацювання під час фіксації
            // результату нижче кинуло б оренду й (дочірній) завершило процес посеред
            // запису: задачу виконали б удруге. Dispose реєстрації дочікується колбеку,
            // що вже біжить, тож після нього Abandoned більше не зміниться.
            await hangHook.DisposeAsync().ConfigureAwait(false);
            await renewStop.CancelAsync().ConfigureAwait(false);
            await renew.ConfigureAwait(false);
        }

        // Кинута оренда (L2-03) — рядок уже не наш: фіксувати нічого.
        if (lease.Lost || lease.Abandoned || failure is JobLeaseLostException)
        {
            LogLeaseLost(logger, claim.JobId);
            return;
        }

        // ⚠ Скасована посеред запиту до бази задача може впасти не OCE, а винятком
        // драйвера («Operation cancelled by user») — межа однаково її причина.
        if (lease.TimedOut && !lease.CancelRequested && !stopping.IsCancellationRequested
            && (cancelled || failure is not null))
        {
            await MarkLostFormulasAsync(job).ConfigureAwait(false);
            await FailOvertimeAsync(job, clock).ConfigureAwait(false);
            return;
        }

        // ✎ PSS-04 (D-561): крок зроблено, задача продовжується наступним — той самий рядок знову Queued з новим payload,
        // слот і лок документа вільні; запит скасування, що прийшов під час кроку, закриває рядок Cancelled (ContinueAsync).
        if (continued is not null)
        {
            Observability.InfrastructureMetrics.RecordJobRun(
                job.JobCode, "ok", Stopwatch.GetElapsedTime(runStarted).TotalSeconds);
            LogJobContinued(logger, claim.JobId, job.JobCode, continued.SettleThrough, continued.Delay);
            await SettleAsync(claim.JobId, q => q.ContinueAsync(
                    claim, continued.PayloadJson, continued.Delay, continued.SettleThrough, CancellationToken.None))
                .ConfigureAwait(false);
            return;
        }

        // ⛔ O1 (I2 ФВ-9.8): ресурс зайнятий (лок документа перерахунку) — у чергу
        // через відступ, без спроби ретраю; слот звільняється одразу, а не після
        // очікування чужого прогону.
        if (deferred is not null)
        {
            // ⛔ Стеля (борг O1): лок, що не звільняється, — не вічні повтори, а Failed.
            // ✎ P3: час паузи вікна обслуговування в стелю не рахується (ризик 2 плану).
            var since = ExcludeLastPause(JobDeferral.SinceOf(job.PayloadJson));
            if (JobDeferral.IsExhausted(since, clock.UtcNow, options.MaxDeferral))
            {
                // Д-1 (огляд O1): комірки задачі злиття — у нову задачу цілі ДО Failed. Навпаки
                // збій між двома записами губив би їх; так — щонайбільше зайвий перерахунок.
                await MarkLostFormulasAsync(job).ConfigureAwait(false);
                await RequeueExhaustedAsync(job).ConfigureAwait(false);
                await FailDeferralExhaustedAsync(job, deferred, clock.UtcNow - since!.Value, clock).ConfigureAwait(false);
                return;
            }

            LogJobDeferred(logger, claim.JobId, job.JobCode, deferred.Delay);
            await SettleAsync(claim.JobId, q => q.DeferAsync(claim, deferred.Delay, CancellationToken.None))
                .ConfigureAwait(false);
            return;
        }

        if (cancelled)
        {
            // Зупинка хоста без запиту скасування — задачу не скасовано, її повертають у чергу.
            var shutdown = stopping.IsCancellationRequested && !lease.CancelRequested;
            if (!shutdown)
            {
                await MarkLostFormulasAsync(job).ConfigureAwait(false);
            }

            await SettleAsync(claim.JobId, q => shutdown
                    ? q.ReleaseAsync(claim, CancellationToken.None)
                    : q.AcknowledgeCancelAsync(claim, CancellationToken.None))
                .ConfigureAwait(false);
            return;
        }

        // ФВ-12.7: тривалість спроби — лише для завершених (ok) і провалених (error); відступ,
        // скасування й втрата оренди — не «робота», їх не міряємо.
        Observability.InfrastructureMetrics.RecordJobRun(
            job.JobCode, failure is null ? "ok" : "error", Stopwatch.GetElapsedTime(runStarted).TotalSeconds);

        if (failure is null)
        {
            await SettleAsync(claim.JobId, q => q.CompleteAsync(claim, CancellationToken.None)).ConfigureAwait(false);
            return;
        }

        var retriesDone = Math.Max(0, job.Attempt - 1);
        if (JobRetryPolicy.ShouldRetry(retriesDone, failure))
        {
            var delay = options.RetryDelay(retriesDone + 1);
            LogJobRetrying(logger, claim.JobId, job.JobCode, failure);

            await WriteProgressAsync(claim.JobId, store => store.ReportAsync(
                    claim.JobId, 0, JobRetryPolicy.RetryScheduledMessage(retriesDone + 1, delay, failure, correlationId),
                    clock.UtcNow, CancellationToken.None))
                .ConfigureAwait(false);
            await SettleAsync(claim.JobId, q => q.RequeueAsync(claim, delay, CancellationToken.None)).ConfigureAwait(false);
            return;
        }

        await MarkLostFormulasAsync(job).ConfigureAwait(false);
        LogJobFailed(logger, claim.JobId, job.JobCode, failure);
        Observability.InfrastructureMetrics.RecordJobFailed(job.JobCode, "error");
        var reason = JobRetryPolicy.FailureText(failure, correlationId);

        // ✎ PERF-06 (D-566, огляд F1): решта роботи задачі (місяці ланцюжка каскаду після кроку, що впав) — новою задачею на
        // ту саму ціль ДО Failed (як перепостановка після стелі відкладень): збій між двома записами дав би щонайбільше зайвий
        // перерахунок, а не загублені місяці. Помилка рядка називає місяць провалу й нову задачу.
        if (JobFailureFollowUp.TryGet(failure, out var followUp))
        {
            reason = JobProgressMessageCodec.Shorten(
                JobFailureFollowUp.Reason(followUp, await RequeueFollowUpAsync(job, followUp).ConfigureAwait(false), reason),
                IJobProgressStore.MaxErrorLength);
        }

        await SettleAsync(claim.JobId, q => q.FailAsync(
                claim, reason, JobRetryPolicy.ErrorCodeOf(failure), CancellationToken.None, JobRetryPolicy.FailureDetails(failure)))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ PERF-06 (огляд F1): робота, яку остаточно провалена задача передала (<see cref="JobFailureFollowUp"/>), — нова задача
    /// на ту саму ціль злиттям (позаду вже чекає — об'єднання періодів каскаду).
    /// </summary>
    /// <returns>Нова задача; <c>null</c> — без цілі чи постановка впала (у журнал).</returns>
    private async Task<string?> RequeueFollowUpAsync(ClaimedJob job, JobFailureFollowUp.FollowUp followUp)
    {
        if (string.IsNullOrWhiteSpace(job.TargetKey))
        {
            return null;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var queued = await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                .EnqueueAsync(
                    new JobEnqueueRequest(
                        job.JobCode, job.Lane, followUp.PayloadJson, job.TargetKey, job.CreatedByUserId, job.CorrelationId,
                        job.DocumentId),
                    CancellationToken.None)
                .ConfigureAwait(false);
            LogFollowUpQueued(logger, job.Claim.JobId, followUp.FailedPeriod, queued.JobId);
            return queued.JobId;
        }
#pragma warning disable CA1031 // Перепостановка — страховка; провал задачі записується в будь-якому разі.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFollowUpFailed(logger, job.Claim.JobId, ex);
            return null;
        }
    }

    /// <summary>
    /// Подовжує оренду, поки задача виконується; запит скасування чи втрата
    /// оренди скасовують токен задачі.
    /// </summary>
    /// <remarks>
    /// ⚠ Не кидає: його дочікуються у <c>finally</c>, і виняток підмінив би причину провалу задачі.
    /// ⛔ The cancellation is not awaited: its callbacks last as long as the statement being run, and a lease that is not renewed meanwhile
    /// lets the clean-up close the row as cancelled while the job still works.
    /// </remarks>
    private async Task RenewLoopAsync(
        JobClaimToken claim, LeaseWatch lease, OffThreadCancellation interrupted, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(options.RenewInterval);
        using var stop = ct.Register(timer.Dispose);

        while (await timer.WaitForNextTickAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (lease.Abandoned)
            {
                return;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var state = await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                    .RenewAsync(claim, options.Lease, CancellationToken.None)
                    .ConfigureAwait(false);

                if (state == LeaseState.Lost)
                {
                    lease.Lost = true;
                    interrupted.Cancel();
                    return;
                }

                if (state == LeaseState.CancelRequested && !lease.CancelRequested)
                {
                    // Скасування з будь-якого хоста: позначка в рядку, токен — тут.
                    lease.CancelRequested = true;
                    LogCancelRequested(logger, claim.JobId);
                    interrupted.Cancel();
                }
            }
#pragma warning disable CA1031 // Пропущене подовження — не втрата: оренда вчетверо довша за інтервал.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogRenewFailed(logger, claim.JobId, ex);
            }
        }
    }

    /// <summary>
    /// Задача перевищила <see cref="JobWorkerOptions.MaxDuration"/>: <c>Failed</c> без
    /// ретраю, причина — конверт <see cref="JobWorkerOptions.MaxDurationKey"/> у
    /// <c>Message</c> (як у отруйної задачі), текст для журналу — в <c>Error</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Без ретраю: та сама задача на тих самих даних упреться в ту саму межу, і
    /// повтор лише втричі довше тримав би місце пулу.
    /// </remarks>
    private async Task FailOvertimeAsync(ClaimedJob job, IClock clock)
    {
        var claim = job.Claim;
        var limit = options.MaxDuration!.Value.ToString("c", System.Globalization.CultureInfo.InvariantCulture);
        LogJobOvertime(logger, claim.JobId, job.JobCode, limit);
        Observability.InfrastructureMetrics.RecordJobFailed(job.JobCode, "overtime");

        var envelope = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            JobWorkerOptions.MaxDurationKey,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["limit"] = limit }));

        await WriteProgressAsync(claim.JobId, async store =>
            {
                // Відсоток лишається тим, до якого задача дійшла: видно, де її зупинили.
                var percent = (await store.FindAsync(claim.JobId, CancellationToken.None).ConfigureAwait(false))?.Percent ?? 0;
                await store.ReportAsync(claim.JobId, percent, envelope, clock.UtcNow, CancellationToken.None)
                    .ConfigureAwait(false);
            })
            .ConfigureAwait(false);

        await SettleAsync(claim.JobId, q => q.FailAsync(
                claim, $"The job ran longer than the limit of {limit} (Jobs:Workers:MaxDuration) and was stopped.",
                errorCode: null, CancellationToken.None))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Відкладення вичерпало <see cref="JobWorkerOptions.MaxDeferral"/>: <c>Failed</c> без
    /// ретраю, конверт <see cref="JobDeferral.ExhaustedKey"/> у <c>Message</c>.
    /// </summary>
    private async Task FailDeferralExhaustedAsync(
        ClaimedJob job, JobDeferredException deferred, TimeSpan waited, IClock clock)
    {
        var claim = job.Claim;
        var shown = JobDeferral.Format(waited);
        LogDeferralExhausted(logger, claim.JobId, job.JobCode, deferred.Resource ?? deferred.ExhaustedKey ?? "—", shown);
        Observability.InfrastructureMetrics.RecordJobFailed(job.JobCode, "deferral_exhausted");

        await WriteProgressAsync(claim.JobId, store => store.ReportAsync(
                claim.JobId, 0, JobDeferral.Envelope(deferred, waited), clock.UtcNow, CancellationToken.None))
            .ConfigureAwait(false);

        await SettleAsync(claim.JobId, q => q.FailAsync(
                claim,
                JobDeferral.ErrorText(deferred, waited),
                errorCode: null, CancellationToken.None))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Стелю вичерпала задача злиття (Д-1 огляду O1) або перерахунок документа з ціллю (AN-13 D4):
    /// нова задача на ту саму ціль злиттям, без витіснення, раз на серію
    /// (<see cref="JobDeferral.RequeuesOnExhaustion"/>, <see cref="JobDeferral.RequeuePayload"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ Поки ця задача <c>Running</c>, нова стоїть <c>Queued</c> позаду (claim не бере ціль
    /// з <c>Running</c>) або зливається в ту, що вже чекає. Збій — у журнал: задача однаково
    /// закривається <c>Failed</c> з конвертом.
    /// </remarks>
    private async Task RequeueExhaustedAsync(ClaimedJob job)
    {
        if (!JobDeferral.RequeuesOnExhaustion(job.JobCode, job.TargetKey)
            || JobDeferral.RequeuePayload(job.PayloadJson) is not { } again)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var requeued = await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                .EnqueueAsync(
                    new JobEnqueueRequest(
                        job.JobCode, job.Lane, again, job.TargetKey, job.CreatedByUserId, job.CorrelationId,
                        job.DocumentId),
                    CancellationToken.None)
                .ConfigureAwait(false);
            LogDeferralRequeued(logger, job.Claim.JobId, requeued.JobId);
        }
#pragma warning disable CA1031 // Перепостановка — страховка; провал задачі записується нижче в будь-якому разі.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogDeferralRequeueFailed(logger, job.Claim.JobId, ex);
        }
    }

    /// <summary>Завершальна дія власника оренди у власному scope; <c>false</c> — оренду вже втрачено.</summary>
    /// <remarks>
    /// ⛔ L2-07: транзієнтний збій бази (дедлок, обрив) на фіксації результату — обмежений
    /// повтор у новому scope. Без нього рядок лишався Running, і через оренду переклейм
    /// виконував уже завершену задачу ще раз (імпорт Excel — з застарілими версіями рядків).
    /// Повтор дії, що насправді встигла закомітитись, безпечний: власник звіряє токен, і
    /// другий виклик отримує <c>false</c> («оренди вже немає»).
    /// </remarks>
    private async Task SettleAsync(string jobId, Func<IJobQueue, Task<bool>> action)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();

                if (!await action(scope.ServiceProvider.GetRequiredService<IJobQueue>()).ConfigureAwait(false))
                {
                    LogLeaseLost(logger, jobId);
                }

                return;
            }
            catch (Exception ex) when (retry < options.SettleRetries && IsTransientDatabaseFault(ex))
            {
                var delay = options.SettleRetryDelay(retry + 1);
                LogSettleRetrying(logger, jobId, retry + 1, delay, ex);
                await Task.Delay(delay, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// B80 N5: для задач, що щойно закінчились, — повернення роботи, яку покривала провалена/скасована «залежні з
    /// затвердженими» (<see cref="ApprovedDependentsFallback"/>; решту задач він відсіює сам).
    /// </summary>
    /// <remarks>⚠ Не кидає: задачу вже закрито, збій повернення — у журнал (сам <see cref="ApprovedDependentsFallback"/>).</remarks>
    private async Task ReturnCoveredAsync(IReadOnlyCollection<string> jobIds)
    {
        if (jobIds.Count == 0)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<ApprovedDependentsFallback>() is { } fallback)
            {
                await fallback.OnEndedAsync(jobIds, CancellationToken.None).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Повернення покритої роботи — страховка; задачу вже закрито, воркер живе.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogReturnCoveredFailed(logger, string.Join(", ", jobIds), ex);
        }
    }

    /// <summary>
    /// The job ends for good without its result (failed, cancelled, stopped at a limit; not when it waits for another attempt): what it had to
    /// work out is marked first. ⛔ Before its row is closed: a process that dies in between leaves a job that is taken over, not a job that is
    /// over and says nothing. If it is taken over and succeeds, the mark costs one recalculation of the month.
    /// </summary>
    private Task MarkLostFormulasAsync(ClaimedJob job)
        => FailedFormulaJobMarks.IsCandidate(job.JobCode)
            ? WithMarksAsync(job.Claim.JobId, marks => marks.OnNotDoneAsync(job.Claim.JobId, job.PayloadJson, CancellationToken.None))
            : Task.CompletedTask;

    /// <summary>The same for the jobs that the queue is about to close because their workers are gone.</summary>
    /// <returns>Jobs that have their marks.</returns>
    private async Task<IReadOnlyList<string>> MarkExpiringAsync()
    {
        IReadOnlyList<string> marked = [];
        await WithMarksAsync(
                "(expired)",
                async marks => marked = await marks.OnExpiringAsync(JobQueueLimits.MaxReclaims, CancellationToken.None).ConfigureAwait(false))
            .ConfigureAwait(false);
        return marked;
    }

    /// <summary>
    /// The jobs ended without their result: the months that read what they had to work out are marked (<see cref="FailedFormulaJobMarks"/>;
    /// it leaves out other jobs and those that go on).
    /// </summary>
    private Task MarkReadersAsync(IReadOnlyCollection<string> jobIds)
        => jobIds.Count == 0
            ? Task.CompletedTask
            : WithMarksAsync(string.Join(", ", jobIds), marks => marks.OnEndedAsync(jobIds, CancellationToken.None));

    private async Task WithMarksAsync(string jobs, Func<FailedFormulaJobMarks, Task> mark)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<FailedFormulaJobMarks>() is { } marks)
            {
                await mark(marks).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The jobs are over with or without the marks; the worker lives on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogMarkReadersFailed(logger, jobs, ex);
        }
    }

    /// <summary>Збій дороги до бази, а не вердикт: повтор має сенс.</summary>
    private static bool IsTransientDatabaseFault(Exception ex)
        => ex is System.Data.Common.DbException or TimeoutException
           && !JobFailureText.IsConstraintViolation(ex);

    /// <summary>Запис прогресу, чий збій не підміняє результат задачі (як у Quartz).</summary>
    private async Task WriteProgressAsync(string jobId, Func<IJobProgressStore, Task> write)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IJobProgressStore>() is { } store)
            {
                await write(store).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Прогрес — розповідь про задачу, а не сама задача.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogProgressWriteFailed(logger, jobId, ex);
        }
    }

    /// <summary>Що повідомило подовження оренди.</summary>
    private sealed class LeaseWatch
    {
        private volatile bool lost;
        private volatile bool cancelRequested;
        private volatile bool timedOut;
        private volatile bool abandoned;

        public bool Lost { get => lost; set => lost = value; }

        public bool CancelRequested { get => cancelRequested; set => cancelRequested = value; }

        /// <summary>Спрацювала межа <see cref="JobWorkerOptions.MaxDuration"/>.</summary>
        public bool TimedOut { get => timedOut; set => timedOut = value; }

        /// <summary>
        /// Задача не повернулась за <see cref="JobWorkerOptions.MaxDuration"/> +
        /// <see cref="JobWorkerOptions.HangGrace"/>: оренду кинуто (L2-03).
        /// </summary>
        public bool Abandoned { get => abandoned; set => abandoned = value; }
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "B85: задача {JobId} ({JobCode}, лейн {Lane}) — черга {QueueWaitMs} мс, claim {ClaimMs} мс, передача {DispatchMs} мс, підготовка {SetupMs} мс, тіло {BodyMs} мс, оренда+фіксація {SettleMs} мс, після фіксації {AfterSettleMs} мс, разом {TotalMs} мс.")]
    private static partial void LogJobPhases(
        ILogger logger, string jobId, string jobCode, string lane, long queueWaitMs, long claimMs, long dispatchMs,
        long setupMs, long bodyMs, long settleMs, long afterSettleMs, long totalMs);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Задача {JobId} ({JobCode}) не відреагувала на скасування за межею тривалості й пільгою; оренду кинуто, рядок переклеймить інший процес.")]
    private static partial void LogJobHung(ILogger logger, string jobId, string jobCode);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Задача {JobCode} ({JobId}) не резолвиться з DI; стан Failed.")]
    private static partial void LogJobResolveFailed(ILogger logger, string jobCode, string jobId, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Фіксація результату задачі {JobId} не вдалася (повтор {Retry} через {Delay}).")]
    private static partial void LogSettleRetrying(ILogger logger, string jobId, int retry, TimeSpan delay, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Задача {JobId} ({TypeName}) перевищила найдовшу тривалість {Limit}; скасовано, стан Failed.")]
    private static partial void LogJobOvertime(ILogger logger, string jobId, string typeName, string limit);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Черга задач не захоплює задач (READ_COMMITTED_SNAPSHOT вимкнено?); наступна спроба за {Backoff}. Повідомлення не повторюватиметься до відновлення.")]
    private static partial void LogQueueUnusable(ILogger logger, TimeSpan backoff, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not claim a job from the queue; next attempt in {Backoff}.")]
    private static partial void LogClaimFailed(ILogger logger, TimeSpan backoff, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Maintenance window pause (year {Year} transfer, state valid until {ExpiresAtUtc:o}): the job queue issues nothing; jobs stay Queued without changing the attempt.")]
    private static partial void LogQueuePaused(ILogger logger, int year, DateTime expiresAtUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "Maintenance window pause lifted (lasted {Duration}): the queue issues jobs again; pause time does not count toward the deferral ceiling.")]
    private static partial void LogQueueResumed(ILogger logger, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Queue cleanup (expired leases) failed.")]
    private static partial void LogExpireFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not close rows of the previous process of this machine and role.")]
    private static partial void LogPreviousInstanceFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {TypeName} ({JobId}) is not registered.")]
    private static partial void LogUnknownJob(ILogger logger, string typeName, string jobId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId} ({TypeName}) finished with an error.")]
    private static partial void LogJobFailed(ILogger logger, string jobId, string typeName, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} ({TypeName}) failed; returned to the queue with a delay.")]
    private static partial void LogJobRetrying(ILogger logger, string jobId, string typeName, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({TypeName}): step up to period {Period} done and committed; next step is queued in {Delay} (PSS-04).")]
    private static partial void LogJobContinued(ILogger logger, string jobId, string typeName, int period, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({TypeName}) deferred by {Delay}: resource busy; the attempt is not counted.")]
    private static partial void LogJobDeferred(ILogger logger, string jobId, string typeName, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId} ({TypeName}) was deferred for {Waited} waiting for resource {Resource}; deferral ceiling exhausted, state Failed.")]
    private static partial void LogDeferralExhausted(ILogger logger, string jobId, string typeName, string resource, string waited);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cells of job {JobId}, which exhausted the deferral ceiling, were re-enqueued as job {RequeuedJobId}.")]
    private static partial void LogDeferralRequeued(ILogger logger, string jobId, string requeuedJobId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not re-enqueue cells of job {JobId}, which exhausted the deferral ceiling.")]
    private static partial void LogDeferralRequeueFailed(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "PERF-06: step of period {Period} of job {JobId} failed; the rest of its work was handed to job {FollowUpJobId}.")]
    private static partial void LogFollowUpQueued(ILogger logger, string jobId, int period, string followUpJobId);

    [LoggerMessage(Level = LogLevel.Error, Message = "PERF-06: could not enqueue the rest of the work of failed job {JobId}.")]
    private static partial void LogFollowUpFailed(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lease of job {JobId} lost: another worker is running it; the result of this run was not written.")]
    private static partial void LogLeaseLost(ILogger logger, string jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} was asked to cancel; stopping it here.")]
    private static partial void LogCancelRequested(ILogger logger, string jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not extend the lease of job {JobId}; next attempt after the interval.")]
    private static partial void LogRenewFailed(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not write progress of job {JobId}; this does not affect the job result.")]
    private static partial void LogProgressWriteFailed(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Queue worker failure on job {JobId}.")]
    private static partial void LogWorkerFault(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Post-commit work of job {JobId} failed; the job is committed as is.")]
    private static partial void LogAfterSettleFailed(ILogger logger, string jobId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "B80 N5: не вдалося повернути роботу, покриту задачами «залежні з затвердженими» {JobIds}.")]
    private static partial void LogReturnCoveredFailed(ILogger logger, string jobIds, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The months that read what the jobs {JobIds} had to work out could not be marked as out of date.")]
    private static partial void LogMarkReadersFailed(ILogger logger, string jobIds, Exception exception);
}

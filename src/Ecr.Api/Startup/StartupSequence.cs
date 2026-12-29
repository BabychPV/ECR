using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Startup;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;

namespace Ecr.Api.Startup;

/// <summary>
/// Послідовність старту застосунку (B01 §6.3).
/// </summary>
/// <remarks>
/// ⚠ Файла немає ні в дереві `05-skeleton.md` §1, ні в `05h`, але
/// <c>Program.cs</c> викликає <c>app.RunEcrStartupSequenceAsync()</c> —
/// без нього не збирається `Ecr.Api` (Q-015).
///
/// <b>Порядок кроків значущий</b> і не є стилем: прогрів кешу до валідації
/// метаданих закешує невалідні метадані, а seed до міграцій впаде на
/// відсутніх таблицях.
/// </remarks>
public static partial class StartupSequence
{
    /// <summary>Скільки разів чекати на базу, перш ніж здатися.</summary>
    private const int DatabaseRetries = 10;

    /// <summary>Пауза між спробами.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// <c>true</c>: the process brings the data up to date (seed and the repairs beside it) and ends with code 0. It takes no background job and
    /// queues none, so nothing of its work is left behind as a failed job; the next ordinary start does all of that. Set by
    /// <c>setup-dev-db.ps1 -Upgrade</c>; default <c>false</c>.
    /// </summary>
    public const string SeedOnlyKey = "Startup:SeedOnly";

    /// <summary>Whether this start is for the seed only (<see cref="SeedOnlyKey"/>).</summary>
    /// <param name="configuration">The configuration of the host.</param>
    /// <returns><c>true</c> - the host must not run.</returns>
    public static bool IsSeedOnly(IConfiguration configuration)
        => bool.TryParse(configuration[SeedOnlyKey], out var value) && value; // an empty value is «not set», not a crash

    /// <summary>Виконує кроки старту в порядку, заданому B01 §6.3.</summary>
    public static async Task RunEcrStartupSequenceAsync(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Ecr.Startup");

        // AN-156: тривалість кожного кроку — у журнал (Information), щоб холодний старт міряли за логом.
        var lap = Stopwatch.StartNew();
        DateTime processStart;
        using (var self = Process.GetCurrentProcess())
        {
            processStart = self.StartTime;
        }

        LogProcessAge(logger, "процес до початку послідовності", processStart);
        _ = app.Lifetime.ApplicationStarted.Register(() =>
            LogProcessAge(logger, "застосунок слухає (від початку процесу)", processStart));

        // ⚠ ПЕРШИМ ділом — журнал Quartz на фабрику ЦЬОГО хоста. Quartz
        // тримає постачальника журналу в статичному полі, і без цього рядка
        // другий хост у тому самому процесі (а саме так працює
        // WebApplicationFactory) звертався б до вже закритої фабрики й падав
        // ще до першого запиту.
        Infrastructure.Jobs.QuartzLogging.UseHost(loggerFactory);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();

        // 1) Дочекатися БД. Стартувати без неї не можна: застосунок без бази
        //    не «частково працює», він не працює зовсім, і краще, щоб це було
        //    видно як невдалий старт, а не як 500 на кожен запит.
        await WaitForDatabaseAsync(db, logger).ConfigureAwait(false);
        Lap(logger, lap, "1 очікування БД");

        // 2) Можливості СУБД. Читаються один раз: редакція між запитами не
        //    змінюється, а кожна перевірка коштує запиту. ⚠ ДО перевірки схеми:
        //    валідатор вирішує про редакцію саме за цими даними, і з
        //    непрочитаною пробою він бачив би нулі й пропускав будь-який сервер.
        var capabilities = scope.ServiceProvider.GetRequiredService<ISqlCapabilities>();
        await ProbeCapabilitiesAsync(app, db, capabilities, logger).ConfigureAwait(false);
        Lap(logger, lap, "2 можливості СУБД");

        // 3) Сумісність середовища (ФВ-7.9) — ЄДИНЕ джерело цих перевірок,
        //    `SchemaValidator`. Зупиняє старт (`ECR-SYS-5031`): редакція/версія,
        //    незастосовані міграції в Validate, база новіша за збірку, файлові
        //    групи, функції й схеми партиціонування. Без зупинки: RCSI —
        //    Critical у журналі (і Unhealthy на /health/ready, D-102);
        //    зіставлення, запас партицій — попередження. У проді застосунок DDL-прав не має
        //    (D-66), тому Validate — це саме перевірка, а не тихе «домігруємо».
        var mode = app.Configuration["Schema:StartupMode"] ?? "Validate";
        var validator = new SchemaValidator(
            db, capabilities, scope.ServiceProvider.GetRequiredService<Domain.Abstractions.IClock>());
        await validator.ValidateAsync(mode, CancellationToken.None).ConfigureAwait(false);

        foreach (var finding in validator.Critical)
        {
            LogSchemaCritical(logger, finding);
        }

        foreach (var warning in validator.Warnings)
        {
            LogSchemaWarning(logger, warning);
        }

        LogSchemaValid(logger);
        Lap(logger, lap, "3 валідація схеми");

        // 4) Ідемпотентний seed. Без нього немає ні мов, ні прав, ні одиниць —
        //    застосунок формально піднімається і не робить нічого.
        //    ⚠ B166: `IStartupSeedRunner` реєструє лише хост тестів (довший таймаут + повтор); у продукті його немає.
        var seedOverride = scope.ServiceProvider.GetService<IStartupSeedRunner>();
        if (seedOverride is null)
        {
            await new SeedRunner(db, logger).RunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await seedOverride.RunAsync(db, logger, CancellationToken.None).ConfigureAwait(false);
        }

        LogSeedDone(logger);
        Lap(logger, lap, "4 seed");

        // 4c) Похідні аргументи методологій (2026-11-02): старі, введені руками `ArgumentsCsv` → маркери `?` у
        //     виразах + похідний список. Ідемпотентно, лише версії старого формату; звіт — у журнал. ⚠ Відмова —
        //     попередження, а не зупинка: рантайм читає маркери зі списку, і старий список рахує так само.
        try
        {
            await new MethodologyArgumentsBackfill(db, logger).RunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (System.Data.Common.DbException ex)
        {
            LogArgumentsBackfillFailed(logger, ex.Message);
        }
        catch (Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException ex)
        {
            LogArgumentsBackfillFailed(logger, ex.Message);
        }

        Lap(logger, lap, "4c аргументи методологій");

        // 4d) ✎ D-568: поля власної таблиці, які читають скрипти, опубліковані до D-568 (calc.MethodologyReadField).
        //     Ідемпотентно, лише версії без запису. ⚠ Відмова — попередження: версію без запису прохід читача вважає
        //     читачем усього (зайвий перерахунок, не пропущений). ✎ Огляд b9, п. 2: дозапис сам не кидає (будь-який збій —
        //     у журнал) і при збої знімає додані рядки з відстеження спільного контексту старту — наступні кроки їх не повторять.
        await new MethodologyReadFieldsBackfill(db, logger).RunAsync(CancellationToken.None).ConfigureAwait(false);

        Lap(logger, lap, "4d поля читання скриптів");

        // 4d') ✎ integ-ms-script-rules: правила рядків, виведені з умов `where` версій-скриптів, опублікованих до виведення
        //      (підказки, код правила проблеми, застосовність обов'язкових входів). Ідемпотентно — лише версії без жодного
        //      правила; сам не кидає (збій версії — у журнал): версія без правил лишається на попередженнях, як і досі.
        await scope.ServiceProvider.GetRequiredService<Ecr.Application.Calculations.Scripting.ScriptDerivedRulesBackfill>()
            .RunAsync(CancellationToken.None).ConfigureAwait(false);

        Lap(logger, lap, "4d' виведені правила скриптів");

        // 4e) ✎ fx-calc-subject-recalc-triggers (AC-1): ребра cfg.RegistryUse версій-скриптів, опублікованих поза обробником
        //     публікації (провізія). Ідемпотентно — лише версії без жодного ребра; сам не кидає (збій — у журнал).
        await new MethodologyRegistryUseBackfill(db, logger).RunAsync(CancellationToken.None).ConfigureAwait(false);

        // 4f) ✎ no-hardcode PR3: таблиця / довідник R у ребрах DOCVALUE (cfg.FormulaDependency) — формулам, записаним до PR3, і
        //     опублікованим версіям методологій. Ідемпотентно (лише неописані ребра / версії без ребер); сам не кидає.
        await new SourceReadEdgesBackfill(db, logger).RunAsync(CancellationToken.None).ConfigureAwait(false);

        Lap(logger, lap, "4e ребра довідників скриптів");

        // 4g) Manual marks over formulas go to the month their value is kept in (year layout). Before the jobs of this process
        //     start: a job of that month would not see the mark; a worker does the same before its jobs (`WorkerProgram`).
        //     One command when there is nothing to move. A failure does not stop the start: the log and the health page say it.
        app.Services.GetRequiredService<OverrideMarkRepairStatus>().Set(
            await new OverrideMarkOwnerRepair(db, logger).TryMoveAsync(CancellationToken.None).ConfigureAwait(false));

        // 4b) ✎ P-4b P3: вʼюхи rpt.v_* — тепер ПІСЛЯ кроку 5 (покинуті задачі), див. нижче.

        // 4a) Bootstrap-адміністратор. ⛔ Крок був ОГОЛОШЕНИЙ (обробник є,
        //     зареєстрований, покритий тестами) і НЕ ВИКЛИКАВСЯ (`A7-10`):
        //     у щойно розгорнутій системі не було жодного користувача, і
        //     увійти не міг ніхто. Ані збірка, ані 597 тестів цього не
        //     бачили — обробник перевірявся напряму, а старт його не звав.
        //
        //     ⚠ Йде ПІСЛЯ seed: роль `Administrator` створює саме seed, і
        //     без неї видати її нікому.
        // ⚠ Директива №13 (Q-215): одноразовий файл — ПЕРШЕ джерело; змінна
        // оточення ECR_Bootstrap__Password лишається запасним шляхом для
        // dev/CI. Файл читається й видаляється тут-таки, ДО виклику
        // HandleAsync — не після, щоб виняток усередині HandleAsync не
        // лишив пароль непрочищеним.
        var secretFile = BootstrapSecretFile.ReadAndDelete(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

        if (secretFile.RejectedOwner is not null)
        {
            LogBootstrapSecretRejected(logger, secretFile.RejectedOwner);
        }

        if (secretFile.DeleteError is not null)
        {
            LogBootstrapSecretNotDeleted(logger, secretFile.DeleteError);
        }

        var bootstrap = scope.ServiceProvider
            .GetRequiredService<Application.Security.EnsureBootstrapAdminHandler>();

        await bootstrap
            .HandleAsync(secretFile.Password ?? app.Configuration["Bootstrap:Password"], CancellationToken.None)
            .ConfigureAwait(false);

        // ⚠ Попередження ВИДИМІ. «Увійти буде нікому» — це стан, про який
        // адміністратор має дізнатися зі старту, а не зі скарги користувача.
        foreach (var warning in bootstrap.Warnings)
        {
            LogBootstrapWarning(logger, warning);
        }

        LogBootstrapOutcome(logger, bootstrap.LastOutcome);
        Lap(logger, lap, "4a bootstrap-адмін");

        // 4d) ✎ AIR-ON-AIR: the AIR permit type's sources tables and the Area registry — idempotent, after the bootstrap admin
        //     (a fresh database gets a publisher here), never stops the start.
        await AirTypeStartupStep.RunAsync(app.Services, logger, CancellationToken.None).ConfigureAwait(false);
        Lap(logger, lap, "4d AIR");

        // 4e) ✎ D-575 / P-1123-18: застаріле в не відкритих місяцях (помилки формул, результати методологій) — одразу на
        //     старті, а не до години пізніше; ніколи не зупиняє старт.
        await AwaitingOpenStartupStep.RunAsync(app.Services, logger, CancellationToken.None).ConfigureAwait(false);
        Lap(logger, lap, "4e D-575");

        // ⛔ From here on the steps are about background jobs and about serving requests. A seed-only process is stopped right after the seed: a job
        // it had taken stayed behind as «Failed» after every update.
        if (IsSeedOnly(app.Configuration))
        {
            LogSeedOnlyDone(logger);
            return;
        }

        // 5) ПОКИНУТІ фонові задачі. ⛔ Задача, яку виконував процес, що
        //     впав, лишається `Running`/`Queued` у базі НАЗАВЖДИ — процеса,
        //     який мав позначити її `Failed`, уже немає. Без цього кроку така
        //     задача показує оператору «виконується» місяцями, і ЗБІГ УВАГИ
        //     (директива №09 §6.5, `S-25`) — без сліду про причину.
        //
        // ⛔ Крок валить ЛИШЕ покинуті задачі — ті, чиє биття серця застигло
        //     довше за `IJobProgressStore.StaleAfter`. Раніше предиката не
        //     було зовсім, і цей самий рядок на старті інстанса B позначав
        //     `Failed` перерахунки й імпорти, які в цю мить виконував інстанс
        //     A. Інстанс у розгортанні не один (ціль — 100 одночасних
        //     користувачів), тож це був не крайній випадок, а щоденний
        //     наслідок будь-якого розгортання.
        //
        // ⚠ U4/U11: той самий прохід, що й періодичне прибирання
        //     (`RecurringScheduleService.SweepOnceAsync`), — разом із журналами
        //     прогонів збору й обслуговування, які раніше не прибирав ніхто.
        //     Рядки ПОПЕРЕДНЬОГО процесу цієї ж машини закриваються НЕЗАЛЕЖНО від
        //     свіжості биття — за `itg.JobProgress.InstanceId`; рядки інших машин
        //     — як і раніше, лише за віком биття.
        var progress = scope.ServiceProvider.GetService<IJobProgressStore>();
        if (progress is not null)
        {
            var clock = scope.ServiceProvider.GetRequiredService<Domain.Abstractions.IClock>();
            var swept = await new Infrastructure.Jobs.AbandonedWorkSweeper(
                    db, progress, lost: scope.ServiceProvider.GetService<Infrastructure.Jobs.LostRecalculations>())
                .SweepAsync(
                    Ecr.Application.Errors.StoredMessage.Encode("jobs.applicationRestarted"),
                    clock.UtcNow,
                    purge: false,
                    CancellationToken.None,
                    (Infrastructure.Persistence.JobProgressStore.CurrentHostName,
                     Infrastructure.Persistence.JobProgressStore.CurrentRole,
                     Infrastructure.Persistence.JobProgressStore.CurrentInstanceId))
                .ConfigureAwait(false);

            if (swept.Any)
            {
                LogStaleJobsFailed(logger, swept.Jobs, swept.CollectionRuns, swept.MaintenanceRuns);
            }
        }

        Lap(logger, lap, "5 покинуті задачі");

        // 5a) ✎ D-582: відкладені постановки Quartz (автоперерахунок після правки, ланки джерел), які процес, що зник, не встиг
        //     запустити, — знову в чергу. ⚠ ПІСЛЯ кроку 5: прибирання закриває рядки-дзеркала попереднього процесу, і саме за
        //     ними видно, що постановка осиротіла, а не належить живому сусідові. Збій не зупиняє старт.
        if (scope.ServiceProvider.GetService<Infrastructure.Jobs.QuartzDelayedJobStore>() is { } delayedStore
            && scope.ServiceProvider.GetService<IBackgroundJobScheduler>() is { } delayedScheduler)
        {
            try
            {
                var recovered = await Infrastructure.Jobs.QuartzDelayedJobRecovery.RecoverAsync(
                        delayedStore,
                        delayedScheduler,
                        scope.ServiceProvider.GetRequiredService<Domain.Abstractions.IClock>(),
                        logger,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (recovered > 0)
                {
                    LogDelayedRecovered(logger, recovered);
                }
            }
            catch (SqlException ex)
            {
                LogDelayedRecoveryFailed(logger, ex.Message);
            }

            Lap(logger, lap, "5a відкладені постановки");
        }

        // 4b) Вʼюхи сирих даних rpt.v_* для SSRS (ФВ-10.2, ФВ-10.4) по
        //     кожній таблиці опублікованих версій шаблонів. ⚠ ПІСЛЯ seed і на
        //     кожному старті: так вʼюхи отримують і версії, опубліковані до
        //     появи генератора, і база після оновлення. Процедура ідемпотентна —
        //     незмінні вʼюхи не чіпає. ⚠ Відмова — попередження, а не зупинка
        //     старту: вʼюхи потрібні SSRS, а не застосунку.
        // ✎ P-4b P3 (F13 на великому бекапі: тут синхронна генерація по всіх впала на стелі 300 с, а картка `reportviews`
        //     лишалась Degraded назавжди): старт лише СТАВИТЬ фонову задачу «усі шаблони, лише змінене» (ціль
        //     ReportViewsTarget.All, стеля команди 1800 с) і йде далі. AN-155d (лише якщо входи змінилися) — у задачі.
        //     ⚠ ПІСЛЯ кроку 5: щойно поставлена задача не потрапляє в прохід покинутих задач.
        try
        {
            var scheduler = scope.ServiceProvider.GetService<IBackgroundJobScheduler>();
            var queued = await Infrastructure.Jobs.ReportViewsJob.QueueAllOnStartupAsync(
                    scheduler,
                    scope.ServiceProvider.GetRequiredService<IReportViewGenerator>(),
                    scope.ServiceProvider.GetService<IReportViewStatus>(),
                    logger,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (!queued && scheduler is not null)
            {
                LogReportViewsFailed(logger, "background regeneration was not queued (see the reportviews health card)");
            }
        }
        catch (SqlException ex)
        {
            LogReportViewsFailed(logger, ex.Message);
        }
        catch (Infrastructure.Jobs.JobDeferredException ex)
        {
            // ✎ PSS-10 (рев'ю L6): синхронний шлях без планувальника — генератор відступив перед читачами вʼюх (50424) і
            // просить повтору; задачі, що повторила б, тут немає. Не зупиняє старт: збій уже на картці `reportviews`.
            LogReportViewsFailed(logger, ex.Message);
        }

        // 5c) fx-registry-use-complete: which registries the versions published before this rule read. Too long for the start (42 s for 210
        //     versions): one job, only while something is left. After step 5, so that the new job isn't taken for an abandoned one.
        await RegistryUseCompletionBackfill.QueueAtStartAsync(app.Services, logger, CancellationToken.None).ConfigureAwait(false);

        // 5d) fx-month-rows-two-numbers: the months of the rows of year tables, once after the update. Here and not in a job: before the first
        //     request, so that no one saves by the old layout; the worker does the same before its jobs. At most 20 seconds, once a build.
        await RowMonthFill.RunAtStartAsync(app.Services, logger, CancellationToken.None).ConfigureAwait(false);

        Lap(logger, lap, "4b вʼюхи rpt.v_* (постановка)");

        // ⚠ Запас партицій окремим кроком тут більше не рахується: його
        //    попередження дає `SchemaValidator` на кроці 3 (одне джерело).

        // 6) Прогрів кешу метаданих — ПІСЛЯ валідації схеми і seed. Прогрітий
        //    до перевірки кеш закешував би структуру, якої ніхто не перевіряв.
        //    Помилка прогріву старт не валить: це оптимізація, і застосунок,
        //    що не піднявся через непрогрітий кеш, гірший за повільний
        //    перший запит.
        var warmed = await scope.ServiceProvider
            .GetRequiredService<MetadataWarmup>()
            .WarmupAsync(CancellationToken.None)
            .ConfigureAwait(false);

        LogWarmupDone(logger, warmed);
        Lap(logger, lap, "6 прогрів кешу метаданих");

        // 6a) Прогрів метаданих моделі MVC (record-тіла запитів) ДО першого запиту: інакше два одночасні перші
        //     запити до дії після рестарту можуть зламати її до наступного рестарту (гонитва
        //     ModelMetadata.GetHashCode у ASP.NET Core; деталі — MvcModelMetadataWarmup). Помилка — попередження.
        var mvc = MvcModelMetadataWarmup.Warm(app.Services, logger);
        LogMvcWarmupDone(logger, mvc.Actions, mvc.Nodes, mvc.Records, mvc.Failures);
        Lap(logger, lap, "6a прогрів метаданих MVC");
        LogProcessAge(logger, "послідовність завершено (від початку процесу)", processStart);

        // 7) Постійні розклади ставить окремий hosted service після того, як
        //    застосунок піднявся: планувальник Quartz стає придатним лише
        //    після ApplicationStarted (RecurringScheduleService).
    }

    // AN-156: тривалість кроку з початку попереднього, потім секундомір з нуля.
    private static void Lap(ILogger logger, Stopwatch lap, string step)
    {
        LogStepTiming(logger, step, lap.ElapsedMilliseconds);
        lap.Restart();
    }

    // AN-156: вік процесу в мс (через TimeProvider: прямий годинник заборонено сторожем ForbiddenApiTests).
    private static void LogProcessAge(ILogger logger, string step, DateTime processStart)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var ageMs = (long)(TimeProvider.System.GetLocalNow() - new DateTimeOffset(processStart)).TotalMilliseconds;
            LogStepTiming(logger, step, ageMs);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup: seed only (Startup:SeedOnly) - done, no background jobs; the process ends.")]
    private static partial void LogSeedOnlyDone(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: delayed enqueues lost by a restart, re-enqueued: {Count}.")]
    private static partial void LogDelayedRecovered(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup: delayed enqueues not recovered ({Error}); retry on the next startup.")]
    private static partial void LogDelayedRecoveryFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: step '{Step}' - {Ms} ms.")]
    private static partial void LogStepTiming(ILogger logger, string step, long ms);

    /// <summary>Waits until the database can be opened, <see cref="DatabaseRetries"/> times at most; then the error goes on and the start fails.</summary>
    /// <param name="db">Context.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="pause">How to wait between two attempts; <c>null</c> - by the clock.</param>
    public static async Task WaitForDatabaseAsync(EcrDbContext db, ILogger logger, Func<TimeSpan, Task>? pause = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await db.Database.OpenConnectionAsync().ConfigureAwait(false);
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
                LogDatabaseReady(logger, attempt);
                return;
            }
            catch (Exception ex) when (attempt < DatabaseRetries && (ex as SqlException ?? ex.InnerException) is SqlException) // EF wraps what it repeats
            {
                LogDatabaseWaiting(logger, attempt, DatabaseRetries);
                await (pause ?? Task.Delay)(RetryDelay).ConfigureAwait(false);
            }
        }
    }

    private static async Task ProbeCapabilitiesAsync(
        WebApplication app, EcrDbContext db, ISqlCapabilities capabilities, ILogger logger)
    {
        // ⚠ Проба — лише для справжнього SqlCapabilitiesProbe. Підмінені в
        // тестах можливості вже «знають» відповідь, і питати сервер нема чого.
        if (capabilities is not SqlCapabilitiesProbe probe)
        {
            return;
        }

        var connectionString = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The context has no connection string.");

        // ⛔ Q-223: раніше тут БУВ хардкод `SqlEditionMode.Auto` — ключ
        // `Database:EditionMode` існував у appsettings.json (з іншим
        // значенням у Development!) і НІКОЛИ не читався. Developer/
        // Evaluation повідомляють EngineEdition = 3 й зовні невідрізнювані
        // від Enterprise (`SqlCapabilitiesProbe`), тож у проді режим
        // мусить бути заданий явно, а не вгаданий автовизначенням.
        var configuredMode = Enum.TryParse<Domain.Enums.SqlEditionMode>(
            app.Configuration["Database:EditionMode"], ignoreCase: true, out var parsed)
            ? parsed
            : Domain.Enums.SqlEditionMode.Auto;

        await probe.ProbeAsync(connectionString, configuredMode, CancellationToken.None)
            .ConfigureAwait(false);

        LogSqlMode(logger, probe.EditionName, probe.EffectiveMode, probe.IsReadCommittedSnapshotOn);

        foreach (var limitation in probe.Limitations())
        {
            LogLimitation(logger, limitation);
        }
    }

    // ⚠ Логування через згенеровані делегати, а не через LogInformation(...):
    // на старті це не про швидкість, а про правило (CA1848), яке в проєкті
    // діє як помилка збірки. Заодно шаблони повідомлень стають типізованими
    // і не розповзаються по коду в різних формулюваннях.

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: database available (attempt {Attempt}).")]
    private static partial void LogDatabaseReady(ILogger logger, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup: database unavailable, attempt {Attempt} of {Total}.")]
    private static partial void LogDatabaseWaiting(ILogger logger, int attempt, int total);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: schema matches the model.")]
    private static partial void LogSchemaValid(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Startup (critical): {Finding}")]
    private static partial void LogSchemaCritical(ILogger logger, string finding);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup (warning): {Warning}")]
    private static partial void LogSchemaWarning(ILogger logger, string warning);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: seed executed.")]
    private static partial void LogSeedDone(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Startup: derived methodology arguments not aligned: {Error}. Old ArgumentsCsv lists are used as before; "
            + "the step is repeated on the next startup.")]
    private static partial void LogArgumentsBackfillFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Startup: rpt.v_* views not generated: {Error}. SSRS does not see new template versions "
            + "until the DBA runs EXEC rpt.usp_GenerateTemplateViews.")]
    private static partial void LogReportViewsFailed(ILogger logger, string error);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Старт: застарілих задач позначено Failed — {Count}; прогонів збору закрито — {CollectionRuns}; "
            + "прогонів обслуговування закрито — {MaintenanceRuns}.")]
    private static partial void LogStaleJobsFailed(ILogger logger, int count, int collectionRuns, int maintenanceRuns);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup: {Warning}")]
    private static partial void LogBootstrapWarning(ILogger logger, string warning);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: bootstrap administrator - {Outcome}.")]
    private static partial void LogBootstrapOutcome(
        ILogger logger, Application.Security.BootstrapAdmin.Outcome outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: template versions warmed: {Count}.")]
    private static partial void LogWarmupDone(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Startup: MVC metadata warmed - actions {Actions}, nodes {Nodes}, record types {Records}, failures {Failures}.")]
    private static partial void LogMvcWarmupDone(ILogger logger, int actions, int nodes, int records, int failures);

    [LoggerMessage(Level = LogLevel.Information, Message = "Startup: SQL {Edition}, mode {Mode}, RCSI {Rcsi}.")]
    private static partial void LogSqlMode(
        ILogger logger, string edition, Domain.Enums.SqlEditionMode mode, bool rcsi);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mode limitation: {Limitation}")]
    private static partial void LogLimitation(ILogger logger, string limitation);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Startup: could not delete the one-time bootstrap password file: {Error}. " +
                   "The password in it is already used - remove the file manually.")]
    private static partial void LogBootstrapSecretNotDeleted(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "Startup: bootstrap password file rejected - owner is {Owner}, not Administrators/SYSTEM (L10-02). " +
                   "The password from it was NOT used, the file was deleted. Someone other than an administrator wrote to the ECR/config folder under %ProgramData% - check the folder permissions.")]
    private static partial void LogBootstrapSecretRejected(ILogger logger, string owner);
}

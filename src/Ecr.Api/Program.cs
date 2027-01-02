using Ecr.Api.Auth;
using Ecr.Api.Errors;
using Ecr.Api.Middleware;
using Ecr.Api.Observability;
using Ecr.Api.Options;
using Ecr.Api.Security;
using Ecr.Api.Startup;
using Ecr.Application;
using Ecr.Infrastructure;
using Ecr.Calculations;
using Ecr.Adapters.Excel;
using Ecr.Adapters.PiAf;
using Ecr.Adapters.Sql;
using Ecr.Api.Health;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Net.Http.Headers;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// ⚠ Без цього виклику процес не відповідає на старт/стоп SCM правильно і
// службу, зареєстровану інсталятором (docs/build/10-installer.md), не
// вдасться підняти. Поза Windows-службою — інертний no-op (перевірено,
// впливу на dev/тести/Linux CI немає): WindowsServiceHelpers.IsWindowsService()
// вмикає цю поведінку лише тоді, коли процес і справді піднятий SCM.
builder.Host.UseWindowsService();

// Startup:SeedOnly ends the process after the seed: under the service manager that is a service that cannot stay up, with no reason shown.
if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()
    && StartupSequence.IsSeedOnly(builder.Configuration))
{
    throw new InvalidOperationException(
        $"{StartupSequence.SeedOnlyKey} is set, but this process is a Windows service. The key is for tools\\setup-dev-db.ps1 -Upgrade only: remove it (environment ECR_Startup__SeedOnly or the configuration file).");
}

// ⛔ U15 (R-03): журнал подій — під джерелом, яке реєструє MSI (`ECR`), а не під
// ім'ям застосунку. Пояснення — в `EventLogSource`.
builder.Services.AddEcrEventLogSource();

// Персистентна конфігурація майданчика (НЕсекретні значення — Q-213):
// інсталятор кладе сюди копію appsettings.Production.json і більше НЕ
// перезаписує при оновленнях (NeverOverwrite, docs/build/10-installer.md,
// Folders.wxs: ConfigFolder) — на відміну від однойменного файлу поруч з
// Ecr.Api.exe, який кожне оновлення MSI перезаписує заповнювачем. Без
// цього рядка ця копія існувала на диску, але жодного налаштування з неї
// застосунок ніколи не читав — знайдено реальним прогоном на
// LenovoNakuLaptop. Логіка — в ProgramDataConfiguration (Ecr.Api.Startup),
// не тут: інакше не піддавалась би прямій перевірці без підняття хоста.
builder.Configuration.AddProgramDataConfig(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

// Конфігурація: змінні оточення з префіксом ECR_ перекривають файли
// (тому й секрети — лише сюди, ніколи в жоден із файлів вище, D-11).
builder.Configuration.AddEnvironmentVariables(prefix: "ECR_");

// ⛔ D14-08/R-01: сертифікат HTTPS за відбитком (Transport:Https:CertificateThumbprint,
// пише deploy-ecr.ps1 -HttpsThumbprint). ПІСЛЯ змінних оточення — ключ приходить
// звідти. Відбиток заданий, а сертифікат непридатний — відмова старту тут.
builder.Services.AddSingleton(builder.ConfigureEcrHttps());

// PM-PASS-A-P3 п.6: `Server: Kestrel` розкриває стек - вимкнено. HSTS і Secure-cookie не чіпаються: HSTS - лише на
// HTTPS-запиті (`SecurityHeadersMiddleware`), cookie `Secure` за `Auth:RequireHttps = true` (типово; `false` - лише стенд).
builder.WebHost.ConfigureKestrel(kestrel => kestrel.AddServerHeader = false);

// Файловий журнал (`D14-09`): під Windows-службою консолі немає, і без файлу
// стек винятку з CorrelationId не зберігався ніде. Консоль і EventLog лишаються
// типовими постачальниками хоста — файл додається поруч, не замість.
builder.Logging.AddEcrFileLog();

builder.Services.AddEcrInfrastructure(builder.Configuration);
builder.Services.AddEcrCalculations(builder.Configuration.GetSection(CalculationLimits.SectionName).Get<CalculationLimits>());
builder.Services.AddExcelAdapters();
// D-462: шматки збору, видалення зниклих у PI точок і тайм-аут команди ODBC — з конфігурації (діапазони
// перевіряє EcrConfigurationValidation на старті).
builder.Services.AddPiAfAdapters(
    Ecr.Adapters.PiAf.CollectionRunnerOptions.From(
        builder.Configuration[Ecr.Adapters.PiAf.CollectionRunnerOptions.ChunkDaysKey],
        builder.Configuration[Ecr.Adapters.PiAf.CollectionRunnerOptions.DeleteMissingPointsKey],
        builder.Configuration[Ecr.Adapters.PiAf.CollectionRunnerOptions.DeleteMissingOnSecondaryKey]),
    new Ecr.Adapters.PiAf.PiSqlClientOptions(
        builder.Configuration.GetValue<int?>(Ecr.Adapters.PiAf.PiSqlClientOptions.CommandTimeoutSecondsKey),
        builder.Configuration.GetValue<int?>(Ecr.Adapters.PiAf.PiSqlClientOptions.EventQueryTimeoutSecondsKey),
        // ✎ pi-sql-local-time: шкала часу драйвера; недійсне значення зупиняє старт раніше (EcrConfigurationValidation).
        Enum.TryParse<Ecr.Adapters.PiAf.PiSqlClientTimestampZone>(
            builder.Configuration[Ecr.Adapters.PiAf.PiSqlClientOptions.TimestampZoneKey], ignoreCase: true, out var piSqlZone)
            ? piSqlZone
            : Ecr.Adapters.PiAf.PiSqlClientTimestampZone.Utc)
    {
        // SRC-1: білий список драйвера/DSN ODBC — той самий розбір, що й при збереженні джерела (EndpointNetwork).
        AllowedDrivers = Ecr.Infrastructure.Integration.EndpointNetwork.List(
            builder.Configuration, Ecr.Application.Integration.DataSourceEndpointPolicy.PiSqlClientAllowedDriversKey),
        AllowedDsns = Ecr.Infrastructure.Integration.EndpointNetwork.List(
            builder.Configuration, Ecr.Application.Integration.DataSourceEndpointPolicy.PiSqlClientAllowedDsnsKey),
    });
// ✎ integ-pi-sync-chunked: синк потоку читає джерело помісячно — тайм-аут місяця і пауза між місяцями.
builder.Services.AddSingleton(Ecr.Application.Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncOptions.From(
    builder.Configuration.GetValue<int?>(Ecr.Application.Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncOptions.ChunkTimeoutSecondsKey),
    builder.Configuration.GetValue<int?>(Ecr.Application.Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncOptions.ChunkPauseMillisecondsKey),
    builder.Configuration.GetValue<int?>(Ecr.Application.Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncOptions.TimeoutCooldownSecondsKey),
    builder.Configuration.GetValue<int?>(Ecr.Application.Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncOptions.ReadBudgetMinutesKey))
    .WithProbe(builder.Configuration.GetValue<int?>(Ecr.Application.Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncOptions.ProbeFullRefreshHoursKey)));
// ⚠ Окремим викликом, а не всередині AddPiAfAdapters: SQL-джерело (FLERT,
// ФВ-11.8) — не PI, і зібрати їх в одну реєстрацію означало б повторити в
// композиції рівно ту помилку, через яку не-PI джерело так довго не мало
// чим оголоситися.
builder.Services.AddSqlAdapters();
// ✎ integ-rds-max-columns: межа колонок звітного набору з ReportDatasets:MaxColumns (діапазон — EcrConfigurationValidation).
builder.Services.AddSingleton(Ecr.Application.ReportDatasets.ReportDatasetLimits.From(
    builder.Configuration[Ecr.Application.ReportDatasets.ReportDatasetLimits.MaxColumnsKey]));
builder.Services.AddEcrApplication();
// ✎ P-1124-1 → 17.12 (integ-ms-formulas-api-retire): формульний авторинг (нові формульні версії, клон, публікація,
// правило рядків формульної чернетки) виведено безумовно — ключа, що повертав би його, немає.
builder.Services.AddSingleton(Ecr.Application.Calculations.FormulaEngineAuthoring.Off);

builder.Services.AddEcrAuthentication(builder.Configuration);
builder.Services.AddHttpContextAccessor();
// ⚠ Конкретний CurrentUser реєструється ОКРЕМО, і той самий екземпляр
// віддається за інтерфейсом. Контролери, яким архітектурне правило
// дозволяє брати CurrentUser напряму (CellsController,
// TemplateVersionsController), без цієї реєстрації просто не
// створювалися б — і 500 отримували б усі їхні ендпоінти.
builder.Services.AddScoped<CurrentUser>();
// ⛔ F-01: за інтерфейсом — обгортка, що у фоновій задачі віддає її АВТОРА
// (`JobActorScope`, встановлює задача), а в запиті — користувача cookie. Без
// неї запис комірок із задачі бачив анонімного користувача (HTTP-запиту
// немає) і великий імпорт не проходив ніколи. Спільне з Ecr.Worker (I1).
builder.Services.AddEcrJobActor<CurrentUser>();
// BE-08: кореляція запиту доїжджає до itg.JobProgress через планувальник.
builder.Services.AddSingleton<Ecr.Application.Ports.ICorrelationIdAccessor,
    Ecr.Api.Middleware.HttpCorrelationIdAccessor>();
// ⚠ Метрики бюджету — фільтром, а не викликом у кожній дії: метрика, яку
// треба не забути дописати, рано чи пізно не дописується. До цього
// `EcrMetrics` існував і не викликався жодного разу (аудит Етапу 5).
builder.Services.AddSingleton<Ecr.Api.Observability.EcrMetrics>();
builder.Services.AddEcrTelemetry(builder.Configuration);
// ⚠ ConsistencyCheckJob живе в Ecr.Infrastructure, яка Ecr.Api не бачить:
// адаптер закриває EcrMetrics портом IConsistencyMetrics, щоб задача могла
// викликати метрику, не порушуючи напрямок залежностей (директива №11, T10
// #41 — RecordConsistencyIssues існував і не мав жодного викликача).
builder.Services.AddSingleton<Ecr.Application.Ports.IConsistencyMetrics,
    Ecr.Api.Observability.ConsistencyMetricsAdapter>();
// ⚠ Те саме для затримки старту задач (ФВ-12.2): міст живе в
// Ecr.Infrastructure, метрика — тут. Без цього рядка ecr.job.start_latency
// не мала б жодного викликача, а `tz/08` §8.3 обіцяв би вимірювання, якого
// немає, — рівно та вада, яку 2026-09-18 знайшли в звільненнях від трасування.
builder.Services.AddSingleton<Ecr.Application.Ports.IJobStartMetrics,
    Ecr.Api.Observability.JobStartMetricsAdapter>();
builder.Services.AddScoped<Ecr.Api.Observability.BudgetMetricsFilter>();
// Б1 (P1-1): маркер «перенос версії в процесі» — один фільтр на всі читання/записи документа й проєкту.
builder.Services.AddSingleton<Ecr.Api.Startup.MigratingProjects>();
builder.Services.AddSingleton<Ecr.Api.Startup.MigrationMarkerFilter>();
builder.Services.AddHostedService<Ecr.Api.Startup.MigratingProjectsRefresher>();
builder.Services
    .AddControllers(options =>
    {
        options.Filters.Add<Ecr.Api.Observability.BudgetMetricsFilter>();
        options.Filters.AddService<Ecr.Api.Startup.MigrationMarkerFilter>();
        // ✎ debt-1109 x3: 415 MVC (немає тіла / чужий Content-Type) — кодована відмова, а не голий ProblemDetails.
        options.Filters.Add(new Ecr.Api.Errors.UnsupportedMediaTypeRefusalFilter());
    })
    // ⚠ Перелік конвертерів — в `EcrJsonSerialization`, а не тут: ті самі
    // правила потрібні двом незалежним наборам опцій (нижче), і копія в
    // кожному розійшлася б непомітно.
    .AddJsonOptions(options => Ecr.Api.Startup.EcrJsonSerialization.Configure(options.JsonSerializerOptions));

// ⛔ B-15 (UX-аудит, четвертий раунд): БЕЗ цього виклику невалідний JSON-body
// чи тип, що не зв'язується (наприклад, рядок у полі int), відповідає
// `[ApiController]` САМ, ДО того, як запит дійде до дії контролера — типовим
// `ValidationProblemDetails`, у якому немає ні `errorCode`, ні `messageKey`.
// Клієнт (`problemOf`, `src/Ecr.Web/src/api/client.ts`) розрізняє відмови
// лише за `errorCode`; без нього ця відмова виглядає як `ControllerErrorContractTests`
// уже ловить для контролерів — «HTTP 400» і нічого більше, хоча причина тут
// на клієнта, а не на сервер.
//
// ⚠ Кидок, а не власноруч зібраний `IActionResult`: `InvalidModelStateResponseFactory`
// викликається зсередини конвеєра дій MVC, тобто ВСЕРЕДИНІ `next(context)`
// `ExceptionHandlingMiddleware` — виняток доїжджає до НЬОГО так само, як і з
// будь-якого обробника, і дістає ту саму локалізацію (`Title` з каталогу,
// `Detail` за `messageKey`), а не окрему копію того самого коду.
//
// ⚠ Код — наявний `ECR-REQ-0422` («параметр самого запиту не проходить
// перевірку», §7), не новий: причина та сама, що й для розміру сторінки чи
// вікна аудиту — сам запит, а не дані, які він мав повернути.
builder.Services.Configure<Microsoft.AspNetCore.Mvc.ApiBehaviorOptions>(options =>
    options.InvalidModelStateResponseFactory = _ =>
        throw new Ecr.Application.Errors.BusinessRuleException(
            Ecr.Domain.Errors.ErrorCodes.RequestInvalid,
            "Запит не відповідає очікуваній формі: перевірте типи полів і синтаксис JSON.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.malformedRequest" }));

// ⚠ Ті самі налаштування — і для генератора OpenAPI. Він читає JSON-опції
// мінімальних API (`Microsoft.AspNetCore.Http.Json`), а не MVC: без цього
// рядка сервер віддавав би імена, а схема описувала б числа — і згенерований
// клієнт розходився б із дійсністю в протилежний бік.
builder.Services.ConfigureHttpJsonOptions(
    options => Ecr.Api.Startup.EcrJsonSerialization.Configure(options.SerializerOptions));
// ⚠ Постійні розклади ставить hosted service, а не крок старту: планувальник
// Quartz стає придатним лише після ApplicationStarted. Без цієї реєстрації
// вночі мовчазно не відбувалася б жодна перевірка.
builder.Services.AddHostedService<Ecr.Api.Startup.RecurringScheduleService>();

// ✎ recalc-window (план «вікно проєкту» §6 п. 7): активація проєкту ставить його нічний тригер перерахунку одразу.
builder.Services.AddScoped<Ecr.Application.Ports.INightlyRecalculationRegistrar, Ecr.Api.Startup.NightlyRecalculationRegistrar>();
// Фоновий прогрів знімка /health/facts після старту (не блокує; Health:WarmupOnStart=false вимикає).
builder.Services.AddHostedService<Ecr.Api.Startup.HealthFactsWarmupService>();
builder.Services.AddHostedService<Ecr.Api.Startup.SharedNumberSettingsService>();
// AN-190: фоновий прогрів шляху першої правки (метадані версій відкритих періодів, граф формул, перший прогін Quartz);
// Startup:WarmEditPath=false вимикає. Quartz гріється лише тоді, коли разові задачі йдуть у нього (режим черги Quartz).
// AN-194: тут же — перше читання зрізу й перший PATCH (EF-запити «порожняками», JIT обробників); Startup:WarmFirstEdit=false вимикає.
// ✎ AC-9: і перше відкриття документа (проблеми й стан розрахунку); Startup:WarmDocumentOpen=false вимикає.
Ecr.Infrastructure.Jobs.EditPathWarmupService.Register(
    builder.Services, builder.Configuration,
    warmQuartz: Ecr.Infrastructure.Jobs.DbBackgroundJobScheduler.ReadModeForRegistration(builder.Configuration)
                == Ecr.Infrastructure.Jobs.JobQueueMode.Quartz,
    servesEdits: true);
// D-430 (LP-45): прогрів і фоновий рефреш карти застарілості гарячих періодів; Documents:StaleMapWarm:Enabled=false вимикає.
// ✎ perf-doc93: запити користувачів, що виконуються, — прогрів після старту поступається їм (UserRequestActivity).
builder.Services.AddSingleton<Ecr.Infrastructure.Jobs.UserRequestActivity>();
builder.Services.AddScoped<Ecr.Infrastructure.Persistence.StaleMapWarmer>();
builder.Services.AddHostedService<Ecr.Api.Startup.StaleMapWarmService>();
// doc-server-paging (PR 1): page size of a document table (Documents:Paging).
builder.Services.Configure<Ecr.Api.Options.DocumentPagingOptions>(
    builder.Configuration.GetSection(Ecr.Api.Options.DocumentPagingOptions.Section));
// ⛔ U8: стандартні 30 с зупинки хоста обривали перерахунок, імпорт чи збір
// посеред роботи. Тепер задачі отримують скасування на зупинці
// (`RecurringScheduleService.StopAsync`, до Quartz), а хост чекає, поки вони запишуть `Cancelled`
// і Quartz (`WaitForJobsToComplete`) їх відпустить. 120 с — судження: з
// запасом на пакет, що добігає до межі скасування.
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(
        builder.Configuration.GetValue("Jobs:ShutdownTimeoutSeconds", defaultValue: 120)));
// ⚠ Трансформер словників обов'язковий: без нього `RowDto.cells` описано як
// об'єкт без дозволених властивостей, і згенерований клієнт не може покласти
// в комірку жодного значення (див. DictionarySchemaTransformer).
builder.Services.AddOpenApi(options =>
{
    options.AddSchemaTransformer<Ecr.Api.Startup.DictionarySchemaTransformer>();
    options.AddSchemaTransformer<Ecr.Api.Startup.NumericSchemaTransformer>();
    options.AddSchemaTransformer<Ecr.Api.Startup.SecretStringSchemaTransformer>();

    // ⛔ `/health/*` — middleware, а не контролер: генератор його не бачить,
    // і саме тому клієнт описував відповідь руками — звідси `A7-04`/`A7-36`.
    options.AddDocumentTransformer<Ecr.Api.Startup.HealthDocumentTransformer>();
});

// ⚠ Теги розділяють перевірки за призначенням: /health/live не має права
// торкатися БД — його опитує оркестратор, і повільна база не привід
// перезапускати процес, який працює.
/*
 * Стиснення відповідей (`RD-01`, `DIRECTIVE-14-ARCH.md` §3.4).
 *
 * ⛔ Його не було взагалі: `AddResponseCompression` у `src` — нуль збігів. Зріз
 * 500×60 — це 0.8–3 МБ JSON, і він їхав мережею як є; SPA-бандл теж.
 *
 * ⚠ `EnableForHttps = true` — свідоме рішення, а не недогляд. Стиснення поверх
 * TLS відкриває BREACH лише тоді, коли тіло відповіді містить СЕКРЕТ і
 * водночас відбитий у ньому вміст запиту. Тут ні того, ні того: токена
 * підробки запиту в тілі немає (cookie `HttpOnly` + `SameSite=Strict`), а
 * відповіді — дані документів того, кому вони й так належать за грантом.
 * Тому вимикати стиснення на HTTPS означало б платити мегабайтами за загрозу,
 * якої в цій моделі немає.
 *
 * ⚠ Brotli на `Fastest`: на рівні за замовчуванням (`Optimal`) процесор
 * коштує більше, ніж економія на мережі всередині майданчика.
 */
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});

builder.Services.Configure<BrotliCompressionProviderOptions>(
    options => options.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(
    options => options.Level = System.IO.Compression.CompressionLevel.Fastest);

// ⚠ Обмеження частоти на анонімні дорогі шляхи (`S-10`). Пакета не додано
// навмисно: `Microsoft.AspNetCore.RateLimiting` — частина спільного фреймворку,
// тобто нової залежності (і нового ліцензійного рядка) тут немає. Правило й
// пояснення — в `Security/LoginRateLimiting.cs`, а не тут: межа, розмазана між
// композицією і конвеєром, розходиться першою ж правкою.
builder.Services.AddEcrRateLimiting(builder.Configuration);
builder.Services.AddEcrScriptAuthoringLimits(); // PSS-21: межі прогонів і перевірок скрипта (Security/ScriptAuthoringRateLimitPolicy.cs)

// PSS-24: успішні входи, невдалі спроби й блокування — у незмінний `aud.SecurityEvent`; ім'я без облікового запису
// маскується (ключований хеш, ключ — під Data Protection). Раніше ці рядки лежали в `AddEcrRateLimiting` (лан L9 уникав
// спільних гарячих файлів), тепер — тут, у композиції.
builder.Services.AddSingleton<ILoginNameMasker, DataProtectedLoginNameMasker>();
builder.Services.AddSingleton<Ecr.Application.Ports.ILoginAuditJournal, LoginAuditJournal>();

// PSS-24: прибирання оперативного `sec.LoginAttempt` за налаштовуваним строком (400 днів за замовчуванням).
builder.Services.AddHostedService<Ecr.Infrastructure.Security.LoginAttemptRetentionService>();

// ФВ-5.24: відмови в доступі (403) → aud.SecurityEvent. Синглтон: обмежувач флуду
// тримає стан між запитами. Запис — в окремому scope, поза транзакцією запиту.
builder.Services.AddSingleton<Ecr.Api.Security.IAccessDenialAuditor, Ecr.Api.Security.AccessDenialAuditor>();

builder.Services.AddScoped<Ecr.Api.Health.IRecalculationWorkerProbe, Ecr.Api.Health.RecalculationWorkerProbe>();
// F-4: база часових поясів ОС — лише попередження (Degraded), старт не блокується.
builder.Services.AddSingleton<Ecr.Api.Health.ITimeZoneOffsetProvider, Ecr.Api.Health.SystemTimeZoneOffsetProvider>();
builder.Services.AddSingleton<Ecr.Api.Health.HealthResultCache>();
builder.Services.AddSingleton<Ecr.Api.Health.ReportDatasetsUnknownSince>();
builder.Services.AddSingleton<Ecr.Api.Startup.AirTypeStartupStatus>();
builder.Services.AddSingleton<Ecr.Api.Startup.LeftBehindJobsStatus>();
builder.Services.AddSingleton<Ecr.Api.Startup.ReadersAddedStatus>();
builder.Services.AddSingleton<Ecr.Api.Startup.ReadersCompletionStatus>();
builder.Services.AddHealthChecks()
    .AddCheck<Ecr.Api.Health.DatabaseHealthCheck>("db", tags: ["db", "ready"])
    .AddCheck<Ecr.Api.Health.JobsHealthCheck>("jobs", tags: ["ready"])
    .AddCheck<Ecr.Api.Health.SourcesHealthCheck>("sources", tags: ["ready"])
    .AddCheck<Ecr.Api.Health.RecalculationWorkerHealthCheck>("worker", tags: ["ready"])
    // Вʼюхи rpt.v_* для SSRS: збій генерації (>250 колонок, зіткнення імен) — жовтий, публікацію не відкочує.
    .AddCheck<Ecr.Api.Health.ReportViewsHealthCheck>("reportviews", tags: ["ready"])
    .AddCheck<Ecr.Api.Health.ManualMarksHealthCheck>("manualmarks", tags: ["ready"])
    // The air permit types the start could not deploy: repeated by the sweep, yellow meanwhile.
    .AddCheck<Ecr.Api.Health.AirTypesHealthCheck>("airtypes", tags: ["ready"])
    .AddCheck<Ecr.Api.Health.ApprovedContentHealthCheck>("approvedcontent", tags: ["ready"])
    .AddCheck<Ecr.Api.Health.RegistryUsesHealthCheck>("registryuses", tags: ["ready"])
    // Вʼюхи звітних наборів rpt.ds_*: опублікована редакція без своєї вʼюхи — жовтий (звіт читає попередню або нічого).
    .AddCheck<Ecr.Api.Health.ReportDatasetsHealthCheck>("reportdatasets", tags: ["ready"])
    .AddCheck<Ecr.Api.Health.TimeZoneDatabaseHealthCheck>("tzdata", tags: ["ready"])
    // Нічне прибирання прогонів (D-560), що зупинилось на журналі чи з іншої причини, — жовтим (fx-purge-logfull-degraded).
    .AddCheck<Ecr.Api.Health.CalcPurgeHealthCheck>("calcpurge", tags: ["ready"])
    .AddCheck<Ecr.Api.Health.SnapshotPurgeHealthCheck>("snapshotpurge", tags: ["ready"])
    // The consistency check starts by itself only at night; overdue (the service is down every night) - yellow.
    .AddCheck<Ecr.Api.Health.ConsistencyCheckHealthCheck>("consistency", tags: ["ready"])
    // Стирання з кошика джерел зупинене блоком (напівстерте теж) — жовтим (fx-source-delete-followups AC-1).
    .AddCheck<Ecr.Api.Health.SourceTrashHealthCheck>("sourcetrash", tags: ["ready"])
    // integ-recalc-self-heal: recalculations stored with their change that cannot be queued.
    .AddCheck<Ecr.Api.Health.RecalcOutboxHealthCheck>("recalcoutbox", tags: ["ready"])
    // D14-08: Production по HTTP без Secure-cookie і строк сертифіката HTTPS — жовтим, не 503.
    .AddCheck<Ecr.Api.Health.TransportHealthCheck>("transport", tags: ["ready"]);

var app = builder.Build();

// U1-08: невдале перечитування файлу конфігурації майданчика (ProgramData, ECR, config, appsettings.Production.json) лягає в журнал.
ProgramDataConfiguration.AttachReloadLogger(
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Ecr.Configuration"));

// ⚠ ДО послідовності старту: якщо в теку журналу не вдається писати, про це
// треба сказати раніше, ніж старт упаде з іншої причини й пояснення не лишиться.
app.ReportFileLog();

// ⛔ U19: недійсне значення конфігурації валить старт з ім'ям ключа — ДО бази,
// а не тихо падає на дефолт. ⚠ Після `Build()`, а не на `builder.Configuration`:
// лише тут видно всі джерела (зокрема ті, що додає хост тестів), і вже є логер,
// тобто причина лягає в журнал подій і файл, а не лише у виняток процесу.
app.ValidateEcrConfiguration();

// F-4: попередження про застарілу базу часових поясів (лише лог, ніколи не кидає).
app.ReportTimeZoneDatabase();

// D14-08: транспорт у журнал старту — HTTP без Secure-cookie у Production і строк сертифіката.
app.ReportTransport();

// ⚠ ПОСЛІДОВНІСТЬ СТАРТУ (B01 §6.3) — порядок значущий:
// 1) retry-очікування БД  2) звірка міграцій  3) Validate/Migrate
// 4) ідемпотентний seed   5) валідація метаданих
// 6) прогрів кешу         7) перевірка запасу партицій
await app.RunEcrStartupSequenceAsync();

// The hosted services (job queues, schedules) start in app.Run(): a process for the seed only ends before it.
if (StartupSequence.IsSeedOnly(app.Configuration))
{
    await app.DisposeAsync();
    return;
}

/*
 * ⛔ `ExceptionHandlingMiddleware` — НАЙЗОВНІШНІЙ (`S-23`). Доти зовні стояв
 * `CorrelationIdMiddleware`, тобто виняток, кинутий у ньому самому, не мав кому
 * перетворитися на `problem+json`: він виходив у хост, і клієнт отримував
 * обірване з'єднання або голий 500 без коду, без `correlationId` і без тіла —
 * рівно в тому випадку, коли пояснити причину найважче.
 *
 * ⚠ Обмін місцями нічого не забирає у кореляції: `ExceptionHandlingMiddleware`
 * читає ідентифікатор з `HttpContext.Items`, який `CorrelationIdMiddleware`
 * заповнює ПЕРШИМ рядком свого `InvokeAsync` — тобто до будь-якого можливого
 * кидка нижче по конвеєру.
 */
app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseMiddleware<CorrelationIdMiddleware>();

// ⚠ Заголовки безпеки (`S-22`) — ВСЕРЕДИНІ обробника помилок, і це не суперечить
// «заголовки в кожній відповіді»: middleware ставить їх через `OnStarting`, який
// виконується після `Response.Clear()` обробника помилок. Пояснення — у файлі.
app.UseMiddleware<SecurityHeadersMiddleware>();

// ⚠ Перенаправлення HTTP → HTTPS — лише коли задано Transport:Https:Port
// (deploy-ecr.ps1 -HttpRedirectPort): без другого http-порту перенаправляти нікого.
app.UseEcrHttpsRedirection();

// ⚠ ПЕРЕД `UseStaticFiles`: інакше бандл і зріз їхали б нестисненими (`RD-01`).
app.UseResponseCompression();

/*
 * Заголовки кешу для SPA (`DAT-08`, серверна половина).
 *
 * ⛔ Їх не було, і це не питання швидкості, а **білого екрана**. Усі сторінки
 * клієнта — ліниві чанки з хешем у назві. Після оновлення MSI відкрита вкладка
 * просить чанк, якого на диску вже немає: `import()` відхиляється, і
 * застосунок зникає — невідрізнимо від дефекту продукту.
 *
 * Тому дві різні політики:
 *   `/assets/*` — ім'я містить хеш вмісту, отже файл незмінний назавжди;
 *   `index.html` (зокрема з фолбека нижче) — `no-store`, бо саме він знає,
 *   які хеші чинні СЬОГОДНІ. Закешований `index.html` і був би тією вкладкою,
 *   що вічно просить старий чанк.
 *   ⛔ AN-108 / S2-03: `no-store`, а не `no-cache` — сторінка з даними
 *   попереднього користувача не відновлюється з bfcache після виходу на
 *   спільному ПК (вимогу «не тримати старий index.html» `no-store` теж виконує).
 *
 * ⚠ Клієнтська половина (`vite:preloadError` → «встановлено нову версію») —
 * окремо, у `src/Ecr.Web`: сервер не може знати, що в чужій вкладці відкрито.
 */
var staticFileOptions = new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        var path = context.Context.Request.Path.Value ?? string.Empty;

        // ⚠ Заголовок пишеться рядком, а не через `CacheControlHeaderValue`:
        // директива `immutable` не має власної властивості в типізованому
        // заголовку, і через `Extensions` вона задається як пара «ім'я=значення»,
        // тобто не тим, чим є. Рядок тут — точніший, а не лінивіший.
        context.Context.Response.Headers[HeaderNames.CacheControl] =
            path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase)
                ? "public, max-age=31536000, immutable"
                : "no-store";
    },
};

// ⚠ Веб-клієнт (src/Ecr.Web, збирається в wwwroot інсталятором —
// tools/build-msi.ps1) НЕ вимагає автентифікації сам по собі: сторінку
// логіну (index.html, JS/CSS) має бути можливо завантажити ДО логіну,
// інакше завантажити її неможливо взагалі. API нижче захищене окремо,
// незалежно від цього виклику. У dev/тестах wwwroot не існує — middleware
// просто нічого не знаходить, без винятку.
app.UseStaticFiles(staticFileOptions);

app.UseAuthentication();

// ✎ perf-doc93: лічильник запитів /api/ для прогріву після старту — він чекає, поки запити користувачів виконуються.
// ✎ AZ-6: рахуються лише АВТЕНТИФІКОВАНІ запити (тому — після UseAuthentication): анонімний потік на /api/ інакше тримав
// прогрів в очікуванні без жодного входу (кожен 401 — теж «запит користувача»).
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated != true
        || !context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
    {
        await next(context).ConfigureAwait(false);
        return;
    }

    var activity = context.RequestServices.GetRequiredService<Ecr.Infrastructure.Jobs.UserRequestActivity>();
    activity.Enter();
    try
    {
        await next(context).ConfigureAwait(false);
    }
    finally
    {
        activity.Exit();
    }
});

app.UseMiddleware<Ecr.Api.Security.CsrfOriginMiddleware>(); // L1-04: небезпечний запит з чужого сайту — 403, до будь-якого обробника
app.UseMiddleware<Ecr.Api.Security.SessionUserMiddleware>(); // AN-108 / S2-05: вкладка вважає себе іншим користувачем (X-Ecr-User) — 409
app.UseMiddleware<SecurityStampMiddleware>();   // після автентифікації, до авторизації
app.UseMiddleware<PasswordChangeMiddleware>();   // разовий пароль закриває все, крім його зміни
app.UseMiddleware<SimulationReadOnlyMiddleware>(); // симуляція «очима користувача» — лише читання (V-06)
app.UseMiddleware<AdminBypassReadMiddleware>();    // AC-45: читання обходів адміністратора не веде
app.UseAuthorization();

// ⚠ Обмежувач — ПІСЛЯ автентифікації й авторизації: межа пошуку (BE-19)
// ділиться за КОРИСТУВАЧЕМ, а до `UseAuthentication` його ще немає; анонімний
// запит до пошуку отримує 401 і межі не витрачає. Вхід (`S-10`) від цього не
// дорожчає: без cookie автентифікація — перевірки в пам'яті, PBKDF2 не почато.
app.UseRateLimiter();
app.UseMiddleware<SmtpTestQuotaMiddleware>(); // системна квота проб SMTP: лише прийняті політикою користувача
app.UseMiddleware<DocumentRecalculateQuotaMiddleware>(); // межа перерахунку документа: користувач+документ, відмови не списують

app.MapControllers();

// ⛔ Q-247: без цієї перевірки схема OpenAPI (усі маршрути, усі DTO —
// включно з полями на кшталт CreateUserRequest.InitialPassword) і
// Scalar-переглядач були доступні АНОНІМНО на будь-якому майданчику,
// не лише в розробці — розвідка поверхні атаки без жодного тертя. На
// відміну від /health/db (Q-221), живий перегляд схеми для вже
// автентифікованих людей у проді не має практичної цінності — тому тут
// не .RequireAuthorization(), а гейт середовища: той самий підхід, який
// типово має шаблон ASP.NET (Swagger/Scalar — інструмент розробника, не
// проду), і найпростіший спосіб узагалі прибрати цю поверхню там, де
// вона не потрібна.
if (app.Environment.IsDevelopment())
{
    // ⛔ PT2-2: без прогріву перший запит схеми валить процес на Windows (stack overflow). Пояснення — у файлі.
    if (OpenApiXmlCommentWarmup.Run(typeof(Program).Assembly) < 0)
    {
        app.Logger.LogOpenApiXmlCommentCacheMissing();
    }

    app.MapOpenApi();
    app.MapScalarApiReference();
}

// /health/live — лише «процес живий». Жодної перевірки: будь-яке звернення
// до БД тут перетворило б перезапуск процесу на наслідок проблем із базою.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),

    // PT2-4 (D-585): подробиці — після входу або з самого сервера; анонімові з мережі — назви й стани.
    ResponseWriter = HealthResponse.WriteReadyForCallerAsync,
});

// /health/db віддає ПОДРОБИЦІ: режим редакції, RCSI, файлові групи, запас
// партицій і перелік того, що в цьому режимі недоступне (АРХ-7 п. 5).
// ⛔ Q-221: на відміну від /health/live й /health/ready (моніторинг/SCM,
// анонімний доступ — навмисно), цей ендпоінт розкриває внутрішню будову
// бази будь-якому, хто дістанеться порту. Споживач — адмінська сторінка
// HealthPage.tsx: фронтенд ховає пункт меню від неавторизованих, але без
// .RequireAuthorization() тут це лише візуальна, не справжня межа.
app.MapHealthChecks("/health/db", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("db"),
    ResponseWriter = HealthResponse.WriteAsync,
}).RequireAuthorization();

// ⚠ Явний 404 для api/health/openapi/scalar ПЕРЕД загальним SPA-фолбеком
// — обов'язково, інакше помилковий запит на неіснуючий `/api/v1/typo`
// отримав би 200 з index.html замість чіткого 404 (контракт
// ECR-DOC-0404) — класична пастка спільного хостингу SPA+API. Це, а не
// один regex на catch-all: конструкція `{*path:nonfile:regex(...)}` на
// ПОРОЖНЬОМУ залишку шляху (сам корінь "/") ламала фолбек узагалі —
// перевірено реальним прогоном проти справжнього `dist` (Q-214). Ці
// маршрути — MapFallback, тому програють будь-якому реальному
// контролеру/health-check вище, і водночас точніші за загальний
// `{*path}` нижче, тож саме вони спрацьовують на цих префіксах.
app.MapFallback("/api/{**_}", () => Results.NotFound());
app.MapFallback("/health/{**_}", () => Results.NotFound());
app.MapFallback("/openapi/{**_}", () => Results.NotFound());
app.MapFallback("/scalar/{**_}", () => Results.NotFound());

// Усе інше (включно з коренем "/") — SPA-шелл; `:nonfile` — запит на
// реально відсутній статичний файл (наприклад, видалену картинку) так
// само лишається 404 від UseStaticFiles вище, а не підміняється
// сторінкою застосунку.
app.MapFallbackToFile("index.html", staticFileOptions)
   .WithMetadata(Ecr.Api.Middleware.SpaShell.Metadata); // A1-01/A1-09: оболонка — без воріт сесії, див. SpaShell

app.Run();

/// <summary>Точка входу; <c>public partial</c> — щоб тести могли підняти застосунок.</summary>
public partial class Program;

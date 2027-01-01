using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Ecr.Adapters.PiAf;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Notifications;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecr.Api.Tests;

/// <summary>
/// Піднімає застосунок на базі, яку вже підготувала <see cref="SqlServerFixture"/>.
/// </summary>
/// <remarks>
/// ⚠ Схема вже вибудувана фікстурою, тому режим старту — <c>Validate</c>:
/// застосунок має **перевірити** схему, а не домігрувати її. Саме так він
/// працює в проді (D-66), і саме це має перевірятися тестами.
///
/// ⚠ Файла немає в дереві `05-skeleton.md` §1 (`Q-053`): без нього жоден
/// тест `Ecr.Api.Tests` не може підняти застосунок із реальною базою.
/// </remarks>
/// <param name="sql">Фікстура бази.</param>
/// <param name="stampCacheSeconds">Кеш штампа сеансу, с (<c>Auth:StampCacheSeconds</c>).</param>
/// <param name="revisionWindow">
/// Вікно мемоїзації ревізії шаблону (<see cref="CacheLifetimes.Revision"/>);
/// <c>null</c> — продуктивне (5 с). Ручки в конфігурації в нього немає, тому
/// підміняється реєстрація <see cref="CacheLifetimes"/>.
/// </param>
/// <param name="editionMode">
/// X8-07: режим редакції (<c>Database:EditionMode</c>, наприклад <c>"Enterprise"</c>); <c>null</c> — як є:
/// <c>Standard</c> із <c>appsettings.Development.json</c>. Прод працює в <c>Enterprise</c> (D-101), де
/// <c>ArchiveBatchSize</c>, <c>SupportsOnlineIndexRebuild</c> і <c>SupportsResourceGovernor</c> інші; без цього
/// параметра жоден HTTP-тест цієї гілки не проходив.
/// </param>
public sealed class EcrApiFactory(
    SqlServerFixture sql, int stampCacheSeconds = 0, TimeSpan? revisionWindow = null, string? editionMode = null)
    : WebApplicationFactory<Program>
{
    /// <summary>Змінна оточення режиму редакції (<c>Database:EditionMode</c>) — той самий канал, що в проді.</summary>
    private const string EditionModeVariable = "ECR_Database__EditionMode";

    /// <summary>
    /// Помилки, які застосунок записав у лог під час прогону.
    /// </summary>
    /// <remarks>
    /// Без цього невдалий тест показує голий <c>500</c> і жодного натяку на
    /// причину: <c>ExceptionHandlingMiddleware</c> навмисно не віддає клієнту
    /// ні тексту винятку, ні стека (ФВ-6.11). Тесту ця інформація потрібна, і
    /// взяти її можна лише з логу сервера.
    /// </remarks>
    public ConcurrentQueue<string> ServerErrors { get; } = new();

    /// <summary>
    /// **Увесь** лог застосунку, а не лише помилки.
    /// </summary>
    /// <remarks>
    /// Потрібен рівно для одного класу перевірок: секрет не має з'явитися в
    /// журналі ЖОДНОГО рівня (ФВ-6.11). Перевіряти лише помилки означало б
    /// пропустити найімовірніше місце витоку — Information від конвеєра.
    /// </remarks>
    public ConcurrentQueue<string> ServerLog { get; } = new();

    /// <summary>Серверні помилки одним рядком — для повідомлення асерту.</summary>
    public string ErrorsText => ServerErrors.IsEmpty
        ? "(сервер не записав жодної помилки)"
        : string.Join("\n", ServerErrors);

    /// <summary>
    /// Адреси, на які застосунок спробував надіслати вебхук Teams.
    /// </summary>
    /// <remarks>
    /// ⛔ Транспорт вебхука підмінений на весь стенд, а не в окремому тесті.
    /// Відправник Teams (<c>BE-34</c>) бере адресу з секрету каналу, тож будь-який
    /// тест, який заведе канал із реальним секретом і торкнеться проби чи
    /// розсилки, пішов би в СПРАВЖНЮ мережу — повільно, ненадійно й назовні.
    /// Підміна тут робить це неможливим за побудовою, а не за домовленістю.
    /// </remarks>
    public ConcurrentQueue<Uri> WebhookCalls { get; } = new();

    /// <summary>
    /// Адреси, за якими застосунок читав каталог джерела PI Web API.
    /// </summary>
    /// <remarks>
    /// ⛔ Та сама причина, що й у вебхука, і той самий захід: перевірка
    /// з'єднання (<c>BE-21</c>) опитує джерело ТИМ САМИМ адаптером, яким потім
    /// збиратимуть, тобто ходить справжнім <c>HttpClient</c> за адресою з
    /// <c>ext.DataSource.Endpoint</c>. Будь-який тест, що заведе джерело й
    /// натисне «перевірити», без цієї підміни пішов би в СПРАВЖНЮ мережу — і
    /// чекав би три спроби по 30 с на адресу, якої не існує.
    /// </remarks>
    public ConcurrentQueue<Uri> SourceCalls { get; } = new();

    /// <summary>
    /// Ті самі спроби, що в <see cref="SourceCalls"/>, разом із заголовком
    /// <c>Authorization</c>, який на них поїхав (S3: куди йде секрет джерела).
    /// </summary>
    /// <remarks>
    /// ⚠ Хост <c>refused.test</c> відповідає відмовою з'єднання (з текстом
    /// <see cref="RefusedMarker"/> у винятку), <c>denied.test</c> — <c>401</c>:
    /// так тест бачить, що проба віддає категорію, а не текст винятку.
    /// </remarks>
    public ConcurrentQueue<(Uri Uri, string? Authorization)> SourceRequests { get; } = new();

    /// <summary>Текст винятку «відмова з'єднання» на хості <c>refused.test</c>.</summary>
    public const string RefusedMarker = "RAW-refused-10.0.0.7:443-banner";

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ⚠ Через ЗМІННІ ОТОЧЕННЯ, а не ConfigureAppConfiguration. Причина не
        // стильова: Program.cs додає AddEnvironmentVariables(prefix: "ECR_")
        // САМ, і це джерело іде після appsettings.json, де ключ
        // ConnectionStrings:Ecr присутній із порожнім значенням (Q-029).
        // In-memory джерело фікстури лягає РАНІШЕ і програє порожньому рядку,
        // а падає це аж у SqlConnection. Заразом так тест конфігурує застосунок
        // тим самим способом, що й прод (D-11).
        Environment.SetEnvironmentVariable("ECR_ConnectionStrings__Ecr", sql.ConnectionString);
        Environment.SetEnvironmentVariable("ECR_Schema__StartupMode", "Validate");
        Environment.SetEnvironmentVariable("ECR_Auth__RequireHttps", "false");

        // ⚠ Negotiate вимкнений: його обробник виконується на кожен запит і
        // вимагає IConnectionItemsFeature, якого TestServer не має — без цього
        // 500 отримує навіть /health/live (`Q-054`). Наслідок чесний і його
        // треба знати: доменний вхід ЦИМИ тестами не покривається.
        Environment.SetEnvironmentVariable("ECR_Auth__EnableNegotiate", "false");

        // ⚠ Кеш штампа типово вимкнений: інакше «негайно» в тесті означало б
        // «через п'ять секунд», і перевірка відкликання прав або спала б, або
        // стала б повільною і плавучою.
        //
        // ⛔ Але саме це вимкнення сховало `A7-21`: із живим кешем застосунок
        // виходив із сеансу, який щойно створив, бо в кеші лишався штамп до
        // зміни пароля. Фікстура вимикала механізм, який ламався, — тому
        // значення тепер задається, і принаймні один тест бере його увімкненим.
        Environment.SetEnvironmentVariable(
            "ECR_Auth__StampCacheSeconds",
            stampCacheSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // ⚠ X8-07: змінну чіпаємо ЛИШЕ коли режим задано явно — типова фабрика поводиться як раніше
        // (Standard із Development), а змінна не просочується в інші фабрики: Dispose її прибирає.
        if (editionMode is not null)
        {
            Environment.SetEnvironmentVariable(EditionModeVariable, editionMode);
        }

        builder.UseEnvironment("Development");
        builder.UseSetting("Health:WarmupOnStart", "false");

        // A job that does not end may hold one test for this long, not for the two minutes of the service.
        builder.UseSetting("Jobs:ShutdownTimeoutSeconds", ShutdownSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Documents:StaleMapWarm:Enabled", "false");
        builder.UseSetting(Ecr.Infrastructure.Jobs.EditPathWarmer.EnabledKey, "false");
        builder.UseSetting(Ecr.Infrastructure.Jobs.FirstEditWarmer.EnabledKey, "false");

        // ⛔ Наздоганяння нічних задач (`NightlyCatchUp`) — вимкнено: журнал обслуговування спільної бази колекції пишуть
        // інші тести старими годинниками, і кожен старт хоста ставив би справжні нічні задачі проти чужих даних — той
        // самий клас, що й cron-вето нижче (`RecurringTriggerVeto`).
        builder.UseSetting(Ecr.Api.Startup.NightlyCatchUp.EnabledKey, "false");

        // Per-host settings of one test (never process-wide environment: tests of the shard run in parallel).
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        // A computer with an installed ECR has a settings file of its own, which the program puts over everything given here: a test that
        // switched something off ran with it on.
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var installed = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            foreach (var source in configuration.Sources.OfType<JsonConfigurationSource>()
                         .Where(s => s.FileProvider is PhysicalFileProvider files && files.Root.StartsWith(installed, StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                configuration.Sources.Remove(source);
            }
        });
        builder.ConfigureLogging(logging =>
        {
            // ⛔ Типові постачальники прибираються ЦІЛКОМ, і головний тут —
            // `EventLog`. `WebApplication.CreateBuilder` додає його на Windows
            // мовчки, а він пише в журнал подій ОС і, на відміну від решти,
            // після закриття хосту КИДАЄ `ObjectDisposedException`
            // ('EventLogInternal').
            //
            // ⛔ Ціна цього була не косметичною. Quartz тримає постачальника
            // логів у СТАТИЧНОМУ полі процесу: його ставить перший піднятий
            // застосунок, а кожен тест піднімає свій. Коли фонова задача
            // падає (а вона падає — див. нижче), Quartz пише про це через
            // фабрику логів ПЕРШОГО застосунку, якого вже немає;
            // `Logger.Log` збирає виняток постачальника в
            // `AggregateException`, той виходить із `JobRunShell.Run`, а
            // `QuartzHostedService.StopAsync` віддає його з
            // `WebApplicationFactory.Dispose()`. Тест червонів на `Dispose`,
            // маючи всі перевірки зеленими, і робив це приблизно раз на п'ять
            // прогонів — тобто виглядав як «плаваючий» без жодної причини.
            //
            // ⚠ Сама задача падає з іншої причини, і вона теж процесна:
            // Quartz реєструє планувальник у статичному `SchedulerRepository`
            // за іменем, тож застосунок, піднятий другим, отримує планувальник
            // ПЕРШОГО. Задача виконується у вже звільненому контейнері й
            // помирає на `IMemoryCache`. Для проду це нічого не означає — там
            // один застосунок на процес, — але жоден тест, який ставить задачу
            // в чергу, без цього не буде стабільним.
            //
            // ⚠ Нічого не втрачається: увесь лог і так збирає
            // `CapturingLoggerProvider`, і саме з нього тести беруть причину
            // невдачі.
            logging.ClearProviders();
            logging.AddProvider(new CapturingLoggerProvider(ServerErrors, ServerLog));
        });

        builder.ConfigureTestServices(services =>
        {
            // ⚠ F-4: стенд «знає» перехід Казахстану на UTC+5, а не питає базу поясів
            // машини — інакше готовність (`tzdata`) жовтіла б на кожній машині зі
            // старою базою й валила б усі перевірки «зелений». Справжню базу цієї
            // машини перевіряє KazakhstanSiteZoneOffsetTests; поведінку картки на
            // застарілій базі — TimeZoneDatabase*Tests (там провайдер підміняється).
            services.AddSingleton<Ecr.Api.Health.ITimeZoneOffsetProvider>(
                Ecr.Api.Tests.Health.FixedTimeZoneOffsetProvider.Current);

            services
                .AddHttpClient(TeamsWebhookSender.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new OfflineWebhookHandler(WebhookCalls));

            // ⚠ Типізований клієнт реєструється під іменем свого типу, тож
            // повторний `AddHttpClient<T>` тут ДОНАЛАШТОВУЄ той самий клієнт, а
            // не заводить другий.
            services
                .AddHttpClient<PiWebApiDataSource>()
                .ConfigurePrimaryHttpMessageHandler(() => new OfflineSourceHandler(SourceCalls, SourceRequests));

            // ⚠ Джерело без секрету (або з секретом `Negotiate`) ходить ОКРЕМИМ
            // іменованим клієнтом Windows-автентифікації (PiWebApiAuthentication):
            // без цієї підміни стенд пішов би в справжню мережу.
            services
                .AddHttpClient(PiWebApiAuthentication.NegotiateClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new OfflineSourceHandler(SourceCalls, SourceRequests));

            if (CachesStay)
            {
                PinnedCaches.Keep(services);
            }

            // ⚠ Решта строків — з конфігурації, як у проді; підмінюється лише
            // вікно ревізії. Пізніша реєстрація виграє в `GetRequiredService`.
            if (revisionWindow is { } window)
            {
                services.AddSingleton(sp =>
                {
                    var configured = CacheLifetimes.FromConfiguration(sp.GetRequiredService<IConfiguration>());
                    return new CacheLifetimes(configured.Metadata, configured.AccessProfile, window);
                });
            }

            // ⛔ Розклади (cron) стоять, але не спрацьовують: хост, що прожив межу hh:05 чи 02:15,
            // інакше виконував справжній NotificationJob/PeriodStateJob/нічні перевірки проти спільної
            // бази колекції (23.10: зведення failures = 2, sent = 0 жовтило /health/ready). Разові
            // задачі й явний запуск (TriggerJob, постановка в чергу) виконуються — див. RecurringTriggerVeto
            // і RecurringTriggersInTestHostTests.
            RecurringTriggerVeto.Register(services);

            // ⛔ B166: seed на старті хоста — таймаут фікстури (300 с) і повтор на перехідних помилках; у продукті служби немає.
            // ✎ 2026-12-07: типово сід — раз на процес і базу (див. RetryingStartupSeed); SeedOnEveryStart — як у продукті.
            if (SeedOnEveryStart)
            {
                RetryingStartupSeed.RegisterEveryStart(services);
            }
            else
            {
                RetryingStartupSeed.Register(services);
            }

            // ⛔ B121: реєстр розкладок закріплюється ДО ExtraServices — тест може перекрити і його.
            if (LayoutRegistry is { } layouts)
            {
                services.AddSingleton(layouts);
            }

            ExtraServices?.Invoke(services);
        });
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && editionMode is not null)
        {
            Environment.SetEnvironmentVariable(EditionModeVariable, null);
        }

        base.Dispose(disposing);

        if (disposing)
        {
            foreach (var limiter in _limiters)
            {
                limiter.Dispose();
            }

            _limiters.Clear();
        }
    }

    /// <summary>How long a stopping host waits for its services, in seconds.</summary>
    private const int ShutdownSeconds = 30;

    /// <summary>How long a test waits for its host to stop: longer than the host waits for its services.</summary>
    private static readonly TimeSpan StopWithin = TimeSpan.FromSeconds(ShutdownSeconds + 15);

    /// <summary>The rate limiters of the hosts of this factory and of the factories derived from it (<see cref="PipelineTimers"/>).</summary>
    private readonly List<IDisposable> _limiters = [];

    /// <inheritdoc />
    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        _limiters.AddRange(PipelineTimers.LimitersOf(host.Services.GetRequiredService<IServer>()));
        return new HostStoppedByItsSignal(host, StopWithin);
    }

    /// <summary>
    /// Додаткові підміни сервісів для окремого тесту (виконуються ПІСЛЯ типових; пізніша реєстрація виграє).
    /// Напр. підставити <c>FakePermitGroupResolver</c> із <c>ThrowOnUse</c> - довести, що гарячий шлях Land
    /// резолвер груп не кличе.
    /// </summary>
    public Action<IServiceCollection>? ExtraServices { get; init; }

    /// <summary>
    /// <c>true</c> — сід виконується на КОЖЕН старт цього хоста, як у продукті; типово — раз на процес і базу
    /// (<see cref="RetryingStartupSeed"/>). Для тесту, що псує засіяні дані й перевіряє, що старт їх відновлює.
    /// </summary>
    public bool SeedOnEveryStart { get; init; }

    /// <summary>What this host keeps in memory for some time does not run out (<see cref="PinnedCaches.Keep"/>).</summary>
    public bool CachesStay { get; init; }

    /// <summary>Configuration values for this host only, applied after the defaults above.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Закріплений реєстр розкладок версій (D-474) замість того, що читає спільну базу колекції; <c>null</c> — справжній.
    /// </summary>
    /// <remarks>
    /// ⛔ B121: тести з точною кількістю звернень до БД ставлять <see cref="EmptyLayoutRegistry.Instance"/> — інакше
    /// річні версії, які лишили інші тести шарду, вмикають роутер місячних колонок і змінюють число від порядку тестів.
    /// </remarks>
    public Ecr.Application.Ports.ITemplateLayoutRegistry? LayoutRegistry { get; init; }

    /// <summary>Каталог джерела з однієї позиції; у мережу не ходить.</summary>
    /// <param name="calls">Куди записати адресу спроби.</param>
    /// <param name="requests">Куди записати адресу разом із заголовком автентифікації.</param>
    private sealed class OfflineSourceHandler(
        ConcurrentQueue<Uri> calls, ConcurrentQueue<(Uri Uri, string? Authorization)> requests) : HttpMessageHandler
    {
        /// <summary>Відповідь у формі PI Web API: <c>Items</c> з одним елементом.</summary>
        private const string Catalog =
            """{"Items":[{"Name":"Unit-01","Description":"Probe element","Path":"\\Srv\\Db\\Unit-01"}]}""";

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (request.RequestUri is { } uri)
            {
                calls.Enqueue(uri);
                requests.Enqueue((uri, request.Headers.Authorization?.ToString()));

                if (string.Equals(uri.Host, "refused.test", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpRequestException(
                        HttpRequestError.ConnectionError, RefusedMarker,
                        new System.Net.Sockets.SocketException(10061));
                }

                if (string.Equals(uri.Host, "denied.test", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Catalog, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>Транспорт вебхука, який нікуди не ходить і завжди приймає.</summary>
    /// <param name="calls">Куди записати адресу спроби.</param>
    private sealed class OfflineWebhookHandler(ConcurrentQueue<Uri> calls) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (request.RequestUri is { } uri)
            {
                calls.Enqueue(uri);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class CapturingLoggerProvider(
        ConcurrentQueue<string> errors, ConcurrentQueue<string> all) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, errors, all);

        public void Dispose() { }

        private sealed class CapturingLogger(
            string category, ConcurrentQueue<string> errors, ConcurrentQueue<string> all) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                ArgumentNullException.ThrowIfNull(formatter);

                var line = $"[{category}] {formatter(state, exception)}\n{exception}";
                all.Enqueue(line);

                if (logLevel >= LogLevel.Error)
                {
                    errors.Enqueue(line);
                }
            }
        }
    }
}

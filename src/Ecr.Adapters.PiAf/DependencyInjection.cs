using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Adapters.PiAf;

/// <summary>Реєстрація адаптерів PI AF.</summary>
public static class DependencyInjection
{
    /// <summary>Додає обидва транспорти читання.</summary>
    /// <remarks>
    /// ⚠ Обидва транспорти реєструються ЗАВЖДИ, а вибір між ними — це
    /// <c>ext.DataSource.Transport</c>, тобто налаштування, а не гілка коду
    /// (ФВ-11.2). Реєструвати «той, що потрібен», означало б, що зміна
    /// джерела в конфігурації потребує перезбирання.
    ///
    /// ⛔ <c>IExternalDataSink</c> не реєструється ніколи — його не існує
    /// (D-44): система читає із зовнішніх джерел і не пише в них.
    /// </remarks>
    /// <param name="services">Контейнер.</param>
    /// <param name="collection">Нарізка й видалення зниклих точок (D-462); <c>null</c> — типові значення продукту.</param>
    /// <param name="piSqlClient">Налаштування PI SQL Client (D-462); <c>null</c> — типові.</param>
    public static IServiceCollection AddPiAfAdapters(
        this IServiceCollection services,
        CollectionRunnerOptions? collection = null,
        PiSqlClientOptions? piSqlClient = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(piSqlClient ?? new PiSqlClientOptions(null));

        // HttpClient через фабрику: власноруч створений і збережений у полі
        // клієнт тримає з'єднання після зміни DNS, і збір починає ходити на
        // адресу, якої вже немає.
        //
        // ⚠ Таймаут — 30 с, а не типові 100 с (Q-250). GetAsync повторює
        // відповідь 5xx/таймаут до трьох разів із паузами 2 с і 4 с
        // (PiWebApiDataSource.MaxAttempts/RetryDelay): при дефолтних 100 с
        // одна лише «напівживу» відповідь джерела (TCP приймає, тіла не
        // віддає) розтягувала одну спробу збору до ~306 с (3×100 с + 2 с +
        // 4 с), тримаючи воркер Quartz (пул за замовчуванням ~10) увесь цей
        // час — а `CollectionRunner.RunAsync` іде по інтервалах і атрибутах
        // ПОСЛІДОВНО, тож повільне джерело множило цю затримку на кожен
        // крок наздоганяння. Немає задокументованого SLA відповіді PI Web
        // API в цьому репозиторії — 30 с узято як практичний поріг «досить
        // повільно, щоб не чекати», не з довідника постачальника.
        services.AddHttpClient<PiWebApiDataSource>()
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(
                () => PiWebApiAuthentication.CreatePrimaryHandler(PiWebApiAuthMode.Bearer));

        // Режим Negotiate (секрет `Negotiate` або відсутній, D-34) — окремий
        // клієнт: облікові дані процесу — властивість ОБРОБНИКА, а не запиту,
        // тож заголовкові режими й Windows-автентифікація не можуть ділити
        // один пул з'єднань. Таймаут той самий, що вище (Q-250).
        services.AddHttpClient(PiWebApiAuthentication.NegotiateClientName)
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(
                () => PiWebApiAuthentication.CreatePrimaryHandler(PiWebApiAuthMode.Negotiate));

        // ⛔ Через ТИПІЗОВАНИЙ клієнт, а не `AddScoped<IExternalDataSource,
        // PiWebApiDataSource>()`. Різниця не стильова: друга форма будує
        // адаптер сама і бере `HttpClient` із контейнера — тобто клієнт із
        // ІМЕНЕМ `""`, якого не торкнулося жодне налаштування вище. Саме на
        // ньому й ходив збір: таймаут 30 с (Q-250) не діяв, лишалися типові
        // 100 с, і «напівжива» відповідь джерела розтягувала одну спробу до
        // ~306 с — рівно та поведінка, яку той коментар описує як виправлену.
        // Знайдено `BE-21`: перевірка з'єднання в тесті пішла в справжню
        // мережу попри підмінений транспорт названого клієнта.
        services.AddScoped<IExternalDataSource>(sp => sp.GetRequiredService<PiWebApiDataSource>());
        services.AddScoped<IExternalDataSource, PiSqlClientDataSource>();

        // P-1126-SRCCRED: перевірка з тіла форми (§13.1) і скидання пулу ODBC після заміни облікових даних (R-20).
        services.AddScoped<IExternalConnectionProbe, PiSqlClientDataSource>();

        // ✎ integ-calc-pi-1: потоки розрахунку читають вʼюхи PI SQL Client таблицею (параметри → позиційні `?`) і ID подій для звірки.
        services.AddScoped<IExternalTableSource, PiSqlClientDataSource>();
        services.AddScoped<IExternalEventIdSource, PiSqlClientDataSource>();
        // ✎ integ-pi-source-wizard: колонки вʼюх/табличних функцій RTQP і попередній перегляд для майстра «Add PI data».
        services.AddScoped<ISourceObjectCatalog, PiSqlClientDataSource>();
        services.AddSingleton<IConnectionPoolReset, OdbcPoolReset>();

        services.AddScoped<SourceUnitConverter>();
        services.AddScoped<CatchUpPlanner>();
        services.AddScoped<PiAfCatalogReader>();
        services.AddScoped<ISourceCatalogReader>(sp => sp.GetRequiredService<PiAfCatalogReader>());

        // ⚠ Фабрикою, а не `AddScoped<ICollectionRunner, CollectionRunner>()`: налаштування D-462 — record, і
        // контейнер не підставляв би його в необов'язковий параметр збирача (решта необов'язкових — дефолти тестів).
        var runnerOptions = collection ?? CollectionRunnerOptions.Default;
        services.AddScoped<ICollectionRunner>(sp => new CollectionRunner(
            sp.GetServices<IExternalDataSource>(),
            sp.GetRequiredService<SourceUnitConverter>(),
            sp.GetRequiredService<CatchUpPlanner>(),
            sp.GetRequiredService<ICollectionStore>(),
            logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<CollectionRunner>>(),
            options: runnerOptions));

        return services;
    }
}

/// <summary>Скидає пул ODBC процесу (R-20): з'єднання зі старим паролем не повертаються з пулу драйвер-менеджера.</summary>
public sealed class OdbcPoolReset : IConnectionPoolReset
{
    /// <inheritdoc />
    public void Reset() => System.Data.Odbc.OdbcConnection.ReleaseObjectPool();
}

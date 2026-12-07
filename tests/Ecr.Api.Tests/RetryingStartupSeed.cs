using Ecr.Api.Startup;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecr.Api.Tests;

/// <summary>
/// Seed на старті ХОСТА ТЕСТІВ: таймаут команди як у фікстури (300 с) і повтор на перехідних помилках
/// (<see cref="TransientSqlRetry.SeedErrors"/>: тайм-аут <c>-2</c>, взаємоблокування, замки).
/// </summary>
/// <remarks>
/// ⛔ B166: під навантаженням машини сід на старті <c>WebApplicationFactory</c> падав «Execution Timeout Expired» із
/// таймаутом застосунку (<c>Database:CommandTimeoutSeconds</c>, 60 с) — і з ним усі тести класу, жоден асерт не впав.
/// Той самий клас, що <c>B133</c> у фікстурі (там сід уже має 300 с). Продуктивний старт цієї служби не має й кличе
/// <see cref="SeedRunner"/> як раніше (<see cref="IStartupSeedRunner"/>). Сід — одна транзакція, тож невдала спроба
/// відкочується цілком, і повтор безпечний.
///
/// ✎ 2026-12-07 (план оптимізації тестів, docs/build/TEST-OPTIMIZATION-PLAN-2026-12-07.md, C0): типова фабрика тестів
/// виконує сід РАЗ на процес і базу, а не на кожен старт хоста. Замір: 1805 тестів піднімають власний
/// <c>EcrApiFactory</c>, і кожен старт виконував увесь сід (4,6 МБ SQL однією транзакцією) — 7,0–7,7 с із 7,5–8,4 с
/// старту хоста на робочій машині, тобто ~90 % старту й більша частина часу типового тесту. Схему й сід фікстура
/// вже виконала до першого тесту; перший хост процесу виконує сід шляхом старту (його доводить
/// <c>RetryingStartupSeedTests</c>), наступні пропускають із рядком у журналі старту.
/// ⚠ Тест, що свідомо псує засіяні дані й чекає, що СТАРТ їх відновить, бере
/// <c>EcrApiFactory.SeedOnEveryStart = true</c> або кличе <see cref="Forget"/>; явний <see cref="SeedRunner"/> у тесті
/// працює як раніше. Продуктивного старту це не стосується: там цієї служби немає.
/// </remarks>
/// <param name="oncePerDatabase">
/// <c>true</c> — сід виконується раз на процес і базу (типова фабрика тестів); <c>false</c> — на кожен виклик.
/// </param>
public sealed partial class RetryingStartupSeed(bool oncePerDatabase = false) : IStartupSeedRunner
{
    /// <summary>Таймаут команди сіду в хості тестів, с (= <c>SqlServerFixture.SetupCommandTimeoutSeconds</c>).</summary>
    public const int CommandTimeoutSeconds = 300;

    /// <summary>До 3 спроб; стеля — два повні таймаути з паузами.</summary>
    public static readonly RetryPolicy Policy = new(
        MaxAttempts: 3,
        BaseDelay: TimeSpan.FromSeconds(2),
        MaxDelay: TimeSpan.FromSeconds(8),
        Budget: TimeSpan.FromSeconds((2 * CommandTimeoutSeconds) + 60));

    /// <summary>Бази, де сід у цьому процесі вже пройшов (ключ — сервер, база й час її створення).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Seeded =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Типова реєстрація хоста тестів: сід раз на процес і базу.</summary>
    /// <param name="services">Сервіси хоста.</param>
    public static void Register(IServiceCollection services) =>
        services.AddSingleton<IStartupSeedRunner>(new RetryingStartupSeed(oncePerDatabase: true));

    /// <summary>Сід на КОЖЕН старт хоста — як у продукті (<c>EcrApiFactory.SeedOnEveryStart</c>).</summary>
    /// <param name="services">Сервіси хоста.</param>
    public static void RegisterEveryStart(IServiceCollection services) =>
        services.AddSingleton<IStartupSeedRunner>(new RetryingStartupSeed());

    /// <summary>Забути, що сід уже пройшов: наступний старт хоста тестів виконає його знову.</summary>
    public static void Forget() => Seeded.Clear();

    /// <inheritdoc />
    public async Task RunAsync(EcrDbContext db, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        // ⚠ У ключі — час створення бази: власна база тесту (`SqlServerFixture.WithOwnDatabase`) видаляється й
        // створюється знову під тим самим імʼям, і це вже інша база, де сід на старті ще не йшов.
        string? key = null;
        if (oncePerDatabase)
        {
            var connection = db.Database.GetDbConnection();
            var created = await db.Database
                .SqlQueryRaw<DateTime>("SELECT create_date AS Value FROM sys.databases WHERE database_id = DB_ID()")
                .SingleAsync(ct)
                .ConfigureAwait(false);
            key = $"{connection.DataSource}|{connection.Database}|{created:O}";
            if (Seeded.ContainsKey(key))
            {
                LogSkipped(logger);
                return;
            }
        }

        // ⚠ Лише на час сіду: далі той самий контекст старту працює з таймаутом застосунку.
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(CommandTimeoutSeconds);
        try
        {
            await TransientSqlRetry.RunAsync(
                    "seed на старті хоста тестів",
                    _ => new SeedRunner(db, logger).RunAsync(ct),
                    TransientSqlRetry.SqlClassifier(TransientSqlRetry.SeedErrors),
                    Policy,
                    ct: ct)
                .ConfigureAwait(false);
            if (key is not null)
            {
                Seeded[key] = 0;
            }
        }
        finally
        {
            db.Database.SetCommandTimeout(previous);
        }
    }

    /// <summary>Рядок журналу старту, коли сід пропущено.</summary>
    public const string SkippedMarker = "Seed: пропущено — у цьому процесі для цієї бази вже виконано";

    [LoggerMessage(Level = LogLevel.Information, Message = SkippedMarker + ".")]
    private static partial void LogSkipped(ILogger logger);
}

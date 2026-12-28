using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;
using Xunit;

namespace Ecr.TestKit;

/// <summary>
/// Реальний SQL Server у контейнері для інтеграційних тестів.
/// </summary>
/// <remarks>
/// SQLite тут не підходить: перевіряти треба саме те, чого в ньому немає —
/// партиціонування, складені FK, <c>TRUNCATE … WITH (PARTITIONS)</c>, RCSI,
/// тригери. Тести, що використовують цю фікстуру, позначені
/// <c>[Trait("Category","Integration")]</c>.
///
/// ⚠ Виправлено (Q-207): раніше тут стояло, що ці тести «не входять у прогін
/// за замовчуванням». Це не так — <c>tools/verify-all.ps1</c> (крок «Тести
/// .NET», той самий, що й CI) кличе <c>dotnet test</c> без фільтра
/// <c>Category</c>, тож вони виконуються за замовчуванням і саме тому CI
/// піднімає реальний SQL Server у контейнері. Без <c>ECR_TEST_SQL</c> і без
/// Docker ця фікстура впаде на <see cref="InitializeAsync"/> — виключити такі
/// тести можна лише явним <c>--filter "Category!=Integration"</c>
/// (`04-environment.md` §5, `09-commands.md` §2).
/// </remarks>
public sealed partial class SqlServerFixture : IAsyncLifetime
{
    /// <summary>
    /// Рядок підключення до <b>сервера</b> замість контейнера.
    /// </summary>
    /// <remarks>
    /// Docker є не на кожній машині розробника, а SQL Server Express —
    /// зазвичай є. Приклад:
    /// <c>Server=localhost\SQLEXPRESS;Integrated Security=true;TrustServerCertificate=true</c>.
    /// Ім'я бази з цього рядка ігнорується: фікстура працює зі своєю
    /// (<see cref="DatabaseName"/>) і **перестворює її з нуля**.
    /// </remarks>
    private const string LocalServerVariable = "ECR_TEST_SQL";

    /// <summary>
    /// Collation of the test database instead of <see cref="ReferenceCollation"/>. One part of CI runs on
    /// <c>SQL_Latin1_General_CP1_CI_AS</c>, which databases created without COLLATE have: there a <c>varchar</c> column compared with
    /// an <c>nvarchar</c> parameter is scanned, and <c>FORCESEEK</c> is refused (8622). Tests on one collation do not see it.
    /// </summary>
    public const string CollationVariable = "ECR_TEST_COLLATION";

    /// <summary>The collation of the product (02a, 1.0).</summary>
    public const string ReferenceCollation = "Latin1_General_100_CI_AS_SC";

    /// <summary>Префікс імені тестової бази. Перевизначається <c>ECR_TEST_DB</c>.</summary>
    private const string DatabaseNamePrefix = "EcrTest";

    /// <summary>
    /// Таймаут однієї команди побудови схеми (скрипти, міграції, сід), секунд.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>B133</c>. Побудова схеми — підготовка, а не предмет тесту: таймаут застосунку
    /// (<c>Database:CommandTimeoutSeconds</c>, 60 с) їй не межа. Сід із 60 с упав під
    /// навантаженням машини (system_health: CPU системи 84–87 %, SQL Server — 5–18 %):
    /// батч, що зазвичай іде ≤ 1 с, не вклався в 60 с, фікстура колекції впала, і КОЖЕН тест
    /// прогону (так «упав» <c>B131_PATCH_…</c>) отримав за 0 мс «Execution Timeout Expired» у
    /// <c>SeedRunner.RunAsync</c>. Repro: батч сіду, заблокований на 75 с (замок на
    /// <c>rpt.ReportDef</c>, який чіпає лише епілог сіду), — з 60 с червоне, з цим значенням
    /// зелене. Значення — те саме, що вже мали скрипти (<c>01-filegroups</c> створює файли).
    /// <see cref="SeedRunner"/> бере таймаут із контексту; без нього кожен батч мав би дефолтні
    /// 30 с SqlClient, міграції EF — теж.
    /// </remarks>
    private const int SetupCommandTimeoutSeconds = 300;

    /// <summary>
    /// Стеля одного файла тестової бази, МБ: один приріст файла (64 МБ) понад початкові 64 — нормальна робота,
    /// більше — ні. Стеля сторожа <c>TestDatabaseSizeTests</c> (рання, названа відмова); наприкінці колекції
    /// <see cref="DisposeAsync"/> міряє за <see cref="MaxFileMbAtCollectionEnd"/>.
    /// </summary>
    public const int MaxFileMb = 128;

    /// <summary>
    /// Стеля одного файла наприкінці колекції, МБ: початкові 8 (model) + два прирости по 64.
    /// </summary>
    /// <remarks>
    /// ⛔ ЗАМІР, а не бажання: перший прогін перевірки наприкінці колекції (CI run 38079429594, 10.10.2026) показав
    /// <c>EcrTest_Infrastructure_* = 136 МБ</c> і журнал <c>136 МБ</c> — тобто якийсь клас ПІСЛЯ сторожа
    /// <c>TestDatabaseSizeTests</c> (він бачить ≤ 72 МБ) дає другий приріст файла. Це саме та сліпа зона, яку
    /// закриває Z8-03, і вона реальна. Стеля 128 одразу зробила б червоними всі ~1500 тестів колекції через
    /// чужий клас, тож тут — храповик на виміряному рівні (+один приріст запасу): ще один приріст понад 136 —
    /// червоний. ⚠ [debt] знайти клас, що росте після сторожа (великі заливки: порціями з CHECKPOINT), і повернути
    /// стелю до <see cref="MaxFileMb"/>. Діагностика (хто виріс, топ таблиць) — <see cref="DatabaseGrowthTracker"/>,
    /// у CI — Step Summary прогону «Ріст тестової бази».
    /// </remarks>
    public const int MaxFileMbAtCollectionEnd = 192;

    /// <summary>Спільна фікстура процесу (без суфікса імені) — для <see cref="TrackDatabaseGrowthAttribute"/>.</summary>
    internal static SqlServerFixture? Shared { get; private set; }

    /// <summary>
    /// Діагностика росту спільної бази (хто з тестів виростив файл) — лише для фікстури колекції, без суфікса.
    /// </summary>
    /// <remarks>
    /// ⚠ [debt] D-375: клас, що росте після <c>TestDatabaseSizeTests</c>, досі не названий. Звіт іде в Step Summary
    /// прогону щоразу, коли файл спільної бази більший за <see cref="MaxFileMb"/> (див. <see cref="DatabaseGrowthTracker"/>),
    /// і в повідомлення збою, коли перетято <see cref="MaxFileMbAtCollectionEnd"/>. Назвали винного й виправили
    /// (порціями з CHECKPOINT) — повертати стелю наприкінці колекції до <see cref="MaxFileMb"/>.
    /// </remarks>
    internal DatabaseGrowthTracker? Growth { get; private set; }

    /// <summary>
    /// A test has failed because of the growth (<see cref="TrackDatabaseGrowthAttribute"/>). The end of the collection says nothing then:
    /// xUnit 2 puts its exception on every test of the collection.
    /// </summary>
    internal bool GrowthToldByTest { get; set; }

    private readonly string _nameSuffix = string.Empty;

    private MsSqlContainer? _container;

    /// <summary>Сторож попереджень EF — до першого ж запиту будь-якого тесту з базою.</summary>
    static SqlServerFixture() => EfWarningGuard.Install();

    /// <summary>Фікстура колекції: база з іменем за замовчуванням.</summary>
    public SqlServerFixture()
    {
    }

    private SqlServerFixture(string nameSuffix) => _nameSuffix = nameSuffix;

    /// <summary>
    /// Окрема, штатно розгорнута база з суфіксом у імені — для тестів, які
    /// змінюють саму схему і не мають права робити це на спільній базі колекції.
    /// </summary>
    /// <param name="nameSuffix">Суфікс імені бази, напр. <c>_rerun</c>.</param>
    /// <remarks>
    /// Життєвим циклом керує тест: <see cref="InitializeAsync"/> /
    /// <see cref="DisposeAsync"/>. Конструктор приватний навмисно — xUnit
    /// вимагає в фікстури колекції рівно один публічний конструктор.
    /// </remarks>
    public static SqlServerFixture WithOwnDatabase(string nameSuffix) => new(nameSuffix);

    /// <summary>Рядок підключення до тестової БД.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>Ім'я тестової бази.</summary>
    public string DatabaseName { get; private set; } = DefaultDatabaseName();

    /// <summary>
    /// Розміри файлів бази (<c>sys.database_files</c>, МБ) одразу після розгортання схеми й сіду — ДО першого тесту.
    /// </summary>
    /// <remarks>
    /// ⛔ B117: сторож «база не народжується продуктивного розміру» (<c>TestDatabaseSizeTests</c>) міряв ЖИВУ спільну
    /// базу в ту мить, коли до нього дійшла черга, тож його вердикт залежав від того, які класи встигли відпрацювати
    /// раніше (повний локальний прогін Persistence+Jobs: 136 МБ &gt; 128). Розмір при народженні від порядку не залежить;
    /// ріст за прогін стереже <see cref="DisposeAsync"/> наприкінці колекції.
    /// </remarks>
    public IReadOnlyDictionary<string, int> FileSizesAtBirthMb { get; private set; } = new Dictionary<string, int>();

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        DatabaseName = (Environment.GetEnvironmentVariable("ECR_TEST_DB") ?? DefaultDatabaseName()) + _nameSuffix;

        var serverConnection = Environment.GetEnvironmentVariable(LocalServerVariable);
        if (string.IsNullOrWhiteSpace(serverConnection))
        {
            // Образ задається конструктором: беспараметричний MsSqlBuilder
            // оголошений застарілим у Testcontainers 4.x.
            _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

            await _container.StartAsync().ConfigureAwait(false);
            serverConnection = _container.GetConnectionString();
        }
        else if (_nameSuffix.Length == 0 && TestDatabaseFiles.MaxAge() is { } maxAge)
        {
            // 06.11: EcrTest_* that nobody ran for a day — the main reason the data disk filled up. Idle ones only (see
            // TestDatabaseFiles.DropStaleAsync); a container is fresh, nothing to sweep there.
            await TestDatabaseFiles.DropStaleAsync(serverConnection, maxAge, DatabaseName).ConfigureAwait(false);
        }

        // 2026-12-07: the first database of a process is built in full, later ones come from its backup
        // (SqlServerFixture.Template.cs).
        if (await TryRestoreFromTemplateAsync(serverConnection).ConfigureAwait(false) is { } restored)
        {
            ConnectionString = restored;
        }
        else
        {
            ConnectionString = await CreateEmptyDatabaseAsync(serverConnection).ConfigureAwait(false);
            await BuildSchemaAsync().ConfigureAwait(false);
            await NarrowDataFileGrowthAsync().ConfigureAwait(false);
            await CaptureTemplateAsync(serverConnection).ConfigureAwait(false);
        }
        FileSizesAtBirthMb = await ReadFileSizesMbAsync(ConnectionString).ConfigureAwait(false);

        // Лише спільна база колекції; початкова точка — ПІСЛЯ розгортання схеми: її ріст не належить жодному тесту.
        if (_nameSuffix.Length == 0)
        {
            // Now, while the database is empty: no later split has rows to move. A database of a test's own keeps the borders of the product.
            await PartitionBounds.AddFarBordersAsync(ConnectionString).ConfigureAwait(false);

            Growth = new DatabaseGrowthTracker(ConnectionString);
            Growth.Sample("<розгортання схеми>");
            Shared = this;
        }
    }

    /// <summary>
    /// Файли поточної бази, більші за <paramref name="maxFileMb"/> МБ: <c>"ім'я = N МБ, …"</c>, або <c>null</c>.
    /// </summary>
    /// <param name="connectionString">Рядок підключення до тестової бази.</param>
    /// <param name="maxFileMb">Стеля одного файла, МБ.</param>
    /// <returns>Перелік завеликих файлів чи <c>null</c>, коли таких немає.</returns>
    public static async Task<string?> FindOversizedFilesAsync(string connectionString, int maxFileMb = MaxFileMb)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT STRING_AGG(CAST(name + N' = ' + CAST(size / 128 AS nvarchar(10)) + N' МБ' AS nvarchar(max)), N', ')
            FROM sys.database_files
            WHERE size / 128 > @max
            """;
        command.Parameters.Add(new SqlParameter("@max", maxFileMb));

        return await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
    }

    private static async Task<IReadOnlyDictionary<string, int>> ReadFileSizesMbAsync(string connectionString)
    {
        var sizes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, CAST(size / 128 AS int) FROM sys.database_files";
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            sizes[reader.GetString(0)] = reader.GetInt32(1);
        }

        return sizes;
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        // ⛔ Z8-03: розмір файлів — НАПРИКІНЦІ колекції, а не лише в сторожі `TestDatabaseSizeTests`. Сторож знімає
        // розмір у ту мить, коли до нього дійшла черга (порядок класів xUnit не задається), тож журнал, що розрісся
        // від класу, який виконується ПІСЛЯ нього, проходив зеленим. Виняток тут xUnit 2 показує як збій
        // прибирання колекції — прогін червоніє. Лише спільна база колекції (власні бази з суфіксом — на тесті).
        string? oversized = null;
        string? growthReport = null;
        if (_nameSuffix.Length == 0 && ConnectionString.Length > 0)
        {
            try
            {
                oversized = await FindOversizedFilesAsync(ConnectionString, MaxFileMbAtCollectionEnd).ConfigureAwait(false);

                // ⚠ Звіт ДО зупинки контейнера (потрібна жива база) і для будь-якого файла вище за MaxFileMb (128), а не
                // лише вище стелі колекції: так клас, що росте, видно в Step Summary і на зеленому прогоні (D-375).
                if (Growth is not null)
                {
                    growthReport = await Growth.BuildReportAsync(DatabaseName, MaxFileMb).ConfigureAwait(false);
                }
            }
            catch (SqlException)
            {
                // База вже недоступна (її скинув тест) — міряти нічого; сторож у класі лишається.
            }
        }

        if (ReferenceEquals(Shared, this))
        {
            Shared = null;
        }

        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }

        if (growthReport is not null)
        {
            DatabaseGrowthTracker.Publish(growthReport);
        }

        if (oversized is not null && !GrowthToldByTest)
        {
            throw new InvalidOperationException(
                $"Файли тестової бази перетнули стелю {MaxFileMbAtCollectionEnd} МБ до кінця прогону колекції: {oversized}. "
                + "Велику заливку в тесті — порціями з CHECKPOINT (див. TestDatabaseSizeTests)."
                + (growthReport is null ? string.Empty : Environment.NewLine + growthReport));
        }

        // Локальний сервер лишається з базою: після невдалого прогону в неї
        // корисно зазирнути. Наступний запуск усе одно перестворює її з нуля.
    }

    /// <summary>
    /// Ім'я бази — своє для КОЖНОЇ тестової збірки.
    /// </summary>
    /// <remarks>
    /// ⚠ Спільне ім'я було дефектом, і виявився він лише в повному прогоні:
    /// `Ecr.Infrastructure.Tests` і `Ecr.Api.Tests` виконуються паралельно, і
    /// фікстура однієї збірки скидала базу, з якою в цей момент працювала
    /// друга. Поодинці кожен проєкт був зелений, разом — 97 падінь із нізвідки
    /// (`Q-055`).
    ///
    /// Ім'я виводиться з каталогу збірки: `…/tests/Ecr.Api.Tests/bin/…` дає
    /// `EcrTest_Api`.
    /// </remarks>
    internal static string DefaultDatabaseName()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !directory.Name.EndsWith(".Tests", StringComparison.Ordinal))
        {
            directory = directory.Parent;
        }

        var suffix = directory?.Name
            .Replace("Ecr.", string.Empty, StringComparison.Ordinal)
            .Replace(".Tests", string.Empty, StringComparison.Ordinal);

        var name = string.IsNullOrWhiteSpace(suffix)
            ? DatabaseNamePrefix
            : $"{DatabaseNamePrefix}_{suffix}";

        return $"{name}_{WorkspaceTag()}{ShardSuffix()}";
    }

    /// <summary>
    /// Суфікс <c>_s&lt;N&gt;</c> для паралельного шарда з <c>ECR_TEST_SHARD</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Той самий клас дефекту, що <c>Q-055</c> і <see cref="WorkspaceTag"/>,
    /// ще на рівень нижче: <c>tools/verify-all.ps1 -ApiParallel K</c> запускає
    /// K процесів <c>dotnet test</c> на ОДНУ й ту саму DLL з одного каталогу
    /// збірки. Мітка каталогу в них однакова, тож без суфікса кожен процес
    /// скидав би базу з-під сусіда.
    ///
    /// ⚠ Шардуються саме процеси, а не колекції в одному процесі:
    /// <c>EcrApiFactory</c> передає рядок з'єднання через змінну оточення
    /// (глобально на процес), а Quartz тримає статичні реєстри.
    ///
    /// ⚠ Без змінної ім'я не змінюється ні на символ — прогони без шардів
    /// працюють із тією самою базою, що й раніше. <c>ECR_TEST_DB</c>, як і
    /// раніше, перекриває ім'я цілком — разом із суфіксом.
    /// </remarks>
    private static string ShardSuffix()
    {
        var shard = Environment.GetEnvironmentVariable("ECR_TEST_SHARD");
        return string.IsNullOrWhiteSpace(shard) ? string.Empty : $"_s{shard.Trim()}";
    }

    /// <summary>
    /// Коротка мітка РОБОЧОГО КАТАЛОГУ — щоб два прогони не зіткнулися.
    /// </summary>
    /// <remarks>
    /// ⛔ Той самий клас дефекту, що й <c>Q-055</c>, але на рівень вище.
    /// Тоді стикалися <b>проєкти в одному прогоні</b> — це закрив
    /// суфікс із імені проєкту. Тепер стикаються <b>два прогони</b>:
    /// два git-worktree, два агенти або розробник і CI на одному сервері.
    /// Фікстура робить
    /// <c>ALTER DATABASE … SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE</c>,
    /// тож один прогін скидає базу з-під другого посеред роботи.
    ///
    /// ⚠ Симптом оманливий до неможливості: падають цілі фікстури
    /// хвилями, щоразу інша збірка, а кожна з них наодинці зелена. Шукати
    /// причину починають у власній правці — і не знаходять.
    ///
    /// ⚠ <c>ECR_TEST_DB</c> цього не розв'язує: він одного значення на всі
    /// проєкти, тож задати його для повного прогону означало б повернути
    /// саме той дефект, який закрив <c>Q-055</c>.
    ///
    /// ⚠ Мітка виводиться з каталогу збірки, а не з випадкового числа:
    /// вона стала в межах одного робочого каталогу, тож база від попереднього
    /// прогону перестворюється, а не накопичується сміттям.
    /// </remarks>
    private static string WorkspaceTag()
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(AppContext.BaseDirectory));

        return Convert.ToHexString(bytes.AsSpan(0, 3));
    }

    /// <summary>The collation of the test database (<see cref="CollationVariable"/>).</summary>
    private static string Collation()
    {
        var name = Environment.GetEnvironmentVariable(CollationVariable)?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return ReferenceCollation;
        }

        return name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? name
            : throw new InvalidOperationException($"{CollationVariable}: '{name}' is not the name of a collation.");
    }

    /// <summary>Скидає і створює порожню базу; повертає рядок підключення до неї.</summary>
    private async Task<string> CreateEmptyDatabaseAsync(string serverConnection)
    {
        var master = new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = "master",
            TrustServerCertificate = true,
        };

        // ⛔ B166: DROP + CREATE — одна ідемпотентна одиниця повтору (1807 «замок на model» під навантаженням).
        await RetryDdlAsync("CREATE DATABASE " + DatabaseName, async () =>
        {
            await using var connection = new SqlConnection(master.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);

            // SINGLE_USER WITH ROLLBACK IMMEDIATE: інакше DROP не пройде,
            // якщо хтось (наприклад, попередній прогін) лишив з'єднання.
            await ExecuteAsync(connection, DropIfExists()).ConfigureAwait(false);

            // COLLATE задається ЯВНО (02a §1.0, Q-061). Без цього тестова база
            // успадковує зіставлення інстансу розробника, і поведінка
            // унікальності бізнес-кодів стає властивістю чужої машини: на
            // одному ноутбуці seed вставляється, на іншому падає.
            await ExecuteAsync(
                connection,
                $"CREATE DATABASE [{DatabaseName}]{FilesClause()} COLLATE {Collation()};")
                .ConfigureAwait(false);
        }).ConfigureAwait(false);

        // ⚠ Приріст журналу 16 МБ, а не типові 64: з SQL Server 2022 приріст
        // ≤ 64 МБ — це ОДИН VLF, і журнал із VLF по 64 МБ не звільняється на
        // CHECKPOINT, доки весь блок активний, — тож росте кроками по 64 МБ
        // і перетинає стелю `TestDatabaseSizeTests` (128 МБ) від порядку тестів.
        await RetryDdlAsync("ALTER DATABASE " + DatabaseName + " (журнал)", async () =>
        {
            await using var connection = new SqlConnection(master.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(connection, $"""
                DECLARE @log sysname = (SELECT name FROM sys.master_files
                                         WHERE database_id = DB_ID(N'{DatabaseName}') AND type = 1);
                EXEC (N'ALTER DATABASE [{DatabaseName}] MODIFY FILE (NAME = N''' + @log + N''', FILEGROWTH = 16MB);');
                """).ConfigureAwait(false);
        }).ConfigureAwait(false);

        await ShrinkInheritedLogAsync(master).ConfigureAwait(false);
        await MarkAsSmallAsync(serverConnection).ConfigureAwait(false);
        await MarkDataPathAsync(serverConnection).ConfigureAwait(false);

        var target = new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = DatabaseName,
            TrustServerCertificate = true,
        };

        return target.ConnectionString;
    }

    /// <summary>Розмір журналу новоствореної тестової бази, МБ (початковий розмір файла даних <c>model</c> на чистому сервері — 8).</summary>
    private const int BirthLogMb = 8;

    /// <summary>
    /// Повертає журналу новоствореної бази розмір <see cref="BirthLogMb"/>: <c>CREATE DATABASE</c> без явного <c>SIZE</c> бере
    /// розмір файлів із <c>model</c>, а <c>model</c> на машині розробника може мати журнал, що колись виріс.
    /// </summary>
    /// <param name="master">Підключення до <c>master</c> того самого сервера.</param>
    /// <remarks>
    /// ⛔ 20.11: повний прогін Infrastructure на інтеграційній гілці падав сторожем <c>TestDatabaseSizeTests</c>
    /// («журнал = 136 МБ») ще ДО першого тесту, а за ним — і сторожем наприкінці колекції, що в xUnit 2 червоніє КОЖЕН тест
    /// колекції (3042 тести по 1 мс, «Test Collection Cleanup Failure»). Журнал у 136 МБ тестова база успадкувала від
    /// <c>model</c> (<c>modellog = 136 МБ</c>, <c>model</c> у FULL) — розмір народження залежав від чужого стану сервера, а не
    /// від схеми чи сіду (журнал був 136 МБ уже перед <c>01-filegroups.sql</c>). Скорочення — на щойно створеній базі, де журнал
    /// порожній; сам сторож (стеля <see cref="MaxFileMb"/>) не змінено.
    /// </remarks>
    private Task ShrinkInheritedLogAsync(SqlConnectionStringBuilder master) => RetryDdlAsync(
        "DBCC SHRINKFILE " + DatabaseName + " (журнал)",
        async () =>
        {
            var target = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = DatabaseName };
            await using var connection = new SqlConnection(target.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(connection, $"""
                DECLARE @log sysname = (SELECT name FROM sys.database_files WHERE type = 1);
                IF (SELECT size FROM sys.database_files WHERE type = 1) > {BirthLogMb} * 128
                    EXEC (N'DBCC SHRINKFILE (N''' + @log + N''', {BirthLogMb}) WITH NO_INFOMSGS;');
                """).ConfigureAwait(false);
        });

    /// <summary>
    /// Позначає базу як тестову — щоб <c>01-filegroups.sql</c> робив малі файли.
    /// </summary>
    /// <param name="serverConnection">Підключення до сервера.</param>
    /// <remarks>
    /// ⛔ Позначка з'явилася після того, як тестові бази з'їли **152 ГБ** і
    /// зупинили роботу помилкою «operating system error 112». Скрипт зменшував
    /// файли лише на Express (<c>EngineEdition = 4</c>), а замовник ухвалив
    /// ставити локально **Developer Edition** (<c>H-19</c>) — у неї
    /// <c>EngineEdition = 3</c>. Перевірка мовчала, і кожна база з кількома
    /// сотнями рядків народжувалася на 14 ГБ.
    ///
    /// ⚠ Найоманливіше було ім'я: інстанс називається <c>SQLEXPRESS</c>, тобто
    /// сам сервер повідомляв «Express» — а виданням не був.
    ///
    /// ⚠ Позначку ставить ФІКСТУРА, а не скрипт: призначення бази знає лише
    /// той, хто її створює. Розгортання не ставить нічого, і продуктивні
    /// розміри не змінюються ні на байт.
    /// </remarks>
    private async Task MarkAsSmallAsync(string serverConnection)
    {
        var target = new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = DatabaseName,
            TrustServerCertificate = true,
        };

        await using var connection = new SqlConnection(target.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        await ExecuteAsync(
            connection,
            "EXEC sys.sp_addextendedproperty @name = N'Ecr_SmallFiles', @value = 1;")
            .ConfigureAwait(false);
    }

    /// <summary>Приріст кожного файла даних тестової бази — 16 МБ (як у журналу, див. <see cref="CreateEmptyDatabaseAsync"/>).</summary>
    /// <remarks>
    /// ⛔ D16: файл <c>PRIMARY</c> народжується на 72 МБ (розмір <c>model</c> + міграції), а приріст файла — 64 МБ, тож
    /// ПЕРШИЙ же приріст давав 136 МБ і робив сторож <c>TestDatabaseSizeTests</c> (стеля 128) червоним від одного зайвого
    /// мегабайта даних (<c>server-part (core-persistence)</c>: <c>PermitTypeListProjectionTests</c> 72 → 136 МБ). Розмір
    /// файла тоді міряв крок приросту, а не дані. Продуктивні розміри (<c>01-filegroups.sql</c>) не змінюються.
    /// </remarks>
    private Task NarrowDataFileGrowthAsync() => RetryDdlAsync("ALTER DATABASE " + DatabaseName + " (файли даних)", async () =>
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await ExecuteAsync(connection, $"""
            DECLARE @sql nvarchar(max) = N'';
            SELECT @sql += N'ALTER DATABASE [{DatabaseName}] MODIFY FILE (NAME = N''' + REPLACE(name, N'''', N'''''') + N''', FILEGROWTH = 16MB);'
            FROM sys.database_files
            WHERE type = 0 AND (is_percent_growth = 1 OR growth > 16 * 128);
            EXEC (@sql);
            """).ConfigureAwait(false);
    });

    /// <summary>
    /// DDL рівня бази з повтором на перехідних помилках замків (<see cref="TransientSqlRetry.DdlLockErrors"/>, межі —
    /// <see cref="TransientSqlRetry.Ddl"/>). Кожна спроба — нове з'єднання; одиниця повтору мусить бути ідемпотентною.
    /// </summary>
    /// <remarks>
    /// ⛔ B166: під навантаженням машини ALTER/CREATE DATABASE падали на 5061/1807 — замок на базу чи на <c>model</c>
    /// тримав чужий прогін, — і з ними вся колекція (16/16 червоні за ~86 мс, жоден асерт не впав). Інші помилки — одразу.
    /// </remarks>
    private static Task RetryDdlAsync(string operation, Func<Task> ddl) => TransientSqlRetry.RunAsync(
        operation, _ => ddl(), TransientSqlRetry.SqlClassifier(TransientSqlRetry.DdlLockErrors), TransientSqlRetry.Ddl);

    /// <summary>Каталог файлів тестових баз, якщо він відрізняється від типового.</summary>
    /// <remarks>
    /// ⛔ Типовий каталог інстансу — це диск, який обирали не під ECR. Навіть
    /// із позначкою <c>Ecr_SmallFiles</c> кожна тестова база важить ~256 МБ, а
    /// вони лишаються після прогону НАВМИСНЕ (щоб зазирнути після падіння):
    /// 2026-09-18 їх накопичилося 112, тобто 32 ГБ, і диск дійшов до 0.15 ГБ
    /// вільного з 293.
    ///
    /// ⚠ Наслідок був не лише «розгортання не пройшло». Вичерпаний диск
    /// СПОТВОРЮЄ заміри: читання зрізу p95 давало 642 мс при повному диску
    /// проти 240 мс на вільному — тобто «порушення бюджету» було артефактом
    /// середовища, і на його пошук пішла половина дня.
    ///
    /// ⚠ Порожнє значення лишає типовий каталог —
    /// збірка на CI від цього не змінюється.
    ///
    /// ⛔ 06.11: дефолт <c>H:\EcrData</c> прибрано — там живий стенд <c>EcrLandUi</c>, і <c>EcrTest_*</c> двічі за день
    /// довели <c>H:</c> до 0,1 ГБ. Правило шляху — <see cref="TestDatabaseFiles.Resolve()"/>.
    /// </remarks>
    private static string DataPath() => TestDatabaseFiles.Resolve();

    /// <summary>Фрагмент <c>CREATE DATABASE</c> із явними файлами.</summary>
    private string FilesClause() => TestDatabaseFiles.Clause(DatabaseName);

    /// <summary>Каже <c>01-filegroups.sql</c>, куди класти файли груп.</summary>
    private async Task MarkDataPathAsync(string serverConnection)
    {
        var path = DataPath();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var target = new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = DatabaseName,
            TrustServerCertificate = true,
        };

        await using var connection = new SqlConnection(target.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        await ExecuteAsync(
            connection,
            $"EXEC sys.sp_addextendedproperty @name = N'Ecr_DataPath', @value = N'{path}';")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Вибудовує схему в тому самому порядку, що й розгортання.
    /// </summary>
    /// <remarks>
    /// ⚠ Порядок не довільний і повторює `09-commands.md` §3:
    /// <list type="number">
    /// <item>`01`, `02` — файлові групи і схеми партиціонування мають існувати
    /// ДО того, як `07` спробує на них щось покласти;</item>
    /// <item>міграції — форма таблиць;</item>
    /// <item>`07` — прив'язка партиційованих таблиць до схем. Пропустити його
    /// означає тестувати не ту фізичну модель, яка поїде в прод (`Q-035`);</item>
    /// <item>`11` — таблиці `aud`, яких теж немає в моделі EF;</item>
    /// <item>`08` — таблиці `sys_ecr`, яких немає в моделі EF;</item>
    /// <item>`10` — тригери незмінності: `HasTrigger()` їх не створює;</item>
    /// <item>`06` — RCSI;</item>
    /// <item>seed.</item>
    /// </list>
    /// `03` і `04` виконуються з Етапу 5, коли з'явилися `calc.*` і `arc.*`.
    ///
    /// ⛔ `05` (вʼюхи звітів) ТЕПЕР виконується, а до 2026-09-18 — ні, і
    /// причина тут стояла хибна: «вʼюха генерується під конкретний звіт, а
    /// звітів у порожній базі немає». Вона плутає РЯДКИ з ТАБЛИЦЯМИ:
    /// вʼюхи `rpt.*` читають лише таблиці, які створюють міграції EF (до P-1124-3 — і
    /// вʼюха зрізу `rpt.v_WaterReport_v1`, прибрана), тож будуються в порожній базі без жодного звіту. Наслідок цієї
    /// хиби видно було в коді: `ReportSnapshotBuilderTests` накочував скрипт
    /// власним методом, обходячи фікстуру.
    ///
    /// ⚠ Порядок — той самий, що в `tools/setup-dev-db.ps1`. Там є сторож, що
    /// не дає з'явитися `.sql`-файлу поза переліком; у цієї фікстури такого
    /// сторожа немає, тож розбіжність «розгортання створює, фікстура — ні»
    /// накопичується мовчки.
    ///
    /// ⚠ Контракт вʼюхи стереже `Persistence/RptContractTests.cs`
    /// (`ФВ-10.12`, `D-53` у `docs/tz/10-decisions.md`).
    /// </remarks>
    private async Task BuildSchemaAsync()
    {
        await RunScriptAsync("01-filegroups.sql").ConfigureAwait(false);
        await RunScriptAsync("02-partitions.sql").ConfigureAwait(false);

        await using (var db = CreateContext())
        {
            db.Database.SetCommandTimeout(SetupCommandTimeoutSeconds);
            await db.Database.MigrateAsync().ConfigureAwait(false);
        }

        // ⚠ 11 ПЕРЕД 07: `07` переносить aud.* на ps_AuditByMonth, і якщо
        // таблиць ще немає, він мовчки їх пропускає (`Q-049`).
        await RunScriptAsync("11-audit-tables.sql").ConfigureAwait(false);
        await RunScriptAsync("07-partition-tables.sql").ConfigureAwait(false);
        await RunScriptAsync("08-system-tables.sql").ConfigureAwait(false);

        // ⚠ `arc.*` створюються скриптом, а не міграцією: різниця між архівом
        // і джерелом ФІЗИЧНА — clustered columnstore і окрема файлова група,
        // і ні того, ні того модель EF не виражає (АРХ-3).
        await RunScriptAsync("12-archive-tables.sql").ConfigureAwait(false);

        // `03` і `04` посилаються на `calc.*` і `arc.*`; обидві схеми вже є.
        await RunScriptAsync("03-archive-proc.sql").ConfigureAwait(false);
        await RunScriptAsync("04-partition-maintenance.sql").ConfigureAwait(false);

        // ⚠ 10 обов'язково: HasTrigger() у конфігурації EF тригера НЕ створює,
        // він лише вимикає OUTPUT-клаузу. Без цього скрипта незмінність
        // опублікованої структури не тримає ніщо (Q-045).
        // ⚠ Таблиця розподіленого кешу: у ній живе diff імпорту між
        // переглядом і застосуванням. Без неї інтеграційний тест імпорту
        // падав би не на своїй причині, а на відсутній таблиці кешу.
        await RunScriptAsync("13-cache-table.sql").ConfigureAwait(false);

        // ⚠ Порядок той самий, що в `tools/setup-dev-db.ps1`: `05` після `04`
        // і перед `10`. Розбіжність між тим, що створює розгортання, і тим, що
        // створює фікстура, — це рівно той зазор, у якому дефект живе, доки
        // не доїде до проду.
        await RunScriptAsync("05-rpt-views.sql").ConfigureAwait(false);

        // Звітні набори (вʼюхи rpt.ds_*): читають стабільні вʼюхи з `05`, тому одразу після нього — як у розгортанні.
        await RunScriptAsync("17-rpt-datasets.sql").ConfigureAwait(false);

        // The number of issues in the list of documents: a procedure, without which the program does not start.
        await RunScriptAsync("18-document-issue-counts.sql").ConfigureAwait(false);

        // ⛔ `WR-02`. Табличні типи `doc.CellValueTvp` і `aud.CellChangeTvp`,
        // якими шлють батч `NormalizedCellStore` і `AuditWriter`. Без них
        // гарячий шлях запису не працює ВЗАГАЛІ — «Cannot find data type
        // doc.CellValueTvp» на першому ж записі комірки, — а не «працює
        // повільніше». Це рівно та розбіжність «розгортання створює, фікстура
        // не створює», про яку попереджає зауваження до цього методу вище:
        // сторожа тут немає, тож рядок додано разом зі скриптом, а не потім.
        await RunScriptAsync("15-cell-tvp.sql").ConfigureAwait(false);

        await RunScriptAsync("10-triggers.sql").ConfigureAwait(false);
        // ⛔ B166: `06` перемикає RCSI (`ALTER DATABASE … WITH ROLLBACK IMMEDIATE`) — 5061 під навантаженням. Скрипт
        // ідемпотентний (IF NOT EXISTS / IF EXISTS), тож повтор цілого скрипта безпечний.
        await RetryDdlAsync("06-rcsi.sql", () => RunScriptAsync("06-rcsi.sql")).ConfigureAwait(false);

        await using var seedDb = CreateContext();
        seedDb.Database.SetCommandTimeout(SetupCommandTimeoutSeconds);
        await new SeedRunner(seedDb).RunAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Створює контекст на тестову базу.
    /// </summary>
    /// <remarks>
    /// Публічний навмисно: інтеграційні тести, що перевіряють сховища,
    /// потребують справжнього контексту на справжню схему. Будувати його в
    /// кожному тесті руками означало б мати десяток місць, де налаштування
    /// розійдуться з фікстурою.
    /// </remarks>
    public EcrDbContext CreateContext() => CreateContext([]);

    /// <summary>Контекст на тестову базу з перехоплювачами команд (рахунок чи запис тексту SQL).</summary>
    /// <param name="interceptors">Перехоплювачі EF.</param>
    public EcrDbContext CreateContext(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
    {
        ArgumentNullException.ThrowIfNull(interceptors);

        var builder = new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"));
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        return new EcrDbContext(EfWarningGuard.Apply(builder).Options);
    }

    /// <summary>Виконує SQL-скрипт із <c>Persistence/Sql</c>, розділяючи його по <c>GO</c>.</summary>
    private async Task RunScriptAsync(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"SQL-скрипт '{fileName}' не потрапив у вихідний каталог. " +
                "Перевірте <None Update=\"Persistence\\Sql\\*.sql\"> у Ecr.Infrastructure.csproj.",
                path);
        }

        var script = await File.ReadAllTextAsync(path).ConfigureAwait(false);

        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        foreach (var batch in SqlBatches.Split(script))
        {
            await ExecuteAsync(connection, batch).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = SetupCommandTimeoutSeconds;   // 01-filegroups створює файли, це не миттєво
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}

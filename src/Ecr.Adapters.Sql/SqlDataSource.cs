using System.Data;
using System.Net;
using System.Net.Sockets;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Adapters.Sql;

/// <summary>
/// Читання з довільної SQL-бази — джерела, яке до PI не має стосунку (ФВ-11.8).
/// </summary>
/// <remarks>
/// Іменований випадок — <b>FLERT</b> (`B14` §7): зовнішня БД із часовими рядами
/// об'ємів газу й рідин. Вона **не зникає після переходу** — на відміну від
/// шаблонів PI AF, які після cutover розділу вимикаються, FLERT лишається
/// єдиним постачальником реальних вимірів.
/// <para>
/// ⛔ Ні синонімів, ні linked server: сьогодні доступ до FLERT зроблений
/// синонімами (<c>Utility_RebindFlertSynonyms</c>), і саме від цього
/// відмовляємось (`B18` §14.5). Синонім прив'язує НАШУ схему до чужого сервера:
/// він переживає розгортання, не видний у міграціях і ламається мовчки при
/// переїзді середовища. Тут джерело — рядок з'єднання в
/// <c>ext.DataSource.Endpoint</c>, тобто конфігурація, яку видно.
/// </para>
/// <para>
/// ⛔ Запити НЕ мають типового значення, і це не недогляд. Імена таблиць і
/// колонок FLERT — факт про світ замовника, якого немає в цьому репозиторії;
/// вигаданий дефолт виглядав би як робоче налаштування і мовчки збирав би
/// порожнечу. Натомість <b>наш</b> бік контракту заданий жорстко: імена
/// колонок результату і набір параметрів (див. <see cref="ValueQueryKey"/>).
/// </para>
/// <para>
/// ⛔ <see cref="IExternalDataSource.ReadCurrentAsync"/> навмисно НЕ
/// перевизначено: типова реалізація відмовляє <c>ECR-INT-0422</c>
/// (<c>.currentValueNotSupported</c>). Довідники з SQL-джерела не
/// синхронізуються — master там ECR (D-50, D-199), а FLERT дає часові ряди, не
/// атрибути елементів.
/// ✎ <c>D-476</c> (людина 11.11): виняток — склад газу FLERT. Його master — FLERT, ECR тримає копію лише
/// для читання; читає її не цей метод, а <see cref="ReadTableAsync(int, string, string, int, CancellationToken)"/> (весь довідник одним запитом
/// <see cref="CompositionQueryKey"/>), і пише копію задача синку, а не адаптер.
/// </para>
/// <para>
/// ⛔ Лише читання (<c>D-44</c>): <see cref="ReadTableAsync(int, string, string, int, CancellationToken)"/> виконує налаштований запит у транзакції, яку
/// ЗАВЖДИ відкочує, тож навіть запит із записом нічого в джерелі не лишить; доступ — окремий логін FLERT лише
/// з <c>EXECUTE</c> на процедуру читання (інструкція встановлення). Сторож — <c>FlertReadOnlyAdapterTests</c>.
/// </para>
/// </remarks>
/// <param name="store">Читання конфігурації джерела.</param>
/// <param name="secrets">Значення секрету за іменем (ФВ-6.11).</param>
/// <param name="settings">Канал налаштувань: тексти запитів.</param>
/// <param name="logger">Журнал: повний виняток відмови з'єднання (у текст помилки він не йде).</param>
/// <param name="credentials">Облікові дані UserPassword (P-1126-SRCCRED): розшифрування в момент з'єднання.</param>
/// <param name="rejections">Мітка відмови автентифікації збереженим паролем (R-03).</param>
public sealed partial class SqlDataSource(
    ICollectionStore store, ISecretProvider secrets, ISecretProvider? settings = null,
    ILogger<SqlDataSource>? logger = null,
    IDataSourceCredentialResolver? credentials = null, IDataSourceCredentialRejections? rejections = null)
    : IExternalDataSource, IExternalTableSource, IExternalConnectionCheck, IExternalConnectionProbe
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Стеля рядків каталогу за один обхід.</summary>
    /// <remarks>Та сама причина, що й у сусіднього транспорту: каталог читає
    /// людина, і двадцять тисяч рядків у випадному списку — не повнота.</remarks>
    public const int MaxCatalogRows = 20_000;

    /// <summary>Скільки разів повторювати операцію, яка відмовила транзитивно.</summary>
    public const int MaxAttempts = 3;

    /// <summary>Стеля довжини шляху сутності — та сама, що в <c>ext.SourceEntity.EntityPath</c>.</summary>
    public const int MaxSourcePath = 400;

    /// <summary>Базова затримка між спробами; далі подвоюється.</summary>
    public static TimeSpan RetryDelay => TimeSpan.FromSeconds(2);

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>Джерело відмовило в автентифікації — не те саме, що недоступність (<c>H-20</c>).</summary>
    private const string AuthenticationRefused = "ECR-INT-0502";

    /// <summary>
    /// Результат запиту значень не відповідає контракту — мітка не читається або
    /// йде не по черзі (аудит A7). Той самий код, що «тип запиту не виконується»:
    /// обидва — дефект налаштування, який повторенням не минає, тож не <c>0503</c>.
    /// </summary>
    private const string ResultRefused = IExternalDataSource.QueryRefusedCode;

    /// <summary>Ключ запиту каталогу.</summary>
    /// <remarks>
    /// Результат мусить мати колонки <c>Code</c>, <c>DisplayName</c>,
    /// <c>EntityPath</c>, <c>Uom</c>, <c>DataType</c>. Обов'язкова з них лише
    /// <c>Code</c> — решта може бути <c>NULL</c> або бути відсутньою.
    /// </remarks>
    public const string CatalogQueryKey = "Sql:CatalogQuery";

    /// <summary>Ключ запиту значень.</summary>
    /// <remarks>
    /// Параметри — <c>@path</c>, <c>@from</c>, <c>@to</c>; межі напіввідкриті
    /// (<c>@from</c> включно, <c>@to</c> виключно). Колонки результату —
    /// <c>Ts</c>, <c>Val</c> і, за наявності, <c>Uom</c> і <c>Quality</c>.
    /// <para>
    /// ⛔ Рядки — <c>ORDER BY</c> за міткою (неспадно): на цьому стоїть хвіст
    /// обрізаного батча, і адаптер порушення відхиляє (аудит A7). <c>Ts</c> —
    /// <c>datetimeoffset</c> (конвертується в UTC) або дата-час без поясу
    /// (вважається UTC — припущення, див. <c>Timestamp</c>).
    /// </para>
    /// <para>
    /// ⛔ Параметри — справжні <see cref="SqlParameter"/>, а не підстановка в
    /// текст. Сусідній <c>PiSqlClientDataSource</c> змушений підставляти
    /// шаблон і атрибут літералами, бо RTQP не парсить параметр у заголовку
    /// таблиці значень; тут такого обмеження немає, отже й конкатенації немає.
    /// </para>
    /// </remarks>
    public const string ValueQueryKey = "Sql:ValueQuery";

    /// <summary>Ключ запиту складу газу FLERT (<c>D-476</c>) для <see cref="ReadTableAsync(int, string, string, int, CancellationToken)"/>.</summary>
    /// <remarks>
    /// Колонки результату — форма <c>FLERT.dbo.usp_GetAllStreamDataFlattened</c> (72 колонки на локальній копії 11.11: потік, кейс,
    /// 52 значення, вікна дії; поточні й історичні версії). Типового тексту НЕМАЄ; еталонний текст —
    /// <c>EXEC dbo.usp_GetAllStreamDataFlattened;</c> (інструкція встановлення). Власний ключ джерела
    /// <c>Sql:&lt;код&gt;:CompositionQuery</c> перекриває спільний, як і для решти запитів.
    /// </remarks>
    public const string CompositionQueryKey = Application.Registries.Flert.FlertCompositionSchema.QueryKey;

    /// <inheritdoc />
    public ExternalTransport Transport => ExternalTransport.Sql;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(
        int dataSourceId, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(dataSourceId);

        var query = Query(source.Code, CatalogQueryKey);

        await using var connection = await OpenAsync(source, ct).ConfigureAwait(false);

        try
        {
            return await ReadCatalogAsync(connection, query, ct).ConfigureAwait(false);
        }
        catch (SqlException ex) when (!IsTransientSqlFailure(ex) && ex.Number != QueryTimeoutError)
        {
            // ⛔ b14 (AC-3): з'єднання ВІДКРИЛОСЯ, тож це не «недоступне», а запит каталогу (немає об'єкта, прав,
            // синтаксис). Сирий текст джерела — лише в журнал (S3); у тексті винятку — номер і кореляція.
            throw new SourceQueryFailedException(
                IExternalDataSource.QueryRefusedCode,
                $"Запит каталогу SQL-джерела {source.Code} не виконався (помилка SQL Server {ex.Number}, кореляція {LogQueryFailure(source.Code, ex)}); подробиці — в журналі сервера.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.catalogQueryFailed",
                    ["dataSource"] = source.Code,
                });
        }
        catch (SqlException ex) when (ex.Number == QueryTimeoutError)
        {
            // ✎ source-test-categories: тайм-аут запиту каталогу (SqlClient -2) — «timeout», а не «unreachable»: сирий SqlException
            // проба зараховувала до DbException. Сирий текст джерела — лише в InnerException (журнал), не в повідомленні.
            throw new TimeoutException($"Запит каталогу SQL-джерела {source.Code} не вклався в час очікування.", ex);
        }
    }

    /// <summary>Номер «час очікування вичерпано» клієнта SqlClient — тайм-аут, не помилка запиту.</summary>
    private const int QueryTimeoutError = -2;

    /// <summary>Читає каталог відкритим з'єднанням.</summary>
    /// <param name="connection">Відкрите з'єднання.</param>
    /// <param name="query">Текст запиту каталогу.</param>
    /// <param name="ct">Скасування.</param>
    private static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadCatalogAsync(
        SqlConnection connection, string query, CancellationToken ct)
    {
        await using var command = new SqlCommand(query, connection);

        var result = new List<SourceEntityDescriptor>();

        // ⛔ Без SequentialAccess, на відміну від сусіднього транспорту. Там
        // запит свій і порядок колонок відомий; тут запит — конфігурація, тож
        // порядок колонок задає замовник. У послідовному режимі звернення до
        // колонки «назад» кидає виняток, і джерело з колонками в іншому
        // порядку падало б із помилки, що не має нічого спільного з причиною.
        await using var reader = await RetryAsync(
            () => command.ExecuteReaderAsync(ct),
            IsTransientSqlFailure,
            ct).ConfigureAwait(false);

        var columns = Columns(reader);

        while (result.Count < MaxCatalogRows && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var code = Text(reader, columns, "Code");

            if (string.IsNullOrWhiteSpace(code))
            {
                // Рядок без коду створити сутність не може: `ext.SourceEntity`
                // унікальний за `(DataSourceId, Code)`. Пропустити тихо краще,
                // ніж завести сутність із порожнім ключем.
                continue;
            }

            result.Add(new SourceEntityDescriptor(
                code,
                Text(reader, columns, "DisplayName"),
                Text(reader, columns, "EntityPath"),

                // ⚠ Одиниця джерела йде в каталог обов'язково: побачити її
                // треба при налаштуванні, а не через місяць на звірці (ФВ-16.9).
                Text(reader, columns, "Uom"),
                Text(reader, columns, "DataType")));
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Те саме відкриття, що й у збору (<see cref="OpenAsync"/>: політика адреси, каталог, секрет, повтор
    /// транзитивних відмов, автентифікація окремо), і <c>SELECT 1</c> — запит, який не залежить від схеми
    /// замовника. Лише читання (<c>D-44</c>).
    /// </remarks>
    public async Task CheckConnectionAsync(int dataSourceId, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(dataSourceId);

        await using var connection = await OpenAsync(source, ct).ConfigureAwait(false);
        await using var command = new SqlCommand("SELECT 1;", connection);

        await RetryAsync(() => command.ExecuteScalarAsync(ct), IsTransientSqlFailure, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ Лише сирі точки (HSE301 F4, D-172): контракт запиту значень
        // (`ValueQueryKey`) кроку не має, і інтерпольований запит мовчки
        // отримав би сирі рядки. Відмова — ДО джерела й до пошуку запиту.
        if (request.Kind != SourceQueryKind.Raw)
        {
            throw IExternalDataSource.QueryKindNotSupported(request.Kind, Transport);
        }

        var source = await store.FindDataSourceAsync(request.DataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(request.DataSourceId);

        var query = Query(source.Code, ValueQueryKey);

        await using var connection = await OpenAsync(source, ct).ConfigureAwait(false);
        await using var command = new SqlCommand(query, connection);

        // ⛔ Саме параметри. `SourcePath` приходить із конфігурації мапінгу,
        // тобто з бази, і вставлений у текст запиту він був би ін'єкцією з
        // власного сховища — найгіршим її різновидом, бо джерело виглядає
        // довіреним.
        //
        // ⚠ Розмір оголошений СТАЛИЙ (`MaxSourcePath` — стеля
        // `ext.SourceEntity.EntityPath`), а не виведений зі значення: інакше
        // кожна довжина шляху дає серверу джерела власний план запиту.
        // Довший шлях ВІДХИЛЯЄТЬСЯ, а не обрізається: обрізаний шлях — це не
        // помилка, а тиша, бо джерело чесно відповість «такого немає».
        if (request.SourcePath.Length > MaxSourcePath)
        {
            throw new BusinessRuleException(
                SourceUnavailable,
                $"Шлях сутності довший за {MaxSourcePath} символів: збирати за ним не можна.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.sourcePathTooLong",
                    ["dataSource"] = source.Code,
                    ["maxLength"] = MaxSourcePath.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        command.Parameters.Add(new SqlParameter("@path", SqlDbType.NVarChar, MaxSourcePath)
        {
            Value = request.SourcePath,
        });
        command.Parameters.Add(new SqlParameter("@from", SqlDbType.DateTime2) { Value = request.FromUtc });
        command.Parameters.Add(new SqlParameter("@to", SqlDbType.DateTime2) { Value = request.ToUtc });

        var points = new List<SourceDataPoint>();

        // ⛔ Без SequentialAccess — причина та сама, що й у DiscoverAsync:
        // порядок колонок тут належить запитові з конфігурації, а не нам.
        await using var reader = await RetryAsync(
            () => command.ExecuteReaderAsync(ct),
            IsTransientSqlFailure,
            ct).ConfigureAwait(false);

        var columns = Columns(reader);
        DateTime? previous = null;

        while (points.Count < request.MaxPoints && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // ⛔ Рядок із міткою, яку не прочитано, НЕ пропускається (аудит A7).
            // Доти `continue` мовчки відкидав, наприклад, усі рядки з колонкою
            // `datetimeoffset`: батч виходив порожнім і необрізаним, і прогін
            // записував покриття за весь інтервал — дірку, яку наздоганяння
            // вже ніколи не знайде.
            var timestamp = Timestamp(reader, columns, source.Code, request.SourcePath);
            EnsureOrdered(previous, timestamp, source.Code, request.SourcePath);
            previous = timestamp;

            var (numeric, text) = Value(Raw(reader, columns, "Val"));

            points.Add(new SourceDataPoint(
                request.SourcePath,
                timestamp,
                numeric,
                text,
                Text(reader, columns, "Uom"),
                Text(reader, columns, "Quality") ?? "Good"));
        }

        // Повний батч, за яким є ще рядок, означає, що хвіст діапазону лишився
        // непрочитаним — і покриття за нього писати не можна (ER-I-03).
        // ⚠ Порожній батч обрізаним НЕ вважається: із MaxPoints = 0 умова була
        // б істинною завжди, а points[^1] упало б на порожньому списку.
        // ⚠ Про обрізання питаємо НАСТУПНИЙ рядок, а не лічильник: рівно
        // MaxPoints рядків — це прочитаний до кінця інтервал, а не хвіст.
        var truncated = points.Count > 0
                        && points.Count >= request.MaxPoints
                        && await reader.ReadAsync(ct).ConfigureAwait(false);

        if (truncated)
        {
            // ⛔ Хвіст `[остання мітка, ToUtc)` правдивий лише тоді, коли
            // непрочитане лежить ПІЗНІШЕ за прочитане. Порядок префікса
            // перевірено вище; перший непрочитаний рядок перевіряється тут —
            // інакше запит, що впорядкований «майже», оголосив би хвостом
            // інтервал, у якому пропущеної точки немає.
            EnsureOrdered(
                previous, Timestamp(reader, columns, source.Code, request.SourcePath), source.Code, request.SourcePath);
        }

        return new CollectionResult(
            points,
            truncated ? [new TimeInterval(points[^1].Timestamp, request.ToUtc)] : [],
            null);
    }

    /// <summary>Порожній набір параметрів запиту таблиці.</summary>
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>();

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Лише читання: запит іде в транзакції, яка НІКОЛИ не фіксується — явний відкат після читання, а на
    /// будь-якому винятку відкат робить звільнення транзакції. Запит із записом (помилка конфігурації чи
    /// процедура, що раптом почала писати) у джерелі нічого не лишає (<c>D-44</c>, <c>D-476</c>).
    /// <para>
    /// ⚠ Без повтору виконання (лише відкриття з'єднання повторюється, <see cref="OpenAsync"/>): повтор
    /// усередині транзакції після транзитивної відмови працював би на приреченій транзакції. Синк повториться
    /// наступним прогоном, копія тим часом лишається попередньою.
    /// </para>
    /// <para>
    /// ⚠ Без <c>SequentialAccess</c> і з читанням усіх колонок за іменем — порядок колонок задає текст запиту
    /// замовника (як у <see cref="DiscoverAsync"/>).
    /// </para>
    /// </remarks>
    public Task<ExternalTable> ReadTableAsync(
        int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
        => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, NoParameters, maxRows, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ integ-calc-subject: значення — параметри <see cref="SqlCommand"/> (не текст запиту); дата — <c>date</c>, решта —
    /// виведений тип. Решта поведінки та сама: транзакція, яку завжди відкочують.
    /// </remarks>
    public async Task<ExternalTable> ReadTableAsync(
        int dataSourceId,
        string queryKey,
        string? fallbackQuery,
        IReadOnlyDictionary<string, object?> parameters,
        int maxRows,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryKey);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        if (!queryKey.StartsWith("Sql:", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Ключ запиту SQL-джерела має починатися з «Sql:»: {queryKey}.", nameof(queryKey));
        }

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(dataSourceId);

        var query = Query(source.Code, queryKey, fallbackQuery);

        await using var connection = await OpenAsync(source, ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            .ConfigureAwait(false);

        var columns = new List<string>();
        var rows = new List<IReadOnlyList<object?>>();
        var truncated = false;

        await using (var command = new SqlCommand(query, connection, transaction))
        {
            foreach (var (name, value) in parameters)
            {
                var parameter = command.Parameters.AddWithValue("@" + name, value ?? DBNull.Value);
                if (value is DateOnly date)
                {
                    parameter.SqlDbType = SqlDbType.Date;
                    parameter.Value = date.ToDateTime(TimeOnly.MinValue);
                }
            }

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(reader.GetName(i));
            }

            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (rows.Count >= maxRows)
                {
                    truncated = true;
                    break;
                }

                var values = new object?[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(values);
            }
        }

        // ⛔ Відкат, а не фіксація — завжди (див. remarks).
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        return new ExternalTable(columns, rows, truncated);
    }

    /// <summary>Текст запиту: спершу власний запит джерела, далі спільний, далі несекретний запасний викликача.</summary>
    /// <param name="code">Код джерела — щоб FLERT і сусідня SQL-база не ділили один запит.</param>
    /// <param name="key">Ключ запиту.</param>
    /// <param name="fallback">Текст із appsettings викликача (<c>Flert:Sync:CompositionQuery</c>); <c>null</c> — немає.</param>
    /// <remarks>
    /// ⚠ Канал налаштувань тут той самий <see cref="ISecretProvider"/>, що й у
    /// <c>PiSqlClientDataSource</c>. Запит не секрет, і читати його через порт
    /// секретів — не краса; але друга дорога до конфігурації в сусідньому
    /// адаптері коштувала б дорожче за цю незграбність.
    /// </remarks>
    private string Query(string code, string key, string? fallback = null)
    {
        var scoped = key.Insert("Sql:".Length, $"{code}:");

        var configured = settings?.Find(scoped) is { Length: > 0 } own
            ? own
            : settings?.Find(key) is { Length: > 0 } shared
                ? shared
                : fallback;

        if (string.IsNullOrWhiteSpace(configured))
        {
            // ⛔ Не вигадуємо запит. Джерело без нього не «порожнє», а
            // ненаштоване, і сказати це треба ключем, який бракує: інакше
            // налаштування шукають у коді, якого не буде.
            // ⚠ b14 source-test-flert (AC-2/AC-3): тип «не налаштовано», а не просто 0503 — проба з'єднання інакше
            // казала «недоступне»; бракує саме КАТАЛОГУ — проба перевіряє з'єднання (CheckConnectionAsync).
            throw new SourceNotConfiguredException(
                SourceUnavailable,
                $"Джерело {code} не має запиту {scoped} (або спільного {key}): збирати нічим.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.queryNotConfigured",
                    ["dataSource"] = code,
                    ["settingKey"] = scoped,
                },
                catalogOnly: string.Equals(key, CatalogQueryKey, StringComparison.Ordinal));
        }

        return configured;
    }

    /// <summary>
    /// L3-05 (<c>D-279</c>): та сама політика адреси, що й при збереженні джерела, — ще раз перед
    /// з'єднанням.
    /// </summary>
    /// <remarks>
    /// ⛔ Збереження перевіряє лише НОВІ адреси (<c>D-245</c>: наявні джерела ретроспективно не
    /// перевіряються), а ім'я між збереженням і з'єднанням може розв'язатися інакше. Рядок —
    /// нормалізований <see cref="SqlConnectionStringBuilder"/> (синоніми ключів зведені), тож політика
    /// бачить саме те, куди піде клієнт. Пароль ще не підставлено — секрет політику не проходить.
    /// </remarks>
    private static async Task RequireAllowedAddressAsync(string code, string connectionString, CancellationToken ct)
    {
        var verdict = DataSourceEndpointPolicy.CheckSqlClientConnectionString(connectionString);

        if (verdict == EndpointVerdict.Allowed)
        {
            foreach (var host in DataSourceEndpointPolicy.SqlClientHostsOf(connectionString) ?? [])
            {
                if (host.Length == 0 || IPAddress.TryParse(host, out _))
                {
                    continue;
                }

                IPAddress[] resolved;

                try
                {
                    resolved = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // Ім'я не розв'язується — з'єднання впаде саме, своєю зрозумілою помилкою.
                    continue;
                }

                if (DataSourceEndpointPolicy.IsResolvedNameForbidden(resolved, DataSourceEndpointPolicy.IsLinkLocal))
                {
                    verdict = EndpointVerdict.HostForbidden;
                    break;
                }
            }
        }

        if (verdict == EndpointVerdict.Allowed)
        {
            return;
        }

        // ⚠ Відмова називає джерело й вердикт, а не вміст рядка з'єднання.
        // ⚠ b14 (AC-3): «не налаштовано» — адресу відхиляє НАША політика, до джерела ніхто не ходив.
        throw new SourceNotConfiguredException(
            SourceUnavailable,
            $"Адресу джерела {code} відхилено політикою адреси ({verdict}): збір не з'єднується.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0503.endpointForbidden",
                ["dataSource"] = code,
            });
    }

    /// <summary>Відкриває з'єднання під службовим обліковим записом.</summary>
    /// <remarks>
    /// ⛔ Секрет береться <b>за іменем</b> і ніколи з конфігурації (ФВ-6.11,
    /// D-11). Рядок з'єднання з паролем не логується.
    /// </remarks>
    /// <param name="source">Джерело з <c>ext.DataSource</c>.</param>
    /// <param name="ct">Скасування.</param>
    private Task<SqlConnection> OpenAsync(Domain.Entities.External.DataSource source, CancellationToken ct)
    {
        // ⛔ R-03: джерело вже відмовило збереженим паролем — до сервера не йдемо, доки пароль не замінено.
        if (source.CredentialsBlocked)
        {
            throw new CredentialsRejectedException(source.Code);
        }

        return OpenWithAsync(
            source,
            () => source.AuthMode == SourceAuthMode.UserPassword
                ? (credentials ?? throw new CredentialsUnreadableException(source.Code)).Resolve(source)
                : null,
            stored: true,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>⛔ З тіла форми (§13.1): секрет середовища не підставляється, мітка відмови не ставиться.</remarks>
    public async Task ProbeAsync(
        Domain.Entities.External.DataSource spec, ResolvedCredentials? credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);

        await using var connection = await OpenWithAsync(spec, () => credentials, stored: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Рядок з'єднання SqlClient з обліковими даними — ЄДИНА точка підстановки (P-1126-SRCCRED, R-06, R-07, AC-3).
    /// </summary>
    /// <remarks>
    /// ⛔ UserPassword: <c>UserID</c>/<c>Password</c> builder-ом (синоніми <c>UID</c>/<c>PWD</c> він зводить сам),
    /// <c>IntegratedSecurity=false</c>, <c>PersistSecurityInfo=false</c>. Windows — як до змін: секрет середовища в
    /// <c>Password</c>, якщо заданий.
    /// </remarks>
    /// <param name="builder">Розібраний рядок з'єднання (після політики адреси й каталогу).</param>
    /// <param name="credentials">Облікові дані; <c>null</c> — Windows.</param>
    /// <param name="envSecret">Секрет середовища (лише Windows).</param>
    public static string BuildConnectionString(
        SqlConnectionStringBuilder builder, ResolvedCredentials? credentials, string? envSecret)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (credentials is not null)
        {
            builder.IntegratedSecurity = false;
            builder.PersistSecurityInfo = false;
            builder.UserID = credentials.UserName;
            builder.Password = credentials.Password.Reveal();
        }
        else if (envSecret is { Length: > 0 })
        {
            builder.Password = envSecret;
        }

        return builder.ConnectionString;
    }

    private async Task<SqlConnection> OpenWithAsync(
        Domain.Entities.External.DataSource source, Func<ResolvedCredentials?> credentialsOf, bool stored,
        CancellationToken ct)
    {
        SqlConnectionStringBuilder builder;

        try
        {
            builder = new SqlConnectionStringBuilder(source.Endpoint);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            // Зіпсований рядок з'єднання — недоступне джерело з погляду збору,
            // а не необроблений виняток: інакше в журналі прогону лежало б
            // «ArgumentException» без натяку, що правити треба поле Endpoint.
            // ⚠ Значення ключа builder розбирає сам: `Connect Timeout=abc`, `User Instance=0` —
            // FormatException, `Max Pool Size=99999999999` — OverflowException (рев'ю an33d, P3-4).
            // ⚠ b14 (AC-3): «не налаштовано» — лагодити поле Endpoint, а не мережу.
            throw new SourceNotConfiguredException(
                SourceUnavailable,
                // ⛔ SEC (TIER2): без `ex.Message` — текст виняток-парсера йде в
                // `itg.CollectionRun.ErrorMessage` і до клієнта; подробиці — в журнал.
                $"Рядок з'єднання джерела {source.Code} не читається (кореляція {LogConnectionStringBroken(source.Code, ex)}); подробиці — в журналі сервера.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.connectionStringBroken",
                    ["dataSource"] = source.Code,
                });
        }

        await RequireAllowedAddressAsync(source.Code, builder.ConnectionString, ct).ConfigureAwait(false);

        // ⚠ Каталог із конфігурації джерела перекриває той, що в рядку
        // з'єднання: `ext.DataSource.Catalog` — це поле, яке видно в
        // конфігураторі, а `Initial Catalog` усередині рядка — ні.
        if (!string.IsNullOrWhiteSpace(source.Catalog))
        {
            builder.InitialCatalog = source.Catalog;
        }

        // ⛔ R-24: розшифрування — ПІСЛЯ політики адреси. R-05: UserPassword ігнорує секрет середовища.
        var resolved = credentialsOf();
        var envSecret = stored && resolved is null && source.AuthMode == SourceAuthMode.Windows
            ? secrets.Find(source.SecretName)
            : null;
        string?[] known = [resolved?.Password.Reveal(), resolved?.UserName, envSecret];

        var connection = new SqlConnection(BuildConnectionString(builder, resolved, envSecret));

        // Прапорець, а не `catch`: будь-який шлях виходу, що не повернув
        // з'єднання, мусить його закрити — зокрема скасування токена.
        var opened = false;
        try
        {
            await RetryAsync(
                async () => { await connection.OpenAsync(ct).ConfigureAwait(false); return true; },
                IsTransientSqlFailure,
                ct).ConfigureAwait(false);
            opened = true;
            return connection;
        }
        catch (SqlException ex)
        {
            throw await FailOpenAsync(
                source, stored, resolved is not null, [.. ex.Errors.Cast<SqlError>().Select(e => e.Number)], ex.Number, ex, known)
                .ConfigureAwait(false);
        }
        finally
        {
            if (!opened)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Виняток, яким завершується невдале відкриття (шов для тестів: <see cref="SqlException"/> ззовні збірки не
    /// створити). Відмова входу збереженим паролем ставить мітку (R-03, L2, L10).
    /// </summary>
    internal async Task<Exception> FailOpenAsync(
        Domain.Entities.External.DataSource source, bool stored, bool userPassword, IReadOnlyList<int> numbers,
        int number, Exception raw, string?[] known)
    {
        // ⛔ Відмова в автентифікації відділяється від недоступності (`H-20`): без цього неправильний пароль виглядав
        // би як тимчасово недоступна база — збір ішов би в наздоганяння і рапортував успіх.
        if (numbers.Any(IsAuthenticationNumber))
        {
            if (stored && userPassword)
            {
                await SourceCredentialRejection.ReportAsync(rejections, source, log).ConfigureAwait(false);
            }

            return new SourceAuthenticationException(
                AuthenticationRefused,
                $"SQL-джерело {source.Code} не приймає облікові дані (помилка SQL Server {number}, кореляція {LogConnectFailure(source.Code, raw, number, known)}); подробиці — в журналі сервера.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0502.credentialsRefused",
                    ["dataSource"] = source.Code,
                });
        }

        return new BusinessRuleException(
            SourceUnavailable,
            $"SQL-джерело {source.Code} не з'єднується (помилка SQL Server {number}, кореляція {LogConnectFailure(source.Code, raw, number, known)}); подробиці — в журналі сервера.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0503.connectFailed",
                ["dataSource"] = source.Code,
            });
    }

    /// <summary>
    /// Відмови входу: «Login failed» (18456), «not associated with a trusted connection» (18452), обліковий запис
    /// вимкнено (18470), заблоковано (18486), пароль протерміновано (18487), треба змінити (18488) — H2.
    /// </summary>
    /// <remarks>
    /// ⚠ Номер помилки, а не текст: текст залежить від мови сервера, і пошук
    /// підрядка розсипався б на першій же машині з іншою локаллю. ⛔ Усі шість — не транзитивні: повтор лише
    /// наближав би блокування облікового запису.
    /// </remarks>
    private static readonly int[] AuthenticationErrors = [18456, 18452, 18470, 18486, 18487, 18488];

    /// <summary>Чи номер помилки SQL Server — відмова входу.</summary>
    /// <param name="number">Номер помилки.</param>
    internal static bool IsAuthenticationNumber(int number) => Array.IndexOf(AuthenticationErrors, number) >= 0;

    /// <summary>Пише повний виняток у журнал сервера і повертає кореляцію для тексту помилки.</summary>
    /// <remarks>⛔ R-02: у журнал — <see cref="SafeLogException"/>, а не сам виняток (текст драйвера, <c>Errors[]</c>).</remarks>
    private string LogConnectFailure(string sourceCode, Exception error, int number, string?[] secrets)
    {
        var correlationId = SafeErrorText.NewCorrelationId();
        LogConnectFailed(
            log, sourceCode, number, correlationId,
            SafeLogException.Of(error, number.ToString(System.Globalization.CultureInfo.InvariantCulture), secrets));
        return correlationId;
    }

    /// <summary>Те саме для зіпсованого рядка з'єднання (облікових даних тут ще немає; скрабер прибирає пари).</summary>
    private string LogConnectionStringBroken(string sourceCode, Exception error)
    {
        var correlationId = SafeErrorText.NewCorrelationId();
        LogConnectionStringUnreadable(log, sourceCode, correlationId, SafeLogException.Of(error, null));
        return correlationId;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SqlDataSource: джерело {SourceCode} не відкрилось (помилка SQL Server {ErrorNumber}); кореляція {CorrelationId}: {Error}.")]
    private static partial void LogConnectFailed(
        ILogger logger, string sourceCode, int errorNumber, string correlationId, SafeLogException error);

    /// <summary>Те саме для запиту, що впав на відкритому з'єднанні (b14, AC-3).</summary>
    private string LogQueryFailure(string sourceCode, SqlException error)
    {
        var correlationId = SafeErrorText.NewCorrelationId();
        LogQueryFailed(
            log, sourceCode, error.Number, correlationId,
            SafeLogException.Of(error, error.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return correlationId;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SqlDataSource: запит каталогу джерела {SourceCode} не виконався (помилка SQL Server {ErrorNumber}); кореляція {CorrelationId}: {Error}.")]
    private static partial void LogQueryFailed(
        ILogger logger, string sourceCode, int errorNumber, string correlationId, SafeLogException error);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SqlDataSource: рядок з'єднання джерела {SourceCode} не читається; кореляція {CorrelationId}: {Error}.")]
    private static partial void LogConnectionStringUnreadable(
        ILogger logger, string sourceCode, string correlationId, SafeLogException error);

    /// <summary>Чи це відмова саме в автентифікації.</summary>
    /// <param name="error">Виняток клієнта.</param>
    private static bool IsAuthenticationFailure(SqlException error)
    {
        foreach (SqlError item in error.Errors)
        {
            if (IsAuthenticationNumber(item.Number))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Чи можна повторити цю відмову — транзитивна і не про пароль.</summary>
    /// <remarks>
    /// ⛔ Відмова в автентифікації не транзитивна: той самий пароль дасть ту
    /// саму відповідь, а повтор лише подовжить збір на час усіх спроб замість
    /// негайного сигналу, що облікові дані джерела треба поправити.
    /// </remarks>
    /// <param name="ex">Виняток спроби.</param>
    public static bool IsTransientSqlFailure(Exception ex)
        => ex is SqlException sql && sql.IsTransient && !IsAuthenticationFailure(sql);

    /// <summary>
    /// Повторює операцію з експоненційною затримкою.
    /// </summary>
    /// <remarks>
    /// ⚠ Цикл повторюється по суті за сусіднім <c>PiSqlClientDataSource</c>, і
    /// це свідомо. Спільний помічник мусив би жити в одному з двох адаптерів —
    /// тобто цей проєкт посилався б на <c>Ecr.Adapters.PiAf</c>, а це рівно та
    /// залежність, заради усунення якої SQL-джерело й винесене окремо.
    /// <para>
    /// Публічний навмисно: <see cref="SqlException"/> ззовні збірки не
    /// сконструюєш — усі конструктори внутрішні, — тож перевірити сам цикл
    /// можна лише підставним <paramref name="operation"/>.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">Результат операції.</typeparam>
    /// <param name="operation">Операція, яку повторюємо.</param>
    /// <param name="isTransient">Чи варто повторювати саме цей виняток.</param>
    /// <param name="ct">Скасування: під час очікування між спробами теж діє.</param>
    public static async Task<T> RetryAsync<T>(
        Func<Task<T>> operation, Func<Exception, bool> isTransient, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(isTransient);

        var delay = RetryDelay;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxAttempts && !ct.IsCancellationRequested && isTransient(ex))
            {
                // Транзитивна відмова — впаде в затримку й повтор нижче.
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
            delay += delay;
        }
    }

    /// <summary>Імена колонок результату.</summary>
    /// <remarks>
    /// ⚠ Набір читається ОДИН раз на reader, а не питається на кожному рядку:
    /// <c>Uom</c> і <c>Quality</c> необов'язкові, і звернення до відсутньої
    /// колонки — виняток, а не <c>null</c>.
    /// </remarks>
    /// <param name="reader">Відкритий reader.</param>
    private static Dictionary<string, int> Columns(SqlDataReader reader)
    {
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < reader.FieldCount; i++)
        {
            columns[reader.GetName(i)] = i;
        }

        return columns;
    }

    /// <summary>Значення колонки; <c>null</c> — колонки немає або вона порожня.</summary>
    /// <param name="reader">Відкритий reader.</param>
    /// <param name="columns">Набір колонок.</param>
    /// <param name="name">Ім'я колонки.</param>
    private static object? Raw(SqlDataReader reader, Dictionary<string, int> columns, string name)
    {
        if (!columns.TryGetValue(name, out var ordinal) || reader.IsDBNull(ordinal))
        {
            return null;
        }

        return reader.GetValue(ordinal);
    }

    /// <summary>Текстове значення колонки.</summary>
    /// <param name="reader">Відкритий reader.</param>
    /// <param name="columns">Набір колонок.</param>
    /// <param name="name">Ім'я колонки.</param>
    private static string? Text(SqlDataReader reader, Dictionary<string, int> columns, string name)
        => Raw(reader, columns, name) switch
        {
            null => null,
            string text => text,
            var other => other.ToString(),
        };

    /// <summary>Значення точки: число або текст, ніколи обидва.</summary>
    /// <remarks>
    /// ⛔ <c>double</c> із джерела переводиться в <c>decimal</c> тут, на межі, і
    /// далі його немає (D-30). Звітні числа звіряються до копійки, а подвійна
    /// точність дає розбіжність, якої ніхто не може пояснити.
    /// </remarks>
    /// <param name="raw">Значення з reader.</param>
    private static (decimal? Numeric, string? Text) Value(object? raw)
        => raw switch
        {
            null or DBNull => (null, null),
            decimal number => (number, null),
            double number when number is >= (double)decimal.MinValue and <= (double)decimal.MaxValue
                => ((decimal)number, null),
            float number => ((decimal)number, null),
            long number => (number, null),
            int number => (number, null),
            short number => (number, null),
            byte number => (number, null),
            bool flag => (null, flag ? "true" : "false"),
            string text => (null, text),

            // Незнайомий тип не вгадується: текстове подання видно у звіті про
            // збір, підставлений нуль — ні.
            _ => (null, raw.ToString()),
        };

    /// <summary>Мітка часу точки в UTC.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>datetimeoffset</c> — <b>конвертується</b> в UTC через
    /// <see cref="DateTimeOffset.UtcDateTime"/>: пояс записано в самому
    /// значенні, і вгадувати нічого не треба.</item>
    /// <item><c>datetime2</c>, <c>datetime</c>, <c>smalldatetime</c>, <c>date</c>
    /// (приходять як <see cref="DateTime"/> без поясу) — <b>вважаються UTC</b>
    /// (<see cref="DateTime.SpecifyKind"/>, переозначення, а не конвертація).
    /// ⚠ Це ЯВНЕ ПРИПУЩЕННЯ, а не знання (аудит A7). Поля поясу в
    /// <c>ext.DataSource</c> немає, і ні `06-integration.md` §6.5a, ні `B20` не
    /// кажуть, у якому поясі FLERT пише <c>datetime</c>. Воно принаймні
    /// узгоджене: межі <c>@from</c>/<c>@to</c> ідуть у запит теж як UTC
    /// <c>datetime2</c>, тож фільтр і мітки точок живуть в одній шкалі. Якщо
    /// джерело пише місцевий час, увесь ряд буде зсунутий на зсув поясу —
    /// лікується полем поясу джерела або <c>AT TIME ZONE</c> у самому запиті
    /// (тоді колонка стає <c>datetimeoffset</c> і йде першою гілкою).</item>
    /// <item>усе інше, зокрема <c>NULL</c>, рядок, <c>time</c>, — <b>відмова</b>
    /// <c>ECR-INT-0422</c>, а не пропуск рядка: пропущений рядок перетворював
    /// невдалий інтервал на «зібраний повністю».</item>
    /// </list>
    /// </remarks>
    /// <param name="reader">Reader на поточному рядку.</param>
    /// <param name="columns">Набір колонок.</param>
    /// <param name="dataSource">Код джерела — для тексту відмови.</param>
    /// <param name="sourcePath">Шлях сутності — для тексту відмови.</param>
    private static DateTime Timestamp(
        SqlDataReader reader, Dictionary<string, int> columns, string dataSource, string sourcePath)
        => Raw(reader, columns, "Ts") switch
        {
            DateTimeOffset zoned => zoned.UtcDateTime,
            DateTime unzoned => DateTime.SpecifyKind(unzoned, DateTimeKind.Utc),
            var other => throw new BusinessRuleException(
                ResultRefused,
                $"Запит значень джерела {dataSource} для «{sourcePath}» повернув Ts типу "
                + $"{other?.GetType().Name ?? "NULL"}: мітку часу прочитати не можна, інтервал не зібрано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.timestampUnreadable",
                    ["dataSource"] = dataSource,
                    ["sourcePath"] = sourcePath,
                    ["valueType"] = other?.GetType().Name ?? "NULL",
                }),
        };

    /// <summary>Мітки йдуть неспадно — інакше відмова.</summary>
    /// <remarks>
    /// ⛔ Вибрано відмову, а не сортування в пам'яті (аудит A7). Сортування
    /// лагодить лише те, що вже прочитано: при обрізаному батчі непрочитані
    /// рядки невідомі, і хвіст <c>[остання мітка, ToUtc)</c> за невпорядкованого
    /// запиту пропускає точки раніше за цю мітку. А відмова лише на великих
    /// батчах зробила б дефект конфігурації випадковим. Тому контракт один:
    /// запит значень мусить мати <c>ORDER BY</c> за міткою, і порушення видно
    /// на першому ж прогоні з двома рядками не по черзі. Рівні мітки дозволені.
    /// <para>
    /// ⚠ Межа перевірки чесно: вона бачить прочитане плюс ОДИН наступний рядок.
    /// Запит без <c>ORDER BY</c>, що випадково віддав упорядкований префікс,
    /// пройде; гарантію дає лише <c>ORDER BY</c> у самому запиті.
    /// </para>
    /// </remarks>
    /// <param name="previous">Попередня мітка; <c>null</c> — рядок перший.</param>
    /// <param name="current">Поточна мітка.</param>
    /// <param name="dataSource">Код джерела — для тексту відмови.</param>
    /// <param name="sourcePath">Шлях сутності — для тексту відмови.</param>
    private static void EnsureOrdered(DateTime? previous, DateTime current, string dataSource, string sourcePath)
        => SourceRowOrder.EnsureOrdered(previous, current, dataSource, sourcePath);

    /// <summary>Джерела немає або воно вимкнене.</summary>
    /// <param name="dataSourceId">Ідентифікатор із запиту.</param>
    /// <remarks>
    /// ⚠ Ключ несе й цей кидок, хоча кидається результат методу, а не
    /// літеральне <c>throw new …Exception(</c>. Доти храповик локалізації таких
    /// місць не бачив; з 2026-09-23 <c>MessageKeyRatchetTests</c> рахує і
    /// фабрики (<c>BusinessRuleException X(…) =&gt; new(…)</c>), тож ключ тут —
    /// не лише чесність, а й вимога сторожа.
    /// </remarks>
    private static BusinessRuleException Unavailable(int dataSourceId)
        => new(
            SourceUnavailable,
            $"Джерело {dataSourceId} не існує або вимкнене.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0503.sourceMissing",
                ["dataSourceId"] = dataSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
}

using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Читання через PI SQL Client (RTQP) — ODBC.
/// </summary>
/// <remarks>
/// Підтверджені факти: RTQP **у продуктиві** (63 land-процедури читають через
/// нього), він **тільки для читання**, **не потребує Kerberos-делегування** і
/// працює через ODBC, не OLE DB (`D-46`). Це основний транспорт для масового
/// читання історії й довідників.
/// </remarks>
public sealed partial class PiSqlClientDataSource(
    ICollectionStore store, ISecretProvider secrets, ISecretProvider? settings = null,
    ILogger<PiSqlClientDataSource>? logger = null, PiSqlClientOptions? options = null,
    IDataSourceCredentialResolver? credentials = null, IDataSourceCredentialRejections? rejections = null)
    : IExternalDataSource, IWindowBatchSource, IExternalConnectionProbe, IAsyncDisposable, IDisposable
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>✎ pi-sql-local-time: межа ODBC — час драйвера (пояс клієнта) ⇄ UTC адаптера, в одному місці.</summary>
    private readonly PiSqlClientClock clock = new(options);

    /// <inheritdoc />
    public TimeZoneInfo? DriverZone => clock.Zone;

    /// <inheritdoc />
    /// <remarks>fx-pisql-timezone-utc: the client machine zone, in which pre-2026-12-12 rows were stored, though the session is now UTC.</remarks>
    public TimeZoneInfo? LegacyDriverZone => clock.LegacyZone;

    /// <summary>Тайм-аут команди ODBC (D-462); без налаштування — <see cref="PiSqlClientOptions.DefaultCommandTimeoutSeconds"/>.</summary>
    private readonly int commandTimeoutSeconds = options?.CommandTimeoutSeconds is > 0 and var seconds
        ? seconds
        : PiSqlClientOptions.DefaultCommandTimeoutSeconds;

    /// <summary>
    /// D-464: тайм-аут читання подій; без налаштування — <see cref="PiSqlClientOptions.DefaultEventQueryTimeoutSeconds"/>.
    /// </summary>
    private readonly int eventQueryTimeoutSeconds = options?.EventQueryTimeoutSeconds is > 0 and var eventSeconds
        ? eventSeconds
        : PiSqlClientOptions.DefaultEventQueryTimeoutSeconds;

    /// <summary>
    /// SRC-7: розв'язання імені сервера перед з'єднанням (шов для тестів; типово — системний DNS, як у <c>SqlDataSource</c>).
    /// </summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } = Dns.GetHostAddressesAsync;

    /// <summary>SRC-1: драйвери ODBC понад <c>PI SQL Client</c>, дозволені конфігурацією.</summary>
    private readonly IReadOnlyList<string> allowedDrivers = options?.AllowedDrivers ?? [];

    /// <summary>SRC-1: системні DSN, дозволені конфігурацією.</summary>
    private readonly IReadOnlyList<string> allowedDsns = options?.AllowedDsns ?? [];

    /// <summary>Чинний тайм-аут команди тега/каталогу, с (для тестів налаштування).</summary>
    internal int CommandTimeoutSeconds => commandTimeoutSeconds;

    /// <summary>Чинний тайм-аут читання подій, с (D-464; для тестів налаштування).</summary>
    internal int EventQueryTimeoutSeconds => eventQueryTimeoutSeconds;

    /// <summary>Перемикання на запасну адресу при відмові зв'язку з основною (D-462).</summary>
    private EndpointFailover Failover => failover ??= new EndpointFailover(log, nameof(PiSqlClientDataSource));

    private EndpointFailover? failover;

    /// <summary>Роль адреси, що відкрила останнє з'єднання (<c>primary</c>/<c>secondary</c>); для діагностики.</summary>
    internal string? LastServedBy => failover?.LastServedBy;

    /// <summary>
    /// Відкрите з'єднання, що чекає наступного читання того самого джерела (D-462); <c>null</c> — немає.
    /// </summary>
    /// <remarks>
    /// ⛔ Раніше КОЖНА сторінка кожного атрибута відкривала нове з'єднання ODBC (з повторами відкриття) і
    /// перечитувала шаблон елемента — сотні рукостискань RTQP на прогін. Тепер з'єднання живе екземпляр
    /// адаптера (scope задачі) і повертається сюди після УСПІШНОГО читання; читання з помилкою своє з'єднання
    /// закриває (зламане ODBC-з'єднання далі не використовується). Одночасні читання не ділять з'єднання:
    /// хто не взяв вільне — відкриває власне, а «зайве» при поверненні закривається.
    /// ✎ source-test-hang: оренда й повернення — у <see cref="ConnectionSlot{TConnection}"/>; читання, покинуте
    /// викликачем (скасований токен), своє з'єднання не повертає.
    /// </remarks>
    private readonly ConnectionSlot<OdbcConnection> slot = new(static c => c.State == ConnectionState.Open);

    /// <summary>Шаблони елементів, уже знайдені цим екземпляром: (джерело, елемент) → шаблон.</summary>
    /// <remarks>⚠ Лише знайдені однозначно: «немає» і «неоднозначно» перепитуються — їх може виправити людина в AF.</remarks>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int SourceId, string Element), string> templates = new();

    /// <summary>Стеля рядків каталогу за один обхід.</summary>
    /// <remarks>
    /// Каталог читає людина в конфігураторі. Двадцять тисяч атрибутів у
    /// випадному списку — це не повнота, а спосіб зробити список непридатним.
    /// </remarks>
    public const int MaxCatalogRows = 20_000;

    /// <summary>Скільки разів повторювати операцію, яка відмовила транзитивно.</summary>
    /// <remarks>
    /// ⛔ Q-251 (аудит): раніше цього поля не було зовсім — ні відкриття
    /// з'єднання, ні читання не повторювались жодного разу, на відміну від
    /// сусіднього <see cref="PiWebApiDataSource"/>, де саме це правило вже
    /// діяло (`MaxAttempts`). Розбіжність не пояснювалась жодним коментарем
    /// поряд, хоча решта файлу пояснює кожне архітектурне рішення — це був
    /// недогляд, а не свідомий вибір. Значення взято тим самим, що й там: три
    /// спроби, не «поки не вийде» — джерело, яке лежить, від наполегливості
    /// не піднімається.
    /// </remarks>
    public const int MaxAttempts = 3;

    /// <summary>Базова затримка між спробами; далі подвоюється (як у <see cref="PiWebApiDataSource"/>).</summary>
    public static TimeSpan RetryDelay => TimeSpan.FromSeconds(2);

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>Джерело відмовило в автентифікації — не те саме, що недоступність (<c>H-20</c>).</summary>
    private const string AuthenticationRefused = "ECR-INT-0502";

    /// <summary>
    /// Каталог елементів і атрибутів AF.
    /// </summary>
    /// <remarks>
    /// ⚠ Імена об'єктів звірені з експортом чинного рішення
    /// (<c>ECR_01_Air_PISqlClientExportedObjects.sql</c>): саме
    /// <c>[Master].[Element].[Element]</c> і <c>[Master].[Element].[Attribute]</c>,
    /// а не вигадані за аналогією. Колонки <c>UnitOfMeasure</c> і
    /// <c>ValueType</c> звірені додатково з офіційною AVEVA PI SQL DAS
    /// (RTQP Engine) Reference, Element schema
    /// (<c>docs.aveva.com/bundle/pi-sql-data-access-server-rtqp-engine/page/1016070.html</c>,
    /// станом на 2026-03-12): раніше тут стояли неіснуючі <c>UOM</c> і
    /// <c>Type</c> (`Q-197`).
    /// </remarks>
    public const string DefaultCatalogQuery = """
        SELECT e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        ORDER BY e.Name, a.Name
        """;

    /// <summary>Ключ конфігурації, яким запит каталогу можна перевизначити.</summary>
    /// <remarks>
    /// ⚠ Запити винесені в **налаштування** (`P-11`). Імена об'єктів
    /// <c>[Master].[Element].[Attribute]</c> звірені як з експортом чинного
    /// рішення, так і з офіційною схемою (`Q-197`) — живого PI SQL Client у
    /// контурі розробки все ще немає, але саму назву колонки перевіряти вже
    /// не потрібно. Ключ конфігурації лишається на випадок, якщо в NCOC
    /// встановлена версія RTQP Engine, де база все ж розходиться.
    /// </remarks>
    public const string CatalogQueryKey = "PiSqlClient:CatalogQuery";

    /// <summary>Ключ конфігурації для запиту шаблона елемента.</summary>
    public const string TemplateQueryKey = "PiSqlClient:TemplateQuery";

    /// <summary>Ключ конфігурації для запиту значень.</summary>
    /// <remarks>
    /// ⚠ У шаблоні запиту доступні два заповнювачі: <c>{template}</c> і
    /// <c>{attribute}</c>. Обидва підставляються **літералами** — RTQP
    /// вимагає їх такими в заголовку таблиці значень, і параметр там не
    /// парситься. Часові межі й ім'я елемента лишаються звичайними
    /// параметрами <c>?</c>.
    /// </remarks>
    public const string ValueQueryKey = "PiSqlClient:ValueQuery";

    /// <summary>Шаблон елемента: потрібен, бо табличну функцію значень ним параметризують.</summary>
    public const string DefaultTemplateQuery = """
        SELECT e.Template AS Template
        FROM [Master].[Element].[Element] e
        WHERE e.Name = ?
        """;

    /// <inheritdoc />
    public ExternalTransport Transport => ExternalTransport.PiSqlClient;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(
        int dataSourceId, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        // ⛔ source-test-hang: каталог — це й перевірка з'єднання: завжди НОВЕ з'єднання, а не вільне з оренди —
        // перевірка має перевіряти мережу зараз, а не сокет, відкритий до обриву.
        // ✎ fx-source-test-orphans AC-3: DiscoverAsync PI SQL Client кличе лише перевірка з'єднання; перегляд каталогу
        // іде BrowseAsync/AttributesAsync (PiAfCatalogReader бере їх для IHierarchicalCatalogSource) з'єднанням з оренди.
        return await WithConnectionAsync(source, connection => ReadCatalogAsync(connection, source, ct), ct, fresh: true)
            .ConfigureAwait(false);
    }

    /// <summary>Каталог елементів і атрибутів відкритим з'єднанням (D-464: з'єднання — з оренди).</summary>
    private async Task<IReadOnlyList<SourceEntityDescriptor>> ReadCatalogAsync(
        OdbcConnection connection, Domain.Entities.External.DataSource source, CancellationToken ct)
    {
        using var command = NewCommand(connection);
        command.CommandText = Query(source.Code, CatalogQueryKey, DefaultCatalogQuery);

        var result = new List<SourceEntityDescriptor>();

        // ⚠ Потоково через reader, не ToList() над усім: каталог AF — це
        // десятки тисяч рядків, і матеріалізація його в пам'ять коштує більше,
        // ніж усе читання разом.
        using var reader = await ExecuteAsync(command, CommandBehavior.SequentialAccess, ct)
            .ConfigureAwait(false);

        // ⚠ `ElementId` (GUID елемента, S1) — необов'язкова: запит каталогу
        // перевизначається налаштуванням, і текст без неї мусить працювати як досі.
        var hasElementId = Enumerable.Range(0, reader.FieldCount)
            .Any(i => string.Equals(reader.GetName(i), "ElementId", StringComparison.OrdinalIgnoreCase));

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (result.Count >= MaxCatalogRows)
            {
                // The person sees a mark that the catalogue goes on, as on a cut level of the tree.
                result.Add(PiAfCatalogReader.TruncatedMarker(result.Count));
                break;
            }

            var element = reader["ElementName"] as string ?? string.Empty;
            var attribute = reader["AttributeName"] as string ?? string.Empty;

            // Порядок звернень — порядок колонок: під SequentialAccess назад не можна.
            var uom = reader["Uom"] as string;
            var dataType = reader["DataType"] as string;
            var elementId = hasElementId ? reader["ElementId"] : null;

            result.Add(new SourceEntityDescriptor(
                $"{element}|{attribute}",
                attribute,
                element,

                // ⚠ Одиниця йде в каталог обов'язково: побачити її треба вже
                // при налаштуванні, а не через місяць на звірці (ФВ-16.9).
                uom,
                dataType,
                elementId is null or DBNull ? null : Convert.ToString(elementId, CultureInfo.InvariantCulture)));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Kind is not (SourceQueryKind.Raw or SourceQueryKind.Interpolated))
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.Kind, "Невідомий тип запиту.");
        }

        if (request.Kind == SourceQueryKind.Interpolated && !(request.Step > TimeSpan.Zero))
        {
            throw new ArgumentException("Інтерпольований запит потребує додатного кроку.", nameof(request));
        }

        var source = await store.FindDataSourceAsync(request.DataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(
                         $"Джерело {request.DataSourceId} не існує або вимкнене.", request.DataSourceId);
        return await ReadKnownAsync(source, request, ct).ConfigureAwait(false);
    }

    /// <summary>Points of one attribute from a source that is known already; several may be read at once, each over a connection of its own.</summary>
    private async Task<CollectionResult> ReadKnownAsync(
        Domain.Entities.External.DataSource source, CollectionRequest request, CancellationToken ct)
    {
        // ⛔ Тип запиту перевіряється ДО з'єднання: без налаштованого тексту
        // інтерпольований запит не підміняється сирим (V-3, D-172). Запис джерела
        // читається раніше — ключ запиту буває власним у кожного джерела (<see cref="ScopedKey"/>).
        var queryText = request.Kind == SourceQueryKind.Interpolated
            ? ConfiguredOrRefuse(source.Code, InterpolatedQueryKey, request.Kind.ToString())
            : null;

        var (element, attribute) = Split(request.SourcePath);

        var result = await WithConnectionAsync(
                source,
                connection => ReadPageAsync(connection, source, request, queryText, element, attribute, ct),
                ct)
            .ConfigureAwait(false);

        // ✎ Аудит 31.10 (G5): відповідь запасної адреси — не доказ відсутності точок (видалення зниклих — збирач).
        return result with { ServedBySecondary = Failover.IsOnSecondary(source.Id) };
    }

    /// <summary>Одна сторінка значень атрибута відкритим з'єднанням (D-462: з'єднання — з оренди).</summary>
    private async Task<CollectionResult> ReadPageAsync(
        OdbcConnection connection,
        Domain.Entities.External.DataSource source,
        CollectionRequest request,
        string? queryText,
        string element,
        string attribute,
        CancellationToken ct)
    {
        // ✎ all1217-pi-data-flow: з ID елемента — шаблон за ID (кеш прогону) і фільтр `e.ID = ?` (PiSqlClientElementIds).
        var byId = ByIdValueText(queryText ?? Query(source.Code, ValueQueryKey, DefaultValueQuery), request.ElementId) is not null
            ? request.ElementId
            : null;

        string? template;
        if (byId is not null)
        {
            template = await TemplateByIdAsync(connection, source, byId, request.SourcePath, ct).ConfigureAwait(false);
        }
        else if (!templates.TryGetValue((source.Id, element), out template))
        {
            var lookup = await TemplateAsync(connection, source.Code, element, ct).ConfigureAwait(false);

            // Елемента за таким іменем немає — відмова шляху, не порожній результат: той записав би покриття за
            // інтервал, у якому даних не буде ніколи (fx-pi-sync-int0503).
            template = RequireTemplate(lookup, source.Code, request.SourcePath);
            templates[(source.Id, element)] = template;
        }

        using var command = NewCommand(connection);
        var text = queryText is null
            ? ValueQuery(source.Code, template, attribute)
            : Fill(queryText, template, attribute);
        command.CommandText = ByIdValueText(text, byId) ?? text;
        command.Parameters.Add(byId is null
            ? new OdbcParameter("element", OdbcType.NVarChar) { Value = element }
            : ElementIdParameter(byId));
        command.Parameters.Add(clock.Parameter("from", request.FromUtc));
        command.Parameters.Add(clock.Parameter("to", request.ToUtc));

        if (request.Kind == SourceQueryKind.Interpolated)
        {
            // Крок — секундами: так його отримує текст запиту з налаштування
            // (наш контракт, як Ts/Val/Uom; форму RTQP задає сам текст).
            command.Parameters.Add(new OdbcParameter("step", OdbcType.Double)
            {
                Value = request.Step!.Value.TotalSeconds,
            });
        }

        // ⛔ Q-251: те саме читання, що йшло без жодного повтору — разовий
        // таймаут RTQP під навантаженням одразу провалював увесь інтервал.
        using var reader = await RetryAsync(
            () => ExecuteAsync(command, CommandBehavior.SequentialAccess, ct),
            IsTransientOdbcFailure,
            ct).ConfigureAwait(false);

        var points = await ReadSourcePointsAsync(reader, source.Code, request.SourcePath, request.MaxPoints, ct)
            .ConfigureAwait(false);

        // Повний батч означає, що хвіст діапазону лишився непрочитаним —
        // і покриття за нього писати не можна.
        // ⚠ Порожній батч НЕ вважається обрізаним: із MaxPoints = 0 умова
        // «набрали стелю» була б істинною завжди, і points[^1] упало б на
        // порожньому списку — на діапазоні, у якому просто немає даних.
        var truncated = points.Count > 0 && points.Count >= request.MaxPoints;

        return new CollectionResult(
            points,
            truncated ? [new TimeInterval(points[^1].Timestamp, request.ToUtc)] : [],
            null);
    }

    /// <summary>
    /// Вікно: summary на сервері, якщо налаштовано <see cref="SummaryQueryKey"/>;
    /// інакше — типова локальна згортка сирих точок (<see cref="WindowFold"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Типового тексту summary-запиту немає і не буде (V-3, <c>D-172</c>): імена
    /// табличних функцій RTQP для summary в репозиторії не підтверджені, а
    /// вигаданий дефолт виглядав би робочим налаштуванням. Текст звіряється з
    /// AVEVA PI SQL DAS (RTQP Engine) Reference процедурою <c>Q-197</c>.
    /// <para>
    /// Контракт тексту: заповнювачі <c>{template}</c>, <c>{attribute}</c>,
    /// <c>{summary}</c> (<c>Total</c>/<c>Average</c>/<c>Minimum</c>/<c>Maximum</c>/<c>Count</c>)
    /// — літералами; параметри <c>?</c> — елемент, від, до. Один рядок: <c>Val</c>,
    /// необов'язкові <c>Uom</c>, <c>PercentGood</c>, <c>PointCount</c>.
    /// ⚠ <c>Val</c> для <c>Total</c> — в «одиниця × секунда», як у локальної згортки.
    /// PI Total за замовчуванням рахує «за добу»; поправка — справа тексту запиту,
    /// інакше число завищене в 86 400 разів і правдоподібне (HQ-16).
    /// </para>
    /// </remarks>
    /// <param name="request">Вікно.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Запис джерела — до вибору шляху: summary-запит теж буває власним у джерела.
        var source = await store.FindDataSourceAsync(request.DataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(
                         $"Джерело {request.DataSourceId} не існує або вимкнене.", request.DataSourceId);

        var configured = ConfiguredQuery(settings, source.Code, SummaryQueryKey);
        if (configured is null)
        {
            return await WindowFold.FromRawAsync(this, request, ct).ConfigureAwait(false);
        }

        return await ReadSummaryAsync(source, request, configured, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// With a summary query of the site the source folds each window itself, so there is a question for each different window; without it a tag is
    /// one question, whatever the number of windows.
    /// </remarks>
    public Task<IReadOnlyList<WindowReadItem>> ReadWindowsAsync(
        Domain.Entities.External.DataSource source, IReadOnlyList<WindowRequest> requests, int atOnce, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ConfiguredQuery(settings, source.Code, SummaryQueryKey) is { } configured
            ? WindowQuestions.FoldedBySourceAsync((request, token) => ReadSummaryAsync(source, request, configured, token), requests, atOnce, ct)
            : WindowQuestions.FoldedHereAsync((request, token) => ReadKnownAsync(source, request, token), requests, atOnce, ct);
    }

    /// <summary>One window folded by the source with the query of the site.</summary>
    private async Task<WindowResult> ReadSummaryAsync(
        Domain.Entities.External.DataSource source, WindowRequest request, string configured, CancellationToken ct)
    {
        if (request.ToUtc <= request.FromUtc)
        {
            throw new ArgumentException("Вікно порожнє або перевернуте.", nameof(request));
        }

        var (element, attribute) = Split(request.SourcePath);

        // ✎ all1217-pi-data-flow: ID — явний (сутність з визначеним ID) або з адреси «ім'я{ID}»; без фільтра `e.Name = ?` у
        // тексті summary — за іменем повністю.
        var elementId = RequestElementId(request.ElementId, request.SourcePath);
        var byId = ByIdValueText(configured, elementId) is not null ? elementId : null;

        return await WithConnectionAsync(
                source,
                connection => ReadSummaryAsync(connection, source, request, configured, element, byId, attribute, ct),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Summary вікна відкритим з'єднанням (D-464: з'єднання — з оренди).</summary>
    private async Task<WindowResult> ReadSummaryAsync(
        OdbcConnection connection,
        Domain.Entities.External.DataSource source,
        WindowRequest request,
        string configured,
        string element,
        string? elementId,
        string attribute,
        CancellationToken ct)
    {
        var lookup = elementId is null
            ? await TemplateAsync(connection, source.Code, element, ct).ConfigureAwait(false)
            : await TemplateLookupByIdAsync(connection, source, elementId, ct).ConfigureAwait(false);

        // Те саме правило, що й у сторінці збору: відсутній елемент — відмова шляху `0404` (fx-pi-sync-int0503).
        var template = RequireTemplate(lookup, source.Code, request.SourcePath);

        using var command = NewCommand(connection);
        var (text, elementParameter) = ElementFilterCommand(SummaryQuery(configured, template, attribute, request.Summary), element, elementId);
        command.CommandText = text;
        command.Parameters.Add(elementParameter);
        command.Parameters.Add(clock.Parameter("from", request.FromUtc));
        command.Parameters.Add(clock.Parameter("to", request.ToUtc));

        using var reader = await RetryAsync(
            () => ExecuteAsync(command, CommandBehavior.SingleRow, ct),
            IsTransientOdbcFailure,
            ct).ConfigureAwait(false);

        if (!await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            return new WindowResult(null, null, 0, null, WindowComputedBy.Server, [], null);
        }

        var row = Row(reader);
        var (value, _) = Value(Column(row, "Val"));

        return new WindowResult(
            value,
            Column(row, "Uom") as string,
            Value(Column(row, "PointCount")).Numeric is { } count ? (int)count : 0,
            Value(Column(row, "PercentGood")).Numeric,
            WindowComputedBy.Server,
            [],
            null);
    }

    /// <summary>Ключ інтерпольованого запиту (HSE301 §4.3). Типового тексту немає.</summary>
    /// <remarks>
    /// Заповнювачі <c>{template}</c>, <c>{attribute}</c> — літералами, як у
    /// <see cref="ValueQueryKey"/>; параметри <c>?</c> — елемент, від, до, крок
    /// (секунди). Результат — ті самі колонки, що в сирого: <c>Ts</c>, <c>Val</c>,
    /// <c>Uom</c>, необов'язкова <c>Quality</c>.
    /// </remarks>
    public const string InterpolatedQueryKey = "PiSqlClient:InterpolatedQuery";

    /// <summary>Ключ summary-запиту вікна (HSE301 §4.3). Типового тексту немає.</summary>
    public const string SummaryQueryKey = "PiSqlClient:SummaryQuery";

    /// <summary>
    /// Текст запиту з налаштування (спершу ключ джерела, далі спільний — <see cref="ConfiguredQuery"/>)
    /// або відмова <c>ECR-INT-0422</c> <c>.queryKindNotConfigured</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Рішення людини 2026-09-29 («ми можемо звертатися до різних баз на одному AF-сервері»):
    /// ключ джерела — для КОЖНОГО запиту, не лише подій. <c>configKey</c> тут — обидва ключі
    /// через « / »: наявний текст сіду <c>.queryKindNotConfigured</c> («set {configKey}») тоді
    /// радить те саме, що перевірялось, без зміни тексту ключа.
    /// </remarks>
    /// <param name="dataSourceCode">Код джерела.</param>
    /// <param name="key">Спільний ключ.</param>
    /// <param name="kind">Тип запиту — для відмови.</param>
    private string ConfiguredOrRefuse(string dataSourceCode, string key, string kind)
        => ConfiguredQuery(settings, dataSourceCode, key)
           ?? throw NotConfigured(
               dataSourceCode, key, kind, "err.ECR-INT-0422.queryKindNotConfigured",
               $"{ScopedKey(dataSourceCode, key)} / {key}");

    /// <summary>
    /// Відмова «запит не налаштовано» — одна форма параметрів для всіх запитів PI SQL Client:
    /// <c>queryKind</c>, <c>dataSource</c>, <c>sourceConfigKey</c>, <c>sharedConfigKey</c>, <c>configKey</c>.
    /// </summary>
    /// <remarks>
    /// <c>configKey</c> — заповнювач тексту сіду свого <c>messageKey</c>: для
    /// <c>.queryKindNotConfigured</c> («set {configKey}») — обидва ключі через « / »; для
    /// <c>.eventQueryNotConfigured</c> («set {sourceConfigKey} (or the shared {configKey})») — спільний.
    /// </remarks>
    private static BusinessRuleException NotConfigured(
        string dataSourceCode, string key, string kind, string messageKey, string configKey)
    {
        var own = ScopedKey(dataSourceCode, key);

        return new BusinessRuleException(
            IExternalDataSource.QueryRefusedCode,
            $"Запит типу {kind} для джерела {dataSourceCode} не налаштовано: немає ні {own}, ні {key}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = messageKey,
                ["queryKind"] = kind,
                ["dataSource"] = dataSourceCode,
                ["sourceConfigKey"] = own,
                ["sharedConfigKey"] = key,
                ["configKey"] = configKey,
            });
    }

    /// <summary>Ключ запиту поточного значення атрибута (S1, FEATURE-REGISTRY-SYNC). Типового тексту немає.</summary>
    /// <remarks>
    /// ⛔ Типового тексту немає з тієї ж причини, що в <see cref="InterpolatedQueryKey"/>
    /// (V-3): таблична функція RTQP для «snapshot» атрибута в репозиторії не
    /// підтверджена, а вигаданий дефолт виглядав би робочим налаштуванням.
    /// <para>
    /// Контракт тексту: заповнювачі <c>{template}</c>, <c>{attribute}</c> —
    /// літералами; один параметр <c>?</c> — ім'я елемента. Перший рядок
    /// результату: <c>Ts</c>, <c>Val</c>, необов'язкові <c>Uom</c>, <c>Quality</c>
    /// (як у <see cref="ReadPointsAsync"/>). Порожній результат — відмова шляху
    /// <c>ECR-INT-0503</c> <c>.currentValueUnreadable</c>, не «нуль».
    /// </para>
    /// </remarks>
    public const string CurrentValueQueryKey = "PiSqlClient:CurrentValueQuery";

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Без <see cref="CurrentValueQueryKey"/> — відмова <c>ECR-INT-0422</c>
    /// <c>.queryKindNotConfigured</c> ДО з'єднання (як інтерпольований запит, F4).
    /// Елемента немає — відмова шляху <c>ECR-INT-0404</c>, решта читається далі.
    /// </remarks>
    public async Task<CurrentValuesResult> ReadCurrentAsync(
        int dataSourceId, IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        var queryText = ConfiguredOrRefuse(source.Code, CurrentValueQueryKey, "CurrentValue");

        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    // ✎ all1217-pi-data-flow: адреса «ім'я{ID}» (перелік елементів) — шаблон і значення за ID, якщо текст
                    // запиту фільтрує `e.Name = ?`; інакше — за іменем, як раніше (неоднозначне ім'я — відмова шляху).
                    var byId = ByIdValueText(queryText, "id") is not null;
                    if (byId)
                    {
                        await PrimePathsAsync(connection, source, paths, ct).ConfigureAwait(false);
                    }

                    return await ReadCurrentPathsAsync(
                            paths,
                            (element, id) => byId && id is not null
                                ? TemplateLookupByIdAsync(connection, source, id, ct)
                                : TemplateAsync(connection, source.Code, element, ct),
                            (path, element, id, template, attribute) => ReadCurrentPointAsync(
                                connection, source.Code, queryText, path, element, byId ? id : null, template, attribute, ct))
                        .ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Поточні значення шляхів «елемент|атрибут»: шаблон — раз на елемент, значення — раз на шлях.</summary>
    /// <param name="paths">Шляхи.</param>
    /// <param name="templateOf">Пошук шаблона елемента (ім'я, ID з адреси або <c>null</c>): знайдено / немає / ім'я неоднозначне.</param>
    /// <param name="pointOf">Поточна точка (шлях, елемент, ID, шаблон, атрибут); <c>null</c> — не прочиталась.</param>
    /// <remarks>
    /// ⛔ L4-09: шаблон елемента перечитувався на КОЖЕН атрибут — два запити RTQP на пару, тобто на
    /// довіднику з десятком атрибутів удесятеро більше звернень до PI, ніж треба. Кеш — у межах виклику:
    /// між викликами шаблон елемента може змінитися.
    /// </remarks>
    internal static async Task<CurrentValuesResult> ReadCurrentPathsAsync(
        IReadOnlyCollection<string> paths,
        Func<string, string?, Task<TemplateLookup>> templateOf,
        Func<string, string, string?, string, string, Task<SourceDataPoint?>> pointOf)
    {
        var values = new List<SourceDataPoint>();
        var failures = new List<CurrentValueFailure>();
        var templates = new Dictionary<(string Element, string? Id), TemplateLookup>();

        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal))
        {
            var (element, attribute) = Split(path);

            // ✎ all1217-pi-data-flow: ID з адреси «ім'я{ID}» — однойменні елементи різні, кеш шаблону — на (ім'я, ID).
            var id = RequestElementId(null, path);
            if (!templates.TryGetValue((element, id), out var lookup))
            {
                lookup = await templateOf(element, id).ConfigureAwait(false);
                templates[(element, id)] = lookup;
            }

            // ⛔ L4-10: однакове ім'я в різних гілках AF — значення, прочитане за ним, може бути чужим.
            // Відмова шляху, а не «перший за порядком»; решта шляхів читається далі.
            if (lookup.Ambiguous)
            {
                failures.Add(new CurrentValueFailure(
                    path, IExternalDataSource.QueryRefusedCode, ElementNameAmbiguousKey));
                continue;
            }

            var template = lookup.Template;

            if (template is null)
            {
                failures.Add(new CurrentValueFailure(path, "ECR-INT-0404", "err.ECR-INT-0404.sourcePathNotFound"));
                continue;
            }

            var point = await pointOf(path, element, id, template, attribute).ConfigureAwait(false);

            if (point is null)
            {
                failures.Add(new CurrentValueFailure(path, SourceUnavailable, "err.ECR-INT-0503.currentValueUnreadable"));
            }
            else
            {
                values.Add(point);
            }
        }

        return new CurrentValuesResult(values, failures);
    }

    /// <summary>Перший рядок запиту поточного значення; <c>null</c> — порожньо чи мітка нечитабельна.</summary>
    private async Task<SourceDataPoint?> ReadCurrentPointAsync(
        OdbcConnection connection,
        string dataSourceCode,
        string queryText,
        string path,
        string element,
        string? elementId,
        string template,
        string attribute,
        CancellationToken ct)
    {
        using var command = NewCommand(connection);
        var (text, elementParameter) = ElementFilterCommand(Fill(queryText, template, attribute), element, elementId);
        command.CommandText = text;
        command.Parameters.Add(elementParameter);

        using var reader = await RetryAsync(
            () => ExecuteAsync(command, CommandBehavior.SingleRow, ct),
            IsTransientOdbcFailure,
            ct).ConfigureAwait(false);

        try
        {
            return (await ReadSourcePointsAsync(reader, dataSourceCode, path, 1, ct).ConfigureAwait(false))
                .FirstOrDefault();
        }
        catch (BusinessRuleException refused) when (IsTimestampRefusal(refused))
        {
            // Поточне значення з нечитабельною міткою — відмова ШЛЯХУ, як і
            // до F4e (тоді рядок мовчки пропускався і шлях так само ставав
            // `.currentValueUnreadable`), а не відмова всього знімка.
            return null;
        }
    }

    /// <summary>Ключ запиту подій (HSE301 §4.7.2). Типового тексту немає.</summary>
    /// <remarks>
    /// ⛔ Типового тексту немає (V-3): імена RTQP-об'єктів подій факела в
    /// репозиторії не підтверджені. Без ключа — <c>ECR-INT-0422</c>
    /// <c>.eventQueryNotConfigured</c>, не порожній список.
    /// <para>
    /// Контракт тексту: заповнювач <c>{template}</c> — літералом
    /// (<see cref="Literal"/>); параметри <c>?</c> — від і до, UTC (події, що
    /// перетинають <c>[від, до)</c>, — справа тексту). Результат — довга форма,
    /// рядок на атрибут: <c>EventId</c>, <c>StartTime</c> (обов'язкові),
    /// <c>EventName</c>, <c>Template</c>, <c>EndTime</c>, <c>Modified</c>,
    /// <c>PrimaryElement</c>, <c>ParentId</c>, <c>AttrScope</c> (<c>E</c>/<c>P</c>),
    /// <c>AttrName</c>, <c>AttrValue</c>, <c>AttrUom</c>. Подія без атрибутів —
    /// рядок з <c>AttrName = NULL</c>. Рядки однієї події — поспіль
    /// (<c>ORDER BY StartTime, EventId</c>): стеля рахує події (<see cref="SourceEventFolder"/>).
    /// </para>
    /// </remarks>
    public const string EventQueryKey = "PiSqlClient:EventQuery";

    /// <summary>Ключ запиту каталогу шаблонів подій. Типового тексту немає.</summary>
    /// <remarks>
    /// Результат: <c>Template</c>, необов'язкові <c>AttrScope</c>, <c>AttrName</c>,
    /// <c>AttrUom</c>, <c>AttrType</c>; шаблон без атрибутів — рядок з <c>AttrName = NULL</c>.
    /// </remarks>
    public const string EventTemplateQueryKey = "PiSqlClient:EventTemplateQuery";

    /// <inheritdoc />
    /// <remarks>
    /// Шаблону елемента не потребує (на відміну від <see cref="ReadAsync"/>):
    /// шаблон подій приходить у запиті. Без <see cref="EventQueryKey"/> — власного
    /// ключа джерела чи спільного — відмова <c>ECR-INT-0422</c> до з'єднання.
    /// </remarks>
    public async Task<SourceEventResult> ReadEventsAsync(SourceEventQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Template, nameof(query));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(query.MaxEvents, nameof(query));

        var from = AsUtc(query.FromUtc);
        var to = AsUtc(query.ToUtc);
        if (to <= from)
        {
            throw new ArgumentException("Вікно подій порожнє або перевернуте.", nameof(query));
        }

        var source = await store.FindDataSourceAsync(query.DataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {query.DataSourceId} не існує або вимкнене.", query.DataSourceId);

        // ✎ integ-pi-source-wizard lane 3: сутність з ролями колонок читається за ролями (вʼюха / запит / шаблон).
        if (query.Roles is { } roles)
        {
            return await ReadRoleEventsAsync(source, query, roles, from, to, ct).ConfigureAwait(false);
        }

        // PI-FLOW-C2: вʼюха — завжди з вʼюхи; шаблон подій без налаштованого запиту подій — запитом за шаблоном.
        if (ReadsEventRows(query, source.Code))
        {
            return await ReadEventRowsFromViewOrTemplateAsync(source, query, from, to, ct).ConfigureAwait(false);
        }

        var text = EventQueryOrRefuse(EventQueryKey, IExternalDataSource.EventQueryKind, source.Code);

        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    // ⛔ D-464: власний тайм-аут читання подій (`PiSqlClient:EventQueryTimeoutSeconds`, типово 300 с):
                    // повна звірка річного періоду — один запит на весь рік, і 60 с сторінки тега для нього замало.
                    using var command = NewCommand(connection, eventQueryTimeoutSeconds);
                    command.CommandText = EventQuery(text, query.Template);
                    command.Parameters.Add(clock.Parameter("from", from));
                    command.Parameters.Add(clock.Parameter("to", to));

                    using var reader = await RetryAsync(
                        () => ExecuteAsync(command, CommandBehavior.SequentialAccess, ct),
                        IsTransientOdbcFailure,
                        ct).ConfigureAwait(false);

                    return await ReadEventRowsAsync(reader, source.Code, query.Template, query.MaxEvents, query.Attributes, ct)
                        .ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEventTemplate>> DiscoverEventTemplatesAsync(
        int dataSourceId, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        var text = EventQueryOrRefuse(EventTemplateQueryKey, IExternalDataSource.EventTemplateQueryKind, source.Code);

        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    using var command = NewCommand(connection);
                    command.CommandText = text;

                    using var reader = await RetryAsync(
                        () => ExecuteAsync(command, CommandBehavior.SequentialAccess, ct),
                        IsTransientOdbcFailure,
                        ct).ConfigureAwait(false);

                    return await ReadEventTemplatesAsync(reader, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Події з результату запиту подій (контракт колонок — <see cref="EventQueryKey"/>).</summary>
    /// <remarks>
    /// Час — правилом <see cref="EventTime"/>: <c>StartTime</c> обов'язковий, <c>EndTime</c>
    /// і <c>Modified</c> можуть бути <c>NULL</c>; нечитабельний тип — відмова
    /// <c>.eventTimestampUnreadable</c>, рядок без <c>EventId</c> — <c>.eventIdMissing</c>
    /// (обидві <c>ECR-INT-0422</c>). Публічний для тестів: <c>OdbcDataReader</c> ззовні не зробиш.
    /// </remarks>
    /// <param name="reader">Відкритий результат запиту.</param>
    /// <param name="dataSource">Код джерела — для тексту відмови.</param>
    /// <param name="template">Шаблон запиту.</param>
    /// <param name="maxEvents">Стеля подій.</param>
    /// <param name="attributes">Які атрибути лишити; порожньо — усі.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<SourceEventResult> ReadEventRowsAsync(
        DbDataReader reader,
        string dataSource,
        string template,
        int maxEvents,
        IReadOnlyCollection<SourceEventAttributeRef>? attributes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var folder = new SourceEventFolder(template, maxEvents, attributes);

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            var row = Row(reader);
            var id = Text(Column(row, "EventId"));
            if (string.IsNullOrWhiteSpace(id))
            {
                // Без ідентифікатора подію не зв'язати з рядком документа ніколи:
                // це дефект тексту запиту, а не стан даних, — відмова вікна (422), не 500.
                throw new BusinessRuleException(
                    IExternalDataSource.QueryRefusedCode,
                    $"Запит подій джерела {dataSource} повернув рядок без EventId: ключа синхронізації немає.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-INT-0422.eventIdMissing",
                        ["dataSource"] = dataSource,
                    });
            }

            var added = folder.Add(new SourceEventRow(
                id,
                Text(Column(row, "EventName")),
                Text(Column(row, "Template")),
                (DateTime)EventTime(Column(row, "StartTime"), dataSource, id, "StartTime", required: true)!,
                EventTime(Column(row, "EndTime"), dataSource, id, "EndTime", required: false),
                EventTime(Column(row, "Modified"), dataSource, id, "Modified", required: false),
                Text(Column(row, "PrimaryElement")),
                Text(Column(row, "ParentId")),
                Text(Column(row, "AttrScope")),
                Text(Column(row, "AttrName")),
                Column(row, "AttrValue"),
                Text(Column(row, "AttrUom"))));

            if (!added)
            {
                break;
            }
        }

        return folder.ToResult();
    }

    /// <summary>Каталог шаблонів подій з результату запиту (<see cref="EventTemplateQueryKey"/>).</summary>
    /// <param name="reader">Відкритий результат запиту.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<IReadOnlyList<SourceEventTemplate>> ReadEventTemplatesAsync(
        DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var order = new List<string>();
        var byName = new Dictionary<string, List<SourceEventAttributeDescriptor>>(StringComparer.Ordinal);
        var rows = 0;
        string? last = null;
        var cut = false;
        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (rows++ >= MaxCatalogRows)
            {
                cut = true;
                break;
            }

            var row = Row(reader);
            var name = Text(Column(row, "Template"));
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (!byName.TryGetValue(name, out var attributes))
            {
                attributes = [];
                byName.Add(name, attributes);
                order.Add(name);
            }

            last = name;

            var attribute = Text(Column(row, "AttrName"));
            if (!string.IsNullOrWhiteSpace(attribute))
            {
                attributes.Add(new SourceEventAttributeDescriptor(
                    attribute,
                    SourceEventFolder.Scope(Text(Column(row, "AttrScope"))),
                    Text(Column(row, "AttrUom")),
                    Text(Column(row, "AttrType"))));
            }
        }

        return [.. order.Select(name => new SourceEventTemplate(name, byName[name], cut && name == last ? true : null))];
    }

    /// <summary>Час події в UTC — тим самим правилом, що <see cref="Utc"/>, але з власним ключем відмови.</summary>
    /// <remarks>
    /// ⚠ Ключ <c>.eventTimestampUnreadable</c>, а не точковий <c>.timestampUnreadable</c>:
    /// текст того говорить про <c>Ts</c> і запит значень, а людина тут читає про подію.
    /// <see cref="DateTime"/> без поясу вважається UTC — результат ODBC уже переведено (<see cref="PiSqlClientClock"/>).
    /// </remarks>
    /// <param name="raw">Значення колонки.</param>
    /// <param name="dataSource">Код джерела.</param>
    /// <param name="eventId">Ідентифікатор події.</param>
    /// <param name="field">Колонка: <c>StartTime</c>, <c>EndTime</c>, <c>Modified</c>.</param>
    /// <param name="required"><c>NULL</c> — відмова, а не <c>null</c>.</param>
    private static DateTime? EventTime(object? raw, string dataSource, string eventId, string field, bool required)
        => raw switch
        {
            DateTimeOffset zoned => zoned.UtcDateTime,
            DateTime unzoned => DateTime.SpecifyKind(unzoned, DateTimeKind.Utc),
            null or DBNull when !required => null,
            _ => throw EventTimestampUnreadable(dataSource, eventId, field, raw),
        };

    /// <summary>Відмова «час події не прочитати».</summary>
    private static BusinessRuleException EventTimestampUnreadable(
        string dataSource, string eventId, string field, object? raw)
    {
        var valueType = raw is null or DBNull ? "NULL" : raw.GetType().Name;

        return new BusinessRuleException(
            IExternalDataSource.QueryRefusedCode,
            $"Запит подій джерела {dataSource} повернув {field} типу {valueType} для події «{eventId}»: "
            + "час прочитати не можна, події вікна не прочитано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.eventTimestampUnreadable",
                ["dataSource"] = dataSource,
                ["eventId"] = eventId,
                ["field"] = field,
                ["valueType"] = valueType,
            });
    }

    /// <summary>Текст запиту подій або відмова <c>ECR-INT-0422</c> <c>.eventQueryNotConfigured</c>.</summary>
    /// <param name="key">Спільний ключ.</param>
    /// <param name="kind">Тип запиту — для відмови.</param>
    /// <param name="dataSourceCode">Код джерела: спершу його власний ключ (<see cref="ConfiguredQuery"/>).</param>
    private string EventQueryOrRefuse(string key, string kind, string dataSourceCode)
        => ConfiguredQuery(settings, dataSourceCode, key)
           ?? throw NotConfigured(dataSourceCode, key, kind, "err.ECR-INT-0422.eventQueryNotConfigured", key);

    /// <summary>Текст запиту подій із шаблоном, підставленим літералом.</summary>
    /// <remarks>
    /// ⚠ Шаблон — текстом, не параметром: RTQP вимагає його літералом (як
    /// <c>{template}</c> у <see cref="ValueQueryKey"/>), тож він проходить
    /// <see cref="Literal"/> — подвоєння лапки й заборона керівних символів.
    /// Публічний для тестів.
    /// </remarks>
    /// <param name="configured">Текст із <see cref="EventQueryKey"/>.</param>
    /// <param name="template">Шаблон подій.</param>
    public static string EventQuery(string configured, string template)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(template);

        return configured.Replace("{template}", Literal(template), StringComparison.Ordinal);
    }

    /// <summary>Межа вікна в UTC: місцевий час переводиться, без поясу — вважається UTC.</summary>
    private static DateTime AsUtc(DateTime value)
        => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>Текстове подання значення колонки; <c>NULL</c> — <c>null</c>.</summary>
    private static string? Text(object? raw)
        => raw switch
        {
            null => null,
            string text => text,
            _ => Convert.ToString(raw, CultureInfo.InvariantCulture),
        };

    /// <summary>Ключ запиту переліку елементів під коренем (синк довідника, <c>D-212</c>). Типового тексту немає.</summary>
    /// <remarks>
    /// ⛔ Типового тексту немає (V-3, як <see cref="CurrentValueQueryKey"/>): як RTQP адресує
    /// «корінь» (шлях, шаблон, категорія) — рішення конкретної бази AF, і вигаданий дефолт
    /// виглядав би робочим налаштуванням.
    /// <para>
    /// Контракт тексту: один параметр <c>?</c> — корінь (<c>EntityPath</c> сутності, інакше її код).
    /// Колонки: <c>ElementId</c> (GUID), <c>ElementName</c>, необов'язкова <c>ElementPath</c>.
    /// Адреса читання — <c>ElementName{ElementId}</c> (✎ all1217-pi-data-flow): <see cref="ReadCurrentAsync"/> шукає
    /// елемент за ID (<c>e.ID = ?</c>), якщо текст запиту фільтрує <c>e.Name = ?</c>; інакше — за іменем. Повний — менше ніж <see cref="MaxCatalogRows"/>
    /// рядків і кожен має <c>ElementId</c>.
    /// </para>
    /// </remarks>
    public const string ElementListQueryKey = "PiSqlClient:ElementListQuery";

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Без <see cref="ElementListQueryKey"/> — відмова <c>ECR-INT-0422</c>
    /// <c>.queryKindNotConfigured</c> ДО з'єднання.
    /// </remarks>
    public async Task<SourceElementsResult> DiscoverElementsAsync(int dataSourceId, string root, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        var queryText = ConfiguredOrRefuse(source.Code, ElementListQueryKey, IExternalDataSource.ElementListQueryKind);

        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    using var command = NewCommand(connection);
                    command.CommandText = queryText;
                    command.Parameters.Add(new OdbcParameter("root", OdbcType.NVarChar) { Value = root });

                    using var reader = await RetryAsync(
                        () => ExecuteAsync(command, CommandBehavior.SequentialAccess, ct),
                        IsTransientOdbcFailure,
                        ct).ConfigureAwait(false);

                    return await ReadElementsAsync(reader, MaxCatalogRows, ct).ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Елементи з результату <see cref="ElementListQueryKey"/>: <c>ElementId</c>, <c>ElementName</c>,
    /// необов'язкові <c>ElementPath</c> і <c>TemplateName</c> (шаблон AF, дерево НАЕ); адреса читання — ім'я.
    /// </summary>
    /// <remarks>Публічний для тестів: <c>OdbcDataReader</c> ззовні не зробиш.</remarks>
    /// <param name="reader">Відкритий результат запиту.</param>
    /// <param name="ceiling">Стеля рядків; дійшли до неї — перелік неповний.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<SourceElementsResult> ReadElementsAsync(
        DbDataReader reader, int ceiling, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var elements = new List<SourceElement>();
        var rows = 0;
        var complete = true;

        while (rows < ceiling && await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            rows++;
            var row = Row(reader);
            var id = Column(row, "ElementId") is { } raw ? Convert.ToString(raw, CultureInfo.InvariantCulture) : null;
            var name = Column(row, "ElementName") as string;

            // Без GUID чи імені елемент не зіставити й не прочитати: перелік неповний, а не падіння.
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            {
                complete = false;
                continue;
            }

            // ✎ all1217-pi-data-flow: адреса читання «ім'я{ID}» — імена AF не унікальні; ReadCurrentAsync читає за ID.
            elements.Add(new SourceElement(
                id, name, Column(row, "ElementPath") as string, $"{name}{{{id}}}", Column(row, "TemplateName") as string));
        }

        return new SourceElementsResult(elements, complete && rows < ceiling);
    }

    /// <summary>Текст summary-запиту з підставленими літералами.</summary>
    /// <param name="configured">Текст із <see cref="SummaryQueryKey"/>.</param>
    /// <param name="template">Шаблон елемента.</param>
    /// <param name="attribute">Атрибут.</param>
    /// <param name="summary">Спосіб згортки: ім'я PI summary type.</param>
    /// <remarks>Публічний для тестів: живого RTQP у контурі розробки немає.</remarks>
    public static string SummaryQuery(
        string configured, string template, string attribute, SourceSummaryKind summary)
    {
        ArgumentNullException.ThrowIfNull(configured);

        if (!Enum.IsDefined(summary))
        {
            throw new ArgumentOutOfRangeException(nameof(summary), summary, "Невідомий спосіб згортки вікна.");
        }

        return Fill(configured, template, attribute)
            .Replace("{summary}", summary.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Підставляє <c>{template}</c> і <c>{attribute}</c> літералами.</summary>
    private static string Fill(string query, string template, string attribute)
        => query
            .Replace("{template}", Literal(template), StringComparison.Ordinal)
            .Replace("{attribute}", Literal(attribute), StringComparison.Ordinal);

    /// <summary>
    /// Точки з результату запиту: <c>Ts</c>, <c>Val</c>, необов'язкові <c>Uom</c> і <c>Quality</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Якість (Д-4, §4.6) — з колонки <c>Quality</c>, якщо запит її повертає;
    /// немає колонки чи значення — <c>Good</c>, як у <c>SqlDataSource</c>.
    /// Типовий <see cref="DefaultValueQuery"/> колонки якості НЕ повертає: два
    /// <c>NULL</c> у заголовку таблиці значень, імовірно, — слоти стану/помилки,
    /// але їхня семантика в репозиторії не підтверджена (як <c>Q-197</c>).
    /// Увімкнути — текстом <see cref="ValueQueryKey"/> після звірки з AVEVA Reference.
    /// Системний стан PI текстом (<c>I/O Timeout</c>) і так лягає в
    /// <see cref="SourceDataPoint.ValueString"/> і згорткою не береться.
    /// <para>
    /// Рядок читається цілим (<c>GetValues</c>): під <c>SequentialAccess</c>
    /// колонки не можна читати не по порядку, а порядок належить тексту з
    /// налаштування. Публічний для тестів: <c>OdbcDataReader</c> ззовні не зробиш.
    /// </para>
    /// </remarks>
    /// <param name="reader">Відкритий результат запиту.</param>
    /// <param name="sourcePath">Шлях атрибута для кожної точки.</param>
    /// <param name="maxPoints">Стеля батча.</param>
    /// <param name="ct">Скасування.</param>
    public static Task<List<SourceDataPoint>> ReadPointsAsync(
        DbDataReader reader, string sourcePath, int maxPoints, CancellationToken ct)
        => ReadSourcePointsAsync(reader, nameof(ExternalTransport.PiSqlClient), sourcePath, maxPoints, ct);

    /// <summary>Точки з результату запиту джерела; час — за правилом <see cref="Utc"/>.</summary>
    /// <remarks>
    /// ⛔ Рядок, чию мітку <c>Ts</c> не прочитати (<c>NULL</c>, рядок, число),
    /// — відмова <c>ECR-INT-0422</c> <c>.timestampUnreadable</c>, а не пропуск
    /// (аудит A7, як <c>SqlDataSource</c>). До F4e такий рядок мовчки
    /// відкидався, і невдалий інтервал записувався в покриття як «зібраний повністю».
    /// <para>
    /// ⚠ Окреме ім'я, а не перевантаження <see cref="ReadPointsAsync"/>: перевантаження
    /// робить неоднозначним <c>cref</c> на старий метод (CS0419 — помилка збірки).
    /// </para>
    /// </remarks>
    /// <param name="reader">Відкритий результат запиту.</param>
    /// <param name="dataSource">Код джерела — для тексту відмови.</param>
    /// <param name="sourcePath">Шлях атрибута для кожної точки.</param>
    /// <param name="maxPoints">Стеля батча.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<List<SourceDataPoint>> ReadSourcePointsAsync(
        DbDataReader reader, string dataSource, string sourcePath, int maxPoints, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var points = new List<SourceDataPoint>();
        DateTime? previous = null;

        while (points.Count < maxPoints && await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            var row = Row(reader);
            var timestamp = Utc(Column(row, "Ts"), dataSource, sourcePath);

            // ⛔ L3-10: хвіст обрізаного батча правдивий лише для впорядкованого
            // результату — той самий контракт, що й у SqlDataSource (аудит A7).
            SourceRowOrder.EnsureOrdered(previous, timestamp, dataSource, sourcePath);
            previous = timestamp;

            var (numeric, text) = Value(Column(row, "Val"));
            var quality = Column(row, "Quality") as string;

            points.Add(new SourceDataPoint(
                sourcePath,
                timestamp,
                numeric,
                text,
                Column(row, "Uom") as string,
                string.IsNullOrWhiteSpace(quality) ? WindowFold.GoodQuality : quality));
        }

        return points;
    }

    /// <summary>Поточний рядок: ім'я колонки → значення.</summary>
    private static Dictionary<string, object?> Row(DbDataReader reader)
    {
        var values = new object[reader.FieldCount];
        reader.GetValues(values);

        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < values.Length; i++)
        {
            row[reader.GetName(i)] = values[i] is DBNull ? null : values[i];
        }

        return row;
    }

    /// <summary>Значення колонки; немає колонки — <c>null</c>.</summary>
    private static object? Column(Dictionary<string, object?> row, string name)
        => row.TryGetValue(name, out var value) ? value : null;

    /// <summary>
    /// L3-09: та сама політика адреси, що й при збереженні джерела
    /// (<see cref="DataSourceEndpointPolicy.CheckSqlServerAddress"/>), — ще раз перед з'єднанням.
    /// </summary>
    /// <remarks>
    /// ⛔ Як <c>SqlDataSource.RequireAllowedAddressAsync</c> (L3-05): збереження перевіряє лише НОВІ
    /// адреси (D-245), тож джерело, збережене до появи політики, інакше ходило б службовим обліковим
    /// записом на link-local/metadata без перевірки. Рядок перевіряється ДО підстановки пароля.
    /// ✎ SRC-7: ~~лише літерали й відомі metadata-імена; повторного розв'язання тут немає~~ — кожне ім'я сервера рядка
    /// розв'язується ще раз перед з'єднанням і перевіряється тим самим правилом, що при збереженні й у
    /// <c>SqlDataSource</c> (<see cref="DataSourceEndpointPolicy.IsResolvedNameForbidden"/> з
    /// <see cref="DataSourceEndpointPolicy.IsLinkLocal"/>): DNS міг змінитися після збереження (rebinding). Ім'я, що не
    /// розв'язується, — не відмова політики: драйвер впаде сам, своєю зрозумілою помилкою. ⚠ Залишковий ризик —
    /// проміжок між цим розв'язанням і розв'язанням у драйвері — названо прямо, як у <c>SqlDataSource</c>.
    /// <para>
    /// ⛔ SRC-1: та сама повна перевірка, що при збереженні (<see cref="DataSourceEndpointPolicy.CheckPiSqlClientConnectionString"/>)
    /// — білий список драйвера/DSN і небезпечні ключі. Рядок, збережений до білого списку
    /// (<c>Driver={SQL Server};…;Trusted_Connection=Yes</c>), менеджер драйверів ODBC не отримає: відмова окремим ключем
    /// <see cref="DriverNotAllowedKey"/>, щоб адміністратор бачив, що виправити (поле Endpoint джерела).
    /// </para>
    /// </remarks>
    private async Task RequireAllowedAddressAsync(string sourceCode, string endpoint, CancellationToken ct)
    {
        var verdict = DataSourceEndpointPolicy.CheckPiSqlClientConnectionString(endpoint, allowedDrivers, allowedDsns);

        if (verdict == EndpointVerdict.Allowed)
        {
            foreach (var host in DataSourceEndpointPolicy.SqlHostsOf(endpoint) ?? [])
            {
                if (host.Length == 0 || IPAddress.TryParse(host, out _))
                {
                    continue;
                }

                IPAddress[] resolved;

                try
                {
                    resolved = await Resolve(host, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is SocketException or ArgumentException)
                {
                    // Ім'я не розв'язується (чи це не ім'я DNS) — з'єднання впаде саме, своєю зрозумілою помилкою.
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
        // ✎ source-test-categories: «не налаштовано» (адресу відхиляє НАША політика) — як у SqlDataSource, а не «недоступне».
        throw new SourceNotConfiguredException(
            SourceUnavailable,
            $"Адресу джерела {sourceCode} відхилено політикою адреси ({verdict}): збір не з'єднується.",
            new Dictionary<string, object?>
            {
                // Той самий ключ, що SqlDataSource.cs: той самий факт («адресу відхилено політикою»); драйвер — окремий факт.
                ["messageKey"] = verdict == EndpointVerdict.DriverNotAllowed ? DriverNotAllowedKey : "err.ECR-INT-0503.endpointForbidden",
                ["dataSource"] = sourceCode,
            });
    }

    /// <summary>SRC-1: ключ відмови з'єднання — драйвер ODBC чи DSN збереженого джерела поза білим списком.</summary>
    public const string DriverNotAllowedKey = "err.ECR-INT-0503.endpointDriverNotAllowed";

    /// <summary>Відкриває з'єднання під службовим обліковим записом.</summary>
    /// <remarks>
    /// ⛔ Секрет береться <b>за іменем</b> із <c>SecretName</c> і ніколи з
    /// конфігурації (ФВ-6.11, D-11). Рядок з'єднання з паролем не логується:
    /// у повідомленні про відмову лишається лише адреса джерела.
    /// <para>
    /// ⛔ Адаптер не створює жодних артефактів у чужій БД — ні в'юх, ні
    /// таблиць. Вони не їдуть із застосунком і стають джерелом поломок при
    /// переїзді середовища (ER-I-01).
    /// </para>
    /// </remarks>
    private Task<OdbcConnection> OpenAsync(
        Domain.Entities.External.DataSource source, CancellationToken ct)
    {
        // ⛔ R-03: джерело вже відмовило збереженим паролем — до драйвера не йдемо зовсім (і не розшифровуємо), доки
        // пароль не замінено: кожна повторна спроба наближає блокування облікового запису.
        if (source.CredentialsBlocked)
        {
            throw new CredentialsRejectedException(source.Code);
        }

        return Failover.RunAsync(
            source,
            (endpoint, token) => OpenEndpointAsync(source, endpoint, () => StoredCredentials(source), stored: true, token),
            IsConnectFailure,
            ct);
    }

    /// <summary>Збережені облікові дані: Windows — <c>null</c>; UserPassword — розшифровані в момент з'єднання.</summary>
    private ResolvedCredentials? StoredCredentials(Domain.Entities.External.DataSource source)
        => source.AuthMode == SourceAuthMode.UserPassword
            ? (credentials ?? throw new CredentialsUnreadableException(source.Code)).Resolve(source)
            : null;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Перевірка з тіла форми (§13.1): та сама точка підстановки, що й збір; секрет середовища НЕ підставляється
    /// (нова ціль не отримує службового секрету), мітка відмови не ставиться (нічого не збережено). Своя
    /// <see cref="EndpointFailover"/>: ефемерна сутність не має id і не чіпає стану збору.
    /// </remarks>
    public async Task ProbeAsync(
        Domain.Entities.External.DataSource spec, ResolvedCredentials? credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var connection = await new EndpointFailover(log, nameof(PiSqlClientDataSource)).RunAsync(
            spec,
            (endpoint, token) => OpenEndpointAsync(spec, endpoint, () => credentials, stored: false, token),
            IsConnectFailure,
            ct).ConfigureAwait(false);

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Рядок з'єднання ODBC з обліковими даними — ЄДИНА точка підстановки (P-1126-SRCCRED, R-06, R-07, AC-3).
    /// </summary>
    /// <remarks>
    /// ⛔ UserPassword: усі аліаси логіна/пароля й Windows-входу (<c>Trusted_Connection</c>, <c>Integrated Security</c>,
    /// <c>Persist Security Info</c>) прибираються, потім ставляться <c>UID</c>/<c>PWD</c> — builder бере значення в
    /// фігурні дужки, тож <c>;</c>/<c>}</c>/<c>=</c> у логіні чи паролі не додають ключів. Windows — як до змін: секрет
    /// середовища в <c>PWD</c>, якщо заданий.
    /// <para>
    /// fx-pisql-timezone-utc: <paramref name="driverTimeZone"/> (default <c>UTC</c>) is the driver session <c>Time Zone</c>
    /// key; without it PI SQL Client returns and accepts times in the client machine zone. Set exactly once: an existing key
    /// (any case, any value) is replaced, so rebuilding gives the same string (same ODBC pool). No extra command to the
    /// source. <c>null</c> leaves the string without the key (<see cref="PiSqlClientTimestampZone.ClientLocal"/>).
    /// </para>
    /// </remarks>
    internal static string BuildConnectionString(
        string endpoint, ResolvedCredentials? credentials, string? envSecret,
        string? driverTimeZone = PiSqlClientClock.DriverTimeZoneUtc)
    {
        var builder = new OdbcConnectionStringBuilder(endpoint);

        if (driverTimeZone is not null)
        {
            builder.Remove(DriverTimeZoneKey);
            builder[DriverTimeZoneKey] = driverTimeZone;
        }

        if (credentials is not null)
        {
            foreach (var key in builder.Keys.Cast<string>().ToList())
            {
                if (SignInAliases.Contains(SourceConnectionString.NormalizeKey(key)))
                {
                    builder.Remove(key);
                }
            }

            // ⛔ Значення — ЗАВЖДИ у фігурних дужках (ODBC: `}` усередині подвоюється). Builder бере в дужки лише
            // значення з `;`/`{`, і пароль із пробілом у кінці доїжджав до драйвера обрізаним (тест AC-8).
            var head = builder.ConnectionString;
            return (head.Length == 0 || head.EndsWith(';') ? head : head + ";")
                   + "UID=" + Braced(credentials.UserName) + ";PWD=" + Braced(credentials.Password.Reveal());
        }

        if (envSecret is not null)
        {
            builder["PWD"] = envSecret;
        }

        return builder.ConnectionString;
    }

    /// <summary>ODBC key of the PI SQL Client session zone (with the space: the driver ignores <c>TimeZone</c>, measured 2026-12-20).</summary>
    private const string DriverTimeZoneKey = "Time Zone";

    /// <summary>Значення ODBC у фігурних дужках: читається драйвером дослівно, з пробілами, <c>;</c> і <c>}</c>.</summary>
    private static string Braced(string value) => "{" + value.Replace("}", "}}", StringComparison.Ordinal) + "}";

    /// <summary>Ключі ODBC, що задають логін, пароль чи Windows-вхід (ім'я без пробілів, нижній регістр).</summary>
    private static readonly HashSet<string> SignInAliases = new(StringComparer.Ordinal)
    {
        "uid", "user", "userid", "username", "pwd", "password",
        "trusted_connection", "trustedconnection", "integratedsecurity", "persistsecurityinfo", "authentication",
    };

    /// <summary>
    /// Відмова ЗВ'ЯЗКУ з адресою — лише <c>connectFailed</c> (ODBC не з'єднався після всіх повторів). Облікові
    /// дані (SQLSTATE 28000), зіпсований рядок з'єднання й відхилена політикою адреса — ні (D-462).
    /// </summary>
    internal static bool IsConnectFailure(Exception ex)
        => ex is BusinessRuleException { Details: { } details }
           && details.GetValueOrDefault("messageKey") is "err.ECR-INT-0503.connectFailed";

    /// <summary>Відкриває з'єднання з однією адресою джерела (основною чи запасною).</summary>
    private async Task<OdbcConnection> OpenEndpointAsync(
        Domain.Entities.External.DataSource source, string endpoint, Func<ResolvedCredentials?> credentialsOf,
        bool stored, CancellationToken ct)
    {
        OdbcConnectionStringBuilder builder;

        try
        {
            builder = new OdbcConnectionStringBuilder(endpoint);
        }
        catch (ArgumentException ex)
        {
            // ⛔ Зіпсований рядок з'єднання — це недоступне джерело з погляду
            // збору, а не необроблений виняток десь у надрах. Інакше в
            // журналі прогону лежало б «ArgumentException» без натяку, що
            // правити треба поле Endpoint у конфігурації джерела.
            // ✎ source-test-categories: зіпсований рядок — «не налаштовано» (лагодити поле Endpoint), як у SqlDataSource.
            throw new SourceNotConfiguredException(
                SourceUnavailable,
                // ⛔ SEC (TIER2): без `ex.Message` — він іде в `itg.CollectionRun.ErrorMessage`
                // і до клієнта; подробиці — в журнал сервера за кореляцією.
                $"Рядок з'єднання джерела {source.Code} не читається (кореляція {LogConnectionStringBroken(source.Code, ex)}); подробиці — в журналі сервера.",
                new Dictionary<string, object?>
                {
                    // Той самий ключ, що SqlDataSource.cs: той самий факт («не читається»).
                    ["messageKey"] = "err.ECR-INT-0503.connectionStringBroken",
                    ["dataSource"] = source.Code,
                });
        }

        // SRC-1: перевіряється НОРМАЛІЗОВАНИЙ рядок — саме він (з дублікатами ключів, зведеними до останнього) іде драйверу.
        await RequireAllowedAddressAsync(source.Code, builder.ConnectionString, ct).ConfigureAwait(false);

        // ⛔ R-24: розшифрування — ПІСЛЯ політики адреси: відхилена адреса пароля не бачить. R-05: UserPassword
        // ігнорує секрет середовища; перевірка з форми не підставляє його ніколи.
        var resolved = credentialsOf();
        var envSecret = stored && resolved is null && source.AuthMode == SourceAuthMode.Windows
            ? secrets.Find(source.SecretName)
            : null;
        string?[] known = [resolved?.Password.Reveal(), resolved?.UserName, envSecret];

        var connection = new OdbcConnection(BuildConnectionString(endpoint, resolved, envSecret, clock.DriverTimeZone));

        // ⛔ Q-222 (аудит): раніше диспозилось лише в `catch (OdbcException)`
        // — будь-яка ІНША помилка `OpenAsync` (скасування токена, таймаут,
        // щось неочікуване) лишала з'єднання відкритим назавжди. `finally`
        // із прапорцем ловить УСІ шляхи, не лише названий тип винятку.
        var opened = false;
        try
        {
            // ⛔ Q-251: відкриття тепер ретраїться (`RetryAsync`) — коротка
            // мережева негода ODBC чи разовий таймаут RTQP більше не
            // провалює весь інтервал з першої ж спроби. Відмова в
            // автентифікації (SQLSTATE 28000) лишається НЕ транзитивною:
            // `IsTransientOdbcFailure` навмисно повертає для неї `false`.
            // ⛔ H2: з логіном і паролем повторюється лише ТРАНСПОРТНА відмова (OpenFailure.Transport) — невідомий
            // SQLSTATE може бути відмовою входу, і кожен повтор наближав би блокування облікового запису.
            await RetryAsync(
                async () => { await connection.OpenAsync(ct).ConfigureAwait(false); return true; },
                resolved is null
                    ? IsTransientOdbcFailure
                    : e => e is OdbcException o && ClassifyOpenFailure(StatesOf(o), userPassword: true) == OpenFailure.Transport,
                ct).ConfigureAwait(false);
            opened = true;
            return connection;
        }
        catch (OdbcException ex)
        {
            throw await FailOpenAsync(source, stored, resolved is not null, StatesOf(ex), ex, known).ConfigureAwait(false);
        }
        finally
        {
            if (!opened)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Чим є відмова відкриття з'єднання.</summary>
    internal enum OpenFailure
    {
        /// <summary>Відмова входу (SQLSTATE 28000).</summary>
        Authentication,

        /// <summary>Мережа / таймаут: повторюється, перемикає на запасну адресу.</summary>
        Transport,

        /// <summary>Інше за логіном і паролем: не повторюється й не перемикає (H2).</summary>
        Other,
    }

    /// <summary>
    /// SQLSTATE, які з логіном і паролем вважаються ТРАНСПОРТНИМИ (H2): <c>08S01</c> (обрив зв'язку), <c>08001</c>
    /// (клієнт не встановив з'єднання — мережа/ім'я), <c>HYT00</c> (таймаут), <c>HYT01</c> (таймаут з'єднання).
    /// </summary>
    /// <remarks>
    /// ⚠ Який SQLSTATE PI SQL Client повертає на НЕПРАВИЛЬНИЙ пароль, перевіряється на AC-0 і записується в лист
    /// готовності: якщо не 28000 — додати його до <see cref="AuthenticationSqlState"/>-гілки.
    /// </remarks>
    internal static readonly IReadOnlySet<string> TransportSqlStates =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "08S01", "08001", "HYT00", "HYT01" };

    /// <summary>
    /// Класифікує відмову відкриття за SQLSTATE: 28000 — вхід; за Windows усе інше — транспорт (як до змін); за
    /// логіном і паролем транспорт — лише <see cref="TransportSqlStates"/>, решта — <see cref="OpenFailure.Other"/>.
    /// </summary>
    /// <param name="states">SQLSTATE усіх помилок драйвера.</param>
    /// <param name="userPassword">Чи з'єднання з логіном і паролем.</param>
    internal static OpenFailure ClassifyOpenFailure(IReadOnlyList<string> states, bool userPassword)
    {
        if (states.Any(s => string.Equals(s, AuthenticationSqlState, StringComparison.Ordinal)))
        {
            return OpenFailure.Authentication;
        }

        return !userPassword || states.Any(TransportSqlStates.Contains) ? OpenFailure.Transport : OpenFailure.Other;
    }

    private static IReadOnlyList<string> StatesOf(OdbcException error)
        => [.. error.Errors.Cast<OdbcError>().Select(e => e.SQLState ?? string.Empty)];

    /// <summary>
    /// Виняток, яким завершується невдале відкриття (шов для тестів: <see cref="OdbcException"/> ззовні збірки не
    /// створити). Відмова входу збереженим паролем ставить мітку (R-03, L2, L10).
    /// </summary>
    internal async Task<Exception> FailOpenAsync(
        Domain.Entities.External.DataSource source, bool stored, bool userPassword, IReadOnlyList<string> states,
        Exception raw, string?[] known)
    {
        var state = states.Count > 0 ? states[0] : "unknown";
        var failure = ClassifyOpenFailure(states, userPassword);

        // ⛔ Відмова в автентифікації відділяється від недоступності (`H-20`): без цього неправильний пароль виглядав
        // би як тимчасово недоступний RTQP — збір ішов би в наздоганяння і рапортував успіх.
        if (failure == OpenFailure.Authentication)
        {
            if (stored && userPassword)
            {
                await SourceCredentialRejection.ReportAsync(rejections, source, log).ConfigureAwait(false);
            }

            return new SourceAuthenticationException(
                AuthenticationRefused,
                $"PI SQL Client не приймає облікові дані джерела {source.Code} (SQLSTATE {state}, кореляція {LogConnectFailure(source.Code, raw, state, known)}); подробиці — в журналі сервера.",
                new Dictionary<string, object?>
                {
                    // Той самий ключ, що SqlDataSource.cs: той самий факт («облікові дані відмовлено»).
                    ["messageKey"] = "err.ECR-INT-0502.credentialsRefused",
                    ["dataSource"] = source.Code,
                });
        }

        return new BusinessRuleException(
            SourceUnavailable,
            $"PI SQL Client не з'єднується з {source.Code} (SQLSTATE {state}, кореляція {LogConnectFailure(source.Code, raw, state, known)}); подробиці — в журналі сервера.",
            new Dictionary<string, object?>
            {
                // `connectFailed` — те, на чому перемикається запасна адреса; `connectFailedNoRetry` — ні (H2).
                ["messageKey"] = failure == OpenFailure.Transport
                    ? "err.ECR-INT-0503.connectFailed"
                    : "err.ECR-INT-0503.connectFailedNoRetry",
                ["dataSource"] = source.Code,
            });
    }

    /// <summary>SQLSTATE відмови в автентифікації — «invalid authorization specification».</summary>
    /// <remarks>
    /// ⚠ Саме SQLSTATE, а не текст повідомлення: текст залежить від драйвера
    /// й мови ОС, і пошук у ньому підрядка розсипався б на першій же машині з
    /// іншою локаллю.
    /// </remarks>
    private const string AuthenticationSqlState = "28000";

    /// <summary>SQLSTATE першої помилки драйвера — безпечний для показу код, на відміну від тексту.</summary>
    private static string SqlStateOf(OdbcException error)
        => error.Errors.Count > 0 ? error.Errors[0].SQLState : "unknown";

    /// <summary>Пише повний виняток у журнал сервера і повертає кореляцію для тексту помилки.</summary>
    /// <remarks>
    /// ⛔ R-02: у журнал — <see cref="SafeLogException"/> (тип, SQLSTATE, скрабоване повідомлення), а не сам виняток:
    /// текст драйвера й <c>Errors[]</c> могли б процитувати рядок з'єднання з паролем.
    /// </remarks>
    private string LogConnectFailure(string sourceCode, Exception error, string sqlState, string?[] secrets)
    {
        var correlationId = SafeErrorText.NewCorrelationId();
        LogConnectFailed(log, sourceCode, sqlState, correlationId, SafeLogException.Of(error, sqlState, secrets));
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
        Message = "PiSqlClientDataSource: джерело {SourceCode} не відкрилось (SQLSTATE {SqlState}); кореляція {CorrelationId}: {Error}.")]
    private static partial void LogConnectFailed(
        ILogger logger, string sourceCode, string sqlState, string correlationId, SafeLogException error);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PiSqlClientDataSource: рядок з'єднання джерела {SourceCode} не читається; кореляція {CorrelationId}: {Error}.")]
    private static partial void LogConnectionStringUnreadable(
        ILogger logger, string sourceCode, string correlationId, SafeLogException error);

    /// <summary>Чи це відмова саме в автентифікації.</summary>
    /// <param name="error">Виняток драйвера.</param>
    private static bool IsAuthenticationFailure(OdbcException error)
    {
        foreach (OdbcError item in error.Errors)
        {
            if (string.Equals(item.SQLState, AuthenticationSqlState, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Чи можна повторити цю відмову ODBC — усе, крім автентифікації.</summary>
    /// <remarks>
    /// ⛔ Q-251: відмова в автентифікації — не транзитивна (`H-20`-подібна
    /// логіка): той самий пароль дасть ту саму відповідь, а повтор лише
    /// подовжить збір на час усіх спроб замість негайного сигналу, що
    /// облікові дані джерела треба поправити.
    /// </remarks>
    private static bool IsTransientOdbcFailure(Exception ex)
        => ex is OdbcException odbc && !IsAuthenticationFailure(odbc);

    /// <summary>
    /// Повторює операцію з експоненційною затримкою — той самий цикл, що й
    /// <c>PiWebApiDataSource.GetAsync</c>, тут узагальнений: точок виклику
    /// дві (відкриття з'єднання й читання), а не одна.
    /// </summary>
    /// <remarks>
    /// ⚠ Публічний і узагальнений навмисно (`Q-251`): живого PI SQL Client
    /// у контурі розробки немає, а <see cref="OdbcException"/> ззовні збірки
    /// не сконструюєш — обидва конструктори в System.Data.Odbc внутрішні.
    /// Це єдиний спосіб перевірити сам цикл повторів напряму — підставним
    /// <paramref name="operation"/> і <paramref name="isTransient"/>, — так
    /// само, як <c>PiWebApiDataSource</c> не потребує живого PI Web API для
    /// перевірки свого ретраю, бо там підміняється транспорт HTTP.
    /// </remarks>
    /// <param name="operation">Операція, яку повторюємо.</param>
    /// <param name="isTransient">Чи варто повторювати саме цей виняток.</param>
    /// <param name="ct">Скасування: під час очікування між спробами теж діє.</param>
    public static async Task<T> RetryAsync<T>(
        Func<Task<T>> operation, Func<Exception, bool> isTransient, CancellationToken ct)
    {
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

    /// <summary>Запит із конфігурації (спершу власний джерела, далі спільний) або типовий.</summary>
    private string Query(string dataSourceCode, string key, string fallback)
        => ConfiguredQuery(settings, dataSourceCode, key) ?? fallback;

    /// <summary>
    /// Ключ запиту, власний для джерела: <c>PiSqlClient:{код}:EventQuery</c> для
    /// <c>PiSqlClient:EventQuery</c> — так само, як <c>Sql:{код}:…</c> у <c>SqlDataSource</c>.
    /// </summary>
    /// <param name="dataSourceCode">Код джерела.</param>
    /// <param name="key">Спільний ключ <c>PiSqlClient:…</c>.</param>
    public static string ScopedKey(string dataSourceCode, string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return key.StartsWith(KeyPrefix, StringComparison.Ordinal)
            ? key.Insert(KeyPrefix.Length, $"{dataSourceCode}:")
            : $"{KeyPrefix}{dataSourceCode}:{key}";
    }

    /// <summary>
    /// Текст запиту з налаштування: спершу власний ключ джерела
    /// (<see cref="ScopedKey"/>), далі спільний; <c>null</c> — немає жодного.
    /// </summary>
    /// <remarks>
    /// ⚠ Запит — властивість <b>джерела</b>, а не транспорту: два PI SQL-джерела
    /// (різні бази AF, різні шаблони подій) не мусять ділити один текст. Без
    /// власного ключа поведінка та сама, що й до F4e, — спільний ключ або типовий текст.
    /// Рішення людини 2026-09-29: так — для КОЖНОГО запиту (<c>Catalog</c>, <c>Template</c>,
    /// <c>Value</c>, <c>Interpolated</c>, <c>Summary</c>, <c>CurrentValue</c>, <c>ElementList</c>,
    /// події). Порожній чи пробільний ключ джерела = відсутній (як <c>ConfigurationSecretProvider</c>
    /// і <c>SqlDataSource</c>): порожній текст запитом не буває.
    /// Публічний для тестів: живого RTQP у контурі розробки немає.
    /// </remarks>
    /// <param name="settings">Канал налаштувань.</param>
    /// <param name="dataSourceCode">Код джерела.</param>
    /// <param name="key">Спільний ключ.</param>
    public static string? ConfiguredQuery(ISecretProvider? settings, string dataSourceCode, string key)
    {
        if (settings is null)
        {
            return null;
        }

        var own = settings.Find(ScopedKey(dataSourceCode, key));
        if (!string.IsNullOrWhiteSpace(own))
        {
            return own;
        }

        var shared = settings.Find(key);
        return string.IsNullOrWhiteSpace(shared) ? null : shared;
    }

    private const string KeyPrefix = "PiSqlClient:";

    /// <summary>Мітка часу з результату запиту в UTC.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><see cref="DateTimeOffset"/> — <b>конвертується</b> в UTC: пояс записано в самому значенні.</item>
    /// <item><see cref="DateTime"/> без поясу — <b>вважається UTC</b> (переозначення, не конвертація).
    /// ✎ pi-sql-local-time: це вже правда — драйвер віддає місцевий час КЛІЄНТА (виміряно на живому AF), і
    /// результат ODBC переводить його в UTC на межі (<see cref="PiSqlClientClock"/>, <see cref="ExecuteAsync"/>),
    /// а межі <c>?</c> ідуть у запит місцевим часом клієнта — фільтр і мітки в одній шкалі.</item>
    /// <item>усе інше, зокрема <c>NULL</c>, — відмова <c>ECR-INT-0422</c>
    /// <c>.timestampUnreadable</c>, а не пропуск рядка.</item>
    /// </list>
    /// </remarks>
    /// <param name="raw">Значення колонки.</param>
    /// <param name="dataSource">Код джерела — для тексту відмови.</param>
    /// <param name="sourcePath">Що читали — для тексту відмови.</param>
    internal static DateTime Utc(object? raw, string dataSource, string sourcePath)
        => UtcOrNull(raw, dataSource, sourcePath) ?? throw TimestampUnreadable(dataSource, sourcePath, raw);

    /// <summary>Як <see cref="Utc"/>, але <c>NULL</c> — це <c>null</c>, а не відмова.</summary>
    /// <param name="raw">Значення колонки.</param>
    /// <param name="dataSource">Код джерела — для тексту відмови.</param>
    /// <param name="sourcePath">Що читали — для тексту відмови.</param>
    internal static DateTime? UtcOrNull(object? raw, string dataSource, string sourcePath)
        => raw switch
        {
            null or DBNull => null,
            DateTimeOffset zoned => zoned.UtcDateTime,
            DateTime unzoned => DateTime.SpecifyKind(unzoned, DateTimeKind.Utc),
            _ => throw TimestampUnreadable(dataSource, sourcePath, raw),
        };

    private const string TimestampUnreadableKey = "err.ECR-INT-0422.timestampUnreadable";

    /// <summary>Відмова «мітку часу не прочитати» — той самий ключ, що <c>SqlDataSource</c>.</summary>
    private static BusinessRuleException TimestampUnreadable(string dataSource, string sourcePath, object? raw)
    {
        var valueType = raw is null or DBNull ? "NULL" : raw.GetType().Name;

        return new BusinessRuleException(
            IExternalDataSource.QueryRefusedCode,
            $"Запит джерела {dataSource} для «{sourcePath}» повернув час типу {valueType}: "
            + "мітку часу прочитати не можна, інтервал не зібрано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.timestampUnreadable",
                ["dataSource"] = dataSource,
                ["sourcePath"] = sourcePath,
                ["valueType"] = valueType,
            });
    }

    /// <summary>Чи це відмова <see cref="TimestampUnreadable"/>.</summary>
    private static bool IsTimestampRefusal(BusinessRuleException error)
        => error.Details is { } details
           && details.TryGetValue("messageKey", out var key)
           && string.Equals(key as string, TimestampUnreadableKey, StringComparison.Ordinal);

    /// <summary>Ключ каталогу відмови «ім'я елемента неоднозначне» (L4-10).</summary>
    internal const string ElementNameAmbiguousKey = "err.ECR-INT-0422.elementNameAmbiguous";

    /// <summary>Результат пошуку шаблона елемента за іменем.</summary>
    /// <param name="Template">Шаблон; <c>null</c> — елемента немає (або ім'я неоднозначне).</param>
    /// <param name="Ambiguous">За іменем знайшлося кілька елементів: читати за ним не можна.</param>
    internal readonly record struct TemplateLookup(string? Template, bool Ambiguous)
    {
        /// <summary>Елемента немає.</summary>
        public static TemplateLookup Missing => new(null, false);

        /// <summary>Рівно один елемент із таким шаблоном.</summary>
        /// <param name="template">Шаблон.</param>
        public static TemplateLookup Found(string? template) => new(template, false);

        /// <summary>Кілька елементів із таким іменем.</summary>
        public static TemplateLookup AmbiguousName => new(null, true);
    }

    /// <summary>Шаблон елемента для читання за шляхом: неоднозначне ім'я чи відсутній елемент — відмова шляху.</summary>
    /// <remarks>
    /// ⛔ fx-pi-sync-int0503: відсутній елемент раніше повертав результат із кодом <c>ECR-INT-0503</c> без причини, і
    /// прогін збору показував «джерело недоступне», хоча джерело відповідало (live: сутність з ім'ям вʼюхи замість
    /// елемента AF). Тепер — та сама відмова шляху, що в читанні поточних значень (<see cref="ReadCurrentPathsAsync"/>):
    /// <c>ECR-INT-0404 sourcePathNotFound</c>. Інтервал так само лишається непокритим (виняток, не порожній результат).
    /// </remarks>
    /// <param name="lookup">Результат пошуку шаблона.</param>
    /// <param name="dataSource">Код джерела.</param>
    /// <param name="sourcePath">Шлях, що читається.</param>
    internal static string RequireTemplate(TemplateLookup lookup, string dataSource, string sourcePath)
        => lookup.Ambiguous
            ? throw ElementNameAmbiguous(dataSource, sourcePath)
            : lookup.Template ?? throw SourcePathNotFound(dataSource, sourcePath);

    /// <summary>Відмова «шляху (елемента) немає в джерелі» — ключ і параметри ті самі, що в перевірці шляху.</summary>
    private static BusinessRuleException SourcePathNotFound(string dataSource, string sourcePath)
        => new(
            "ECR-INT-0404",
            $"У джерелі {dataSource} немає елемента зі шляху «{sourcePath}»: інтервал не зібрано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0404.sourcePathNotFound",
                ["path"] = sourcePath,
                ["code"] = dataSource,
            });

    /// <summary>Відмова «ім'я елемента неоднозначне» для шляхів, що читаються цілим запитом.</summary>
    private static BusinessRuleException ElementNameAmbiguous(string dataSource, string sourcePath)
        => new(
            IExternalDataSource.QueryRefusedCode,
            $"У джерелі {dataSource} кілька елементів мають ім'я з шляху «{sourcePath}»: "
            + "значення, прочитане за іменем, могло б належати іншому елементу, тож інтервал не зібрано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ElementNameAmbiguousKey,
                ["dataSource"] = dataSource,
                ["sourcePath"] = sourcePath,
            });

    /// <summary>Шаблон елемента за іменем; <see cref="TemplateLookup.Missing"/> — елемента немає.</summary>
    /// <remarks>
    /// ⛔ L4-10: читається до ДВОХ рядків, а не перший за порядком. Ім'я елемента в AF унікальне лише в
    /// межах батька; запит `WHERE e.Name = ?` бачить усю базу, тож другий рядок — це тезка поза коренем
    /// сутності, і її значення не можна видавати за значення потрібного елемента.
    /// </remarks>
    private async Task<TemplateLookup> TemplateAsync(
        OdbcConnection connection, string dataSourceCode, string element, CancellationToken ct)
    {
        using var command = NewCommand(connection);
        command.CommandText = Query(dataSourceCode, TemplateQueryKey, DefaultTemplateQuery);
        command.Parameters.Add(new OdbcParameter("element", OdbcType.NVarChar) { Value = element });

        // ⛔ Q-251: цей виклик — частина шляху `ReadAsync` (єдиний викликач
        // нижче), тож повторюється тим самим правилом, а не лишається дірою
        // всередині щойно виправленого методу.
        // ⚠ Без `SingleRow`: цей режим просить драйвер віддати один рядок, а потрібно побачити другий.
        using var reader = await RetryAsync(
            () => ExecuteAsync(command, CommandBehavior.Default, ct),
            IsTransientOdbcFailure,
            ct).ConfigureAwait(false);

        return await LookupAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>Розбір результату запиту шаблона: порожньо / один рядок / більше одного.</summary>
    /// <param name="reader">Читач результату запиту шаблона.</param>
    /// <param name="ct">Скасування.</param>
    internal static async Task<TemplateLookup> LookupAsync(DbDataReader reader, CancellationToken ct)
    {
        if (!await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            return TemplateLookup.Missing;
        }

        var template = reader["Template"] as string;

        return await reader.ReadRowAsync(ct).ConfigureAwait(false)
            ? TemplateLookup.AmbiguousName
            : TemplateLookup.Found(template);
    }

    /// <summary>
    /// Запит значень атрибута через таблицю <c>[Master].[Element].[Value]</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Шаблон і шлях атрибута підставляються <b>текстом</b>, а не
    /// параметрами, і це не недогляд: RTQP вимагає їх літералами в заголовку
    /// таблиці значень — параметр там не парситься. Тому обидва проходять
    /// <see cref="Literal"/>: подвоєння лапки і заборона керівних символів.
    /// Часові межі й ім'я елемента лишаються звичайними параметрами.
    /// </remarks>
    private string ValueQuery(string dataSourceCode, string template, string attribute)
        => Fill(Query(dataSourceCode, ValueQueryKey, DefaultValueQuery), template, attribute);

    /// <summary>Типовий запит значень; перевизначається через конфігурацію.</summary>
    public const string DefaultValueQuery = """
        SELECT v.[Ts] AS Ts, v.[Val] AS Val, v.[Uom] AS Uom
        FROM [Master].[Element].[Element] e
        INNER JOIN [Master].[Element].[Value]
        <
            N'{template}',
            {
                N'{attribute}',
                N'Ts',
                N'Val',
                N'Uom',
                NULL,
                NULL
            }
        > v ON e.ID = v.ElementID
        WHERE e.Name = ? AND v.[Ts] >= ? AND v.[Ts] < ?
        ORDER BY v.[Ts]
        """;

    /// <summary>Літерал для заголовка таблиці значень.</summary>
    private static string Literal(string value)
    {
        foreach (var symbol in value)
        {
            if (char.IsControl(symbol))
            {
                throw new BusinessRuleException(
                    SourceUnavailable,
                    "Ім'я об'єкта джерела містить керівний символ: запит не будується.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-INT-0503.controlCharacterInName",
                    });
            }
        }

        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    /// <summary>Значення точки: число або текст, ніколи обидва.</summary>
    /// <remarks>
    /// ⛔ <c>double</c> із джерела переводиться в <c>decimal</c> тут, на межі,
    /// і далі його немає (D-30). Звітні числа звіряються до копійки, а
    /// подвійна точність дає розбіжність, якої ніхто не може пояснити.
    /// </remarks>
    internal static (decimal? Numeric, string? Text) Value(object? raw)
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
            bool flag => (null, flag ? "true" : "false"),
            string text => (null, text),

            // ⚠ Дата — ISO 8601 ("O"), а не ToString() за культурою потоку: той самий
            // атрибут давав би різний текст на різних серверах (і вічну «розбіжність»).
            DateTime date => (null, date.ToString("O", CultureInfo.InvariantCulture)),
            DateTimeOffset date => (null, date.ToString("O", CultureInfo.InvariantCulture)),

            // Незнайомий тип не вгадується: текстове подання видно у звіті про
            // збір, підставлений нуль — ні.
            _ => (null, raw.ToString()),
        };

    /// <summary>
    /// Розбирає шлях на елемент і атрибут. ✎ all1217-pi-data-flow: суфікс <c>{ID}</c> однойменних елементів
    /// (<see cref="ElementAddresses"/>) зрізається — ім'я елемента без нього; сам ID іде в <see cref="CollectionRequest.ElementId"/>.
    /// </summary>
    internal static (string Element, string Attribute) Split(string sourcePath)
    {
        var separator = sourcePath.LastIndexOf('|');

        return separator > 0
            ? (ElementNameOf(sourcePath[..separator]), sourcePath[(separator + 1)..])
            : (sourcePath, sourcePath);
    }

    /// <summary>Ім'я елемента без суфікса <c>{ID}</c> (<c>{}</c> заборонені в іменах AF — справжнє ім'я не зріжеться).</summary>
    internal static string ElementNameOf(string element)
    {
        var open = element.LastIndexOf('{');
        return open > 0 && element.EndsWith('}') ? element[..open] : element;
    }

    /// <summary>
    /// ✎ pi-sql-local-time: ЄДИНЕ виконання команди ODBC адаптера — результат віддає час уже в UTC
    /// (<see cref="PiSqlClientClock.Reader"/>); межі часу йдуть параметрами через <see cref="PiSqlClientClock.Parameter"/>.
    /// </summary>
    private async Task<DbDataReader> ExecuteAsync(OdbcCommand command, CommandBehavior behavior, CancellationToken ct)
        => clock.Reader(await command.ExecuteReaderAsync(behavior, ct).ConfigureAwait(false));

    /// <summary>Команда з тайм-аутом із налаштування (D-462), а не типовими 30 с драйвера.</summary>
    private OdbcCommand NewCommand(OdbcConnection connection) => NewCommand(connection, commandTimeoutSeconds);

    /// <summary>Команда з заданим тайм-аутом (D-464: читання подій має власний).</summary>
    private static OdbcCommand NewCommand(OdbcConnection connection, int timeoutSeconds)
    {
        var command = connection.CreateCommand();
        command.CommandTimeout = timeoutSeconds;
        return command;
    }

    /// <summary>
    /// D-464: читання орендованим з'єднанням — кожен метод читання адаптера, а не лише сторінка тега (D-462).
    /// </summary>
    /// <remarks>
    /// ⛔ Раніше події, шаблони подій, поточні значення, перелік елементів, summary вікна й каталог відкривали
    /// НОВЕ з'єднання ODBC (з повторами відкриття й перемиканням адрес) на кожен виклик — синк подій, що читає
    /// кілька шаблонів і сторінок, робив стільки ж рукостискань RTQP. Тепер з'єднання одне на екземпляр адаптера
    /// (scope задачі). ⚠ Повертається на повторне використання лише після УСПІШНОГО читання: будь-яка відмова
    /// (тайм-аут, обрив, відмова даних) закриває своє з'єднання, і наступне читання відкриває нове — тим самим
    /// <see cref="OpenAsync"/>, тобто з тим самим перемиканням на запасну адресу (D-462).
    /// </remarks>
    private Task<T> WithConnectionAsync<T>(
        Domain.Entities.External.DataSource source, Func<OdbcConnection, Task<T>> read, CancellationToken ct,
        bool fresh = false)
        => slot.UseAsync(AddressOf(source), fresh, () => OpenAsync(source, ct), read, ct);

    /// <remarks>
    /// ✎ R-20: і версія рядка — після заміни облікових даних вільне з'єднання зі старим паролем не береться.
    /// Джерело — теж частина ключа: змінене джерело чи інше джерело — нове з'єднання.
    /// </remarks>
    private static string AddressOf(Domain.Entities.External.DataSource source)
        => source.Id.ToString(CultureInfo.InvariantCulture) + "" + source.Endpoint + ""
           + source.SecondaryEndpoint + "" + Convert.ToBase64String(source.RowVersion);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => slot.DisposeAsync();

    /// <inheritdoc />
    public void Dispose() => slot.Dispose();

    private static BusinessRuleException Unavailable(string message, int dataSourceId)
        => new(
            SourceUnavailable,
            message,
            new Dictionary<string, object?>
            {
                // Той самий ключ, що SqlDataSource.cs/CollectionRunner.cs/PiAfCatalogReader.cs.
                ["messageKey"] = "err.ECR-INT-0503.sourceMissing",
                ["dataSourceId"] = dataSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
}

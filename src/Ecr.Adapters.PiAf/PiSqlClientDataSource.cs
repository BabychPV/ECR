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
/// Reading via PI SQL Client (RTQP) — ODBC.
/// </summary>
/// <remarks>
/// Confirmed facts: RTQP is **in production** (63 land procedures read through
/// it), it is **read-only**, **does not require Kerberos delegation** and
/// works via ODBC, not OLE DB (`D-46`). This is the main transport for bulk
/// reading of history and reference data.
/// </remarks>
public sealed partial class PiSqlClientDataSource(
    ICollectionStore store, ISecretProvider secrets, ISecretProvider? settings = null,
    ILogger<PiSqlClientDataSource>? logger = null, PiSqlClientOptions? options = null,
    IDataSourceCredentialResolver? credentials = null, IDataSourceCredentialRejections? rejections = null)
    : IExternalDataSource, IExternalConnectionProbe, IAsyncDisposable, IDisposable
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>✎ pi-sql-local-time: the ODBC boundary — driver time (client zone) ⇄ adapter UTC, in one place.</summary>
    private readonly PiSqlClientClock clock = new(options);

    /// <inheritdoc />
    public TimeZoneInfo? DriverZone => clock.Zone;

    /// <summary>ODBC command timeout (D-462); without configuration — <see cref="PiSqlClientOptions.DefaultCommandTimeoutSeconds"/>.</summary>
    private readonly int commandTimeoutSeconds = options?.CommandTimeoutSeconds is > 0 and var seconds
        ? seconds
        : PiSqlClientOptions.DefaultCommandTimeoutSeconds;

    /// <summary>
    /// D-464: event read timeout; without configuration — <see cref="PiSqlClientOptions.DefaultEventQueryTimeoutSeconds"/>.
    /// </summary>
    private readonly int eventQueryTimeoutSeconds = options?.EventQueryTimeoutSeconds is > 0 and var eventSeconds
        ? eventSeconds
        : PiSqlClientOptions.DefaultEventQueryTimeoutSeconds;

    /// <summary>
    /// SRC-7: resolving the server name before connecting (a seam for tests; by default — system DNS, as in <c>SqlDataSource</c>).
    /// </summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } = Dns.GetHostAddressesAsync;

    /// <summary>SRC-1: ODBC drivers beyond <c>PI SQL Client</c> allowed by configuration.</summary>
    private readonly IReadOnlyList<string> allowedDrivers = options?.AllowedDrivers ?? [];

    /// <summary>SRC-1: system DSNs allowed by configuration.</summary>
    private readonly IReadOnlyList<string> allowedDsns = options?.AllowedDsns ?? [];

    /// <summary>Effective tag/catalog command timeout, s (for configuration tests).</summary>
    internal int CommandTimeoutSeconds => commandTimeoutSeconds;

    /// <summary>Effective event read timeout, s (D-464; for configuration tests).</summary>
    internal int EventQueryTimeoutSeconds => eventQueryTimeoutSeconds;

    /// <summary>Switch to the fallback address when connectivity to the primary fails (D-462).</summary>
    private EndpointFailover Failover => failover ??= new EndpointFailover(log, nameof(PiSqlClientDataSource));

    private EndpointFailover? failover;

    /// <summary>Role of the address that opened the last connection (<c>primary</c>/<c>secondary</c>); for diagnostics.</summary>
    internal string? LastServedBy => failover?.LastServedBy;

    /// <summary>
    /// An open connection waiting for the next read of the same source (D-462); <c>null</c> — none.
    /// </summary>
    /// <remarks>
    /// ⛔ Previously EVERY page of every attribute opened a new ODBC connection (with open retries) and
    /// re-read the element template — hundreds of RTQP handshakes per run. Now the connection lives for the instance
    /// of the adapter (task scope) and is returned here after a SUCCESSFUL read; a read with an error closes its own connection
    /// (a broken ODBC connection is not used further). Concurrent reads do not share a connection:
    /// whoever did not take the free one opens its own, and the "extra" one is closed on return.
    /// ✎ source-test-hang: lease and return — in <see cref="ConnectionSlot{TConnection}"/>; a read abandoned
    /// by the caller (cancelled token) does not return its connection.
    /// </remarks>
    private readonly ConnectionSlot<OdbcConnection> slot = new(static c => c.State == ConnectionState.Open);

    /// <summary>Element templates already found by this instance: (source, element) → template.</summary>
    /// <remarks>⚠ Only unambiguously found ones: "none" and "ambiguous" are re-asked — a person can fix them in AF.</remarks>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int SourceId, string Element), string> templates = new();

    /// <summary>Ceiling of catalog rows per traversal.</summary>
    /// <remarks>
    /// The catalog is read by a person in the configurator. Twenty thousand attributes in a
    /// dropdown is not completeness, but a way to make the list unusable.
    /// </remarks>
    public const int MaxCatalogRows = 20_000;

    /// <summary>How many times to retry an operation that failed transiently.</summary>
    /// <remarks>
    /// ⛔ Q-251 (audit): this field did not exist at all before — neither opening
    /// the connection nor reading was retried even once, unlike the
    /// neighbouring <see cref="PiWebApiDataSource"/>, where exactly this rule
    /// already applied (`MaxAttempts`). The discrepancy was not explained by any comment
    /// nearby, although the rest of the file explains every architectural decision — it was an
    /// oversight, not a deliberate choice. The value is the same as there: three
    /// attempts, not "until it works" — a source that is down does not come back
    /// through persistence.
    /// </remarks>
    public const int MaxAttempts = 3;

    /// <summary>Base delay between attempts; then it doubles (as in <see cref="PiWebApiDataSource"/>).</summary>
    public static TimeSpan RetryDelay => TimeSpan.FromSeconds(2);

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>The source refused authentication — not the same as unavailability (<c>H-20</c>).</summary>
    private const string AuthenticationRefused = "ECR-INT-0502";

    /// <summary>
    /// Catalog of AF elements and attributes.
    /// </summary>
    /// <remarks>
    /// ⚠ Object names were checked against the export of the current solution
    /// (<c>ECR_01_Air_PISqlClientExportedObjects.sql</c>): exactly
    /// <c>[Master].[Element].[Element]</c> and <c>[Master].[Element].[Attribute]</c>,
    /// not invented by analogy. The columns <c>UnitOfMeasure</c> and
    /// <c>ValueType</c> were additionally checked against the official AVEVA PI SQL DAS
    /// (RTQP Engine) Reference, Element schema
    /// (<c>docs.aveva.com/bundle/pi-sql-data-access-server-rtqp-engine/page/1016070.html</c>,
    /// as of 2026-03-12): previously the nonexistent <c>UOM</c> and
    /// <c>Type</c> (`Q-197`).
    /// </remarks>
    public const string DefaultCatalogQuery = """
        SELECT e.Name AS ElementName, a.Name AS AttributeName, a.UnitOfMeasure AS Uom, a.ValueType AS DataType, e.ID AS ElementId
        FROM [Master].[Element].[Attribute] a
        INNER JOIN [Master].[Element].[Element] e ON e.ID = a.ElementID
        ORDER BY e.Name, a.Name
        """;

    /// <summary>Configuration key by which the catalog query can be overridden.</summary>
    /// <remarks>
    /// ⚠ The queries are moved to **settings** (`P-11`). The object names
    /// <c>[Master].[Element].[Attribute]</c> were checked both against the export of the current
    /// solution and against the official schema (`Q-197`) — there is still no live PI SQL Client in the
    /// development environment, but the column name itself no longer needs
    /// checking. The configuration key remains in case the NCOC
    /// has an installed version of RTQP Engine where the database nevertheless differs.
    /// </remarks>
    public const string CatalogQueryKey = "PiSqlClient:CatalogQuery";

    /// <summary>Configuration key for the element template query.</summary>
    public const string TemplateQueryKey = "PiSqlClient:TemplateQuery";

    /// <summary>Configuration key for the values query.</summary>
    /// <remarks>
    /// ⚠ Two placeholders are available in the query template: <c>{template}</c> and
    /// <c>{attribute}</c>. Both are substituted as **literals** — RTQP
    /// requires them as such in the header of the values table, and a parameter is not
    /// parsed there. The time bounds and the element name remain ordinary
    /// <c>?</c> parameters.
    /// </remarks>
    public const string ValueQueryKey = "PiSqlClient:ValueQuery";

    /// <summary>Element template: needed because the values table function is parameterized by it.</summary>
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

        // ⛔ source-test-hang: the catalog is also a connection check: always a NEW connection, not a free one from the lease —
        // the check must test the network now, not a socket opened before a drop.
        // ✎ fx-source-test-orphans AC-3: PI SQL Client's DiscoverAsync is called only by the connection check; catalog browsing
        // goes through BrowseAsync/AttributesAsync (PiAfCatalogReader uses them for IHierarchicalCatalogSource) over a connection from the lease.
        return await WithConnectionAsync(source, connection => ReadCatalogAsync(connection, source, ct), ct, fresh: true)
            .ConfigureAwait(false);
    }

    /// <summary>Catalog of elements and attributes over an open connection (D-464: the connection is from the lease).</summary>
    private async Task<IReadOnlyList<SourceEntityDescriptor>> ReadCatalogAsync(
        OdbcConnection connection, Domain.Entities.External.DataSource source, CancellationToken ct)
    {
        using var command = NewCommand(connection);
        command.CommandText = Query(source.Code, CatalogQueryKey, DefaultCatalogQuery);

        var result = new List<SourceEntityDescriptor>();

        // ⚠ Streamed through the reader, not ToList() over everything: the AF catalog is
        // tens of thousands of rows, and materializing it in memory costs more
        // than the whole reading together.
        using var reader = await ExecuteAsync(command, CommandBehavior.SequentialAccess, ct)
            .ConfigureAwait(false);

        // ⚠ `ElementId` (the element GUID, S1) is optional: the catalog query
        // is overridden by configuration, and a text without it must keep working as before.
        var hasElementId = Enumerable.Range(0, reader.FieldCount)
            .Any(i => string.Equals(reader.GetName(i), "ElementId", StringComparison.OrdinalIgnoreCase));

        while (result.Count < MaxCatalogRows && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var element = reader["ElementName"] as string ?? string.Empty;
            var attribute = reader["AttributeName"] as string ?? string.Empty;

            // The access order is the column order: with SequentialAccess one cannot go backwards.
            var uom = reader["Uom"] as string;
            var dataType = reader["DataType"] as string;
            var elementId = hasElementId ? reader["ElementId"] : null;

            result.Add(new SourceEntityDescriptor(
                $"{element}|{attribute}",
                attribute,
                element,

                // ⚠ The unit goes into the catalog necessarily: it must be seen already
                // at configuration time, not a month later at reconciliation (FR-16.9).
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

        // ⛔ The query type is checked BEFORE connecting: without a configured text
        // an interpolated query is not replaced by a raw one (V-3, D-172). The source record
        // is read earlier — the query key may be the source's own for each source (<see cref="ScopedKey"/>).
        var queryText = request.Kind == SourceQueryKind.Interpolated
            ? ConfiguredOrRefuse(source.Code, InterpolatedQueryKey, request.Kind.ToString())
            : null;

        var (element, attribute) = Split(request.SourcePath);

        var result = await WithConnectionAsync(
                source,
                connection => ReadPageAsync(connection, source, request, queryText, element, attribute, ct),
                ct)
            .ConfigureAwait(false);

        // ✎ Audit 31.10 (G5): the answer of the fallback address is not proof of the absence of points (deletion of vanished ones — the collector).
        return result with { ServedBySecondary = Failover.IsOnSecondary(source.Id) };
    }

    /// <summary>One page of attribute values over an open connection (D-462: the connection is from the lease).</summary>
    private async Task<CollectionResult> ReadPageAsync(
        OdbcConnection connection,
        Domain.Entities.External.DataSource source,
        CollectionRequest request,
        string? queryText,
        string element,
        string attribute,
        CancellationToken ct)
    {
        // ✎ all1217-pi-data-flow: with an element ID — the template by ID (run cache) and the filter `e.ID = ?` (PiSqlClientElementIds).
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

            // No element with such a name — a path refusal, not an empty result: that would record coverage for
            // an interval in which there will never be data (fx-pi-sync-int0503).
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
            // The step is in seconds: this is how the query text from configuration receives it
            // (our contract, like Ts/Val/Uom; the shape of RTQP is set by the text itself).
            command.Parameters.Add(new OdbcParameter("step", OdbcType.Double)
            {
                Value = request.Step!.Value.TotalSeconds,
            });
        }

        // ⛔ Q-251: the same read that went without any retry — a one-off
        // RTQP timeout under load failed the whole interval at once.
        using var reader = await RetryAsync(
            () => ExecuteAsync(command, CommandBehavior.SequentialAccess, ct),
            IsTransientOdbcFailure,
            ct).ConfigureAwait(false);

        var points = await ReadSourcePointsAsync(reader, source.Code, request.SourcePath, request.MaxPoints, ct)
            .ConfigureAwait(false);

        // A full batch means the tail of the range remained unread —
        // and coverage for it must not be written.
        // ⚠ An empty batch is NOT considered truncated: with MaxPoints = 0 the condition
        // "reached the ceiling" would always be true, and points[^1] would fail on
        // an empty list — on a range that simply has no data.
        var truncated = points.Count > 0 && points.Count >= request.MaxPoints;

        return new CollectionResult(
            points,
            truncated ? [new TimeInterval(points[^1].Timestamp, request.ToUtc)] : [],
            null);
    }

    /// <summary>
    /// Window: a summary on the server, if <see cref="SummaryQueryKey"/> is configured;
    /// otherwise — the default local fold of raw points (<see cref="WindowFold"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ There is no default summary query text and there will not be (V-3, <c>D-172</c>): the names of
    /// RTQP table functions for summary are not confirmed in the repository, and
    /// an invented default would look like a working setting. The text is checked against the
    /// AVEVA PI SQL DAS (RTQP Engine) Reference by procedure <c>Q-197</c>.
    /// <para>
    /// Text contract: placeholders <c>{template}</c>, <c>{attribute}</c>,
    /// <c>{summary}</c> (<c>Total</c>/<c>Average</c>/<c>Minimum</c>/<c>Maximum</c>/<c>Count</c>)
    /// — as literals; <c>?</c> parameters — element, from, to. One row: <c>Val</c>,
    /// optional <c>Uom</c>, <c>PercentGood</c>, <c>PointCount</c>.
    /// ⚠ <c>Val</c> for <c>Total</c> is in "unit × second", as in the local fold.
    /// PI Total counts "per day" by default; the correction is up to the query text,
    /// otherwise the number is overstated 86,400 times and plausible (HQ-16).
    /// </para>
    /// </remarks>
    /// <param name="request">Window.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The source record comes before choosing the path: a summary query may also be the source's own.
        var source = await store.FindDataSourceAsync(request.DataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(
                         $"Джерело {request.DataSourceId} не існує або вимкнене.", request.DataSourceId);

        var configured = ConfiguredQuery(settings, source.Code, SummaryQueryKey);
        if (configured is null)
        {
            return await WindowFold.FromRawAsync(this, request, ct).ConfigureAwait(false);
        }

        if (request.ToUtc <= request.FromUtc)
        {
            throw new ArgumentException("Вікно порожнє або перевернуте.", nameof(request));
        }

        var (element, attribute) = Split(request.SourcePath);

        // ✎ all1217-pi-data-flow: the ID is explicit (an entity with a defined ID) or from the address "name{ID}"; without the filter `e.Name = ?` in
        // the summary text — entirely by name.
        var elementId = RequestElementId(request.ElementId, request.SourcePath);
        var byId = ByIdValueText(configured, elementId) is not null ? elementId : null;

        return await WithConnectionAsync(
                source,
                connection => ReadSummaryAsync(connection, source, request, configured, element, byId, attribute, ct),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Window summary over an open connection (D-464: the connection is from the lease).</summary>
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

        // The same rule as on the collection page: a missing element is a path refusal `0404` (fx-pi-sync-int0503).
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

        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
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

    /// <summary>Key of the interpolated query (HSE301 §4.3). There is no default text.</summary>
    /// <remarks>
    /// Placeholders <c>{template}</c>, <c>{attribute}</c> — as literals, as in
    /// <see cref="ValueQueryKey"/>; <c>?</c> parameters — element, from, to, step
    /// (seconds). The result — the same columns as for raw: <c>Ts</c>, <c>Val</c>,
    /// <c>Uom</c>, optional <c>Quality</c>.
    /// </remarks>
    public const string InterpolatedQueryKey = "PiSqlClient:InterpolatedQuery";

    /// <summary>Key of the window summary query (HSE301 §4.3). There is no default text.</summary>
    public const string SummaryQueryKey = "PiSqlClient:SummaryQuery";

    /// <summary>
    /// Query text from configuration (first the source's key, then the shared one — <see cref="ConfiguredQuery"/>)
    /// or the refusal <c>ECR-INT-0422</c> <c>.queryKindNotConfigured</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Person's decision 2026-09-29 ("we can access different databases on one AF server"):
    /// the source's key is for EVERY query, not only events. <c>configKey</c> here is both keys
    /// through " / ": the existing seed text of <c>.queryKindNotConfigured</c> ("set {configKey}") then
    /// advises the same thing that was checked, without changing the key text.
    /// </remarks>
    /// <param name="dataSourceCode">Source code.</param>
    /// <param name="key">Shared key.</param>
    /// <param name="kind">Query kind — for the refusal.</param>
    private string ConfiguredOrRefuse(string dataSourceCode, string key, string kind)
        => ConfiguredQuery(settings, dataSourceCode, key)
           ?? throw NotConfigured(
               dataSourceCode, key, kind, "err.ECR-INT-0422.queryKindNotConfigured",
               $"{ScopedKey(dataSourceCode, key)} / {key}");

    /// <summary>
    /// The refusal "query not configured" — one parameter shape for all PI SQL Client queries:
    /// <c>queryKind</c>, <c>dataSource</c>, <c>sourceConfigKey</c>, <c>sharedConfigKey</c>, <c>configKey</c>.
    /// </summary>
    /// <remarks>
    /// <c>configKey</c> is the placeholder of the seed text of its own <c>messageKey</c>: for
    /// <c>.queryKindNotConfigured</c> ("set {configKey}") — both keys through " / "; for
    /// <c>.eventQueryNotConfigured</c> ("set {sourceConfigKey} (or the shared {configKey})") — the shared one.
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

    /// <summary>Key of the attribute current-value query (S1, FEATURE-REGISTRY-SYNC). There is no default text.</summary>
    /// <remarks>
    /// ⛔ There is no default text for the same reason as in <see cref="InterpolatedQueryKey"/>
    /// (V-3): the RTQP table function for an attribute "snapshot" is not
    /// confirmed in the repository, and an invented default would look like a working setting.
    /// <para>
    /// Text contract: placeholders <c>{template}</c>, <c>{attribute}</c> —
    /// as literals; one <c>?</c> parameter — the element name. The first row of the
    /// result: <c>Ts</c>, <c>Val</c>, optional <c>Uom</c>, <c>Quality</c>
    /// (as in <see cref="ReadPointsAsync"/>). An empty result is a path refusal
    /// <c>ECR-INT-0503</c> <c>.currentValueUnreadable</c>, not "zero".
    /// </para>
    /// </remarks>
    public const string CurrentValueQueryKey = "PiSqlClient:CurrentValueQuery";

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Without <see cref="CurrentValueQueryKey"/> — a refusal <c>ECR-INT-0422</c>
    /// <c>.queryKindNotConfigured</c> BEFORE connecting (like the interpolated query, F4).
    /// The element does not exist — a path refusal <c>ECR-INT-0404</c>, the rest is read on.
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
                    // ✎ all1217-pi-data-flow: the address "name{ID}" (element list) — template and values by ID if the query text
                    // filters on `e.Name = ?`; otherwise — by name, as before (an ambiguous name is a path refusal).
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

    /// <summary>Current values of the "element|attribute" paths: the template — once per element, the value — once per path.</summary>
    /// <param name="paths">Paths.</param>
    /// <param name="templateOf">Element template lookup (name, ID from the address or <c>null</c>): found / none / name ambiguous.</param>
    /// <param name="pointOf">Current point (path, element, ID, template, attribute); <c>null</c> — not read.</param>
    /// <remarks>
    /// ⛔ L4-09: the element template was re-read for EVERY attribute — two RTQP queries per pair, i.e. on a
    /// reference with a dozen attributes ten times more calls to PI than needed. The cache is within the call:
    /// between calls an element's template may change.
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

            // ✎ all1217-pi-data-flow: the ID from the address "name{ID}" — same-named elements differ, the template cache is on (name, ID).
            var id = RequestElementId(null, path);
            if (!templates.TryGetValue((element, id), out var lookup))
            {
                lookup = await templateOf(element, id).ConfigureAwait(false);
                templates[(element, id)] = lookup;
            }

            // ⛔ L4-10: the same name in different AF branches — a value read by it may belong to another.
            // A path refusal, not "the first by order"; the other paths are read on.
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

    /// <summary>First row of the current-value query; <c>null</c> — empty or the timestamp is unreadable.</summary>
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
            // A current value with an unreadable timestamp is a refusal of the PATH, as
            // before F4e (then the row was silently skipped and the path likewise became
            // `.currentValueUnreadable`), not a refusal of the whole snapshot.
            return null;
        }
    }

    /// <summary>Key of the events query (HSE301 §4.7.2). There is no default text.</summary>
    /// <remarks>
    /// ⛔ There is no default text (V-3): the names of the RTQP flare event objects are not
    /// confirmed in the repository. Without a key — <c>ECR-INT-0422</c>
    /// <c>.eventQueryNotConfigured</c>, not an empty list.
    /// <para>
    /// Text contract: placeholder <c>{template}</c> — as a literal
    /// (<see cref="Literal"/>); <c>?</c> parameters — from and to, UTC (events that
    /// cross <c>[from, to)</c> are up to the text). The result — long form,
    /// a row per attribute: <c>EventId</c>, <c>StartTime</c> (required),
    /// <c>EventName</c>, <c>Template</c>, <c>EndTime</c>, <c>Modified</c>,
    /// <c>PrimaryElement</c>, <c>ParentId</c>, <c>AttrScope</c> (<c>E</c>/<c>P</c>),
    /// <c>AttrName</c>, <c>AttrValue</c>, <c>AttrUom</c>. An event without attributes —
    /// a row with <c>AttrName = NULL</c>. The rows of one event go consecutively
    /// (<c>ORDER BY StartTime, EventId</c>): the ceiling counts events (<see cref="SourceEventFolder"/>).
    /// </para>
    /// </remarks>
    public const string EventQueryKey = "PiSqlClient:EventQuery";

    /// <summary>Key of the event template catalog query. There is no default text.</summary>
    /// <remarks>
    /// Result: <c>Template</c>, optional <c>AttrScope</c>, <c>AttrName</c>,
    /// <c>AttrUom</c>, <c>AttrType</c>; a template without attributes — a row with <c>AttrName = NULL</c>.
    /// </remarks>
    public const string EventTemplateQueryKey = "PiSqlClient:EventTemplateQuery";

    /// <inheritdoc />
    /// <remarks>
    /// Does not need an element template (unlike <see cref="ReadAsync"/>):
    /// the event template arrives in the query. Without <see cref="EventQueryKey"/> — the source's own
    /// key or the shared one — a refusal <c>ECR-INT-0422</c> before connecting.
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

        // ✎ integ-pi-source-wizard lane 3: an entity with column roles is read by roles (view / query / template).
        if (query.Roles is { } roles)
        {
            return await ReadRoleEventsAsync(source, query, roles, from, to, ct).ConfigureAwait(false);
        }

        // PI-FLOW-C2: a view — always from the view; an event template without a configured events query — by the query by template.
        if (ReadsEventRows(query, source.Code))
        {
            return await ReadEventRowsFromViewOrTemplateAsync(source, query, from, to, ct).ConfigureAwait(false);
        }

        var text = EventQueryOrRefuse(EventQueryKey, IExternalDataSource.EventQueryKind, source.Code);

        return await WithConnectionAsync(
                source,
                async connection =>
                {
                    // ⛔ D-464: own event read timeout (`PiSqlClient:EventQueryTimeoutSeconds`, default 300 s):
                    // a full reconciliation of the yearly period is one query for the whole year, and the tag page's 60 s is too short for it.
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

    /// <summary>Events from the events query result (column contract — <see cref="EventQueryKey"/>).</summary>
    /// <remarks>
    /// Time — by the <see cref="EventTime"/> rule: <c>StartTime</c> is required, <c>EndTime</c>
    /// and <c>Modified</c> may be <c>NULL</c>; an unreadable type — refusal
    /// <c>.eventTimestampUnreadable</c>, a row without <c>EventId</c> — <c>.eventIdMissing</c>
    /// (both <c>ECR-INT-0422</c>). Public for tests: an <c>OdbcDataReader</c> cannot be created from outside.
    /// </remarks>
    /// <param name="reader">Open query result.</param>
    /// <param name="dataSource">Source code — for the refusal text.</param>
    /// <param name="template">Query template.</param>
    /// <param name="maxEvents">Event ceiling.</param>
    /// <param name="attributes">Which attributes to keep; empty — all.</param>
    /// <param name="ct">Cancellation.</param>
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

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = Row(reader);
            var id = Text(Column(row, "EventId"));
            if (string.IsNullOrWhiteSpace(id))
            {
                // Without an identifier an event can never be linked to a document row:
                // this is a defect of the query text, not a data state — a window refusal (422), not 500.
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

    /// <summary>Catalog of event templates from the query result (<see cref="EventTemplateQueryKey"/>).</summary>
    /// <param name="reader">Open query result.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<SourceEventTemplate>> ReadEventTemplatesAsync(
        DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var order = new List<string>();
        var byName = new Dictionary<string, List<SourceEventAttributeDescriptor>>(StringComparer.Ordinal);
        var rows = 0;

        while (rows < MaxCatalogRows && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows++;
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

        return [.. order.Select(name => new SourceEventTemplate(name, byName[name]))];
    }

    /// <summary>Event time in UTC — by the same rule as <see cref="Utc"/>, but with its own refusal key.</summary>
    /// <remarks>
    /// ⚠ The key is <c>.eventTimestampUnreadable</c>, not the point <c>.timestampUnreadable</c>:
    /// the latter's text talks about <c>Ts</c> and the values query, while here a person reads about an event.
    /// A <see cref="DateTime"/> without a zone is considered UTC — the ODBC result is already converted (<see cref="PiSqlClientClock"/>).
    /// </remarks>
    /// <param name="raw">Column value.</param>
    /// <param name="dataSource">Source code.</param>
    /// <param name="eventId">Event identifier.</param>
    /// <param name="field">Column: <c>StartTime</c>, <c>EndTime</c>, <c>Modified</c>.</param>
    /// <param name="required"><c>NULL</c> — a refusal, not <c>null</c>.</param>
    private static DateTime? EventTime(object? raw, string dataSource, string eventId, string field, bool required)
        => raw switch
        {
            DateTimeOffset zoned => zoned.UtcDateTime,
            DateTime unzoned => DateTime.SpecifyKind(unzoned, DateTimeKind.Utc),
            null or DBNull when !required => null,
            _ => throw EventTimestampUnreadable(dataSource, eventId, field, raw),
        };

    /// <summary>Refusal "the event time cannot be read".</summary>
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

    /// <summary>Events query text or the refusal <c>ECR-INT-0422</c> <c>.eventQueryNotConfigured</c>.</summary>
    /// <param name="key">Shared key.</param>
    /// <param name="kind">Query kind — for the refusal.</param>
    /// <param name="dataSourceCode">Source code: its own key first (<see cref="ConfiguredQuery"/>).</param>
    private string EventQueryOrRefuse(string key, string kind, string dataSourceCode)
        => ConfiguredQuery(settings, dataSourceCode, key)
           ?? throw NotConfigured(dataSourceCode, key, kind, "err.ECR-INT-0422.eventQueryNotConfigured", key);

    /// <summary>Events query text with the template substituted as a literal.</summary>
    /// <remarks>
    /// ⚠ The template as text, not a parameter: RTQP requires it as a literal (like
    /// <c>{template}</c> in <see cref="ValueQueryKey"/>), so it passes through
    /// <see cref="Literal"/> — doubling of the quote and a ban on control characters.
    /// Public for tests.
    /// </remarks>
    /// <param name="configured">Text from <see cref="EventQueryKey"/>.</param>
    /// <param name="template">Event template.</param>
    public static string EventQuery(string configured, string template)
    {
        ArgumentNullException.ThrowIfNull(configured);
        ArgumentNullException.ThrowIfNull(template);

        return configured.Replace("{template}", Literal(template), StringComparison.Ordinal);
    }

    /// <summary>Window bound in UTC: local time is converted, without a zone — considered UTC.</summary>
    private static DateTime AsUtc(DateTime value)
        => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>Text representation of a column value; <c>NULL</c> — <c>null</c>.</summary>
    private static string? Text(object? raw)
        => raw switch
        {
            null => null,
            string text => text,
            _ => Convert.ToString(raw, CultureInfo.InvariantCulture),
        };

    /// <summary>Key of the element list query under the root (reference sync, <c>D-212</c>). There is no default text.</summary>
    /// <remarks>
    /// ⛔ There is no default text (V-3, like <see cref="CurrentValueQueryKey"/>): how RTQP addresses
    /// the "root" (path, template, category) is the decision of a particular AF database, and an invented default
    /// would look like a working setting.
    /// <para>
    /// Text contract: one <c>?</c> parameter — the root (the entity's <c>EntityPath</c>, otherwise its code).
    /// Columns: <c>ElementId</c> (GUID), <c>ElementName</c>, optional <c>ElementPath</c>.
    /// The read address is <c>ElementName{ElementId}</c> (✎ all1217-pi-data-flow): <see cref="ReadCurrentAsync"/> looks up
    /// the element by ID (<c>e.ID = ?</c>) if the query text filters on <c>e.Name = ?</c>; otherwise — by name. Complete — fewer than <see cref="MaxCatalogRows"/>
    /// rows and every one has an <c>ElementId</c>.
    /// </para>
    /// </remarks>
    public const string ElementListQueryKey = "PiSqlClient:ElementListQuery";

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Without <see cref="ElementListQueryKey"/> — a refusal <c>ECR-INT-0422</c>
    /// <c>.queryKindNotConfigured</c> BEFORE connecting.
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
    /// Elements from the <see cref="ElementListQueryKey"/> result: <c>ElementId</c>, <c>ElementName</c>,
    /// optional <c>ElementPath</c> and <c>TemplateName</c> (AF template, the NAE tree); the read address is the name.
    /// </summary>
    /// <remarks>Public for tests: an <c>OdbcDataReader</c> cannot be created from outside.</remarks>
    /// <param name="reader">Open query result.</param>
    /// <param name="ceiling">Row ceiling; reaching it means the list is incomplete.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<SourceElementsResult> ReadElementsAsync(
        DbDataReader reader, int ceiling, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var elements = new List<SourceElement>();
        var rows = 0;
        var complete = true;

        while (rows < ceiling && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows++;
            var row = Row(reader);
            var id = Column(row, "ElementId") is { } raw ? Convert.ToString(raw, CultureInfo.InvariantCulture) : null;
            var name = Column(row, "ElementName") as string;

            // Without a GUID or a name an element can be neither matched nor read: the list is incomplete, not a failure.
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            {
                complete = false;
                continue;
            }

            // ✎ all1217-pi-data-flow: the read address "name{ID}" — AF names are not unique; ReadCurrentAsync reads by ID.
            elements.Add(new SourceElement(
                id, name, Column(row, "ElementPath") as string, $"{name}{{{id}}}", Column(row, "TemplateName") as string));
        }

        return new SourceElementsResult(elements, complete && rows < ceiling);
    }

    /// <summary>Summary query text with literals substituted.</summary>
    /// <param name="configured">Text from <see cref="SummaryQueryKey"/>.</param>
    /// <param name="template">Element template.</param>
    /// <param name="attribute">Attribute.</param>
    /// <param name="summary">Fold method: the PI summary type name.</param>
    /// <remarks>Public for tests: there is no live RTQP in the development environment.</remarks>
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

    /// <summary>Substitutes <c>{template}</c> and <c>{attribute}</c> as literals.</summary>
    private static string Fill(string query, string template, string attribute)
        => query
            .Replace("{template}", Literal(template), StringComparison.Ordinal)
            .Replace("{attribute}", Literal(attribute), StringComparison.Ordinal);

    /// <summary>
    /// Points from the query result: <c>Ts</c>, <c>Val</c>, optional <c>Uom</c> and <c>Quality</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Quality (D-4, §4.6) — from the <c>Quality</c> column, if the query returns it;
    /// no column or value — <c>Good</c>, as in <c>SqlDataSource</c>.
    /// The default <see cref="DefaultValueQuery"/> does NOT return a quality column: the two
    /// <c>NULL</c>s in the header of the values table are probably the state/error slots,
    /// but their semantics are not confirmed in the repository (like <c>Q-197</c>).
    /// To enable — via the <see cref="ValueQueryKey"/> text after checking against the AVEVA Reference.
    /// A PI system state as text (<c>I/O Timeout</c>) lands in
    /// <see cref="SourceDataPoint.ValueString"/> anyway and is not taken by a fold.
    /// <para>
    /// The row is read whole (<c>GetValues</c>): under <c>SequentialAccess</c>
    /// columns cannot be read out of order, and the order belongs to the text from
    /// configuration. Public for tests: an <c>OdbcDataReader</c> cannot be created from outside.
    /// </para>
    /// </remarks>
    /// <param name="reader">Open query result.</param>
    /// <param name="sourcePath">Attribute path for each point.</param>
    /// <param name="maxPoints">Batch ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public static Task<List<SourceDataPoint>> ReadPointsAsync(
        DbDataReader reader, string sourcePath, int maxPoints, CancellationToken ct)
        => ReadSourcePointsAsync(reader, nameof(ExternalTransport.PiSqlClient), sourcePath, maxPoints, ct);

    /// <summary>Points from the source query result; time — by the <see cref="Utc"/> rule.</summary>
    /// <remarks>
    /// ⛔ A row whose <c>Ts</c> timestamp cannot be read (<c>NULL</c>, a string, a number)
    /// is a refusal <c>ECR-INT-0422</c> <c>.timestampUnreadable</c>, not a skip
    /// (audit A7, like <c>SqlDataSource</c>). Before F4e such a row was silently
    /// dropped, and a failed interval was recorded in coverage as "fully collected".
    /// <para>
    /// ⚠ A separate name, not an overload of <see cref="ReadPointsAsync"/>: an overload
    /// makes the <c>cref</c> to the old method ambiguous (CS0419 — a build error).
    /// </para>
    /// </remarks>
    /// <param name="reader">Open query result.</param>
    /// <param name="dataSource">Source code — for the refusal text.</param>
    /// <param name="sourcePath">Attribute path for each point.</param>
    /// <param name="maxPoints">Batch ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<List<SourceDataPoint>> ReadSourcePointsAsync(
        DbDataReader reader, string dataSource, string sourcePath, int maxPoints, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var points = new List<SourceDataPoint>();
        DateTime? previous = null;

        while (points.Count < maxPoints && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = Row(reader);
            var timestamp = Utc(Column(row, "Ts"), dataSource, sourcePath);

            // ⛔ L3-10: the tail of a truncated batch is truthful only for an ordered
            // result — the same contract as in SqlDataSource (audit A7).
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

    /// <summary>Current row: column name → value.</summary>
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

    /// <summary>Column value; no column — <c>null</c>.</summary>
    private static object? Column(Dictionary<string, object?> row, string name)
        => row.TryGetValue(name, out var value) ? value : null;

    /// <summary>
    /// L3-09: the same address policy as when saving the source
    /// (<see cref="DataSourceEndpointPolicy.CheckSqlServerAddress"/>) — once more before connecting.
    /// </summary>
    /// <remarks>
    /// ⛔ As <c>SqlDataSource.RequireAllowedAddressAsync</c> (L3-05): saving checks only NEW
    /// addresses (D-245), so a source saved before the policy appeared would otherwise go with the service
    /// account to link-local/metadata without a check. The string is checked BEFORE the password is substituted.
    /// ✎ SRC-7: ~~only literals and known metadata names; there is no re-resolution here~~ — every server name of the string
    /// is resolved once more before connecting and checked by the same rule as when saving and in
    /// <c>SqlDataSource</c> (<see cref="DataSourceEndpointPolicy.IsResolvedNameForbidden"/> with
    /// <see cref="DataSourceEndpointPolicy.IsLinkLocal"/>): DNS could change after saving (rebinding). A name that
    /// does not resolve is not a policy refusal: the driver will fail by itself with its own clear error. ⚠ The residual risk —
    /// the gap between this resolution and the resolution in the driver — is named directly, as in <c>SqlDataSource</c>.
    /// <para>
    /// ⛔ SRC-1: the same full check as when saving (<see cref="DataSourceEndpointPolicy.CheckPiSqlClientConnectionString"/>)
    /// — a driver/DSN whitelist and dangerous keys. A string saved before the whitelist
    /// (<c>Driver={SQL Server};…;Trusted_Connection=Yes</c>) will not reach the ODBC driver manager: a refusal with a separate key
    /// <see cref="DriverNotAllowedKey"/>, so that the administrator sees what to fix (the source's Endpoint field).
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
                    // The name does not resolve (or it is not a DNS name) — the connection will fail by itself, with its own clear error.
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

        // ⚠ The refusal names the source and the verdict, not the contents of the connection string.
        // ✎ source-test-categories: "not configured" (our policy rejects the address) — as in SqlDataSource, not "unavailable".
        throw new SourceNotConfiguredException(
            SourceUnavailable,
            $"Адресу джерела {sourceCode} відхилено політикою адреси ({verdict}): збір не з'єднується.",
            new Dictionary<string, object?>
            {
                // The same key as SqlDataSource.cs: the same fact ("the address was rejected by the policy"); the driver is a separate fact.
                ["messageKey"] = verdict == EndpointVerdict.DriverNotAllowed ? DriverNotAllowedKey : "err.ECR-INT-0503.endpointForbidden",
                ["dataSource"] = sourceCode,
            });
    }

    /// <summary>SRC-1: connection refusal key — the ODBC driver or DSN of the saved source is outside the whitelist.</summary>
    public const string DriverNotAllowedKey = "err.ECR-INT-0503.endpointDriverNotAllowed";

    /// <summary>Opens a connection under the service account.</summary>
    /// <remarks>
    /// ⛔ The secret is taken <b>by name</b> from <c>SecretName</c> and never from
    /// configuration (FR-6.11, D-11). A connection string with a password is not logged:
    /// only the source's address remains in the refusal message.
    /// <para>
    /// ⛔ The adapter creates no artifacts in a foreign DB — no views and no
    /// tables. They do not ship with the application and become a source of breakage on
    /// an environment move (ER-I-01).
    /// </para>
    /// </remarks>
    private Task<OdbcConnection> OpenAsync(
        Domain.Entities.External.DataSource source, CancellationToken ct)
    {
        // ⛔ R-03: the source has already refused the saved password — we do not go to the driver at all (and do not decrypt) until
        // the password is replaced: every repeated attempt brings the account lockout closer.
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

    /// <summary>Saved credentials: Windows — <c>null</c>; UserPassword — decrypted at connection time.</summary>
    private ResolvedCredentials? StoredCredentials(Domain.Entities.External.DataSource source)
        => source.AuthMode == SourceAuthMode.UserPassword
            ? (credentials ?? throw new CredentialsUnreadableException(source.Code)).Resolve(source)
            : null;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ A check from the form body (§13.1): the same substitution point as the collection; the environment secret is NOT substituted
    /// (the new target does not get the service secret), the refusal marker is not set (nothing is saved). Its own
    /// <see cref="EndpointFailover"/>: an ephemeral entity has no id and does not touch the collection state.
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
    /// ODBC connection string with credentials — the ONLY substitution point (P-1126-SRCCRED, R-06, R-07, AC-3).
    /// </summary>
    /// <remarks>
    /// ⛔ UserPassword: all aliases of login/password and of Windows sign-in (<c>Trusted_Connection</c>, <c>Integrated Security</c>,
    /// <c>Persist Security Info</c>) are removed, then <c>UID</c>/<c>PWD</c> are set — the builder puts the value in
    /// braces, so <c>;</c>/<c>}</c>/<c>=</c> in a login or password do not add keys. Windows — as before the changes: the environment
    /// secret in <c>PWD</c>, if set.
    /// </remarks>
    internal static string BuildConnectionString(string endpoint, ResolvedCredentials? credentials, string? envSecret)
    {
        var builder = new OdbcConnectionStringBuilder(endpoint);

        if (credentials is not null)
        {
            foreach (var key in builder.Keys.Cast<string>().ToList())
            {
                if (SignInAliases.Contains(SourceConnectionString.NormalizeKey(key)))
                {
                    builder.Remove(key);
                }
            }

            // ⛔ The value is ALWAYS in braces (ODBC: `}` inside is doubled). The builder puts in braces only
            // values with `;`/`{`, and a password with a trailing space reached the driver trimmed (test AC-8).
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

    /// <summary>ODBC value in braces: read by the driver verbatim, with spaces, <c>;</c> and <c>}</c>.</summary>
    private static string Braced(string value) => "{" + value.Replace("}", "}}", StringComparison.Ordinal) + "}";

    /// <summary>ODBC keys that set the login, password or Windows sign-in (name without spaces, lower case).</summary>
    private static readonly HashSet<string> SignInAliases = new(StringComparer.Ordinal)
    {
        "uid", "user", "userid", "username", "pwd", "password",
        "trusted_connection", "trustedconnection", "integratedsecurity", "persistsecurityinfo", "authentication",
    };

    /// <summary>
    /// A CONNECTIVITY failure of an address — only <c>connectFailed</c> (ODBC did not connect after all retries). Credentials
    /// (SQLSTATE 28000), a corrupted connection string and an address rejected by the policy are not (D-462).
    /// </summary>
    internal static bool IsConnectFailure(Exception ex)
        => ex is BusinessRuleException { Details: { } details }
           && details.GetValueOrDefault("messageKey") is "err.ECR-INT-0503.connectFailed";

    /// <summary>Opens a connection to one address of the source (primary or fallback).</summary>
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
            // ⛔ A corrupted connection string is an unavailable source from the point of view of the
            // collection, not an unhandled exception somewhere in the depths. Otherwise the
            // run log would contain an "ArgumentException" with no hint that the
            // Endpoint field in the source configuration needs fixing.
            // ✎ source-test-categories: a corrupted string is "not configured" (fix the Endpoint field), as in SqlDataSource.
            throw new SourceNotConfiguredException(
                SourceUnavailable,
                // ⛔ SEC (TIER2): without `ex.Message` — it goes into `itg.CollectionRun.ErrorMessage`
                // and to the client; details — to the server log by correlation.
                $"Рядок з'єднання джерела {source.Code} не читається (кореляція {LogConnectionStringBroken(source.Code, ex)}); подробиці — в журналі сервера.",
                new Dictionary<string, object?>
                {
                    // The same key as SqlDataSource.cs: the same fact ("unreadable").
                    ["messageKey"] = "err.ECR-INT-0503.connectionStringBroken",
                    ["dataSource"] = source.Code,
                });
        }

        // SRC-1: the NORMALIZED string is checked — it (with duplicate keys folded to the last) is what goes to the driver.
        await RequireAllowedAddressAsync(source.Code, builder.ConnectionString, ct).ConfigureAwait(false);

        // ⛔ R-24: decryption — AFTER the address policy: a rejected address never sees the password. R-05: UserPassword
        // ignores the environment secret; the form check never substitutes it.
        var resolved = credentialsOf();
        var envSecret = stored && resolved is null && source.AuthMode == SourceAuthMode.Windows
            ? secrets.Find(source.SecretName)
            : null;
        string?[] known = [resolved?.Password.Reveal(), resolved?.UserName, envSecret];

        var connection = new OdbcConnection(BuildConnectionString(endpoint, resolved, envSecret));

        // ⛔ Q-222 (audit): previously it was disposed only in `catch (OdbcException)`
        // — any OTHER `OpenAsync` error (token cancellation, a timeout,
        // something unexpected) left the connection open forever. A `finally`
        // with a flag catches ALL paths, not only the named exception type.
        var opened = false;
        try
        {
            // ⛔ Q-251: opening is now retried (`RetryAsync`) — a short
            // ODBC network hiccup or a one-off RTQP timeout no longer
            // fails the whole interval on the first attempt. An authentication
            // refusal (SQLSTATE 28000) stays NOT transient:
            // `IsTransientOdbcFailure` deliberately returns `false` for it.
            // ⛔ H2: with a login and password only a TRANSPORT failure (OpenFailure.Transport) is repeated — an unknown
            // SQLSTATE may be a login refusal, and every retry would bring the account lockout closer.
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

    /// <summary>What kind of connection-open failure it is.</summary>
    internal enum OpenFailure
    {
        /// <summary>Login refusal (SQLSTATE 28000).</summary>
        Authentication,

        /// <summary>Network / timeout: repeated, switches to the fallback address.</summary>
        Transport,

        /// <summary>Anything else with a login and password: not repeated and does not switch (H2).</summary>
        Other,
    }

    /// <summary>
    /// SQLSTATEs that are considered TRANSPORT with a login and password (H2): <c>08S01</c> (link failure), <c>08001</c>
    /// (the client could not establish the connection — network/name), <c>HYT00</c> (timeout), <c>HYT01</c> (connection timeout).
    /// </summary>
    /// <remarks>
    /// ⚠ Which SQLSTATE PI SQL Client returns for a WRONG password is checked at AC-0 and recorded in the readiness
    /// letter: if it is not 28000 — add it to the <see cref="AuthenticationSqlState"/> branch.
    /// </remarks>
    internal static readonly IReadOnlySet<string> TransportSqlStates =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "08S01", "08001", "HYT00", "HYT01" };

    /// <summary>
    /// Classifies an open failure by SQLSTATE: 28000 — login; with Windows everything else is transport (as before the changes); with
    /// a login and password transport is only <see cref="TransportSqlStates"/>, the rest — <see cref="OpenFailure.Other"/>.
    /// </summary>
    /// <param name="states">SQLSTATEs of all driver errors.</param>
    /// <param name="userPassword">Whether the connection uses a login and password.</param>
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
    /// The exception that ends an unsuccessful open (a seam for tests: <see cref="OdbcException"/> cannot be created from outside the
    /// assembly). A login refusal with the saved password sets the marker (R-03, L2, L10).
    /// </summary>
    internal async Task<Exception> FailOpenAsync(
        Domain.Entities.External.DataSource source, bool stored, bool userPassword, IReadOnlyList<string> states,
        Exception raw, string?[] known)
    {
        var state = states.Count > 0 ? states[0] : "unknown";
        var failure = ClassifyOpenFailure(states, userPassword);

        // ⛔ An authentication refusal is separated from unavailability (`H-20`): without this a wrong password would look
        // like a temporarily unavailable RTQP — the collection would go into catch-up and report success.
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
                    // The same key as SqlDataSource.cs: the same fact ("credentials refused").
                    ["messageKey"] = "err.ECR-INT-0502.credentialsRefused",
                    ["dataSource"] = source.Code,
                });
        }

        return new BusinessRuleException(
            SourceUnavailable,
            $"PI SQL Client не з'єднується з {source.Code} (SQLSTATE {state}, кореляція {LogConnectFailure(source.Code, raw, state, known)}); подробиці — в журналі сервера.",
            new Dictionary<string, object?>
            {
                // `connectFailed` is what the fallback address switches on; `connectFailedNoRetry` is not (H2).
                ["messageKey"] = failure == OpenFailure.Transport
                    ? "err.ECR-INT-0503.connectFailed"
                    : "err.ECR-INT-0503.connectFailedNoRetry",
                ["dataSource"] = source.Code,
            });
    }

    /// <summary>SQLSTATE of an authentication refusal — "invalid authorization specification".</summary>
    /// <remarks>
    /// ⚠ Precisely the SQLSTATE, not the message text: the text depends on the driver
    /// and the OS language, and a substring search in it would fall apart on the very first machine
    /// with another locale.
    /// </remarks>
    private const string AuthenticationSqlState = "28000";

    /// <summary>SQLSTATE of the first driver error — a code safe to show, unlike the text.</summary>
    private static string SqlStateOf(OdbcException error)
        => error.Errors.Count > 0 ? error.Errors[0].SQLState : "unknown";

    /// <summary>Writes the full exception to the server log and returns the correlation for the error text.</summary>
    /// <remarks>
    /// ⛔ R-02: to the log goes <see cref="SafeLogException"/> (type, SQLSTATE, scrubbed message), not the exception itself:
    /// the driver text and <c>Errors[]</c> could quote a connection string with a password.
    /// </remarks>
    private string LogConnectFailure(string sourceCode, Exception error, string sqlState, string?[] secrets)
    {
        var correlationId = SafeErrorText.NewCorrelationId();
        LogConnectFailed(log, sourceCode, sqlState, correlationId, SafeLogException.Of(error, sqlState, secrets));
        return correlationId;
    }

    /// <summary>The same for a corrupted connection string (there are no credentials here yet; the scrubber removes pairs).</summary>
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

    /// <summary>Whether this is a refusal specifically of authentication.</summary>
    /// <param name="error">Driver exception.</param>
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

    /// <summary>Whether this ODBC refusal can be retried — everything except authentication.</summary>
    /// <remarks>
    /// ⛔ Q-251: an authentication refusal is not transient (`H-20`-like
    /// logic): the same password gives the same answer, and a retry would only
    /// lengthen the collection by the time of all attempts instead of an immediate signal that
    /// the source's credentials need fixing.
    /// </remarks>
    private static bool IsTransientOdbcFailure(Exception ex)
        => ex is OdbcException odbc && !IsAuthenticationFailure(odbc);

    /// <summary>
    /// Retries the operation with exponential backoff — the same loop as
    /// <c>PiWebApiDataSource.GetAsync</c>, generalized here: there are
    /// two call points (opening a connection and reading), not one.
    /// </summary>
    /// <remarks>
    /// ⚠ Public and generalized deliberately (`Q-251`): there is no live PI SQL Client
    /// in the development environment, and an <see cref="OdbcException"/> cannot be
    /// constructed from outside the assembly — both constructors in System.Data.Odbc are internal.
    /// This is the only way to verify the retry loop itself directly — with a substitute
    /// <paramref name="operation"/> and <paramref name="isTransient"/>, — just
    /// as <c>PiWebApiDataSource</c> does not need a live PI Web API to
    /// verify its retry, because the HTTP transport is substituted there.
    /// </remarks>
    /// <param name="operation">The operation we retry.</param>
    /// <param name="isTransient">Whether this particular exception is worth retrying.</param>
    /// <param name="ct">Cancellation: it also applies while waiting between attempts.</param>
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
                // A transient failure — falls into the delay and retry below.
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
            delay += delay;
        }
    }

    /// <summary>Query from configuration (first the source's own, then the shared one) or the default.</summary>
    private string Query(string dataSourceCode, string key, string fallback)
        => ConfiguredQuery(settings, dataSourceCode, key) ?? fallback;

    /// <summary>
    /// Query key own to the source: <c>PiSqlClient:{code}:EventQuery</c> for
    /// <c>PiSqlClient:EventQuery</c> — the same as <c>Sql:{code}:…</c> in <c>SqlDataSource</c>.
    /// </summary>
    /// <param name="dataSourceCode">Source code.</param>
    /// <param name="key">Shared key <c>PiSqlClient:…</c>.</param>
    public static string ScopedKey(string dataSourceCode, string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return key.StartsWith(KeyPrefix, StringComparison.Ordinal)
            ? key.Insert(KeyPrefix.Length, $"{dataSourceCode}:")
            : $"{KeyPrefix}{dataSourceCode}:{key}";
    }

    /// <summary>
    /// Query text from configuration: first the source's own key
    /// (<see cref="ScopedKey"/>), then the shared one; <c>null</c> — none at all.
    /// </summary>
    /// <remarks>
    /// ⚠ A query is a property of the <b>source</b>, not of the transport: two PI SQL sources
    /// (different AF databases, different event templates) need not share one text. Without
    /// its own key the behaviour is the same as before F4e — the shared key or the default text.
    /// Person's decision 2026-09-29: yes — for EVERY query (<c>Catalog</c>, <c>Template</c>,
    /// <c>Value</c>, <c>Interpolated</c>, <c>Summary</c>, <c>CurrentValue</c>, <c>ElementList</c>,
    /// events). An empty or blank source key = absent (like <c>ConfigurationSecretProvider</c>
    /// and <c>SqlDataSource</c>): an empty text is never a query.
    /// Public for tests: there is no live RTQP in the development environment.
    /// </remarks>
    /// <param name="settings">Settings channel.</param>
    /// <param name="dataSourceCode">Source code.</param>
    /// <param name="key">Shared key.</param>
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

    /// <summary>Timestamp from the query result in UTC.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><see cref="DateTimeOffset"/> — is <b>converted</b> to UTC: the zone is recorded in the value itself.</item>
    /// <item><see cref="DateTime"/> without a zone — is <b>considered UTC</b> (a relabelling, not a conversion).
    /// ✎ pi-sql-local-time: this is already true — the driver returns the CLIENT's local time (measured on live AF), and
    /// the ODBC result converts it to UTC at the boundary (<see cref="PiSqlClientClock"/>, <see cref="ExecuteAsync"/>),
    /// while the <c>?</c> bounds go into the query in the client's local time — the filter and the timestamps on one scale.</item>
    /// <item>everything else, including <c>NULL</c>, — a refusal <c>ECR-INT-0422</c>
    /// <c>.timestampUnreadable</c>, not a row skip.</item>
    /// </list>
    /// </remarks>
    /// <param name="raw">Column value.</param>
    /// <param name="dataSource">Source code — for the refusal text.</param>
    /// <param name="sourcePath">What was read — for the refusal text.</param>
    internal static DateTime Utc(object? raw, string dataSource, string sourcePath)
        => UtcOrNull(raw, dataSource, sourcePath) ?? throw TimestampUnreadable(dataSource, sourcePath, raw);

    /// <summary>Like <see cref="Utc"/>, but <c>NULL</c> is <c>null</c>, not a refusal.</summary>
    /// <param name="raw">Column value.</param>
    /// <param name="dataSource">Source code — for the refusal text.</param>
    /// <param name="sourcePath">What was read — for the refusal text.</param>
    internal static DateTime? UtcOrNull(object? raw, string dataSource, string sourcePath)
        => raw switch
        {
            null or DBNull => null,
            DateTimeOffset zoned => zoned.UtcDateTime,
            DateTime unzoned => DateTime.SpecifyKind(unzoned, DateTimeKind.Utc),
            _ => throw TimestampUnreadable(dataSource, sourcePath, raw),
        };

    private const string TimestampUnreadableKey = "err.ECR-INT-0422.timestampUnreadable";

    /// <summary>Refusal "the timestamp cannot be read" — the same key as <c>SqlDataSource</c>.</summary>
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

    /// <summary>Whether this is a refusal of <see cref="TimestampUnreadable"/>.</summary>
    private static bool IsTimestampRefusal(BusinessRuleException error)
        => error.Details is { } details
           && details.TryGetValue("messageKey", out var key)
           && string.Equals(key as string, TimestampUnreadableKey, StringComparison.Ordinal);

    /// <summary>Catalog key of the refusal "the element name is ambiguous" (L4-10).</summary>
    internal const string ElementNameAmbiguousKey = "err.ECR-INT-0422.elementNameAmbiguous";

    /// <summary>Result of looking up an element template by name.</summary>
    /// <param name="Template">Template; <c>null</c> — no element (or the name is ambiguous).</param>
    /// <param name="Ambiguous">Several elements were found by name: reading by it is not allowed.</param>
    internal readonly record struct TemplateLookup(string? Template, bool Ambiguous)
    {
        /// <summary>No element.</summary>
        public static TemplateLookup Missing => new(null, false);

        /// <summary>Exactly one element with such a template.</summary>
        /// <param name="template">Template.</param>
        public static TemplateLookup Found(string? template) => new(template, false);

        /// <summary>Several elements with such a name.</summary>
        public static TemplateLookup AmbiguousName => new(null, true);
    }

    /// <summary>Element template for reading by path: an ambiguous name or a missing element is a path refusal.</summary>
    /// <remarks>
    /// ⛔ fx-pi-sync-int0503: a missing element used to return a result with code <c>ECR-INT-0503</c> without a reason, and
    /// the collection run showed "source unavailable" although the source answered (live: an entity with a view name instead of
    /// an AF element). Now — the same path refusal as in reading current values (<see cref="ReadCurrentPathsAsync"/>):
    /// <c>ECR-INT-0404 sourcePathNotFound</c>. The interval likewise remains uncovered (an exception, not an empty result).
    /// </remarks>
    /// <param name="lookup">Template lookup result.</param>
    /// <param name="dataSource">Source code.</param>
    /// <param name="sourcePath">Path being read.</param>
    internal static string RequireTemplate(TemplateLookup lookup, string dataSource, string sourcePath)
        => lookup.Ambiguous
            ? throw ElementNameAmbiguous(dataSource, sourcePath)
            : lookup.Template ?? throw SourcePathNotFound(dataSource, sourcePath);

    /// <summary>Refusal "the path (element) does not exist in the source" — the key and parameters are the same as in the path check.</summary>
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

    /// <summary>Refusal "the element name is ambiguous" for paths read by a whole query.</summary>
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

    /// <summary>Element template by name; <see cref="TemplateLookup.Missing"/> — no element.</summary>
    /// <remarks>
    /// ⛔ L4-10: up to TWO rows are read, not the first by order. An element name in AF is unique only
    /// within its parent; the query `WHERE e.Name = ?` sees the whole database, so the second row is a namesake outside the root
    /// of the entity, and its value must not be passed off as the value of the needed element.
    /// </remarks>
    private async Task<TemplateLookup> TemplateAsync(
        OdbcConnection connection, string dataSourceCode, string element, CancellationToken ct)
    {
        using var command = NewCommand(connection);
        command.CommandText = Query(dataSourceCode, TemplateQueryKey, DefaultTemplateQuery);
        command.Parameters.Add(new OdbcParameter("element", OdbcType.NVarChar) { Value = element });

        // ⛔ Q-251: this call is part of the `ReadAsync` path (the only caller
        // below), so it is retried by the same rule rather than remaining a hole
        // inside a just-fixed method.
        // ⚠ Without `SingleRow`: this mode asks the driver to return one row, but we need to see the second.
        using var reader = await RetryAsync(
            () => ExecuteAsync(command, CommandBehavior.Default, ct),
            IsTransientOdbcFailure,
            ct).ConfigureAwait(false);

        return await LookupAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>Parse of the template query result: empty / one row / more than one.</summary>
    /// <param name="reader">Template query result reader.</param>
    /// <param name="ct">Cancellation.</param>
    internal static async Task<TemplateLookup> LookupAsync(DbDataReader reader, CancellationToken ct)
    {
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return TemplateLookup.Missing;
        }

        var template = reader["Template"] as string;

        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? TemplateLookup.AmbiguousName
            : TemplateLookup.Found(template);
    }

    /// <summary>
    /// Values query via the table <c>[Master].[Element].[Value]</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ The template and the attribute path are substituted as <b>text</b>, not as
    /// parameters, and this is not an oversight: RTQP requires them as literals in the header of the
    /// values table — a parameter is not parsed there. So both pass through
    /// <see cref="Literal"/>: doubling of the quote and a ban on control characters.
    /// The time bounds and the element name remain ordinary parameters.
    /// </remarks>
    private string ValueQuery(string dataSourceCode, string template, string attribute)
        => Fill(Query(dataSourceCode, ValueQueryKey, DefaultValueQuery), template, attribute);

    /// <summary>Default values query; overridden via configuration.</summary>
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

    /// <summary>Literal for the header of the values table.</summary>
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

    /// <summary>Point value: a number or text, never both.</summary>
    /// <remarks>
    /// ⛔ A <c>double</c> from the source is converted to <c>decimal</c> here, at the boundary,
    /// and does not exist further on (D-30). Report numbers are reconciled to the kopeck, while
    /// double precision gives a discrepancy that nobody can explain.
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

            // ⚠ A date is ISO 8601 ("O"), not ToString() by the thread culture: the same
            // attribute would give different text on different servers (and an eternal "discrepancy").
            DateTime date => (null, date.ToString("O", CultureInfo.InvariantCulture)),
            DateTimeOffset date => (null, date.ToString("O", CultureInfo.InvariantCulture)),

            // An unfamiliar type is not guessed: a text representation is visible in the
            // collection report, a substituted zero is not.
            _ => (null, raw.ToString()),
        };

    /// <summary>
    /// Parses a path into an element and an attribute. ✎ all1217-pi-data-flow: the <c>{ID}</c> suffix of same-named elements
    /// (<see cref="ElementAddresses"/>) is cut off — the element name without it; the ID itself goes into <see cref="CollectionRequest.ElementId"/>.
    /// </summary>
    internal static (string Element, string Attribute) Split(string sourcePath)
    {
        var separator = sourcePath.LastIndexOf('|');

        return separator > 0
            ? (ElementNameOf(sourcePath[..separator]), sourcePath[(separator + 1)..])
            : (sourcePath, sourcePath);
    }

    /// <summary>Element name without the <c>{ID}</c> suffix (<c>{}</c> are forbidden in AF names — a real name will not be cut).</summary>
    internal static string ElementNameOf(string element)
    {
        var open = element.LastIndexOf('{');
        return open > 0 && element.EndsWith('}') ? element[..open] : element;
    }

    /// <summary>
    /// ✎ pi-sql-local-time: the ONLY ODBC command execution of the adapter — the result gives time already in UTC
    /// (<see cref="PiSqlClientClock.Reader"/>); time bounds go as parameters through <see cref="PiSqlClientClock.Parameter"/>.
    /// </summary>
    private async Task<DbDataReader> ExecuteAsync(OdbcCommand command, CommandBehavior behavior, CancellationToken ct)
        => clock.Reader(await command.ExecuteReaderAsync(behavior, ct).ConfigureAwait(false));

    /// <summary>Command with the timeout from configuration (D-462), not the driver's default 30 s.</summary>
    private OdbcCommand NewCommand(OdbcConnection connection) => NewCommand(connection, commandTimeoutSeconds);

    /// <summary>Command with a given timeout (D-464: event reading has its own).</summary>
    private static OdbcCommand NewCommand(OdbcConnection connection, int timeoutSeconds)
    {
        var command = connection.CreateCommand();
        command.CommandTimeout = timeoutSeconds;
        return command;
    }

    /// <summary>
    /// D-464: reading over a leased connection — every read method of the adapter, not only the tag page (D-462).
    /// </summary>
    /// <remarks>
    /// ⛔ Previously events, event templates, current values, the element list, the window summary and the catalog opened
    /// a NEW ODBC connection (with open retries and address switching) on every call — an events sync that reads
    /// several templates and pages made as many RTQP handshakes. Now there is one connection per adapter instance
    /// (task scope). ⚠ It is returned for reuse only after a SUCCESSFUL read: any failure
    /// (timeout, drop, data failure) closes its own connection, and the next read opens a new one — by the same
    /// <see cref="OpenAsync"/>, i.e. with the same switch to the fallback address (D-462).
    /// </remarks>
    private Task<T> WithConnectionAsync<T>(
        Domain.Entities.External.DataSource source, Func<OdbcConnection, Task<T>> read, CancellationToken ct,
        bool fresh = false)
        => slot.UseAsync(AddressOf(source), fresh, () => OpenAsync(source, ct), read, ct);

    /// <remarks>
    /// ✎ R-20: and the string version — after credentials are replaced, a free connection with the old password is not taken.
    /// The source is also part of the key: a changed source or another source — a new connection.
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
                // The same key as SqlDataSource.cs/CollectionRunner.cs/PiAfCatalogReader.cs.
                ["messageKey"] = "err.ECR-INT-0503.sourceMissing",
                ["dataSourceId"] = dataSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
}

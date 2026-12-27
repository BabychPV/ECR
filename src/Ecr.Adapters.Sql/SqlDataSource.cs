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
/// Reading from an arbitrary SQL database — a source that has nothing to do with PI (FR-11.8).
/// </summary>
/// <remarks>
/// The named case is <b>FLERT</b> (`B14` §7): an external DB with time series of
/// gas and liquid volumes. It **does not disappear after the transition** — unlike the
/// PI AF templates, which are switched off after the section cutover, FLERT remains
/// the only supplier of real measurements.
/// <para>
/// ⛔ No synonyms, no linked server: today access to FLERT is done through
/// synonyms (by a procedure that rewires the old system), and this is exactly what
/// we are abandoning (`B18` §14.5). A synonym binds OUR schema to a foreign server:
/// it survives deployment, is not visible in migrations and breaks silently on
/// an environment move. Here the source is a connection string in
/// <c>ext.DataSource.Endpoint</c>, i.e. configuration that can be seen.
/// </para>
/// <para>
/// ⛔ The queries have NO default value, and this is not an oversight. The names of FLERT tables and
/// columns are a fact about the customer's world that is not in this repository;
/// an invented default would look like a working setting and would silently collect
/// emptiness. Instead <b>our</b> side of the contract is strict: the names of
/// the result columns and the set of parameters (see <see cref="ValueQueryKey"/>).
/// </para>
/// <para>
/// ⛔ <see cref="IExternalDataSource.ReadCurrentAsync"/> is deliberately NOT
/// overridden: the default implementation refuses with <c>ECR-INT-0422</c>
/// (<c>.currentValueNotSupported</c>). Reference data is not synchronized from a SQL source —
/// the master there is ECR (D-50, D-199), and FLERT gives time series, not
/// element attributes.
/// ✎ <c>D-476</c> (person 11.11): an exception — the FLERT gas composition. Its master is FLERT, ECR keeps a read-only
/// copy; it is read not by this method but by <see cref="ReadTableAsync(int, string, string, int, CancellationToken)"/> (the whole reference in one query
/// <see cref="CompositionQueryKey"/>), and the copy is written by the sync task, not by the adapter.
/// </para>
/// <para>
/// ⛔ Read-only (<c>D-44</c>): <see cref="ReadTableAsync(int, string, string, int, CancellationToken)"/> runs the configured query in a transaction that
/// is ALWAYS rolled back, so even a query with a write leaves nothing in the source; access is a separate FLERT login with
/// only <c>EXECUTE</c> on the read procedure (installation guide). Guard — <c>FlertReadOnlyAdapterTests</c>.
/// </para>
/// </remarks>
/// <param name="store">Reading of the source configuration.</param>
/// <param name="secrets">Secret value by name (FR-6.11).</param>
/// <param name="settings">Settings channel: query texts.</param>
/// <param name="logger">Log: the full exception of a connection failure (it does not go into the error text).</param>
/// <param name="credentials">UserPassword credentials (P-1126-SRCCRED): decrypted at connection time.</param>
/// <param name="rejections">Marker of an authentication failure with the saved password (R-03).</param>
public sealed partial class SqlDataSource(
    ICollectionStore store, ISecretProvider secrets, ISecretProvider? settings = null,
    ILogger<SqlDataSource>? logger = null,
    IDataSourceCredentialResolver? credentials = null, IDataSourceCredentialRejections? rejections = null)
    : IExternalDataSource, IExternalTableSource, IExternalConnectionCheck, IExternalConnectionProbe
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Ceiling of catalog rows per traversal.</summary>
    /// <remarks>The same reason as in the neighbouring transport: the catalog is read by
    /// a person, and twenty thousand rows in a dropdown is not completeness.</remarks>
    public const int MaxCatalogRows = 20_000;

    /// <summary>How many times to retry an operation that failed transiently.</summary>
    public const int MaxAttempts = 3;

    /// <summary>Ceiling of the entity path length — the same as in <c>ext.SourceEntity.EntityPath</c>.</summary>
    public const int MaxSourcePath = 400;

    /// <summary>Base delay between attempts; then it doubles.</summary>
    public static TimeSpan RetryDelay => TimeSpan.FromSeconds(2);

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>The source refused authentication — not the same as unavailability (<c>H-20</c>).</summary>
    private const string AuthenticationRefused = "ECR-INT-0502";

    /// <summary>
    /// The result of the values query does not meet the contract — the timestamp is unreadable or
    /// goes out of order (audit A7). The same code as "the query type is not executed":
    /// both are a configuration defect that repetition does not fix, so not <c>0503</c>.
    /// </summary>
    private const string ResultRefused = IExternalDataSource.QueryRefusedCode;

    /// <summary>Catalog query key.</summary>
    /// <remarks>
    /// The result must have the columns <c>Code</c>, <c>DisplayName</c>,
    /// <c>EntityPath</c>, <c>Uom</c>, <c>DataType</c>. Of these only
    /// <c>Code</c> is required — the rest may be <c>NULL</c> or absent.
    /// </remarks>
    public const string CatalogQueryKey = "Sql:CatalogQuery";

    /// <summary>Values query key.</summary>
    /// <remarks>
    /// Parameters — <c>@path</c>, <c>@from</c>, <c>@to</c>; the bounds are half-open
    /// (<c>@from</c> inclusive, <c>@to</c> exclusive). Result columns —
    /// <c>Ts</c>, <c>Val</c> and, if present, <c>Uom</c> and <c>Quality</c>.
    /// <para>
    /// ⛔ Rows — <c>ORDER BY</c> the timestamp (non-descending): the tail of a truncated batch
    /// stands on this, and the adapter rejects a violation (audit A7). <c>Ts</c> is
    /// <c>datetimeoffset</c> (converted to UTC) or a date-time without a zone
    /// (considered UTC — an assumption, see <c>Timestamp</c>).
    /// </para>
    /// <para>
    /// ⛔ Parameters are real <see cref="SqlParameter"/>s, not substitution into the
    /// text. The neighbouring <c>PiSqlClientDataSource</c> is forced to substitute the
    /// template and attribute as literals, because RTQP does not parse a parameter in the header of the
    /// values table; there is no such limitation here, hence no concatenation.
    /// </para>
    /// </remarks>
    public const string ValueQueryKey = "Sql:ValueQuery";

    /// <summary>Key of the FLERT gas composition query (<c>D-476</c>) for <see cref="ReadTableAsync(int, string, string, int, CancellationToken)"/>.</summary>
    /// <remarks>
    /// Result columns — the shape of <see cref="Application.Registries.Flert.FlertSourceColumns"/> (stream, case, composition value,
    /// validity windows; current and historical versions; other names — by setting). There is NO default text: the query (usually
    /// <c>EXEC &lt;schema&gt;.&lt;procedure&gt;;</c>) is set by the site. The source's own key
    /// <c>Sql:&lt;code&gt;:CompositionQuery</c> overrides the shared one, as for the other queries.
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
            // ⛔ b14 (AC-3): the connection OPENED, so this is not "unavailable" but a catalog query failure (no object, rights,
            // syntax). The raw source text goes only to the log (S3); the exception text carries the number and correlation.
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
            // ✎ source-test-categories: the catalog query timeout (SqlClient -2) is "timeout", not "unreachable": the raw SqlException
            // was counted by the probe as a DbException. The raw source text is only in the InnerException (log), not in the message.
            throw new TimeoutException($"Запит каталогу SQL-джерела {source.Code} не вклався в час очікування.", ex);
        }
    }

    /// <summary>Number "timeout expired" of the SqlClient — a timeout, not a query error.</summary>
    private const int QueryTimeoutError = -2;

    /// <summary>Reads the catalog over an open connection.</summary>
    /// <param name="connection">Open connection.</param>
    /// <param name="query">Catalog query text.</param>
    /// <param name="ct">Cancellation.</param>
    private static async Task<IReadOnlyList<SourceEntityDescriptor>> ReadCatalogAsync(
        SqlConnection connection, string query, CancellationToken ct)
    {
        await using var command = new SqlCommand(query, connection);

        var result = new List<SourceEntityDescriptor>();

        // ⛔ Without SequentialAccess, unlike the neighbouring transport. There
        // the query is ours and the column order is known; here the query is configuration, so the
        // column order is set by the customer. In sequential mode an access to a
        // column "backwards" throws an exception, and a source with columns in a different
        // order would fail with an error that has nothing to do with the cause.
        await using var reader = await RetryAsync(
            () => command.ExecuteReaderAsync(ct),
            IsTransientSqlFailure,
            ct).ConfigureAwait(false);

        var columns = Columns(reader);

        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (result.Count >= MaxCatalogRows)
            {
                // The person sees a mark that the catalogue goes on.
                result.Add(new SourceEntityDescriptor(
                    SourceCatalogKinds.TruncatedCode,
                    result.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    null, null, null, null, SourceCatalogKinds.Truncated));
                break;
            }

            var code = Text(reader, columns, "Code");

            if (string.IsNullOrWhiteSpace(code))
            {
                // A row without a code cannot create an entity: `ext.SourceEntity` is
                // unique by `(DataSourceId, Code)`. Skipping silently is better
                // than creating an entity with an empty key.
                continue;
            }

            result.Add(new SourceEntityDescriptor(
                code,
                Text(reader, columns, "DisplayName"),
                Text(reader, columns, "EntityPath"),

                // ⚠ The source unit goes into the catalog necessarily: it must be seen
                // at configuration time, not a month later at reconciliation (FR-16.9).
                Text(reader, columns, "Uom"),
                Text(reader, columns, "DataType")));
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ The same opening as in the collection (<see cref="OpenAsync"/>: address policy, catalog, secret, retry
    /// of transient failures, authentication separately), and <c>SELECT 1</c> — a query that does not depend on the customer's
    /// schema. Read-only (<c>D-44</c>).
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

        // ⛔ Only raw points (HSE301 F4, D-172): the values query contract
        // (`ValueQueryKey`) has no step, and an interpolated query would silently
        // get raw rows. The refusal comes BEFORE the source and before the query lookup.
        if (request.Kind != SourceQueryKind.Raw)
        {
            throw IExternalDataSource.QueryKindNotSupported(request.Kind, Transport);
        }

        var source = await store.FindDataSourceAsync(request.DataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(request.DataSourceId);

        var query = Query(source.Code, ValueQueryKey);

        await using var connection = await OpenAsync(source, ct).ConfigureAwait(false);
        await using var command = new SqlCommand(query, connection);

        // ⛔ Precisely parameters. `SourcePath` comes from the mapping configuration,
        // i.e. from the database, and inserted into the query text it would be an injection from
        // our own storage — the worst kind, because the source looks
        // trusted.
        //
        // ⚠ The size is declared CONSTANT (`MaxSourcePath` — the ceiling of
        // `ext.SourceEntity.EntityPath`), not derived from the value: otherwise
        // every path length gives the source server its own query plan.
        // A longer path is REJECTED, not truncated: a truncated path is not an
        // error but silence, because the source will honestly answer "there is no such".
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

        // ⛔ Without SequentialAccess — the same reason as in DiscoverAsync:
        // the column order here belongs to the query from configuration, not to us.
        await using var reader = await RetryAsync(
            () => command.ExecuteReaderAsync(ct),
            IsTransientSqlFailure,
            ct).ConfigureAwait(false);

        var columns = Columns(reader);
        DateTime? previous = null;

        while (points.Count < request.MaxPoints && await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            // ⛔ A row with an unread timestamp is NOT skipped (audit A7).
            // Until then `continue` silently dropped, for example, all rows with a
            // `datetimeoffset` column: the batch came out empty and untruncated, and the run
            // recorded coverage for the whole interval — a hole that catch-up
            // will never find.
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

        // A full batch followed by one more row means the tail of the range remained
        // unread — and coverage for it must not be written (ER-I-03).
        // ⚠ An empty batch is NOT considered truncated: with MaxPoints = 0 the condition would
        // be always true, and points[^1] would fail on an empty list.
        // ⚠ We ask about truncation by the NEXT row, not by a counter: exactly
        // MaxPoints rows is an interval read to the end, not a tail.
        var truncated = points.Count > 0
                        && points.Count >= request.MaxPoints
                        && await reader.ReadRowAsync(ct).ConfigureAwait(false);

        if (truncated)
        {
            // ⛔ The tail `[last timestamp, ToUtc)` is truthful only when the
            // unread part lies LATER than the read part. The order of the prefix was
            // verified above; the first unread row is checked here —
            // otherwise a query that is ordered "almost" would declare as the tail
            // an interval in which there is no skipped point.
            EnsureOrdered(
                previous, Timestamp(reader, columns, source.Code, request.SourcePath), source.Code, request.SourcePath);
        }

        return new CollectionResult(
            points,
            truncated ? [new TimeInterval(points[^1].Timestamp, request.ToUtc)] : [],
            null);
    }

    /// <summary>Empty set of parameters of a table query.</summary>
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>();

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Read-only: the query runs in a transaction that is NEVER committed — an explicit rollback after reading, and on
    /// any exception the rollback is done by disposing the transaction. A query with a write (a configuration error or a
    /// procedure that suddenly began writing) leaves nothing in the source (<c>D-44</c>, <c>D-476</c>).
    /// <para>
    /// ⚠ Without retrying the execution (only opening the connection is retried, <see cref="OpenAsync"/>): a retry
    /// inside a transaction after a transient failure would work on a doomed transaction. The sync will repeat
    /// on the next run, the copy remains the previous one meanwhile.
    /// </para>
    /// <para>
    /// ⚠ Without <c>SequentialAccess</c> and reading all columns by name — the column order is set by the text of the
    /// customer's query (as in <see cref="DiscoverAsync"/>).
    /// </para>
    /// </remarks>
    public Task<ExternalTable> ReadTableAsync(
        int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
        => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, NoParameters, maxRows, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ integ-calc-subject: values are parameters of <see cref="SqlCommand"/> (not query text); a date is <c>date</c>, the rest is the
    /// inferred type. The rest of the behaviour is the same: a transaction that is always rolled back.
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
            throw new ArgumentException($"The SQL source query key must start with 'Sql:': {queryKey}.", nameof(queryKey));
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

            while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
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

        // ⛔ Rollback, not commit — always (see remarks).
        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

        return new ExternalTable(columns, rows, truncated);
    }

    /// <summary>Query text: first the source's own query, then the shared one, then the caller's non-secret fallback.</summary>
    /// <param name="code">Source code — so that FLERT and a neighbouring SQL database do not share one query.</param>
    /// <param name="key">Query key.</param>
    /// <param name="fallback">Text from the caller's appsettings (<c>Flert:Sync:CompositionQuery</c>); <c>null</c> — none.</param>
    /// <remarks>
    /// ⚠ The settings channel here is the same <see cref="ISecretProvider"/> as in
    /// <c>PiSqlClientDataSource</c>. A query is not a secret, and reading it through the secrets
    /// port is not pretty; but a second road to configuration in the neighbouring
    /// adapter would cost more than this awkwardness.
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
            // ⛔ We do not invent a query. A source without it is not "empty" but
            // unconfigured, and this must be said by the key that is missing: otherwise
            // the configuration is searched for in code that will not exist.
            // ⚠ b14 source-test-flert (AC-2/AC-3): the type "not configured", not just 0503 — the connection probe otherwise
            // said "unavailable"; it is the CATALOG that is missing — the probe checks the connection (CheckConnectionAsync).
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
    /// L3-05 (<c>D-279</c>): the same address policy as when saving the source — once more before
    /// connecting.
    /// </summary>
    /// <remarks>
    /// ⛔ Saving checks only NEW addresses (<c>D-245</c>: existing sources are not
    /// retroactively checked), and the name between saving and connecting may resolve differently. The string is
    /// normalized by <see cref="SqlConnectionStringBuilder"/> (key synonyms are folded), so the policy
    /// sees exactly where the client will go. The password is not substituted yet — the secret does not pass through the policy.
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
                    // The name does not resolve — the connection will fail by itself, with its own clear error.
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
        // ⚠ b14 (AC-3): "not configured" — our policy rejects the address, nobody went to the source.
        throw new SourceNotConfiguredException(
            SourceUnavailable,
            $"Адресу джерела {code} відхилено політикою адреси ({verdict}): збір не з'єднується.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0503.endpointForbidden",
                ["dataSource"] = code,
            });
    }

    /// <summary>Opens a connection under the service account.</summary>
    /// <remarks>
    /// ⛔ The secret is taken <b>by name</b> and never from configuration (FR-6.11,
    /// D-11). A connection string with a password is not logged.
    /// </remarks>
    /// <param name="source">Source from <c>ext.DataSource</c>.</param>
    /// <param name="ct">Cancellation.</param>
    private Task<SqlConnection> OpenAsync(Domain.Entities.External.DataSource source, CancellationToken ct)
    {
        // ⛔ R-03: the source has already refused the saved password — we do not go to the server until the password is replaced.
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
    /// <remarks>⛔ From the form body (§13.1): the environment secret is not substituted, the refusal marker is not set.</remarks>
    public async Task ProbeAsync(
        Domain.Entities.External.DataSource spec, ResolvedCredentials? credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);

        await using var connection = await OpenWithAsync(spec, () => credentials, stored: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// SqlClient connection string with credentials — the ONLY substitution point (P-1126-SRCCRED, R-06, R-07, AC-3).
    /// </summary>
    /// <remarks>
    /// ⛔ UserPassword: <c>UserID</c>/<c>Password</c> via the builder (it folds the synonyms <c>UID</c>/<c>PWD</c> itself),
    /// <c>IntegratedSecurity=false</c>, <c>PersistSecurityInfo=false</c>. Windows — as before the changes: the environment secret in
    /// <c>Password</c>, if set.
    /// </remarks>
    /// <param name="builder">Parsed connection string (after the address policy and the catalog).</param>
    /// <param name="credentials">Credentials; <c>null</c> — Windows.</param>
    /// <param name="envSecret">Environment secret (Windows only).</param>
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
            // A corrupted connection string is an unavailable source from the collection's point of view,
            // not an unhandled exception: otherwise the run log would contain
            // an "ArgumentException" with no hint that the Endpoint field is what needs fixing.
            // ⚠ The key values are parsed by the builder itself: `Connect Timeout=abc`, `User Instance=0` —
            // FormatException, `Max Pool Size=99999999999` — OverflowException (review an33d, P3-4).
            // ⚠ b14 (AC-3): "not configured" — fix the Endpoint field, not the network.
            throw new SourceNotConfiguredException(
                SourceUnavailable,
                // ⛔ SEC (TIER2): without `ex.Message` — the parser exception text goes into
                // `itg.CollectionRun.ErrorMessage` and to the client; details — to the log.
                $"Рядок з'єднання джерела {source.Code} не читається (кореляція {LogConnectionStringBroken(source.Code, ex)}); подробиці — в журналі сервера.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.connectionStringBroken",
                    ["dataSource"] = source.Code,
                });
        }

        await RequireAllowedAddressAsync(source.Code, builder.ConnectionString, ct).ConfigureAwait(false);

        // ⚠ The catalog from the source configuration overrides the one in the connection
        // string: `ext.DataSource.Catalog` is a field that is visible in the
        // configurator, while `Initial Catalog` inside the string is not.
        if (!string.IsNullOrWhiteSpace(source.Catalog))
        {
            builder.InitialCatalog = source.Catalog;
        }

        // ⛔ R-24: decryption — AFTER the address policy. R-05: UserPassword ignores the environment secret.
        var resolved = credentialsOf();
        var envSecret = stored && resolved is null && source.AuthMode == SourceAuthMode.Windows
            ? secrets.Find(source.SecretName)
            : null;
        string?[] known = [resolved?.Password.Reveal(), resolved?.UserName, envSecret];

        var connection = new SqlConnection(BuildConnectionString(builder, resolved, envSecret));

        // A flag, not a `catch`: any exit path that did not return
        // the connection must close it — including token cancellation.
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
    /// The exception that ends an unsuccessful open (a seam for tests: <see cref="SqlException"/> cannot be created from outside the assembly).
    /// A login refusal with the saved password sets the marker (R-03, L2, L10).
    /// </summary>
    internal async Task<Exception> FailOpenAsync(
        Domain.Entities.External.DataSource source, bool stored, bool userPassword, IReadOnlyList<int> numbers,
        int number, Exception raw, string?[] known)
    {
        // ⛔ An authentication refusal is separated from unavailability (`H-20`): without this a wrong password would look
        // like a temporarily unavailable database — the collection would go into catch-up and report success.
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

        if (numbers.Contains(ClosedDuringSignIn))
        {
            return new BusinessRuleException(
                SourceUnavailable,
                $"SQL source {source.Code} closed the connection during the sign-in (SQL Server error {number}, correlation {LogConnectFailure(source.Code, raw, number, known)}); the server log has the details.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.signInDropped",
                    ["reason"] = "signInDropped",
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
    /// Login refusals: "Login failed" (18456), "not associated with a trusted connection" (18452), account
    /// disabled (18470), locked (18486), password expired (18487), must be changed (18488) — H2.
    /// </summary>
    /// <remarks>
    /// ⚠ The error number, not the text: the text depends on the server language, and a substring
    /// search would fall apart on the very first machine with another locale. ⛔ All six are not transient: a retry would only
    /// bring the account lockout closer.
    /// </remarks>
    private static readonly int[] AuthenticationErrors = [18456, 18452, 18470, 18486, 18487, 18488];

    /// <summary>
    /// The server answered and closed the connection during the sign-in: a wrong user name or password, but also no free connections or an
    /// encryption it does not accept. Not proven to be the password, so it is not an authentication refusal and sets no marker.
    /// </summary>
    private const int ClosedDuringSignIn = 233;

    /// <summary>Whether the SQL Server error number is a login refusal.</summary>
    /// <param name="number">Error number.</param>
    internal static bool IsAuthenticationNumber(int number) => Array.IndexOf(AuthenticationErrors, number) >= 0;

    /// <summary>Writes the full exception to the server log and returns the correlation for the error text.</summary>
    /// <remarks>⛔ R-02: to the log goes <see cref="SafeLogException"/>, not the exception itself (driver text, <c>Errors[]</c>).</remarks>
    private string LogConnectFailure(string sourceCode, Exception error, int number, string?[] secrets)
    {
        var correlationId = SafeErrorText.NewCorrelationId();
        LogConnectFailed(
            log, sourceCode, number, correlationId,
            SafeLogException.Of(error, number.ToString(System.Globalization.CultureInfo.InvariantCulture), secrets));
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
        Message = "SqlDataSource: джерело {SourceCode} не відкрилось (помилка SQL Server {ErrorNumber}); кореляція {CorrelationId}: {Error}.")]
    private static partial void LogConnectFailed(
        ILogger logger, string sourceCode, int errorNumber, string correlationId, SafeLogException error);

    /// <summary>The same for a query that failed on an open connection (b14, AC-3).</summary>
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

    /// <summary>Whether this is a refusal specifically of authentication.</summary>
    /// <param name="error">Client exception.</param>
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

    /// <summary>Whether this refusal can be retried — transient and not about the password.</summary>
    /// <remarks>
    /// ⛔ An authentication refusal is not transient: the same password gives the
    /// same answer, and a retry would only lengthen the collection by the time of all attempts instead of
    /// an immediate signal that the source's credentials need fixing.
    /// </remarks>
    /// <param name="ex">Attempt exception.</param>
    public static bool IsTransientSqlFailure(Exception ex)
        => ex is SqlException sql && sql.IsTransient && !IsAuthenticationFailure(sql);

    /// <summary>
    /// Retries the operation with exponential backoff.
    /// </summary>
    /// <remarks>
    /// ⚠ The loop is repeated essentially after the neighbouring <c>PiSqlClientDataSource</c>, and
    /// this is deliberate. A shared helper would have to live in one of the two adapters —
    /// i.e. this project would reference <c>Ecr.Adapters.PiAf</c>, and that is exactly the
    /// dependency to eliminate which the SQL source was separated out.
    /// <para>
    /// Public deliberately: <see cref="SqlException"/> cannot be constructed from outside the
    /// assembly — all constructors are internal — so the loop itself can
    /// be verified only with a substitute <paramref name="operation"/>.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">Operation result.</typeparam>
    /// <param name="operation">The operation we retry.</param>
    /// <param name="isTransient">Whether this particular exception is worth retrying.</param>
    /// <param name="ct">Cancellation: it also applies while waiting between attempts.</param>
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
                // A transient failure — falls into the delay and retry below.
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
            delay += delay;
        }
    }

    /// <summary>Names of the result columns.</summary>
    /// <remarks>
    /// ⚠ The set is read ONCE per reader, not asked on every row:
    /// <c>Uom</c> and <c>Quality</c> are optional, and an access to a missing
    /// column is an exception, not <c>null</c>.
    /// </remarks>
    /// <param name="reader">Open reader.</param>
    private static Dictionary<string, int> Columns(SqlDataReader reader)
    {
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < reader.FieldCount; i++)
        {
            columns[reader.GetName(i)] = i;
        }

        return columns;
    }

    /// <summary>Column value; <c>null</c> — no column or it is empty.</summary>
    /// <param name="reader">Open reader.</param>
    /// <param name="columns">Column set.</param>
    /// <param name="name">Column name.</param>
    private static object? Raw(SqlDataReader reader, Dictionary<string, int> columns, string name)
    {
        if (!columns.TryGetValue(name, out var ordinal) || reader.IsDBNull(ordinal))
        {
            return null;
        }

        return reader.GetValue(ordinal);
    }

    /// <summary>Text value of a column.</summary>
    /// <param name="reader">Open reader.</param>
    /// <param name="columns">Column set.</param>
    /// <param name="name">Column name.</param>
    private static string? Text(SqlDataReader reader, Dictionary<string, int> columns, string name)
        => Raw(reader, columns, name) switch
        {
            null => null,
            string text => text,
            var other => other.ToString(),
        };

    /// <summary>Point value: a number or text, never both.</summary>
    /// <remarks>
    /// ⛔ A <c>double</c> from the source is converted to <c>decimal</c> here, at the boundary, and
    /// does not exist further on (D-30). Report numbers are reconciled to the kopeck, and double
    /// precision gives a discrepancy that nobody can explain.
    /// </remarks>
    /// <param name="raw">Value from the reader.</param>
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

            // An unfamiliar type is not guessed: a text representation is visible in the
            // collection report, a substituted zero is not.
            _ => (null, raw.ToString()),
        };

    /// <summary>Point timestamp in UTC.</summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>datetimeoffset</c> — is <b>converted</b> to UTC via
    /// <see cref="DateTimeOffset.UtcDateTime"/>: the zone is recorded in the
    /// value itself, and nothing needs guessing.</item>
    /// <item><c>datetime2</c>, <c>datetime</c>, <c>smalldatetime</c>, <c>date</c>
    /// (come as <see cref="DateTime"/> without a zone) — are <b>considered UTC</b>
    /// (<see cref="DateTime.SpecifyKind"/>, a relabelling, not a conversion).
    /// ⚠ This is an EXPLICIT ASSUMPTION, not knowledge (audit A7). There is no zone field in
    /// <c>ext.DataSource</c>, and neither `06-integration.md` §6.5a nor `B20` say
    /// in which zone FLERT writes <c>datetime</c>. It is at least
    /// consistent: the <c>@from</c>/<c>@to</c> bounds also go into the query as UTC
    /// <c>datetime2</c>, so the filter and the point timestamps live on one scale. If the
    /// source writes local time, the whole series will be shifted by the zone offset —
    /// cured by a source zone field or <c>AT TIME ZONE</c> in the query itself
    /// (then the column becomes <c>datetimeoffset</c> and goes the first branch).</item>
    /// <item>everything else, including <c>NULL</c>, a string, <c>time</c> — a <b>refusal</b>
    /// <c>ECR-INT-0422</c>, not a row skip: a skipped row turned
    /// a failed interval into "fully collected".</item>
    /// </list>
    /// </remarks>
    /// <param name="reader">Reader on the current row.</param>
    /// <param name="columns">Column set.</param>
    /// <param name="dataSource">Source code — for the failure text.</param>
    /// <param name="sourcePath">Entity path — for the failure text.</param>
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

    /// <summary>Timestamps go non-descending — otherwise a refusal.</summary>
    /// <remarks>
    /// ⛔ A refusal was chosen, not sorting in memory (audit A7). Sorting
    /// fixes only what has already been read: with a truncated batch the unread
    /// rows are unknown, and the tail <c>[last timestamp, ToUtc)</c> of an unordered
    /// query skips points earlier than this timestamp. And a refusal only on large
    /// batches would make a configuration defect random. So there is one contract:
    /// the values query must have <c>ORDER BY</c> the timestamp, and a violation is visible
    /// on the very first run with two rows out of order. Equal timestamps are allowed.
    /// <para>
    /// ⚠ The limit of the check, honestly: it sees what was read plus ONE next row.
    /// A query without <c>ORDER BY</c> that happened to return an ordered prefix
    /// will pass; the guarantee comes only from <c>ORDER BY</c> in the query itself.
    /// </para>
    /// </remarks>
    /// <param name="previous">Previous timestamp; <c>null</c> — the row is the first.</param>
    /// <param name="current">Current timestamp.</param>
    /// <param name="dataSource">Source code — for the failure text.</param>
    /// <param name="sourcePath">Entity path — for the failure text.</param>
    private static void EnsureOrdered(DateTime? previous, DateTime current, string dataSource, string sourcePath)
        => SourceRowOrder.EnsureOrdered(previous, current, dataSource, sourcePath);

    /// <summary>The source does not exist or is disabled.</summary>
    /// <param name="dataSourceId">Identifier from the request.</param>
    /// <remarks>
    /// ⚠ The key is carried by this throw too, although what is thrown is the method's result, not
    /// a literal <c>throw new …Exception(</c>. Until then the localization ratchet did not see such
    /// places; since 2026-09-23 <c>MessageKeyRatchetTests</c> counts the
    /// factories as well (<c>BusinessRuleException X(…) =&gt; new(…)</c>), so the key here is
    /// not only honesty but also a guard requirement.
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

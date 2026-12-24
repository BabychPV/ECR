using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Text;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-2, DESIGN calc-universal-pi §1): a table from a PI SQL Client view for calculation streams —
/// <see cref="IExternalTableSource"/> (rows) and <see cref="IExternalEventIdSource"/> (the view's default query; ✎ fx-calc-streams-live-ready:
/// ID reconciliation uses the same stream query, there is no separate ID read).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>ODBC RTQP knows only positional <c>?</c>: named <c>@Name</c> in the text are replaced with <c>?</c> in order of appearance (outside
/// literals, brackets and comments), values — as command parameters, never by substitution.</item>
/// <item>⛔ Read-only (<c>D-44</c>): the text must start with <c>SELECT</c> and be a single statement — otherwise a refusal before
/// connecting (<see cref="RequireSelectOnly"/>).</item>
/// <item>View and column names — from the stream configuration, in square brackets (<see cref="QuoteName"/>).</item>
/// </list>
/// </remarks>
public sealed partial class PiSqlClientDataSource : IExternalTableSource, IExternalEventIdSource
{
    /// <summary>Time column of the RTQP event views.</summary>
    public const string StartTimeColumn = "StartTime";

    /// <summary>Refusal key: the query text is not a single <c>SELECT</c>.</summary>
    public const string SelectOnlyKey = "err.ECR-INT-0422.querySelectOnly";

    /// <summary>Refusal key: the text has a parameter that was not supplied.</summary>
    public const string ParameterMissingKey = "err.ECR-INT-0422.queryParameterMissing";

    /// <inheritdoc />
    public string DefaultRangeColumn => StartTimeColumn;

    /// <inheritdoc />
    public async Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryKey);
        return await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false) is { } source
               && ConfiguredQuery(settings, source.Code, queryKey) is not null;
    }

    /// <inheritdoc />
    public async Task<string?> QueryOverrideStampAsync(int dataSourceId, string queryKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryKey);
        return await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false) is { } source
               && ConfiguredQuery(settings, source.Code, queryKey) is { } text
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            : null;
    }

    /// <inheritdoc />
    public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
        => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, new Dictionary<string, object?>(), maxRows, ct);

    /// <inheritdoc />
    public async Task<ExternalTable> ReadTableAsync(
        int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryKey);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);
        var text = ConfiguredQuery(settings, source.Code, queryKey) ?? fallbackQuery;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new BusinessRuleException(
                SourceUnavailable,
                $"Запит {queryKey} для джерела {source.Code} не налаштовано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.queryNotConfigured",
                    ["dataSource"] = source.Code,
                    ["settingKey"] = queryKey,
                });
        }

        var (positional, values) = Positional(RequireSelectOnly(text), parameters);
        try
        {
            return await WithConnectionAsync(
                    source,
                    async connection =>
                    {
                        using var command = NewCommand(connection, eventQueryTimeoutSeconds);
                        command.CommandText = positional;
                        for (var i = 0; i < values.Count; i++)
                        {
                            command.Parameters.Add(Parameter(i, values[i]));
                        }

                        return await ReadCancellableAsync(
                                command, () => ExecuteNamedAsync(command, source.Code, null, ct, IsTransientTableFailure), maxRows, ct)
                            .ConfigureAwait(false);
                    },
                    ct)
                .ConfigureAwait(false);
        }
        catch (OdbcException error) when (!ct.IsCancellationRequested && IsQueryTimeoutOf(ErrorsOf(error)))
        {
            // ✎ integ-pi-sync-live-load (review #1149 LOW): command timeout is the same "chunk not read in time" as the sync
            // timeout: no retry by the adapter and no retry of the background task (a retry on top of an unfinished AF query only multiplies queries).
            throw new SourceReadTimeoutException(
                SourceUnavailable,
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"Query {queryKey} of source {source.Code} did not finish within the command timeout of {eventQueryTimeoutSeconds} s."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.queryTimedOut",
                    ["dataSource"] = source.Code,
                    ["query"] = queryKey,
                    ["seconds"] = eventQueryTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load: SQLSTATE of a query timeout (<c>HYT00</c>) or connection timeout (<c>HYT01</c>) — the table read is not
    /// retried, but becomes <see cref="SourceReadTimeoutException"/>. Public for tests (an OdbcException cannot be
    /// constructed from outside the assembly).
    /// </summary>
    /// <param name="states">SQLSTATE of all driver errors.</param>
    public static bool IsQueryTimeout(IReadOnlyList<string> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        return states.Any(s => string.Equals(s, "HYT00", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "HYT01", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ✎ integ-pi-sync-timeout: query timeout by driver errors — <see cref="IsQueryTimeout"/> by SQLSTATE or the PI SQL Client
    /// timeout text. Live b65/b67 (12–13.12): the driver returns a command timeout with state <c>42000</c> and the text
    /// <c>Command timeout has expired.</c> or <c>The operation has timed out.</c>, not <c>HYT00</c>; another <c>42000</c>
    /// (syntax, missing object) is not a timeout. Public for tests (an OdbcException cannot be constructed from outside the assembly).
    /// </summary>
    /// <param name="errors">SQLSTATE and text of each driver error.</param>
    public static bool IsQueryTimeoutOf(IReadOnlyList<(string State, string Message)> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return IsQueryTimeout([.. errors.Select(e => e.State)])
               || errors.Any(e => e.Message is { } text && TimeoutTexts.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>PI SQL Client command timeout texts (state 42000).</summary>
    private static readonly string[] TimeoutTexts = ["timeout has expired", "operation has timed out"];

    /// <summary>SQLSTATE and text of all driver errors.</summary>
    private static IReadOnlyList<(string State, string Message)> ErrorsOf(OdbcException error)
        => [.. error.Errors.Cast<OdbcError>().Select(e => (e.SQLState ?? string.Empty, e.Message ?? string.Empty))];

    /// <summary>Transient table read failure: like <see cref="IsTransientOdbcFailure"/>, but a timeout is not.</summary>
    private static bool IsTransientTableFailure(Exception ex)
        => IsTransientOdbcFailure(ex) && !(ex is OdbcException odbc && IsQueryTimeoutOf(ErrorsOf(odbc)));

    /// <summary>
    /// Command execution and row reading under cancellation. ✎ integ-pi-sync-live-load (live b67: an abandoned query lived on AF after the
    /// ECR timeout): the base <c>ExecuteReaderAsync</c> cancels the command only during execution, while the ODBC driver's <c>ReadAsync</c>
    /// is synchronous and does not hear the token — cancellation stops the command (SQLCancel) while rows are being read too; the result is closed before
    /// returning (the connection is closed by <see cref="ConnectionSlot{TConnection}"/>: a cancelled read does not return it to the lease).
    /// Internal for tests (a slow driver fake, debts-1216-pi).
    /// </summary>
    /// <param name="command">Command (CommandTimeout already set).</param>
    /// <param name="execute">Command execution.</param>
    /// <param name="maxRows">Row ceiling.</param>
    /// <param name="ct">Cancellation (sync chunk timeout).</param>
    internal static async Task<ExternalTable> ReadCancellableAsync(
        DbCommand command, Func<Task<DbDataReader>> execute, int maxRows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(execute);
        using var cancel = ct.Register(static c => CancelQuietly((DbCommand)c!), command);
        using var reader = await execute().ConfigureAwait(false);
        return await ReadTableRowsAsync(reader, maxRows, ct).ConfigureAwait(false);
    }

    /// <summary>SQLCancel of the command; a cancel failure (the command has already finished, the connection is closed) does not matter.</summary>
    private static void CancelQuietly(DbCommand command)
    {
        try
        {
            command.Cancel();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ObjectDisposedException)
        {
            // Nothing left to cancel.
        }
    }

    /// <inheritdoc />
    public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => ViewRowsQuery(view, rangeColumn, modifiedColumn);

    /// <summary>Text of the stream view rows query (see <see cref="IExternalEventIdSource.ViewQuery"/>). Public for tests.</summary>
    /// <param name="view">View.</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="modifiedColumn">Watermark column.</param>
    public static string ViewRowsQuery(string view, string rangeColumn, string? modifiedColumn)
    {
        var range = QuoteName(rangeColumn);
        var text = new StringBuilder("SELECT * FROM [Master].[Category].")
            .Append(QuoteName(view))
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd");
        if (modifiedColumn is not null)
        {
            // ⚠ ">=", not ">": an event with the same modification time as the watermark is not lost; the unchanged are filtered out by the row hash.
            text.Append(" AND ").Append(QuoteName(modifiedColumn)).Append(" >= @Modified");
        }

        return text.Append(" ORDER BY ").Append(range).ToString();
    }

    /// <inheritdoc />
    public string? IdQuery(string view, string rangeColumn, string idColumn) => ViewIdsQuery(view, rangeColumn, idColumn);

    /// <summary>
    /// ✎ PERF-3 (calc-perf audit): text of a query for ONLY the ID column of the stream view — the same <c>FROM</c> and <c>WHERE</c> as
    /// <see cref="ViewRowsQuery"/> without the watermark, without <c>ORDER BY</c>. RTQP does not compute the other event attributes, so ID reconciliation
    /// of the whole period on every sync reads only identifiers from AF. Public for tests.
    /// </summary>
    /// <param name="view">View.</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="idColumn">Event ID column.</param>
    public static string ViewIdsQuery(string view, string rangeColumn, string idColumn)
    {
        var range = QuoteName(rangeColumn);
        return new StringBuilder("SELECT ").Append(QuoteName(idColumn)).Append(" FROM [Master].[Category].")
            .Append(QuoteName(view))
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd")
            .ToString();
    }

    /// <inheritdoc />
    public string? ProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn)
        => ViewProbeQuery(from, rangeColumn, idColumn, modifiedColumn);

    /// <inheritdoc />
    public string? TableQuery(string from, string rangeColumn, IReadOnlyList<string> columns)
        => ViewTableQuery(from, rangeColumn, columns);

    /// <summary>
    /// ✎ integ-pi-read-architecture: a single view read for all branches of a custom query — <c>SELECT [a], [b], … FROM &lt;table&gt;
    /// WHERE [range] &gt;= @PeriodStart AND [range] &lt; @PeriodEnd</c>. Public for tests.
    /// </summary>
    /// <param name="from">Table (name chain from the stream query).</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="columns">Columns (non-empty).</param>
    public static string ViewTableQuery(string from, string rangeColumn, IReadOnlyList<string> columns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(from);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("No columns.", nameof(columns));
        }

        var range = QuoteName(rangeColumn);
        return new StringBuilder("SELECT ").AppendJoin(", ", columns.Select(QuoteName))
            .Append(" FROM ").Append(from)
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd")
            .ToString();
    }

    /// <summary>
    /// ✎ integ-pi-read-architecture: text of the change probe — <c>SELECT [id], [modified] FROM &lt;table&gt; WHERE [range] &gt;= @PeriodStart
    /// AND [range] &lt; @PeriodEnd</c>. RTQP takes the ID and modification time from the AF event header without loading attribute values (live
    /// 17.12: month of FlareDailyReport_V — 0.7 s and 4.3 thousand logical reads of PIFD versus 4.7 s and 1.96 million for a full read).
    /// Public for tests.
    /// </summary>
    /// <param name="from">Table — name chain from the stream query (verified by parsing <c>SyncQueryBounds.ChangeProbeSources</c>).</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="idColumn">ID column.</param>
    /// <param name="modifiedColumn">Modification time column.</param>
    public static string ViewProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(from);
        var range = QuoteName(rangeColumn);
        return new StringBuilder("SELECT ").Append(QuoteName(idColumn)).Append(", ").Append(QuoteName(modifiedColumn))
            .Append(" FROM ").Append(from)
            .Append(" WHERE ").Append(range).Append(" >= @PeriodStart AND ").Append(range).Append(" < @PeriodEnd")
            .ToString();
    }

    /// <summary>
    /// ⛔ D-44: the text is a single statement starting with <c>SELECT</c> (after comments); <c>;</c> outside literals — only at the
    /// end; outside literals, bracketed names and comments there is no write or execute keyword at all
    /// (<see cref="SqlTextScanner.IsSelectOnly"/>: <c>SELECT 1 DELETE …</c>, <c>SELECT … INTO</c>, <c>… EXEC …</c> without <c>;</c>);
    /// a nested block comment — a refusal (nesting parsing is not repeated). Otherwise a refusal before connecting.
    /// Public for tests.
    /// </summary>
    /// <remarks>✎ integ-pi-source-wizard, review #1121 MED2: the wizard's custom query is entered by a person, not by configuration.</remarks>
    /// <param name="text">Query text.</param>
    /// <returns>The same text.</returns>
    public static string RequireSelectOnly(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!SqlTextScanner.IsSelectOnly(text))
        {
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                "Запит таблиці PI SQL Client має бути одним SELECT: інші оператори не виконуються (D-44).",
                new Dictionary<string, object?> { ["messageKey"] = SelectOnlyKey });
        }

        return text;
    }

    /// <summary>
    /// <c>@Name</c> → <c>?</c> in order of appearance outside literals, brackets and comments; values — in the same order (the
    /// same parameter twice — twice). A parameter that was not supplied is a refusal. Public for tests.
    /// </summary>
    /// <param name="text">Text.</param>
    /// <param name="parameters">Values by name (without <c>@</c>, case-insensitive).</param>
    public static (string Text, IReadOnlyList<object?> Values) Positional(string text, IReadOnlyDictionary<string, object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(parameters);
        var lookup = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
        var result = new StringBuilder(text.Length);
        var values = new List<object?>();
        var at = 0;
        foreach (var (start, end, name) in SqlTextScanner.Parameters(text))
        {
            if (!lookup.TryGetValue(name, out var value))
            {
                throw new BusinessRuleException(
                    IExternalDataSource.QueryRefusedCode,
                    $"Запит має параметр @{name}, якого не передано.",
                    new Dictionary<string, object?> { ["messageKey"] = ParameterMissingKey, ["parameter"] = name });
            }

            values.Add(value);
            result.Append(text, at, start - at).Append('?');
            at = end;
        }

        result.Append(text, at, text.Length - at);
        return (result.ToString(), values);
    }


    private OdbcParameter Parameter(int index, object? value)
    {
        var name = "p" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return value switch
        {
            null => new OdbcParameter(name, DBNull.Value),
            DateTime t => clock.Parameter(name, t),
            DateTimeOffset o => clock.Parameter(name, o.UtcDateTime),
            DateOnly d => PiSqlClientClock.DateParameter(name, d),
            decimal m => new OdbcParameter(name, OdbcType.Decimal) { Value = m },
            int n => new OdbcParameter(name, OdbcType.Int) { Value = n },
            long n => new OdbcParameter(name, OdbcType.BigInt) { Value = n },
            double f => new OdbcParameter(name, OdbcType.Double) { Value = f },
            bool b => new OdbcParameter(name, OdbcType.Bit) { Value = b },
            _ => new OdbcParameter(name, OdbcType.NVarChar) { Value = Text(value) },
        };
    }

    /// <summary>Result rows up to the ceiling (<paramref name="maxRows"/> + 1 is the truncation flag). Public for tests.</summary>
    /// <param name="reader">Result.</param>
    /// <param name="maxRows">Ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<ExternalTable> ReadTableRowsAsync(DbDataReader reader, int maxRows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        var truncated = false;
        while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }

            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add([.. values.Select(v => v switch
            {
                DBNull => null,
                DateTimeOffset o => (object?)o.UtcDateTime,
                _ => v,
            })]);
        }

        return new ExternalTable(columns, rows, truncated);
    }
}

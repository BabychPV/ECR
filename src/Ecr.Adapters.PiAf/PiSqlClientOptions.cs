namespace Ecr.Adapters.PiAf;

/// <summary>Settings of the PI SQL Client transport (D-462, D-464).</summary>
/// <param name="CommandTimeoutSeconds">
/// Timeout of a single ODBC command, in seconds; <c>null</c> or non-positive — <see cref="DefaultCommandTimeoutSeconds"/>.
/// </param>
/// <param name="EventQueryTimeoutSeconds">
/// D-464: timeout of the EVENT read command (Event Frames, <c>EventQuery</c>), in seconds; <c>null</c> or non-positive —
/// <see cref="DefaultEventQueryTimeoutSeconds"/>. Separate from <paramref name="CommandTimeoutSeconds"/>: the event sync
/// re-reads the WHOLE open (yearly) period in one query, while a tag page is up to 5,000 rows.
/// </param>
/// <remarks>
/// ⚠ The timeout applies to EACH attempt of the command: the read is retried up to <see cref="PiSqlClientDataSource.MaxAttempts"/>
/// times, so the worst page is about three timeouts plus pauses, and this must fit within the run limit
/// (<see cref="CollectionRunner.DefaultMaxRunDuration"/>) with room for the other pages. Events are read not by the collection but by the task
/// of the event sync (it has no collection run limit): the worst events page is up to three
/// <see cref="EventQueryTimeoutSeconds"/> plus pauses.
/// </remarks>
/// <param name="TimestampZone">
/// ✎ pi-sql-local-time: driver time scale (<c>PiSqlClient:TimestampZone</c>): <see cref="PiSqlClientTimestampZone.ClientLocal"/>
/// (default) — the driver returns and accepts the local time of the client machine; <see cref="PiSqlClientTimestampZone.Utc"/> — UTC.
/// Conversion — <see cref="PiSqlClientClock"/>.
/// </param>
public sealed record PiSqlClientOptions(
    int? CommandTimeoutSeconds,
    int? EventQueryTimeoutSeconds = null,
    PiSqlClientTimestampZone TimestampZone = PiSqlClientTimestampZone.ClientLocal)
{
    /// <summary>Configuration key of the driver time scale (✎ pi-sql-local-time).</summary>
    public const string TimestampZoneKey = "PiSqlClient:TimestampZone";

    /// <summary>
    /// Client time zone for <see cref="PiSqlClientTimestampZone.ClientLocal"/>; <c>null</c> — <see cref="TimeZoneInfo.Local"/>.
    /// For tests: a DST zone independent of the machine.
    /// </summary>
    public TimeZoneInfo? ClientZone { get; init; }

    /// <summary>
    /// SRC-1: <c>PiSqlClient:AllowedDrivers</c> — names of ODBC drivers allowed IN ADDITION to <c>PI SQL Client</c>; empty
    /// by default. The same list is read by source saving (<c>IEndpointNetwork</c>).
    /// </summary>
    public IReadOnlyList<string> AllowedDrivers { get; init; } = [];

    /// <summary>SRC-1: <c>PiSqlClient:AllowedDsns</c> — allowed system DSNs; empty by default (<c>DSN=</c> is forbidden).</summary>
    public IReadOnlyList<string> AllowedDsns { get; init; } = [];

    /// <summary>Configuration key of the command timeout.</summary>
    public const string CommandTimeoutSecondsKey = "PiSqlClient:CommandTimeoutSeconds";

    /// <summary>Configuration key of the event read timeout (D-464).</summary>
    public const string EventQueryTimeoutSecondsKey = "PiSqlClient:EventQueryTimeoutSeconds";

    /// <summary>
    /// Default command timeout — 60 s: twice the driver's default 30 s (a page is up to 5,000 RTQP rows
    /// under load), and three attempts — 3 min, a fifth of the run limit.
    /// </summary>
    public const int DefaultCommandTimeoutSeconds = 60;

    /// <summary>
    /// D-464: default event read timeout — 300 s. A full reconciliation of the yearly period is one query for the whole year
    /// (a page of up to 2,000 events with attributes), and the 60 s tag command timeout is too short for it under RTQP load.
    /// </summary>
    public const int DefaultEventQueryTimeoutSeconds = 300;
}

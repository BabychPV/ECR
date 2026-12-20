namespace Ecr.Api.Health;

/// <summary>
/// Health check report — a <b>real type</b>, not an anonymous object.
/// </summary>
/// <remarks>
/// ⛔ <c>A7-04</c>/<c>A7-36</c> lived here twice: the writer serialized an anonymous
/// object with a <c>checks</c> field, the client declared its own interface with an
/// <c>entries</c> field, and neither declaration knew about the other. The dashboard
/// opened empty and looked like a healthy system without checks.
///
/// ⚠ An anonymous object cannot be described in OpenAPI: it is not in the schema, so
/// there is nothing to generate a client type from, so the client writes its own. The gap
/// started here — hence the type is named.
///
/// ⚠ `/health/*` is middleware, not a controller, so the paths are added to the document
/// by a separate transformer (<see cref="Startup.HealthDocumentTransformer"/>).
/// </remarks>
/// <param name="Status">Aggregate state: <c>Healthy</c>, <c>Degraded</c>, <c>Unhealthy</c>.</param>
/// <param name="TotalDurationMs">How long all the checks took, in milliseconds.</param>
/// <param name="Checks">The checks. The order is set by the container — look up by name.</param>
public sealed record HealthReportDto(
    string Status,
    double TotalDurationMs,
    IReadOnlyList<HealthCheckDto> Checks);

/// <summary>One check in the report.</summary>
/// <param name="Name">Check name: <c>db</c>, <c>jobs</c>, <c>sources</c>.</param>
/// <param name="Status">State of this check.</param>
/// <param name="Description">What exactly it found out; <c>null</c> if it said nothing.</param>
/// <param name="DurationMs">Duration of this check.</param>
/// <param name="Data">
/// Details: SQL Server edition, RCSI, partition reserve, number of sources with
/// gaps (ARCH-7 item 5).
///
/// ⚠ The exception text does NOT get in here (FR-6.11): it may contain DB object names
/// and query fragments. To the client — the fact itself, to the log — the details.
/// </param>
public sealed record HealthCheckDto(
    string Name,
    string Status,
    string? Description,
    double DurationMs,
    IReadOnlyDictionary<string, object> Data);

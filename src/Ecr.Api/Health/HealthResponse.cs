using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Response format of the health endpoints.
/// </summary>
/// <remarks>
/// The standard writer returns just the word <c>Healthy</c> and nothing else. For
/// <c>/health/db</c> this is not enough: the administrator needs the edition mode,
/// RCSI, filegroups and partition reserve — otherwise they will not understand why the nightly
/// operation behaves differently than in the test (ARCH-7 item 5).
///
/// ⚠ The file is not in the `05-skeleton.md` §1 tree (`Q-050`): a writer is needed because
/// the Stage 1 DoD requires <c>/health/db</c> to "show the edition mode", and
/// it cannot be shown with the standard writer.
/// </remarks>
public static class HealthResponse
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>Checks whose details do NOT go into anonymously accessible reports.</summary>
    /// <remarks>
    /// ⛔ Q-221: <c>DatabaseHealthCheck</c> is registered with the tags <c>["db",
    /// "ready"]</c> — i.e. the same instance, with the same <c>Data</c>
    /// (SQL Server edition, RCSI, filegroups, partition reserve), ends up
    /// both in <c>/health/db</c> (now under <c>RequireAuthorization</c>) and in
    /// <c>/health/ready</c> (deliberately anonymous — read by the installer and
    /// monitoring, D-139). A gate on <c>/health/db</c> alone closes nothing
    /// as long as the writer blindly copies <c>Data</c> INTO BOTH reports: the same
    /// "detail" is simply duplicated into the endpoint where nobody has yet
    /// put authorization — and would keep leaking even after the fix
    /// of <c>/health/db</c> itself.
    /// </remarks>
    private static readonly IReadOnlySet<string> ReadyReportRedactedChecks =
        new HashSet<string>(StringComparer.Ordinal) { "db" };

    /// <summary>Writes the report as JSON, with all details (for <c>/health/db</c>).</summary>
    public static Task WriteAsync(HttpContext context, HealthReport report)
        => WriteAsync(context, report, redactedChecks: null);

    /// <summary>
    /// Writes the report as JSON for <c>/health/ready</c>: the check details
    /// from <see cref="ReadyReportRedactedChecks"/> are empty — the status and description
    /// stay (monitoring needs exactly them), the detailed data does not.
    /// </summary>
    public static Task WriteReadyAsync(HttpContext context, HealthReport report)
        => WriteAsync(context, report, ReadyReportRedactedChecks);

    /// <summary>
    /// The <c>/health/ready</c> report according to who asks (PT2-4, D-585): details — to a user after login or to a request
    /// from the server itself; to anonymous callers from the network — only check names, states and phrases from the allow list.
    /// </summary>
    /// <param name="context">Request.</param>
    /// <param name="report">Check report.</param>
    public static Task WriteReadyForCallerAsync(HttpContext context, HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);

        return context.User.Identity?.IsAuthenticated == true || IsLocalCaller(context)
            ? WriteReadyAsync(context, report)
            : WriteAsync(context, report, report.Entries.Keys.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>Whether the request came from the server itself (deployment script, SCM), not from the network or through a proxy.</summary>
    /// <param name="context">Request.</param>
    /// <remarks>
    /// ⚠ A request with <c>X-Forwarded-For</c> is not considered local: behind a proxy on the same host everyone would look
    /// local. A proxy that does not append this header is a configuration error (warning
    /// <c>EcrConfigurationValidation</c>). A connection without an address (in-memory host — tests) is local: there is no network there.
    /// </remarks>
    public static bool IsLocalCaller(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Request.Headers.ContainsKey(Security.ForwardedClientAddress.ForwardedForHeader))
        {
            return false;
        }

        var connection = context.Connection;
        if (connection.RemoteIpAddress is not { } remote)
        {
            return true;
        }

        return System.Net.IPAddress.IsLoopback(remote)
            || (connection.LocalIpAddress is { } local && remote.Equals(local));
    }

    private static Task WriteAsync(HttpContext context, HealthReport report, IReadOnlySet<string>? redactedChecks)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);

        context.Response.ContentType = "application/json; charset=utf-8";

        // ⛔ A NAMED type, not an anonymous object. An anonymous one cannot be described in
        // OpenAPI: it is not in the schema, there is nothing to generate a client type from,
        // and the client writes its own — hence `A7-04`/`A7-36`, when the server wrote
        // `checks`, the client read `entries`, and the dashboard opened empty.
        var payload = new HealthReportDto(
            report.Status.ToString(),
            report.TotalDuration.TotalMilliseconds,
            report.Entries
                .Select(e => new HealthCheckDto(
                    e.Key,
                    e.Value.Status.ToString(),

                    // ⛔ L1-11 (Q-221): the "db" check description carries the same details (RCSI script, filegroups,
                    // certificate thumbprints) — we do not give it to anonymous /health/ready either.
                    // A2-11: instead of null — a short phrase from the allow list (PublicHealthReason).
                    Description(e.Value, redactedChecks, redacted: redactedChecks?.Contains(e.Key) == true),
                    e.Value.Duration.TotalMilliseconds,

                    // ⚠ The exception is NOT returned to the client: it may contain database
                    // object names and query fragments. To the client — the fact itself, to the
                    // logs — the details (FR-6.11).
                    redactedChecks?.Contains(e.Key) == true
                        ? new Dictionary<string, object>()
                        : WithoutServiceKeys(e.Value.Data)))
                .ToList());

        return JsonSerializer.SerializeAsync(context.Response.Body, payload, Options, context.RequestAborted);
    }

    /// <summary>Check description for the report.</summary>
    /// <remarks>
    /// ⛔ A2-11: if a check threw an exception itself, the framework puts
    /// <c>ex.Message</c> into the description — and that may contain a server name, login, path, query
    /// fragment. Such text does not go into anonymous <c>/health/ready</c>: a neutral
    /// phrase instead, the details in the journal. The check's deliberate text next
    /// to the exception (<c>Degraded(text, ex)</c>) stays: it does not contain
    /// the exception message.
    /// </remarks>
    private static string? Description(HealthReportEntry entry, IReadOnlySet<string>? redactedChecks, bool redacted)
    {
        if (redacted)
        {
            return PublicHealthReason.Describe(entry);
        }

        if (redactedChecks is not null && entry.Description is { } text && CarriesExceptionText(text, entry.Exception))
        {
            return PublicHealthReason.CheckFailed;
        }

        return entry.Description;
    }

    private static bool CarriesExceptionText(string description, Exception? exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(ex.Message) && description.Contains(ex.Message, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Details without the service key <see cref="PublicHealthReason.DataKey"/>.</summary>
    private static IReadOnlyDictionary<string, object> WithoutServiceKeys(IReadOnlyDictionary<string, object> data)
        => data.ContainsKey(PublicHealthReason.DataKey)
            ? data.Where(p => !string.Equals(p.Key, PublicHealthReason.DataKey, StringComparison.Ordinal))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
            : data;
}

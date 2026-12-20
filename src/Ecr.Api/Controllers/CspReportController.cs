using Ecr.Api.Observability;
using Ecr.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>Receiver of Content-Security-Policy violation reports (<c>S14</c>).</summary>
/// <remarks>
/// ⛔ The consumer of this endpoint is the BROWSER, not our client: it takes the address from
/// the policy header (<c>report-uri</c>/<c>report-to</c>,
/// <see cref="SecurityHeadersMiddleware"/>). Therefore there is none in <c>src/Ecr.Web</c>, and
/// the "every action has a consumer" guard keeps it in the exclusion list
/// (<c>ServerOnlyActions</c>) with this same explanation.
///
/// ⛔ The endpoint is ANONYMOUS (the browser sends the report without interactive authentication,
/// and the policy also applies on the sign-in page) and is therefore deliberately cheap and safe:
/// <list type="bullet">
/// <item>body ≤ <see cref="MaxBodyBytes"/> — checked both by
/// <c>Content-Length</c> and by what was actually read (chunked has none);</item>
/// <item>does NOT write to the database: only a log line and a counter;</item>
/// <item>what goes to the log is truncated and cleaned (see <see cref="CspReportParser"/>) —
/// addresses without query/fragment, without personal data, without IP;</item>
/// <item>rate limiting by address — the global limiter
/// (<c>LoginRateLimiting</c>, key <c>Security:RateLimit:CspReportPermitPerMinute</c>);
/// a rejected request gets a bare <c>429</c> without touching the database.</item>
/// </list>
///
/// ⚠ Response bodies are empty deliberately: the browser does not read them, and <c>problem+json</c>
/// from the string catalog would mean a database trip for every anonymous report.
/// </remarks>
[ApiController]
[Route("api/v1/csp-report")]
public sealed partial class CspReportController(
    ILogger<CspReportController> logger,
    EcrMetrics metrics) : ControllerBase
{
    /// <summary>Endpoint path — for the rate limiter.</summary>
    /// <remarks>⚠ Equal to <c>[Route]</c> above; this is proven by a test, not by a textual match.</remarks>
    public const string RoutePath = "/api/v1/csp-report";

    /// <summary>Largest accepted body, bytes.</summary>
    public const int MaxBodyBytes = 8 * 1024;

    /// <summary>Content types browsers send (and <c>application/json</c> — our own checks).</summary>
    private static readonly string[] AllowedContentTypes =
    [
        "application/csp-report",
        "application/reports+json",
        "application/json",
    ];

    /// <summary>Accepts a report (or an array of Reporting API reports).</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(void), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(void), StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(typeof(void), StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(typeof(void), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Report(CancellationToken ct)
    {
        if (!IsAllowedContentType(Request.ContentType))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        // ⚠ A cheap denial before reading, when the size is declared in advance.
        if (Request.ContentLength is > MaxBodyBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        // ⚠ +1 byte: this is how "exactly the limit" is told from "over the limit" without
        // reading the whole body (chunked has no Content-Length).
        var buffer = new byte[MaxBodyBytes + 1];
        var total = 0;

        try
        {
            while (total < buffer.Length)
            {
                var read = await Request.Body.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A3-03: the browser closed the request mid-body. This is not a server failure — without this
            // catch the exception reached ExceptionHandlingMiddleware and landed
            // in the log as an Error-level "Unhandled exception". Nobody reads the response.
            return StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (BadHttpRequestException)
        {
            // A3-03: "Unexpected end of request content" — a truncated/malformed body from
            // the client (we did not read it to the end), this is a 400, not a 500.
            return StatusCode(StatusCodes.Status400BadRequest);
        }

        if (total > MaxBodyBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!CspReportParser.TryParse(buffer.AsMemory(0, total), out var violations))
        {
            return StatusCode(StatusCodes.Status400BadRequest);
        }

        foreach (var violation in violations)
        {
            LogViolation(
                logger,
                violation.Directive,
                violation.ViolatedDirective,
                violation.BlockedUri,
                violation.DocumentUri,
                violation.SourceFile,
                violation.LineNumber);

            metrics.RecordCspViolation(violation.Directive);
        }

        return NoContent();
    }

    private static bool IsAllowedContentType(string? contentType)
        => MediaTypeHeaderValue.TryParse(contentType, out var parsed)
           && parsed.MediaType.HasValue
           && AllowedContentTypes.Contains(parsed.MediaType.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>One log line per report; all fields are already cleaned and truncated.</summary>
    /// <remarks>
    /// ⚠ Information level, not Warning: Warning+ goes to the Windows event
    /// log, and the per-minute report limit would clutter it. Neither IP, nor cookie, nor
    /// request headers are here, deliberately.
    /// </remarks>
    [LoggerMessage(
        EventId = 6001,
        Level = LogLevel.Information,
        Message = "CSP violation: directive={Directive} violated={ViolatedDirective} blocked={BlockedUri} "
                  + "document={DocumentUri} source={SourceFile} line={LineNumber}")]
    private static partial void LogViolation(
        ILogger logger,
        string directive,
        string violatedDirective,
        string blockedUri,
        string documentUri,
        string sourceFile,
        int? lineNumber);
}

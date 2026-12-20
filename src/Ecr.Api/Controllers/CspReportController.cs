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
/// ⛔ Ендпоінт АНОНІМНИЙ (браузер шле звіт без інтерактивної автентифікації,
/// а політика діє й на сторінці входу) і тому навмисно дешевий та безпечний:
/// <list type="bullet">
/// <item>тіло ≤ <see cref="MaxBodyBytes"/> — перевіряється і за
/// <c>Content-Length</c>, і за фактично прочитаним (chunked його не має);</item>
/// <item>у базу НЕ пише: лише рядок журналу й лічильник;</item>
/// <item>у журнал іде обрізане й очищене (див. <see cref="CspReportParser"/>) —
/// адреси без query/fragment, без персональних даних, без IP;</item>
/// <item>обмеження частоти за адресою — глобальний обмежувач
/// (<c>LoginRateLimiting</c>, ключ <c>Security:RateLimit:CspReportPermitPerMinute</c>);
/// відхилений запит отримує голе <c>429</c> без звернення до бази.</item>
/// </list>
///
/// ⚠ Тіла відповідей порожні навмисно: браузер їх не читає, а <c>problem+json</c>
/// із каталогу рядків означав би похід у базу на кожен анонімний звіт.
/// </remarks>
[ApiController]
[Route("api/v1/csp-report")]
public sealed partial class CspReportController(
    ILogger<CspReportController> logger,
    EcrMetrics metrics) : ControllerBase
{
    /// <summary>Шлях ендпоінта — для обмежувача частоти.</summary>
    /// <remarks>⚠ Дорівнює <c>[Route]</c> вище; це доводить тест, а не збіг у тексті.</remarks>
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

    /// <summary>Приймає звіт (чи масив звітів Reporting API).</summary>
    /// <param name="ct">Токен скасування.</param>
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
    /// ⚠ Рівень Information, а не Warning: Warning+ потрапляє в журнал подій
    /// Windows, і хвилинна межа звітів засмітила б його. Ні IP, ні cookie, ні
    /// заголовків запиту тут немає навмисно.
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

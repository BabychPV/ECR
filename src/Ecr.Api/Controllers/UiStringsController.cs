using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>UI strings catalog.</summary>
/// <remarks>
/// ⚠ The file is not in the <c>05-skeleton.md</c> §1 tree, but the endpoints
/// <c>/api/v1/ui-strings/…</c> are declared in <c>02-contracts.md</c> §9, and the
/// handlers <see cref="GetUiStringsHandler"/> and <see cref="SetUiStringHandler"/>
/// exist. They must not be placed in another controller: localization is its own
/// area, and the only controller with anonymous access besides login (Q-015).
///
/// The catalog is split into two scopes (<c>D-114</c>). <c>scope=public</c> is
/// anonymous — the login page needs button labels before anyone is
/// authenticated. <c>scope=private</c> — only after login: the names of
/// administrative areas and permissions must not be visible to someone who has not
/// logged in yet (FR-14.2).
/// </remarks>
[ApiController]
[Route("api/v1/ui-strings")]
public sealed class UiStringsController(
    GetUiStringsHandler get,
    SetUiStringHandler set,
    GetUiStringCoverageHandler coverage,
    ListUiStringsHandler list,
    ExportUiStringsCsvHandler export,
    UiStringImportHandler import,
    IConfiguration configuration) : ControllerBase
{
    /// <summary>Export of a translation to CSV: <c>key, scope, en, &lt;lang&gt;, updatedAt</c>. Permission <c>System.ManageLocalization</c>.</summary>
    /// <remarks>UTF-8 with BOM and CRLF so Excel reads Cyrillic; formulas are neutralized.</remarks>
    /// <param name="lang">Translation language (not the default language).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("export.csv")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Export([FromQuery] string lang, CancellationToken ct)
    {
        var csv = await export.HandleAsync(lang, ct).ConfigureAwait(false);
        var bytes = new System.Text.UTF8Encoding(true).GetPreamble()
            .Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray();

        return File(bytes, "text/csv; charset=utf-8", $"ui-strings-{lang}.csv");
    }

    /// <summary>Import of a translation from CSV. Permission <c>System.ManageLocalization</c>.</summary>
    /// <remarks>
    /// The report is always 200: row errors are data for the terminologist. If there is at least one
    /// error or <c>dryRun</c> — nothing is written. The file ceiling is
    /// <c>Localization:ImportMaxBytes</c>.
    /// </remarks>
    /// <param name="lang">Translation language.</param>
    /// <param name="dryRun">Validation only.</param>
    /// <param name="file">CSV in UTF-8 encoding.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("import")]
    [Authorize]
    [ProducesResponseType<UiStringImportReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Import(
        [FromQuery] string lang, [FromQuery] bool dryRun, IFormFile file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);

        var maxBytes = configuration.GetValue("Localization:ImportMaxBytes", UiStringImportHandler.DefaultMaxBytes);

        // Beyond the ceiling the file is not read — the handler will refuse after the permission check.
        var content = string.Empty;
        var notUtf8 = false;
        if (file.Length <= maxBytes)
        {
            // ⛔ S1-03 (L5-11 for translations): strict decoding. A file re-saved by Excel in cp1251
            // used to be read with the substitution "�" and silently overwrote the language's translation for everyone; now —
            // 422 `uiStringCsvNotUtf8` (after the permission check in the handler), as in RegistriesController.
            using var reader = new StreamReader(
                file.OpenReadStream(), new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true));
            try
            {
                content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            catch (System.Text.DecoderFallbackException)
            {
                notUtf8 = true;
            }
        }

        return Ok(await import
            .HandleAsync(lang, content, file.Length, maxBytes, dryRun, ct, notUtf8)
            .ConfigureAwait(false));
    }

    /// <summary>Translation coverage by language. Permission <c>System.ManageLocalization</c>.</summary>
    /// <remarks>
    /// ⚠ The literal segment <c>coverage</c> beats the <c>{lang}</c> template under
    /// the routing rules; there is no language with such a code — a language code is
    /// <c>char(2..5)</c> of the registry.
    /// </remarks>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("coverage")]
    [Authorize]
    [ProducesResponseType<UiStringCoverageResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Coverage(CancellationToken ct)
        => Ok(await coverage.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Administrative list of a language's strings **without fallback**. Permission
    /// <c>System.ManageLocalization</c>.
    /// </summary>
    /// <remarks>
    /// The catalog <c>GET {lang}</c> substitutes a missing translation with the default
    /// language, and the missing one is invisible there. Here <c>value = null</c> means
    /// exactly "no translation".
    /// </remarks>
    /// <param name="lang">Language; empty means the default language.</param>
    /// <param name="missingOnly">Only strings without a translation.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [Authorize]
    [ProducesResponseType<UiStringListResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] string? lang, [FromQuery] bool missingOnly, CancellationToken ct)
        => Ok(await list
            .HandleAsync(string.IsNullOrWhiteSpace(lang) ? UiStringResolver.DefaultLanguage : lang, missingOnly, ct)
            .ConfigureAwait(false));

    /// <summary>Strings catalog for a language.</summary>
    /// <remarks>
    /// Each scope has its **own** <c>ETag = revision</c>; on
    /// <c>If-None-Match</c> with a match — <c>304</c>. A missing translation
    /// is replaced by the default language, and a missing key is returned
    /// as the key itself — an empty label in the UI is worse than an English one.
    /// </remarks>
    /// <param name="lang">UI language.</param>
    /// <param name="scope"><c>public</c> or <c>private</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{lang}")]
    [AllowAnonymous]

    // ⛔ The response type is declared explicitly. Without it the OpenAPI schema was left with an
    // empty 200, the client described the catalog with a handwritten interface and
    // got a field name wrong: it expected `language`, while the server returns `languageCode`
    // (`A7-16`). The error broke nothing — and that is exactly why it lived.
    [ProducesResponseType<Ecr.Application.Ports.UiStringCatalog>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Get(string lang, [FromQuery] string? scope, CancellationToken ct)
    {
        var publicOnly = IsPublicOnly(scope, User.Identity?.IsAuthenticated == true);

        // An anonymous request for the private scope is rejected in the handler (FR-14.2);
        // here only the conditional request.
        var catalog = await get.HandleAsync(lang, publicOnly, ct).ConfigureAwait(false);
        // PT2-3: the language is the one the store has already reduced to the effective one, not the raw route value: non-ASCII in the header
        // gave an anonymous 500, and an unknown language got the ETag of a language that is not in the response.
        var etag = GetUiStringsHandler.ETag(publicOnly, catalog.LanguageCode, catalog.Revision);

        Response.Headers[HeaderNames.ETag] = etag;

        if (UiStringResolver.IsNotModified(Request.Headers[HeaderNames.IfNoneMatch], etag))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return Ok(catalog);
    }

    /// <summary>
    /// Which scope to return. T2-09: in the contract <c>scope</c> is optional (previously a request without it was 422).
    /// Absent: an anonymous caller gets the PUBLIC scope (the login screen does not break), an authenticated one gets the private scope.
    /// Explicit value: anything other than "public" is private (a typo closes the catalog).
    /// </summary>
    /// <param name="scope">Request value.</param>
    /// <param name="authenticated">Whether the request is authenticated.</param>
    public static bool IsPublicOnly(string? scope, bool authenticated)
        => scope is null ? !authenticated : string.Equals(scope, "public", StringComparison.OrdinalIgnoreCase);

    /// <summary>Changes a catalog string. Permission <c>System.ManageLocalization</c>.</summary>
    /// <remarks>Any write increments <c>Revision</c> — otherwise clients will not see the change.</remarks>
    /// <param name="lang">Language.</param>
    /// <param name="key">Key.</param>
    /// <param name="request">Text and scope.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{lang}/{key}")]
    [Authorize]
    [ProducesResponseType<UiStringRevisionResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Set(
        string lang, string key, [FromBody] SetUiStringRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var revision = await set
            .HandleAsync(key, lang, request.Value, (byte)request.Scope, ct)
            .ConfigureAwait(false);

        return Ok(new UiStringRevisionResponse(revision));
    }
}

/// <summary>Request to change a catalog string.</summary>
/// <param name="Value">Text.</param>
/// <param name="Scope">Scope: 0 — public, 1 — private (<c>D-114</c>).</param>
public sealed record SetUiStringRequest(string Value, UiStringScope Scope);

/// <summary>Catalog version after the write.</summary>
/// <param name="Revision">Version; serves as the <c>ETag</c>.</param>
public sealed record UiStringRevisionResponse(int Revision);

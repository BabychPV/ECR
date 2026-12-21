using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>UI strings catalog.</summary>
/// <remarks>
/// ⚠ Файла немає в дереві <c>05-skeleton.md</c> §1, але ендпоінти
/// <c>/api/v1/ui-strings/…</c> оголошені в <c>02-contracts.md</c> §9, а
/// обробники <see cref="GetUiStringsHandler"/> і <see cref="SetUiStringHandler"/>
/// існують. Розміщувати їх в іншому контролері не можна: локалізація — власна
/// область, і єдиний контролер із анонімним доступом, крім входу (Q-015).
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
    /// <summary>Експорт перекладу в CSV: <c>key, scope, en, &lt;lang&gt;, updatedAt</c>. Право <c>System.ManageLocalization</c>.</summary>
    /// <remarks>UTF-8 із BOM і CRLF, щоб Excel прочитав кирилицю; формули нейтралізовані.</remarks>
    /// <param name="lang">Мова перекладу (не мова за замовчуванням).</param>
    /// <param name="ct">Токен скасування.</param>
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

    /// <summary>Імпорт перекладу з CSV. Право <c>System.ManageLocalization</c>.</summary>
    /// <remarks>
    /// Звіт — завжди 200: помилки рядків є даними для термінолога. Є хоч одна
    /// помилка або <c>dryRun</c> — не записано нічого. Стеля файлу —
    /// <c>Localization:ImportMaxBytes</c>.
    /// </remarks>
    /// <param name="lang">Мова перекладу.</param>
    /// <param name="dryRun">Лише перевірка.</param>
    /// <param name="file">CSV у кодуванні UTF-8.</param>
    /// <param name="ct">Токен скасування.</param>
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

    /// <summary>Покриття перекладу по мовах. Право <c>System.ManageLocalization</c>.</summary>
    /// <remarks>
    /// ⚠ Літеральний сегмент <c>coverage</c> виграє в шаблону <c>{lang}</c> за
    /// правилами маршрутизації; мови з таким кодом не буває — код мови це
    /// <c>char(2..5)</c> реєстру.
    /// </remarks>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("coverage")]
    [Authorize]
    [ProducesResponseType<UiStringCoverageResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Coverage(CancellationToken ct)
        => Ok(await coverage.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Адміністративний перелік рядків мови **без fallback**. Право
    /// <c>System.ManageLocalization</c>.
    /// </summary>
    /// <remarks>
    /// Каталог <c>GET {lang}</c> підміняє відсутній переклад мовою за
    /// замовчуванням, і відсутнє там невидиме. Тут <c>value = null</c> означає
    /// рівно «перекладу немає».
    /// </remarks>
    /// <param name="lang">Мова; порожньо — мова за замовчуванням.</param>
    /// <param name="missingOnly">Лише рядки без перекладу.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet]
    [Authorize]
    [ProducesResponseType<UiStringListResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] string? lang, [FromQuery] bool missingOnly, CancellationToken ct)
        => Ok(await list
            .HandleAsync(string.IsNullOrWhiteSpace(lang) ? UiStringResolver.DefaultLanguage : lang, missingOnly, ct)
            .ConfigureAwait(false));

    /// <summary>Каталог рядків для мови.</summary>
    /// <remarks>
    /// Кожна область має **власний** <c>ETag = revision</c>; на
    /// <c>If-None-Match</c> зі збігом — <c>304</c>. Відсутній переклад
    /// підмінюється мовою за замовчуванням, а відсутній ключ повертається
    /// як сам ключ — порожній підпис у UI гірший за англійський.
    /// </remarks>
    /// <param name="lang">Мова інтерфейсу.</param>
    /// <param name="scope"><c>public</c> або <c>private</c>.</param>
    /// <param name="ct">Токен скасування.</param>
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

    /// <summary>Змінює рядок каталогу. Право <c>System.ManageLocalization</c>.</summary>
    /// <remarks>Будь-який запис інкрементує <c>Revision</c> — інакше клієнти не побачать зміни.</remarks>
    /// <param name="lang">Мова.</param>
    /// <param name="key">Ключ.</param>
    /// <param name="request">Текст і область.</param>
    /// <param name="ct">Токен скасування.</param>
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

/// <summary>Запит на зміну рядка каталогу.</summary>
/// <param name="Value">Текст.</param>
/// <param name="Scope">Область: 0 — публічна, 1 — приватна (<c>D-114</c>).</param>
public sealed record SetUiStringRequest(string Value, UiStringScope Scope);

/// <summary>Версія каталогу після запису.</summary>
/// <param name="Revision">Версія; слугує <c>ETag</c>.</param>
public sealed record UiStringRevisionResponse(int Revision);

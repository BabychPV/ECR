using Ecr.Application.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Interface languages from the registry.</summary>
/// <remarks>
/// ⛔ A separate controller rather than an action in <c>UiStringsController</c>: there the route
/// <c>{lang}</c> takes the first segment, and <c>/api/v1/ui-strings/languages</c>
/// would read as "the catalog in language languages". The literal would win in routing,
/// but only until someone reorders the attributes.
///
/// ⚠ The endpoint appeared because of `FV-14.9`: "adding a language is a registry entry, not a
/// client build". The server kept the promise (a translation is accepted in any
/// language) and the client did not: nobody returned the list of languages, so the localized-name field
/// and the translation editor would have had to be hardcoded with the constant
/// <c>['en','ru','kz']</c> - i.e. do exactly what the requirement forbids.
/// </remarks>
[ApiController]
[Route("api/v1/languages")]
[Authorize]
public sealed class LanguagesController(IUiStringCatalog catalog) : ControllerBase
{
    /// <summary>Enabled languages in display order.</summary>
    /// <remarks>
    /// No right needed: the language list is not a secret, and it is needed by every screen that
    /// has a localized name.
    ///
    /// ⛔ ✎ 2026-09-19 (<c>BE-07</c>): the sentence "it is not returned anonymously either -
    /// the sign-in page picks the language from the browser and the saved choice, it does not
    /// need the registry" is NO LONGER VALID and is therefore removed rather than left next to the new
    /// truth. The sign-in screen mockup gives a language choice as an explicit switch, not only
    /// guessing from the browser, and the anonymous list for it is returned by
    /// <c>GET /api/v1/public/bootstrap</c> (<see cref="PublicController"/>).
    /// THIS route stays closed: it serves the translation editor and
    /// localized-name fields, i.e. already authenticated screens, and opening
    /// it for the sign-in screen was not necessary.
    ///
    /// ✎ AN-40 / L9-13: each language carries <c>hasTranslations</c> - the language switcher in the user menu no longer pulls
    /// the full catalogs of all languages to decide which to show.
    /// </remarks>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<LanguageDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var languages = await catalog.ListLanguagesAsync(ct).ConfigureAwait(false);
        var translated = await catalog.ListTranslatedLanguagesAsync(ct).ConfigureAwait(false);

        return Ok(translated is null
            ? languages
            : [.. languages.Select(l => l with { HasTranslations = l.IsDefault || translated.Contains(l.Code) })]);
    }
}

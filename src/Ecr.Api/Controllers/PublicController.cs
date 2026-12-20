using System.Reflection;
using Ecr.Application.PublicApi;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Data returned WITHOUT authentication (<c>BE-07</c>).</summary>
/// <remarks>
/// ⛔ Окремий контролер із власним префіксом <c>/api/v1/public</c>, а не дія в
/// <see cref="AuthController"/>. Причина не стильова: анонімна поверхня має
/// бути ПЕРЕЛІЧУВАНОЮ. Доки анонімні дії розкидані по контролерах поруч із
/// закритими, єдиний спосіб дізнатися повний список — перечитати всі
/// контролери й не помилитися; з префіксом це один пошук. Третій анонімний
/// маршрут (після входу й каталогу рядків) — саме той момент, коли ціна
/// розкиданості стає видимою.
///
/// ⚠ Що саме сюди можна класти — у
/// <see cref="GetPublicBootstrapHandler"/>. Коротко: поле дозволене, лише якщо
/// воно НЕ дозволяє відрізнити наявний логін від неіснуючого і НЕ називає
/// внутрішніх деталей розгортання.
/// </remarks>
[ApiController]
[Route("api/v1/public")]
public sealed class PublicController(
    GetPublicBootstrapHandler bootstrap,
    IAuthenticationSchemeProvider schemes) : ControllerBase
{
    /// <summary>Версія продукту, мови і доступні способи входу.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Дія не приймає ЖОДНОГО параметра — ні шляху, ні рядка запиту, ні тіла.
    /// Це і є доказ того, що відповідь не може залежати від імені користувача:
    /// їй нізвідки його взяти.
    /// </remarks>
    [HttpGet("bootstrap")]
    [AllowAnonymous]
    [ProducesResponseType<PublicBootstrapResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Bootstrap(CancellationToken ct)
    {
        // ⛔ The state of the schemes is taken from the PIPELINE, not by rereading
        // `Auth:EnableNegotiate` from the configuration. The key and the actual registration are
        // two different things: `AddEcrAuthentication` reads the key once at startup,
        // and any future condition around `builder.AddNegotiate()` (missing
        // package, platform, failure) would silently make them diverge. Then the login screen
        // would show a domain sign-in button that is guaranteed to give 401.
        var registered = await schemes.GetAllSchemesAsync().ConfigureAwait(false);
        var names = registered.Select(scheme => scheme.Name).ToHashSet(StringComparer.Ordinal);

        var response = await bootstrap
            .HandleAsync(
                new PublicBootstrapRequest(
                    typeof(PublicController).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                        ?.InformationalVersion,
                    names.Contains(NegotiateDefaults.AuthenticationScheme),
                    names.Contains(CookieAuthenticationDefaults.AuthenticationScheme)),
                ct)
            .ConfigureAwait(false);

        return Ok(response);
    }
}

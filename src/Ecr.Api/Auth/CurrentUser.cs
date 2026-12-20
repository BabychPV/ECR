using System.Globalization;
using System.Security.Claims;
using Ecr.Api.Middleware;
using Ecr.Application.Common;
using Ecr.Application.Localization;

namespace Ecr.Api.Auth;

/// <summary>
/// Implementation of <see cref="ICurrentUser"/> on top of <c>HttpContext</c>.
/// </summary>
/// <remarks>
/// Below the sign-in level it is not visible **how** the user signed in — domain or
/// local (FR-6.2). Both providers produce one cookie and one
/// <see cref="ICurrentUser"/>, so use-cases have no branching
/// on the authentication method.
/// </remarks>
public sealed class CurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    /// <summary>Default language when it cannot be determined.</summary>
    private const string FallbackLanguage = "en";

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Береться саме <c>ecr:uid</c>, а не SID: у локального користувача SID
    /// не існує взагалі, а автором дії в аудиті завжди має бути наш
    /// <c>UserId</c> (D-37, D-86).
    /// </remarks>
    public int? UserId
    {
        get
        {
            var value = Principal?.FindFirstValue(AuthenticationSetup.UserIdClaim);
            return int.TryParse(value, CultureInfo.InvariantCulture, out var id) ? id : null;
        }
    }

    /// <inheritdoc />
    public string? UserName => Principal?.FindFirstValue(ClaimTypes.Name);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Читається <c>ClaimTypes.GroupSid</c> — саме те, що кладе в токен
    /// Negotiate. На вході це весь квиток; далі — наша cookie, куди вхід
    /// переносить лише групи з призначеннями (<c>AuthController.SignInAsync</c>).
    /// У локального користувача таких заявок немає, і перелік
    /// порожній: це не помилка, а нормальний стан (`P-02`).
    /// </remarks>
    /// <inheritdoc />
    public long? SimulationSessionId
    {
        get
        {
            var value = Principal?.FindFirstValue(AuthenticationSetup.SimulationSessionClaim);
            return long.TryParse(value, CultureInfo.InvariantCulture, out var id) ? id : null;
        }
    }

    public IReadOnlyList<string> GroupSids =>
        Principal?.FindAll(ClaimTypes.GroupSid).Select(c => c.Value).ToArray() ?? [];

    /// <inheritdoc />
    /// <remarks>
    /// Якщо ідентифікатора немає в <c>HttpContext.Items</c>, це означає, що
    /// <see cref="CorrelationIdMiddleware"/> не відпрацював — тобто конвеєр
    /// зібрано неправильно. Генерувати новий тут означало б приховати дефект:
    /// у логах був би один ідентифікатор, у відповіді інший.
    /// </remarks>
    public string CorrelationId
    {
        get
        {
            var context = accessor.HttpContext
                ?? throw new InvalidOperationException(
                    "ICurrentUser used outside a request: there is no HttpContext.");

            return context.Items.TryGetValue(CorrelationIdMiddleware.ItemKey, out var raw) && raw is string id
                ? id
                : throw new InvalidOperationException(
                    "HttpContext has no CorrelationId. CorrelationIdMiddleware must be " +
                    "FIRST in the pipeline - see Program.cs.");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Мова з <c>Accept-Language</c> (клієнт шле в ньому мову профілю), далі мова за
    /// замовчуванням. Самі тексти беруться з <c>IUiStringCatalog</c>, а не
    /// хардкодом (D-95): додати мову має означати запис у реєстр, а не збірку.
    /// </remarks>
    public string Language
    {
        get
        {
            var accept = accessor.HttpContext?.Request.Headers.AcceptLanguage.ToString();
            if (string.IsNullOrWhiteSpace(accept))
            {
                return FallbackLanguage;
            }

            // Take the first tag without weight: "ru-RU,ru;q=0.9,en;q=0.8" → "ru-RU".
            var first = accept.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                              .FirstOrDefault();
            var tag = first?.Split(';')[0].Trim();

            // ⚠ `LanguageCodes.FromTag`, not a cut down to the primary subtag: the
            // header carries a BCP-47 TAG, while the catalog and registry
            // (`sys_ecr.Language`) operate on internal CODES. For Kazakh
            // these are different strings — tag `kk`, code `kz` — so without conversion
            // an anonymous request from a Kazakh browser asked the catalog for a language
            // that is not in the registry, and silently got the default language.
            //
            // ⛔ L1-02: the header is set by anyone, including an anonymous user. Only the shape of the language
            // code (2–3 Latin letters); whether the language is enabled is decided by the catalog
            // (`IUiStringCatalog.ResolveLanguageAsync`), and the cache key is built from
            // its answer, not from the header.
            var code = LanguageCodes.FromTag(tag);
            return IsLanguageCodeShape(code) ? code : FallbackLanguage;
        }
    }

    private static bool IsLanguageCodeShape(string code)
        => code.Length is 2 or 3 && code.All(c => c is >= 'a' and <= 'z');

    private ClaimsPrincipal? Principal
        => accessor.HttpContext?.User is { Identity.IsAuthenticated: true } user ? user : null;
}

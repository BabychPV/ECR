using Ecr.Application.Common;
using Ecr.Application.Localization;
using Ecr.Application.Ports;

namespace Ecr.Api.Health;

/// <summary>
/// Resolves a health check text through the strings catalog (<c>Q-304</c>).
/// </summary>
/// <remarks>
/// ⛔ До цієї картки `DatabaseHealthCheck`/`JobsHealthCheck`/`SourcesHealthCheck`
/// будували `HealthCheckResult.Description` одразу готовим українським
/// реченням: `Ecr.Expressions` мала ту саму хворобу (`Q-303`) через
/// відсутність DI, але ТУТ причина інша — DI є (перевірки резолвяться в
/// scope запиту, той самий, з якого `DatabaseHealthCheck` уже бере
/// `EcrDbContext`), просто нею не скористались. Український рядок доїжджав
/// до `/admin/health` незалежно від мови інтерфейсу — знайдено живим
/// відкриттям сторінки, не тестом.
///
/// ⚠ `ICurrentUser.Language` works for anonymous requests too
/// (`/health/ready`, `/health/live`, D-139) — it falls back to `Accept-Language`,
/// then to `en` (`CurrentUser.cs`), so the call here never requires
/// a login.
///
/// ⛔ Any resolve failure (catalog/database unavailable — exactly the state this
/// check diagnoses) is swallowed: the health check reports its
/// own failure rather than failing a second time while trying to say it in a nice
/// language. The same principle as `ExceptionHandlingMiddleware.
/// LocalizedTitleAsync`.
/// </remarks>
internal static class HealthCatalogText
{
    /// <summary>Resolves one catalog key; on any failure — the English fallback.</summary>
    /// <param name="catalog">Strings catalog.</param>
    /// <param name="currentUser">Current user (language); an anonymous one also has a language.</param>
    /// <param name="key">Catalog key, prefix <c>health.</c>.</param>
    /// <param name="fallback">
    /// Англійський текст на випадок відсутності ключа в каталозі чи збою
    /// самого резолву — НЕ на випадок відсутності перекладу мовою користувача
    /// (для цього каталог сам підставляє мову за замовчуванням).
    /// </param>
    /// <param name="parameters">Підстановки <c>{name}</c>; <c>null</c> — без змінних частин.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<string> ResolveAsync(
        IUiStringCatalog catalog,
        ICurrentUser currentUser,
        string key,
        string fallback,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        try
        {
            var strings = await catalog.GetScopedAsync(currentUser.Language, UiStringScope.Private, ct)
                .ConfigureAwait(false);

            var resolved = UiStringResolver.Resolve(strings, key);

            // The key is absent from the catalog — `Resolve` returns the key itself (a D-138-like
            // invariant): this is not "translation missing" but "the entry is not created yet",
            // and the English fallback is more honest here than a bare `health.db.available`.
            var text = string.Equals(resolved, key, StringComparison.Ordinal) ? fallback : resolved;
            return UiStringResolver.Format(text, parameters);
        }
#pragma warning disable CA1031 // The reason is in ⛔ above: a second failure here is worse than the fallback.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return UiStringResolver.Format(fallback, parameters);
        }
    }
}

namespace Ecr.Api.Middleware;

/// <summary>
/// Наскрізний ідентифікатор запиту. Потрапляє в логи, метрики, аудит і тіло
/// помилки — без нього звірити скаргу користувача з логом неможливо.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    /// <summary>Заголовок кореляції.</summary>
    public const string HeaderName = "X-Correlation-Id";

    /// <summary>Ключ у <see cref="HttpContext.Items"/>.</summary>
    public const string ItemKey = "Ecr.CorrelationId";

    /// <summary>Поле логу зі значенням заголовка клієнта (WEB-6): окремо від серверного <c>CorrelationId</c>.</summary>
    public const string ClientCorrelationIdField = "ClientCorrelationId";

    /// <summary>Найдовше значення клієнта, що потрапляє в лог.</summary>
    public const int ClientCorrelationIdMaxLength = 64;

    /// <summary>Обробляє запит.</summary>
    public async Task InvokeAsync(HttpContext context, ILogger<CorrelationIdMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(logger);

        // ⛔ WEB-6 (аудит 2026-12): ідентифікатор запиту генерує ЛИШЕ сервер. Раніше брався заголовок клієнта, і
        // клієнт сам обирав, під яким «нашим» ідентифікатором його дії лягають в aud.SecurityEvent, задачі черги й
        // тіло помилки: міг повторити чужий (журнал змішував запити різних людей) чи підігнати під пошук. Значення
        // клієнта лишається для склеювання з його журналом — окремим полем логу ClientCorrelationId, і лише в лозі.
        var correlationId = Guid.NewGuid().ToString("N");
        var clientCorrelationId = ClientValue(context.Request.Headers[HeaderName].ToString());

        context.Items[ItemKey] = correlationId;

        // Заголовок ставиться ДО виконання конвеєра, через OnStarting: якщо
        // писати його після next(), відповідь уже може бути надіслана, і
        // заголовок мовчки не потрапить у неї — саме в помилкових сценаріях,
        // де він найпотрібніший.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        var scope = new Dictionary<string, object> { ["CorrelationId"] = correlationId };
        if (clientCorrelationId is not null)
        {
            scope[ClientCorrelationIdField] = clientCorrelationId;
        }

        using (logger.BeginScope(scope))
        {
            await next(context).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Значення клієнта для поля логу: лише латиниця, цифри, <c>-</c> і <c>_</c>, не довше
    /// <see cref="ClientCorrelationIdMaxLength"/>; нічого придатного — <c>null</c> (поля немає).
    /// </summary>
    /// <remarks>
    /// Значення приходить ззовні і потрапляє в журнал: перенесення рядка в ньому дозволило б підробити рядок
    /// логу, тому лишаємо тільки безпечні символи й обмежуємо довжину.
    /// </remarks>
    private static string? ClientValue(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var clean = new string([.. value.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
        return clean.Length == 0 ? null
             : clean.Length > ClientCorrelationIdMaxLength ? clean[..ClientCorrelationIdMaxLength]
             : clean;
    }
}

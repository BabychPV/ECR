// src/Ecr.Api/Security/TemplateImportRateLimitPolicy.cs

namespace Ecr.Api.Security;

/// <summary>
/// Межа імпорту пакета шаблону <c>POST /api/v1/templates/import</c> на КОРИСТУВАЧА — типово 4 за хвилину (сухий прогін і
/// запис разом); понад межу — 429 <c>ECR-REQ-0429</c> із <c>Retry-After</c>.
/// </summary>
/// <remarks>
/// Кожен виклик читає пакет до 32 МБ і порівнює всі записи довідників-залежностей із наявними: це найважчий запит
/// конфігуратора. Людині, що переглядає звіт і підтверджує, чотирьох за хвилину досить.
/// </remarks>
/// <param name="configuration">Конфігурація застосунку.</param>
public sealed class TemplateImportRateLimitPolicy(IConfiguration configuration)
    : UserPerMinuteRateLimitPolicy(configuration, PermitKey, DetailKey, DetailFallback, DefaultTemplateImportPermit)
{
    /// <summary>Ім'я політики для <c>[EnableRateLimiting]</c>.</summary>
    public const string PolicyName = "template-import";

    /// <summary>Ключ конфігурації: межа за хвилину на користувача.</summary>
    public const string PermitKey = "Security:RateLimit:TemplateImportPermitPerMinute";

    /// <summary>Межа за хвилину на користувача, якщо конфігурація мовчить (ім'я унікальне — див. <see cref="DocumentExportRateLimitPolicy.DefaultExportPermit"/>).</summary>
    public const int DefaultTemplateImportPermit = 30;

    /// <summary>Ключ каталогу подробиці відмови (повним літералом — так його шукає сторож каталогу).</summary>
    public const string DetailKey = "err.ECR-REQ-0429.tooManyTemplateImports";

    /// <summary>Запасна подробиця відмови — коли каталог недоступний.</summary>
    public const string DetailFallback = "Too many template import requests in a short time. Wait a moment and try again.";
}

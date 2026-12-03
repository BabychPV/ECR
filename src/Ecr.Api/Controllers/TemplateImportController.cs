using Ecr.Api.Security;
using Ecr.Application.Templates.Package.Import;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Імпорт пакета шаблону <c>ecr-template-package</c> v1.</summary>
/// <remarks>
/// ⚠ Окремий контролер: імпорт не адресується жодною версією чи шаблоном — він їх створює (як імпорт методологій).
/// </remarks>
[ApiController]
[Route("api/v1/templates")]
[Authorize]
public sealed class TemplateImportController(ImportTemplatePackageHandler import) : ControllerBase
{
    /// <summary>
    /// План або запис імпорту пакета шаблону: шаблон (новий чи нова версія наявного, завжди чернетка), кожна залежність, блокери,
    /// вплив на звіти SSRS і хеш плану. Право <c>Template.Import</c>.
    /// </summary>
    /// <param name="request">Пакет, згоди на залежності, хеш плану.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт, нічого не пишеться.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Формат чи межі пакета — <c>422 ECR-REQ-0422</c>; блокери — <c>422 ECR-TMPL-0422</c> зі звітом; план застарів —
    /// <c>409 ECR-TMPL-0409</c> з новим звітом. Запис (<c>dryRun=false</c>) створює чернетку однією транзакцією; створення
    /// залежностей імпортом ще недоступне (<c>422</c>).
    /// </remarks>
    [HttpPost("import")]

    // ⛔ Право — ДО читання тіла (`RequirePermissionsBeforeBody`): без права пакет до 32 МБ не приймається й не
    // розбирається. Обробник перевіряє його повторно. Звичайним коментарем, щоб не потрапило в контракт OpenAPI.
    // ✎ D-588: стеля 8 → 32 МБ — запит імпорту реального Land уже 7,1 МБ (пакет без відступів; з відступами 13,3 МБ), а
    // прив'язки розрахунку його ще збільшують: 8 МБ запасу не лишали. Кількісні межі пакета — `TemplatePackageLimits`.
    [RequirePermissionsBeforeBody(ImportTemplatePackageHandler.Permission)]
    [RequestSizeLimit(32 * 1024 * 1024)]
    [EnableRateLimiting(TemplateImportRateLimitPolicy.PolicyName)]
    [ProducesResponseType<TemplateImportReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<TemplateImportReportDto>> Import(
        [FromBody] TemplateImportRequest request, [FromQuery] bool dryRun, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await import.HandleAsync(request, dryRun, ct).ConfigureAwait(false));
    }
}

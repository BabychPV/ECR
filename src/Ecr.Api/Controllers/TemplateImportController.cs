using Ecr.Api.Security;
using Ecr.Application.Templates.Package.Import;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Import of a <c>ecr-template-package</c> v1 template package.</summary>
/// <remarks>
/// ⚠ A separate controller: import is not addressed to any version or template — it creates them (like methodology import).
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
    /// <param name="request">Package, dependency consents, plan hash.</param>
    /// <param name="dryRun"><c>true</c> — report only, nothing is written.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Формат чи межі пакета — <c>422 ECR-REQ-0422</c>; блокери — <c>422 ECR-TMPL-0422</c> зі звітом; план застарів —
    /// <c>409 ECR-TMPL-0409</c> з новим звітом. Запис (<c>dryRun=false</c>) створює чернетку однією транзакцією; створення
    /// залежностей імпортом ще недоступне (<c>422</c>).
    /// </remarks>
    [HttpPost("import")]

    // ⛔ The right is checked BEFORE reading the body (`RequirePermissionsBeforeBody`): without the right a package of up to 32 MB is not accepted or
    // parsed. The handler checks it again. An ordinary comment, so as not to get into the OpenAPI contract.
    // ✎ D-588: ceiling 8 → 32 MB — the import request of the real Land is already 7.1 MB (package without indentation; with indentation 13.3 MB), and
    // calculation bindings increase it further: 8 MB left no margin. The package count limits are `TemplatePackageLimits`.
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

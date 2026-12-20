using Ecr.Api.Security;
using Ecr.Application.Calculations.Package;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Package of script methodologies <c>ecr-methodology-package</c> v2: export of selected versions and import as drafts.</summary>
/// <remarks>
/// ⚠ A separate controller: <see cref="MethodologiesController"/> already holds several dozen handlers, and the package is not
/// addressed by a single methodology. Package v1 (formulas from the old system) was removed together with formula authoring (17.12).
/// </remarks>
[ApiController]
[Route("api/v1/methodologies/package")]
[Authorize]
public sealed class MethodologyPackageController(
    ExportMethodologyPackageHandler export,
    ImportMethodologyScriptPackageHandler import) : ControllerBase
{
    /// <summary>
    /// Вивантажує вибрані скриптові версії методологій одним файлом (без Id бази); бібліотеки, які вони імпортують,
    /// додаються самі. Право <c>Calculation.View</c>.
    /// </summary>
    /// <param name="request">Versions (one per methodology).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("export")]
    [EnableRateLimiting(DocumentExportRateLimitPolicy.PolicyName)] // the same bucket as document and template export
    // ⚠ The response is a FILE (like template package export): there is deliberately no body schema in OpenAPI.
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces(ExportMethodologyPackageHandler.ContentType)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Export([FromBody] MethodologyPackageExportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var file = await export.HandleAsync(request, ct).ConfigureAwait(false);

        Response.Headers.ContentDisposition =
            ExportAttachment.Header(file.FileBaseName, "methodologies", ExportMethodologyPackageHandler.FileExtension);

        return File(file.Content, ExportMethodologyPackageHandler.ContentType);
    }

    /// <summary>
    /// Імпортує пакет: план (<c>dryRun=true</c>) або запис вибраних методологій ЧЕРНЕТКАМИ (<c>dryRun=false</c> з
    /// <c>planHash</c> плану). Наявне не змінюється. Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="request">Package, methodology selection and plan hash.</param>
    /// <param name="dryRun"><c>true</c> - write nothing, only a report.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("import")]

    // ⛔ The right is checked BEFORE reading the body (`RequirePermissionsBeforeBody`): without the right the package is neither accepted nor parsed.
    // The handler checks it again. A plain comment, so it does not end up in the OpenAPI contract.
    [RequirePermissionsBeforeBody(ImportMethodologyScriptPackageHandler.Permission)]
    [RequestSizeLimit(32 * 1024 * 1024)]
    [EnableRateLimiting(ScriptAuthoringRateLimitPolicy.PolicyName)]
    [ProducesResponseType<MethodologyPackageImportReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<MethodologyPackageImportReportDto>> Import(
        [FromBody] MethodologyPackageImportRequest request, [FromQuery] bool dryRun, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await import.HandleAsync(request, dryRun, ct).ConfigureAwait(false));
    }
}

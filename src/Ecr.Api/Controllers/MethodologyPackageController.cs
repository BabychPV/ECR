using Ecr.Api.Security;
using Ecr.Application.Calculations.Package;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Пакет скриптових методологій <c>ecr-methodology-package</c> v2: експорт вибраних версій та імпорт чернетками.</summary>
/// <remarks>
/// ⚠ Окремий контролер: <see cref="MethodologiesController"/> уже тримає кілька десятків обробників, а пакет не
/// адресується однією методологією. Пакет v1 (формули зі старої системи) приймає <see cref="MethodologyImportController"/>.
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
    /// <param name="request">Версії (по одній на методологію).</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("export")]
    [EnableRateLimiting(DocumentExportRateLimitPolicy.PolicyName)] // той самий кошик, що й експорт документа й шаблону
    // ⚠ Відповідь — ФАЙЛ (як експорт пакета шаблону): схеми тіла в OpenAPI немає навмисно.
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
    /// <param name="request">Пакет, вибір методологій і хеш плану.</param>
    /// <param name="dryRun"><c>true</c> — нічого не писати, лише звіт.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("import")]

    // ⛔ Право — ДО читання тіла (`RequirePermissionsBeforeBody`): без права пакет не приймається й не розбирається.
    // Обробник перевіряє його повторно. Звичайним коментарем, щоб не потрапило в контракт OpenAPI.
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

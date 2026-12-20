using Ecr.Api.Security;
using Ecr.Application.Templates.Package;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Пакет шаблону <c>ecr-template-package</c>: експорт версії з залежностями.</summary>
/// <remarks>
/// ⚠ Окремий контролер, а не ще одна дія в <see cref="TemplateVersionsController"/>: той уже тримає кілька десятків
/// обробників, а пакет — окрема функція (експорт тут, імпорт — наступним кроком).
/// </remarks>
[ApiController]
[Route("api/v1/template-versions/{id:int}")]
[Authorize]
public sealed class TemplatePackageController(ExportTemplatePackageHandler export) : ControllerBase
{
    /// <summary>
    /// Вивантажує версію шаблону пакетом <c>ecr-template-package</c> v1 (JSON-файл, без Id бази). Право
    /// <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("export")]
    [EnableRateLimiting(DocumentExportRateLimitPolicy.PolicyName)] // the same bucket as document export (PT-6)
    // ⚠ The response is a FILE (like `GET /documents/{id}/export/{exportId}`): there is deliberately no body schema in OpenAPI.
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces(ExportTemplatePackageHandler.ContentType)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Export(int id, CancellationToken ct)
    {
        var file = await export.HandleAsync(id, ct).ConfigureAwait(false);

        // ⛔ X-1: the name is given by an explicit header (`filename*=UTF-8''…` + an ASCII fallback), as in document export.
        Response.Headers.ContentDisposition =
            ExportAttachment.Header(file.FileBaseName, "template", ExportTemplatePackageHandler.FileExtension);

        return File(file.Content, ExportTemplatePackageHandler.ContentType);
    }
}

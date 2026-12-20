using Ecr.Api.Security;
using Ecr.Application.Templates.Package;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Template package <c>ecr-template-package</c>: export of a version with dependencies.</summary>
/// <remarks>
/// ⚠ A separate controller, not one more action in <see cref="TemplateVersionsController"/>: that one already holds several dozen
/// handlers, while the package is a separate function (export here, import — as the next step).
/// </remarks>
[ApiController]
[Route("api/v1/template-versions/{id:int}")]
[Authorize]
public sealed class TemplatePackageController(ExportTemplatePackageHandler export) : ControllerBase
{
    /// <summary>
    /// Exports a template version as an <c>ecr-template-package</c> v1 package (a JSON file, without database Ids). Right
    /// <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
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

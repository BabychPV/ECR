using Ecr.Application.Templates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ D-461: "Allow manual value" on a template formula - also in a published version, without a new version.
/// Right <c>Template.Edit</c>.
/// </summary>
/// <remarks>
/// ⚠ A separate controller rather than one more method of <c>TemplateVersionsController</c>: the setting is addressed by the formula Id
/// (returned by <c>GET …/structure</c> - <c>formulaId</c> of the column, row and cell formulas), not by a target, unlike authoring of an
/// expression in a draft.
/// </remarks>
[ApiController]
[Route("api/v1/template-versions/{id:int}/formulas/{formulaId:int}/manual-override")]
[Authorize]
public sealed class FormulaManualOverrideController(FormulaManualOverrideHandler handler) : ControllerBase
{
    /// <summary>
    /// Enables/disables a manual value instead of the formula; <c>dryRun</c> - only a count of existing manual values
    /// (for a warning before disabling).
    /// </summary>
    /// <param name="id">Template version (any state).</param>
    /// <param name="formulaId">Version formula.</param>
    /// <param name="request">New state and <c>dryRun</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <c>403</c> - no <c>Template.Edit</c>; <c>404 ECR-TMPL-0404</c> - the version has no such (live) formula.
    /// Disabling does not erase existing manual values - it only forbids new ones.
    /// </remarks>
    [HttpPut]
    [ProducesResponseType<FormulaManualOverrideResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FormulaManualOverrideResult>> Set(
        int id, int formulaId, [FromBody] SetFormulaManualOverrideRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await handler
            .HandleAsync(id, formulaId, request.Allow, request.DryRun, ct)
            .ConfigureAwait(false));
    }
}

/// <summary>✎ D-461: body of <c>PUT …/formulas/{formulaId}/manual-override</c>.</summary>
/// <param name="Allow">Allow a manual value.</param>
/// <param name="DryRun"><c>true</c> - change nothing, only count existing manual values.</param>
public sealed record SetFormulaManualOverrideRequest(bool Allow, bool DryRun = false);

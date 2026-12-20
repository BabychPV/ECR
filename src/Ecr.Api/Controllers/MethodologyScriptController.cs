using Ecr.Api.Security;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// Script of a methodology version ("ECR Script", MS): read, save, check, preview on a document,
/// constant formatting.
/// </summary>
/// <remarks>
/// ⛔ Each action first verifies that the version belongs to the methodology from the address (<see cref="MethodologyVersionScope"/>:
/// right, then ownership) - the same as <c>MethodologiesController</c> actions on a version.
/// </remarks>
[ApiController]
[Route("api/v1/methodologies/{id:int}/versions/{vid:int}/script")]
[Authorize]
public sealed class MethodologyScriptController(
    GetMethodologyScriptHandler get,
    SaveMethodologyScriptHandler save,
    ValidateMethodologyScriptHandler validate,
    PreviewMethodologyScriptHandler preview,
    FormatScriptConstHandler formatConst,
    MethodologyVersionScope scope,
    ScriptRunGate gate) : ControllerBase
{
    /// <summary>Version script: text, hash, diagnostics, structure. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<MethodologyScriptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyScriptDto>> Get(int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, GetMethodologyScriptHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await get.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Saves the draft script text. Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Draft version with the <c>Script</c> engine.</param>
    /// <param name="request">Text and, if needed, the hash the editor started from.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The text is always saved, even with errors; outputs, substances, imports and read tables
    /// are materialized only when there are no diagnostics. Not a draft or not a script - <c>409 scriptNotEditable</c>;
    /// <c>expectedHash</c> did not match - <c>409 scriptChanged</c>.
    /// </remarks>
    [HttpPut]
    [ProducesResponseType<MethodologyScriptDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyScriptDto>> Save(
        int id, int vid, [FromBody] SaveMethodologyScriptRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologyScriptHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await save.HandleAsync(vid, request.Text, request.ExpectedHash, ct).ConfigureAwait(false));
    }

    /// <summary>Checks the text without saving anything. Right <c>Calculation.View</c>; limit 120/min per user (PSS-21).</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="request">Script text.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("validate")]
    [EnableRateLimiting(ScriptCheckRateLimitPolicy.PolicyName)] // PSS-21: the checks bucket, shared with format-const
    [ProducesResponseType<ScriptValidationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ScriptValidationDto>> Validate(
        int id, int vid, [FromBody] ScriptTextRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, ValidateMethodologyScriptHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await validate.HandleAsync(vid, request.Text, ct).ConfigureAwait(false));
    }

    /// <summary>Dry run of the script on a document: what was selected, what was computed. Right <c>Calculation.View</c>, access to the document and <c>Document.View</c>; limit 30/min per user (PSS-21).</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="request">Text (empty - the saved one), document, period, table, row count.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Writes nothing. Text with diagnostics is not executed - only the diagnostics are returned. Over 30 s - 422 scriptPreviewTimeout.</remarks>
    [HttpPost("preview")]
    [EnableRateLimiting(ScriptAuthoringRateLimitPolicy.PolicyName)] // PSS-21: the runs bucket, shared with parity
    [ProducesResponseType<ScriptPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ScriptPreviewDto>> Preview(
        int id, int vid, [FromBody] PreviewMethodologyScriptRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, PreviewMethodologyScriptHandler.Permission, ct).ConfigureAwait(false);

        using var lease = await gate.EnterAsync(ct).ConfigureAwait(false);
        return Ok(await preview.HandleAsync(vid, request, ct).ConfigureAwait(false));
    }

    /// <summary>Canonical printing of a constant literal for the coefficient table editor. Right <c>Calculation.View</c>; limit 120/min per user (PSS-21).</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="request">Constant literal: number, string or map.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("format-const")]
    [EnableRateLimiting(ScriptCheckRateLimitPolicy.PolicyName)] // PSS-21: the same bucket as validate
    [ProducesResponseType<FormatConstDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<FormatConstDto>> FormatConst(
        int id, int vid, [FromBody] ScriptTextRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, FormatScriptConstHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await formatConst.HandleAsync(request.Text, ct).ConfigureAwait(false));
    }
}

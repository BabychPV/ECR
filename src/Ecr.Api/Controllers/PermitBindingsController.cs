using Ecr.Application.Permits.Bindings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Bindings of tables of a template-version sheet to permit-type tables: list, read, write, delete and preview
/// through the user's eyes (Permits, PM-09). Rights: read and preview - <c>Template.View</c>, write and delete -
/// <c>Template.Edit</c>; preview from a document additionally requires <c>Document.View</c>.
/// </summary>
[ApiController]
[Route("api/v1/template-versions/{id:int}")]
[Authorize]
public sealed class PermitBindingsController(
    ListPermitBindingsHandler list,
    GetPermitBindingHandler get,
    SavePermitBindingHandler save,
    DeletePermitBindingHandler delete,
    PreviewPermitBindingHandler preview) : ControllerBase
{
    /// <summary>Bindings of a version. Right <c>Template.View</c>.</summary>
    /// <param name="id">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ An empty list is a legitimate response (the mechanism is optional); the response is an envelope with <c>isEditable</c>, so the client does not
    /// show "new binding" where the version is frozen.
    /// </remarks>
    [HttpGet("permit-bindings")]
    [ProducesResponseType<PermitBindingsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PermitBindingsDto>> List(int id, CancellationToken ct)
        => Ok(await list.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>One binding by code. Right <c>Template.View</c>.</summary>
    /// <param name="id">Template version.</param>
    /// <param name="code">Binding code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("permit-bindings/{code}")]
    [ProducesResponseType<PermitBindingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PermitBindingDto>> Get(int id, string code, CancellationToken ct)
        => Ok(await get.HandleAsync(id, code, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates or replaces a draft binding (columns are replaced entirely). Right <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Binding code (unique across the whole system).</param>
    /// <param name="request">Binding settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ <c>PUT</c> by code: creation and change are the same action. <c>409 ECR-PRM-4101</c> - the sheet table is already taken or the
    /// code is taken; <c>422 ECR-PRM-0422</c> - the binding does not compose (<c>details.caseKeys</c> - all cases);
    /// <c>409 ECR-TMPL-0409</c> - the version is frozen.
    /// </remarks>
    [HttpPut("permit-bindings/{code}")]
    [ProducesResponseType<PermitBindingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitBindingDto>> Save(
        int id, string code, [FromBody] SavePermitBindingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await save.HandleAsync(id, code, request, ct).ConfigureAwait(false));
    }

    /// <summary>Deletes a draft binding together with its columns. Right <c>Template.Edit</c>.</summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Binding code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("permit-bindings/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, string code, CancellationToken ct)
    {
        await delete.HandleAsync(id, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Sheet preview through the user's eyes: the chosen permit, columns with roles, rows from the permit, warnings. Right
    /// <c>Template.View</c>; with <c>documentId</c> - also <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Template version.</param>
    /// <param name="code">Binding code.</param>
    /// <param name="documentId">Document - source of the facility, header fields and actual cells (optional).</param>
    /// <param name="periodKey">Document period <c>YYYYMM</c>; required together with <c>documentId</c>.</param>
    /// <param name="facilityName">Facility entered manually (<c>ByFacilityPeriodEnd</c>); overrides the document's facility.</param>
    /// <param name="periodEnd">Last day of the period entered manually (<c>yyyy-MM-dd</c>); without it - the end of the document period, and without a document - today.</param>
    /// <param name="permitEntryId">Permit entered manually (<c>FromHeaderLookup</c>); overrides the document header field.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Permit not found - is a <c>200</c> with <c>permit.reasonIfNone</c> (<c>noFacility</c>, <c>noPermit</c>,
    /// <c>headerEmpty</c>, <c>headerUnknown</c>), not an error: this is exactly what the preview must show.
    /// </remarks>
    [HttpGet("permit-bindings/{code}/preview")]
    [ProducesResponseType<PermitBindingPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitBindingPreviewDto>> Preview(
        int id,
        string code,
        [FromQuery] long? documentId,
        [FromQuery] int? periodKey,
        [FromQuery] string? facilityName,
        [FromQuery] DateOnly? periodEnd,
        [FromQuery] long? permitEntryId,
        CancellationToken ct)
        => Ok(await preview
            .HandleAsync(id, code, new PermitPreviewQuery(documentId, periodKey, facilityName, periodEnd, permitEntryId), ct)
            .ConfigureAwait(false));
}

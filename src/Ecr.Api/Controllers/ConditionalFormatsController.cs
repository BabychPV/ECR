using Ecr.Application.Templates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>Conditional formatting rules of a template version (FR-2.6/2.7).</summary>
[ApiController]
[Route("api/v1/template-versions/{id:int}/conditional-formats")]
[Authorize]
public sealed class ConditionalFormatsController(
    GetConditionalFormatsHandler get,
    SaveConditionalFormatsHandler save) : ControllerBase
{
    /// <summary>Version rules: column → order of application. Permission <c>Template.View</c>.</summary>
    /// <param name="id">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ConditionalFormatRuleDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ConditionalFormatRuleDto>>> List(int id, CancellationToken ct)
    {
        var rules = await get.HandleAsync(id, ct).ConfigureAwait(false);

        // ⚠ The set's version is in the `ETag` header (the body remains an array); it is
        // returned in `If-Match` on `PUT`. The action description in the XML doc is deliberately
        // unchanged: it goes into `openapi.snapshot.json`.
        Response.Headers[HeaderNames.ETag] = $"\"{ConditionalFormatsVersion.Of(rules)}\"";

        return Ok(rules);
    }

    /// <summary>
    /// Replaces the rule set of a draft version (an empty list — remove all).
    /// Permission <c>Template.Edit</c>; in a frozen version — <c>409 ECR-TMPL-0409</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="request">The full rule set; the order within a column is the order in the list.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut]
    [ProducesResponseType<IReadOnlyList<ConditionalFormatRuleDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IReadOnlyList<ConditionalFormatRuleDto>>> Replace(
        int id, [FromBody] SaveConditionalFormatsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ `If-Match` from the `ETag` of the `GET` response: the set was changed after reading —
        // `409 ECR-TMPL-0409` (`condFormatChanged`, the current version in
        // `details.version`); without the header — `422 ECR-REQ-0422`
        // (`condFormatIfMatch`). The new version is in the response `ETag`.
        var ifMatch = Request.Headers[HeaderNames.IfMatch].ToString();

        var saved = await save.HandleAsync(id, request.Rules, ifMatch, ct).ConfigureAwait(false);

        Response.Headers[HeaderNames.ETag] = $"\"{ConditionalFormatsVersion.Of(saved)}\"";

        return Ok(saved);
    }
}

/// <summary>Body of <c>PUT …/conditional-formats</c>.</summary>
/// <param name="Rules">The full rule set of the version.</param>
public sealed record SaveConditionalFormatsRequest(IReadOnlyList<ConditionalFormatRuleDto> Rules);
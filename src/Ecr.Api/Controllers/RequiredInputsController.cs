using Ecr.Application.Documents.RequiredInputs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>✎ D-577 (L6): empty required methodology inputs of a table — immediately on open.</summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class RequiredInputsController(
    GetRequiredInputsHandler requiredInputs, GetDocumentRequiredInputsHandler documentRequiredInputs) : ControllerBase
{
    /// <summary>
    /// ✎ perf-missing-inputs-panel: empty required methodology inputs of ALL visible tables of a document for a period — one
    /// request instead of one per table; the number of database calls does not depend on the number of tables and rows. Right
    /// <c>Document.View</c>; a document invisible in the period is 404; hidden tables are not in the list, hidden columns neither.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period (the same as in <c>GET …/tables</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/required-inputs")]
    [ProducesResponseType<DocumentRequiredInputsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetForDocument(long id, [FromQuery] int periodKey, CancellationToken ct)
    {
        var result = await documentRequiredInputs.HandleAsync(id, periodKey, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(result);
    }

    /// <summary>
    /// Cells of a table where a required methodology input is empty (<c>ECR-CALC-0437</c>): rows with at least one entered
    /// value and the predefined template rows. <c>level = block</c> will not let the sheet be submitted (Q6) or the row saved. Right
    /// <c>Document.View</c>; access as in the snapshot (a hidden table and someone else's instance are 404, hidden columns are absent).
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/tables/{tableInstanceId:long}/required-inputs")]
    [ProducesResponseType<RequiredInputsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(long id, long tableInstanceId, CancellationToken ct)
    {
        var result = await requiredInputs.HandleAsync(id, tableInstanceId, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(result);
    }
}

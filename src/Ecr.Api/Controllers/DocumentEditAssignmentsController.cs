using Ecr.Api.Security;
using Ecr.Application.Documents.EditAssignments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// Handing a month (a document slice) to assignees for filling: the owner hands over, the assignee sets
/// "Filled", the owner validates or returns with a reason (EA-C).
/// </summary>
/// <remarks>
/// ⛔ An invisible document, someone else's assignment, an assignment of another document and a non-assignee on <c>fill</c> —
/// one <c>404</c> response. Management permission — the document author or <c>Manage</c> on the project.
/// </remarks>
[ApiController]
[Route("api/v1/documents/{documentId:long}/edit-assignments")]
[Authorize]
public sealed class DocumentEditAssignmentsController(
    ListEditAssignmentsHandler list,
    UpsertEditAssignmentHandler upsert,
    DeleteEditAssignmentHandler delete,
    FillEditAssignmentHandler fill,
    ValidateEditAssignmentHandler validate,
    ReturnEditAssignmentHandler returnBack,
    ListEditAssignmentCandidatesHandler candidates,
    BatchEditAssignmentsHandler batch,
    RecallEditAssignmentHandler recall,
    ReassignEditAssignmentIssuerHandler reassignIssuer) : ControllerBase
{
    /// <summary>Document assignments (for the author and the project manager).</summary>
    [HttpGet]
    [ProducesResponseType<EditAssignmentListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(long documentId, CancellationToken ct)
        => Ok(await list.HandleAsync(documentId, ct).ConfigureAwait(false));

    /// <summary>Creates or changes a slice assignment (upsert by slice; a repeat is idempotent).</summary>
    /// <remarks>
    /// <c>422</c> — exceeding one's own permissions, an assignee without access to the document, an invalid slice;
    /// <c>409</c> — stale <c>baseVersion</c>.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Upsert(
        long documentId, [FromBody] UpsertEditAssignmentRequest request, CancellationToken ct)
        => Ok(await upsert.HandleAsync(documentId, request, ct).ConfigureAwait(false));

    /// <summary>Removes an assignment.</summary>
    [HttpDelete("{assignmentId:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(long documentId, long assignmentId, CancellationToken ct)
    {
        await delete.HandleAsync(documentId, assignmentId, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>"Filled" — only the assignee themselves; a repeat — 200 without changes.</summary>
    [HttpPost("{assignmentId:long}/fill")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Fill(long documentId, long assignmentId, CancellationToken ct)
        => Ok(await fill.HandleAsync(documentId, assignmentId, ct).ConfigureAwait(false));

    /// <summary>✎ P-1129-ACCESS: withdraw what was sent to the owner — only the assignee themselves, while the slice is not approved.</summary>
    /// <remarks>A repeat — 200 without changes; already approved — <c>409 editAssignmentState</c>.</remarks>
    [HttpPost("{assignmentId:long}/recall")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Recall(long documentId, long assignmentId, CancellationToken ct)
        => Ok(await recall.HandleAsync(documentId, assignmentId, ct).ConfigureAwait(false));

    /// <summary>Validation by the owner: all assignees must be "Filled".</summary>
    /// <summary>
    /// ✎ access-gaps AC-19: rebind an assignment whose issuer is disabled (R7 — it does not apply) to the document owner
    /// (owner mode) or to oneself (Legacy). The issuer is active — 409 <c>IssuerActive</c>; the owner is disabled — 409
    /// <c>OwnerInactive</c>. Audit event <c>EditAssignmentIssuerReassigned</c>.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="assignmentId">Assignment.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{assignmentId:long}/reassign-issuer")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReassignIssuer(long documentId, long assignmentId, CancellationToken ct)
        => Ok(await reassignIssuer.HandleAsync(documentId, assignmentId, ct).ConfigureAwait(false));

    [HttpPost("{assignmentId:long}/validate")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Validate(
        long documentId, long assignmentId, [FromBody] ValidateEditAssignmentRequest request, CancellationToken ct)
        => Ok(await validate.HandleAsync(documentId, assignmentId, request, ct).ConfigureAwait(false));

    /// <summary>Return for rework with a mandatory reason (also allowed after validation).</summary>
    [HttpPost("{assignmentId:long}/return")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Return(
        long documentId, long assignmentId, [FromBody] ReturnEditAssignmentRequest request, CancellationToken ct)
        => Ok(await returnBack.HandleAsync(documentId, assignmentId, request, ct).ConfigureAwait(false));

    /// <summary>Applies the owner's set of assignees to 1..12 slices (for example, to months).</summary>
    [HttpPost("apply-set")]
    [ProducesResponseType<EditAssignmentBatchDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ApplySet(
        long documentId, [FromBody] ApplyEditorSetRequest request, CancellationToken ct)
        => Ok(await batch.ApplySetAsync(documentId, request, ct).ConfigureAwait(false));

    /// <summary>Copies the composition and flags of an existing assignment to 1..12 other slices ("to the next month").</summary>
    [HttpPost("copy")]
    [ProducesResponseType<EditAssignmentBatchDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Copy(
        long documentId, [FromBody] CopyEditAssignmentRequest request, CancellationToken ct)
        => Ok(await batch.CopyAsync(documentId, request, ct).ConfigureAwait(false));
    /// <summary>Search for assignee candidates (≥ 2 characters, ≤ 20; without email and SID).</summary>
    [HttpGet("candidates")]
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)] // T8: per-user limit, 429
    [ProducesResponseType<IReadOnlyList<EditAssignmentCandidateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Candidates(long documentId, [FromQuery] string? q, CancellationToken ct)
        => Ok(await candidates.HandleAsync(documentId, q, ct).ConfigureAwait(false));
}

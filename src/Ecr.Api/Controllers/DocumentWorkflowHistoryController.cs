using Ecr.Application.Documents;
using Ecr.Application.Workflow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Log of document sheet state transitions (<c>BE-11b</c>) and submission recall (<c>BE-31</c>).</summary>
/// <remarks>
/// ⚠ A separate controller under the same prefix as <see cref="DocumentsController"/>:
/// that one already holds sixteen handlers, and reading the log does not belong with them.
/// </remarks>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentWorkflowHistoryController(
    GetWorkflowHistoryHandler history,
    Ecr.Application.Audit.GetSheetActivityHandler sheetActivity,
    RecallSheetHandler recall,
    GetSubmissionTargetHandler submissionTarget,
    GetApproverEditAvailabilityHandler approverEdit) : ControllerBase
{
    /// <summary>What "Submit" on a sheet will submit (D-441): the earliest unsubmitted period in the <c>Open</c>/<c>Grace</c> state, the next unsubmitted one, open periods to choose from and the monthly column statuses. Permission <c>Document.View</c>.</summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period open on screen; its year sets the column months.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetCopyId">Sheet copy (RS); without it - the original (for the log - only events of the originals).</param>
    [HttpGet("{id:long}/submission-target")]
    [ProducesResponseType<SubmissionTargetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SubmissionTarget(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, CancellationToken ct,
        [FromQuery] long? sheetCopyId = null)
        => Ok(await submissionTarget.HandleAsync(id, sheetDefId, periodKey, ct, sheetCopyId).ConfigureAwait(false));

    /// <summary>
    /// ✎ perf-live-doc96 / perf-doc93: submission targets of several sheets in one request — for each the same as
    /// <c>GET …/submission-target</c>; a sheet for which that would deny is an item without <c>target</c>. Compact form
    /// (<see cref="CompactSubmissionTargetItemDto"/>): the month state — once per month, not in every monthly column
    /// (the full batch form <c>GET …/submission-targets</c> was removed: its only consumer was the client). Permission <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period open on screen.</param>
    /// <param name="sheetDefId">Sheets (repeated parameter).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetCopyId">Sheet copies in the same order (<c>0</c> — the original); without the parameter — all originals.</param>
    [HttpGet("{id:long}/submission-targets/compact")]
    [ProducesResponseType<IReadOnlyList<CompactSubmissionTargetItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CompactSubmissionTargets(
        long id, [FromQuery] int periodKey, [FromQuery] int[] sheetDefId, CancellationToken ct,
        [FromQuery] long[]? sheetCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(sheetDefId);
        var sheets = sheetDefId
            .Select((sheet, i) => new SubmissionSheetRef(
                sheet,
                sheetCopyId is { } copies && i < copies.Length && copies[i] > 0 ? copies[i] : null))
            .ToList();
        var items = await submissionTarget.HandleManyAsync(id, periodKey, sheets, ct).ConfigureAwait(false);
        return Ok(items.Select(CompactSubmissionTargetItemDto.From).ToList());
    }

    /// <summary>
    /// Who submitted, approved, rejected or returned the document's sheets, and when, for the
    /// period; newest first, at most 200 events. Permission <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetCopyId">Sheet copy (RS); without it - the original (for the log - only events of the originals).</param>
    /// <param name="year">
    /// ✎ LAND-YEAR L6: a yearly-layout document — events of all months of the period's year, each with <c>periodKey</c>; any other
    /// layout — as without the flag.
    /// </param>
    [HttpGet("{id:long}/workflow/history")]
    [ProducesResponseType<IReadOnlyList<WorkflowEventDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> History(
        long id, [FromQuery] int periodKey, CancellationToken ct, [FromQuery] long? sheetCopyId = null,
        [FromQuery] bool year = false)
        => Ok(await history.HandleAsync(id, periodKey, ct, sheetCopyId, year).ConfigureAwait(false));

    /// <summary>
    /// Log of actions on a sheet for a period (History panel): value edits by people (grid, import, approver edit)
    /// and process actions with a comment; newest first, keyset (50 by default, up to 100). Permission <c>Document.View</c>;
    /// a sheet closed to the reader - <c>404</c>, like a nonexistent document; closed tables do not get into the log.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="author">Only actions of this user (<c>UserId</c>); without it - all.</param>
    /// <param name="includeSystem">Add system value changes (recalculation, integration, migration); by default - only human actions.</param>
    /// <param name="limit">Page size; <c>0</c> - 50.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="year">
    /// ✎ LAND-YEAR L6: a yearly-layout document — the log of all months of the period's year, merged by time; a row carries its own
    /// <c>periodKey</c>. Any other layout — as without the flag.
    /// </param>
    [HttpGet("{id:long}/sheets/{sheetDefId:int}/activity")]
    [ProducesResponseType<Ecr.Application.Audit.SheetActivityPage>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SheetActivity(
        long id, int sheetDefId, [FromQuery] int periodKey, [FromQuery] int? author, [FromQuery] bool includeSystem,
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct, [FromQuery] bool year = false)
        => Ok(await sheetActivity.HandleAsync(id, sheetDefId, periodKey, author, includeSystem, limit, cursor, ct, year).ConfigureAwait(false));

    /// <summary>
    /// Recall of a submitted sheet by the author: <c>Submitted → Draft</c> with a reason.
    /// The grant level is the same as for submission.
    /// </summary>
    /// <remarks><c>409</c> — the sheet is not submitted or the first route step has already been signed.</remarks>
    [HttpPost("{id:long}/recall")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Recall(long id, [FromBody] RecallSheetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await recall
            .HandleAsync(id, request.SheetDefId, request.PeriodKey, request.Reason, request.SheetCopyId, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Whether the current user can recall the sheet right now — the server's decision for the button.</summary>
    [HttpGet("{id:long}/recall")]
    [ProducesResponseType<RecallAvailabilityDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CanRecall(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, CancellationToken ct,
        [FromQuery] long? sheetCopyId = null)
        => Ok(await recall.CanRecallAsync(id, sheetDefId, periodKey, ct, sheetCopyId).ConfigureAwait(false));

    /// <summary>
    /// Whether the current user can decide on a submitted sheet (Approve/Reject): only the approver of the current
    /// route step. Nobody can edit a submitted sheet (P-1201-SUBMIT-LOCK). Permission <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetCopyId">Sheet copy (RS); without it - the original (for the log - only events of the originals).</param>
    [HttpGet("{id:long}/approver-edit")]
    [ProducesResponseType<ApproverEditAvailabilityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApproverEdit(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, CancellationToken ct,
        [FromQuery] long? sheetCopyId = null)
        => Ok(await approverEdit.HandleAsync(id, sheetDefId, periodKey, ct, sheetCopyId).ConfigureAwait(false));
}

/// <summary>Sheet recall body.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Reason">Reason; mandatory.</param>
/// <param name="SheetCopyId">RS: sheet copy; <c>null</c> — the original.</param>
public sealed record RecallSheetRequest(int SheetDefId, int PeriodKey, string Reason, long? SheetCopyId = null);

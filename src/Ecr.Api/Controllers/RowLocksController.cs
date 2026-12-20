using Ecr.Application.Documents.RowLocks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ B75 (human decision 13.11): locking document table rows for a date range — while the lock is active, nobody but the one
/// who locked changes the row; it is released automatically after the end date or by the owner or a holder of the right.
/// </summary>
/// <remarks>
/// ⚠ Dates are in the project time zone, the end date inclusive. Editing a locked row is rejected with the reason
/// <c>RowLocked</c> (<c>403</c>, <c>deny.RowLocked</c>) on all write paths: cells, workbook, row creation and
/// deletion. Recalculation and collection (integration) do not see the lock.
/// </remarks>
[ApiController]
[Route("api/v1/documents/{documentId:long}/row-locks")]
[Authorize]
public sealed class RowLocksController(
    GetRowLocksHandler get,
    CreateRowLocksHandler create,
    ReleaseRowLockHandler release) : ControllerBase
{
    /// <summary>Active (not released and not expired) document locks for a period (only tables the reader sees).</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the table instance.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<RowLockDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<RowLockDto>>> List(
        long documentId, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await get.HandleAsync(documentId, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Locks table rows (all or nothing). The document owner with Write level on the table or a holder of the right
    /// <c>Document.RowLock</c>; whoever locks becomes the lock owner.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="request">Rows, dates, note.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <c>403</c> — no right, project archived or being archived, period closed; <c>404</c> — the document, table or
    /// row is missing or invisible; <c>409 rowAlreadyLocked</c> — the row is already locked for this time;
    /// <c>422 lockRangeInvalid</c> — the range is empty or has passed.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<IReadOnlyList<RowLockDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IReadOnlyList<RowLockDto>>> Create(
        long documentId, [FromBody] CreateRowLocksRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await create.HandleAsync(documentId, request, ct).ConfigureAwait(false));
    }

    /// <summary>Releases a lock (the lock owner or a holder of the <c>Document.RowLock</c> right); the history stays.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="lockId">Lock.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{lockId:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Release(long documentId, long lockId, CancellationToken ct)
    {
        await release.HandleAsync(documentId, lockId, ct).ConfigureAwait(false);

        return NoContent();
    }
}

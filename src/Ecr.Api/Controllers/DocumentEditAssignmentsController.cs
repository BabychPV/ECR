using Ecr.Api.Security;
using Ecr.Application.Documents.EditAssignments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// Передача місяця (зрізу документа) виконавцям для заповнення: власник передає, виконавець ставить
/// «Заповнено», власник валідує або повертає з причиною (EA-C).
/// </summary>
/// <remarks>
/// ⛔ Невидимий документ, чужа передача, передача іншого документа й не-виконавець на <c>fill</c> —
/// одна відповідь <c>404</c>. Права керування — автор документа або <c>Manage</c> на проєкт.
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
    /// <summary>Передачі документа (для автора й менеджера проєкту).</summary>
    [HttpGet]
    [ProducesResponseType<EditAssignmentListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(long documentId, CancellationToken ct)
        => Ok(await list.HandleAsync(documentId, ct).ConfigureAwait(false));

    /// <summary>Створює або змінює передачу зрізу (upsert за зрізом; повтор ідемпотентний).</summary>
    /// <remarks>
    /// <c>422</c> — вихід за власні права, виконавець без доступу до документа, некоректний зріз;
    /// <c>409</c> — застаріла <c>baseVersion</c>.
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

    /// <summary>Знімає передачу.</summary>
    [HttpDelete("{assignmentId:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(long documentId, long assignmentId, CancellationToken ct)
    {
        await delete.HandleAsync(documentId, assignmentId, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>«Заповнено» — лише сам виконавець; повтор — 200 без змін.</summary>
    [HttpPost("{assignmentId:long}/fill")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Fill(long documentId, long assignmentId, CancellationToken ct)
        => Ok(await fill.HandleAsync(documentId, assignmentId, ct).ConfigureAwait(false));

    /// <summary>✎ P-1129-ACCESS: відкликати надіслане власникові — лише сам виконавець, поки зріз не погоджено.</summary>
    /// <remarks>Повтор — 200 без змін; уже погоджено — <c>409 editAssignmentState</c>.</remarks>
    [HttpPost("{assignmentId:long}/recall")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Recall(long documentId, long assignmentId, CancellationToken ct)
        => Ok(await recall.HandleAsync(documentId, assignmentId, ct).ConfigureAwait(false));

    /// <summary>Валідація власником: усі виконавці мають бути «Заповнено».</summary>
    /// <summary>
    /// ✎ access-gaps AC-19: переприв'язати передачу, чий видавець вимкнений (R7 — вона не діє), до власника документа
    /// (режим власника) або до себе (Legacy). Видавець активний — 409 <c>IssuerActive</c>; власник вимкнений — 409
    /// <c>OwnerInactive</c>. Подія аудиту <c>EditAssignmentIssuerReassigned</c>.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="assignmentId">Передача.</param>
    /// <param name="ct">Токен скасування.</param>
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

    /// <summary>Повернення на доопрацювання з обов'язковою причиною (допустимо й після валідації).</summary>
    [HttpPost("{assignmentId:long}/return")]
    [ProducesResponseType<EditAssignmentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Return(
        long documentId, long assignmentId, [FromBody] ReturnEditAssignmentRequest request, CancellationToken ct)
        => Ok(await returnBack.HandleAsync(documentId, assignmentId, request, ct).ConfigureAwait(false));

    /// <summary>Застосовує набір виконавців власника до 1..12 зрізів (наприклад, до місяців).</summary>
    [HttpPost("apply-set")]
    [ProducesResponseType<EditAssignmentBatchDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ApplySet(
        long documentId, [FromBody] ApplyEditorSetRequest request, CancellationToken ct)
        => Ok(await batch.ApplySetAsync(documentId, request, ct).ConfigureAwait(false));

    /// <summary>Копіює склад і ознаки наявної передачі на 1..12 інших зрізів («на наступний місяць»).</summary>
    [HttpPost("copy")]
    [ProducesResponseType<EditAssignmentBatchDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Copy(
        long documentId, [FromBody] CopyEditAssignmentRequest request, CancellationToken ct)
        => Ok(await batch.CopyAsync(documentId, request, ct).ConfigureAwait(false));
    /// <summary>Пошук кандидатів у виконавці (≥ 2 символи, ≤ 20; без email і SID).</summary>
    [HttpGet("candidates")]
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)] // T8: межа на користувача, 429
    [ProducesResponseType<IReadOnlyList<EditAssignmentCandidateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Candidates(long documentId, [FromQuery] string? q, CancellationToken ct)
        => Ok(await candidates.HandleAsync(documentId, q, ct).ConfigureAwait(false));
}

using Ecr.Application.Ports;
using Ecr.Application.Registries.Deletion;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): safe registry deletion in two steps — archive (reversible) and final deletion
/// of an unused archived registry. A separate controller, not one more constructor parameter of
/// <see cref="RegistriesController"/>: a rare administrative action, its own handler. Right <c>Registry.Delete</c>
/// (global, among built-in roles only SystemAdministrator).
/// </summary>
[ApiController]
[Route("api/v1/registries")]
[Authorize]
public sealed class RegistryDeletionController(RegistryDeletionHandler deletion) : ControllerBase
{
    /// <summary>Archived registries (they are not in the general list). Right <c>Registry.Delete</c>.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("archived")]
    [ProducesResponseType<IReadOnlyList<ArchivedRegistryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<ArchivedRegistryDto>>> Archived(CancellationToken ct)
        => Ok(await deletion.ListArchivedAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Preview of archiving and deletion: the registry's own rows (entries, values, keys, relations, fields,
    /// rules, draft, history) and blocking references (template columns of any version, header fields, fields of other
    /// registries, usage edges, methodology scripts by compiled codes, expressions, source-document links,
    /// external sources and keys, permits, document data, system registries). Right <c>Registry.Delete</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}/deletion-preview")]
    [ProducesResponseType<RegistryDeletionPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryDeletionPreviewDto>> DeletionPreview(string code, CancellationToken ct)
        => Ok(await deletion.PreviewAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Step 1: archives an unused registry — it disappears from selection lists and editors, new bindings are rejected,
    /// data and history stay. The reason is mandatory (<c>422 ECR-REG-0422</c>); refusal <c>409 ECR-REG-0409</c>:
    /// <c>registryAlreadyArchived</c>, <c>registrySystem</c>, <c>registryInUse</c>. Security event <c>RegistryArchived</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/archive")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Archive(string code, [FromBody] RegistryArchiveRequest request, CancellationToken ct)
    {
        await deletion.ArchiveAsync(code, request, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Restores a registry from the archive. The reason is mandatory; refusal <c>409</c>: <c>registryNotArchived</c>,
    /// <c>registrySystem</c>. Security event <c>RegistryRestored</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/restore")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Restore(string code, [FromBody] RegistryArchiveRequest request, CancellationToken ct)
    {
        await deletion.RestoreAsync(code, request, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Step 2: deletes an ARCHIVED unused registry permanently — irreversible. The body is the typed code (exact match) and
    /// a reason (<c>422 ECR-REG-0422</c>: <c>purgeCodeMismatch</c>, <c>deletionReasonRequired</c>). Blockers are checked
    /// again in the deletion transaction; refusal <c>409 ECR-REG-0409</c>: <c>registryNotArchived</c>, <c>registrySystem</c>,
    /// <c>registryInUse</c>, <c>registryChangedDuringPurge</c>. The history of temporal tables and the logs stay.
    /// Security event <c>RegistryDeleted</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Typed code and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/purge")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Purge(string code, [FromBody] PurgeRegistryRequest request, CancellationToken ct)
    {
        await deletion.PurgeAsync(code, request, ct).ConfigureAwait(false);
        return NoContent();
    }
}

using Ecr.Application.GasComposition;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Gas composition (D-NEW, human 24.11): streams, cases and composition versions - owned by ECR. Read right
/// <c>GasComposition.View</c>, changes - <c>GasComposition.Edit</c>.
/// </summary>
/// <remarks>⚠ Nothing is written to FLERT here: FLERT is only read once by the import (<c>POST import</c>).</remarks>
[ApiController]
[Route("api/v1/gas-composition")]
[Authorize]
public sealed class GasCompositionController(GasCompositionService service) : ControllerBase
{
    /// <summary>List of streams with a version summary, the change right and the FLERT import state.</summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("streams")]
    [ProducesResponseType<GasStreamListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListStreams(CancellationToken ct)
        => Ok(await service.ListAsync(ct).ConfigureAwait(false));

    /// <summary>Components for the composition editor.</summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("components")]
    [ProducesResponseType<IReadOnlyList<GasComponentDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListComponents(CancellationToken ct)
        => Ok(await service.ListComponentsAsync(ct).ConfigureAwait(false));

    /// <summary>A stream with cases and versions.</summary>
    /// <param name="id">Stream record.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("streams/{id:long}")]
    [ProducesResponseType<GasStreamDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStream(long id, CancellationToken ct)
        => Ok(await service.GetStreamAsync(id, ct).ConfigureAwait(false));

    /// <summary>New stream (Id = largest + 1).</summary>
    /// <param name="request">Attributes.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("streams")]
    [ProducesResponseType<GasChangeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateStream([FromBody] GasStreamRequest request, CancellationToken ct)
        => Ok(await service.CreateStreamAsync(request, ct).ConfigureAwait(false));

    /// <summary>Change of stream attributes.</summary>
    /// <param name="id">Stream record.</param>
    /// <param name="request">Attributes.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("streams/{id:long}")]
    [ProducesResponseType<GasChangeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateStream(long id, [FromBody] GasStreamRequest request, CancellationToken ct)
        => Ok(await service.UpdateStreamAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Logical deletion of a stream with all versions.</summary>
    /// <param name="id">Stream record.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("streams/{id:long}")]
    [ProducesResponseType<GasChangeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteStream(long id, CancellationToken ct)
        => Ok(await service.DeleteStreamAsync(id, ct).ConfigureAwait(false));

    /// <summary>New version of a case (or the first version of a new case).</summary>
    /// <param name="id">Stream record.</param>
    /// <param name="request">Version.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("streams/{id:long}/versions")]
    [ProducesResponseType<GasChangeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateVersion(long id, [FromBody] GasVersionCreateRequest request, CancellationToken ct)
        => Ok(await service.CreateVersionAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Renaming a stream case (all its versions).</summary>
    /// <param name="id">Stream record.</param>
    /// <param name="request">Old and new name.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("streams/{id:long}/cases")]
    [ProducesResponseType<GasChangeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RenameCase(long id, [FromBody] GasCaseRenameRequest request, CancellationToken ct)
        => Ok(await service.RenameCaseAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Change of a version (values and/or start month).</summary>
    /// <param name="versionId">Version.</param>
    /// <param name="request">New values.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("versions/{versionId:long}")]
    [ProducesResponseType<GasChangeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateVersion(long versionId, [FromBody] GasVersionUpdateRequest request, CancellationToken ct)
        => Ok(await service.UpdateVersionAsync(versionId, request, ct).ConfigureAwait(false));

    /// <summary>Deletion of a version (the previous one is extended over its window).</summary>
    /// <param name="versionId">Version.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("versions/{versionId:long}")]
    [ProducesResponseType<GasChangeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteVersion(long versionId, CancellationToken ct)
        => Ok(await service.DeleteVersionAsync(versionId, ct).ConfigureAwait(false));

    /// <summary>One-time import from FLERT (only into an empty database): 202 with <c>jobId</c>.</summary>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("import")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Import(CancellationToken ct)
    {
        var jobId = await service.StartImportAsync(ct).ConfigureAwait(false);
        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }
}

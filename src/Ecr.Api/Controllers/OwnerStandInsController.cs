using Ecr.Api.Security;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Documents.StandIns;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>F384: people who work some days in the documents of one owner in their place, in projects where owners see only their own documents.</summary>
/// <remarks>
/// Sets and changes: the owner, or who may give the documents to another owner (sees all documents and manages the project). Ends: the person themselves
/// as well. An entry that does not concern the reader is <c>404</c>.
/// </remarks>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class OwnerStandInsController(OwnerStandInReader reader, OwnerStandInCommands commands) : ControllerBase
{
    /// <summary>Who works in place of the reader, and in whose place the reader works.</summary>
    [HttpGet("me/stand-ins")]
    [ProducesResponseType<MyStandInsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken ct)
        => Ok(await reader.MineAsync(ct).ConfigureAwait(false));

    /// <summary>The entries of the project: all for who manages it, their own for an owner.</summary>
    /// <remarks><c>403</c> - the reader neither owns documents here nor manages the project.</remarks>
    [HttpGet("projects/{projectId:int}/stand-ins")]
    [ProducesResponseType<ProjectStandInsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(int projectId, CancellationToken ct)
        => Ok(await reader.OfProjectAsync(projectId, ct).ConfigureAwait(false));

    /// <summary>People who may be set, by a part of the name (at least 2 characters, at most 20 people; names only).</summary>
    [HttpGet("projects/{projectId:int}/stand-ins/candidates")]
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)]
    [ProducesResponseType<EditAssignmentCandidatesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Candidates(int projectId, [FromQuery] int ownerUserId, [FromQuery] string? q, CancellationToken ct)
        => Ok(await reader.CandidatesAsync(projectId, ownerUserId, q, ct).ConfigureAwait(false));

    /// <summary>Sets a person in place of an owner.</summary>
    /// <remarks>
    /// <c>403</c> - not for this owner, or the approval may be allowed only by the owner or who may approve in the whole project; <c>409</c> - another
    /// person works in these documents on these days; <c>422</c> - the days, the documents or the people do not fit.
    /// </remarks>
    [HttpPost("projects/{projectId:int}/stand-ins")]
    [ProducesResponseType<OwnerStandInDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(int projectId, [FromBody] CreateOwnerStandInRequest request, CancellationToken ct)
        => Ok(await commands.SetAsync(projectId, request, ct).ConfigureAwait(false));

    /// <summary>Changes the days, the documents or the approval of an entry that is not over.</summary>
    /// <remarks><c>403</c>, <c>422</c> - as for a new one; <c>409</c> - it is over, was changed meanwhile, or another person works there then.</remarks>
    [HttpPut("stand-ins/{id:int}")]
    [ProducesResponseType<OwnerStandInDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Change(int id, [FromBody] ChangeOwnerStandInRequest request, CancellationToken ct)
        => Ok(await commands.ChangeAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Ends an entry now; one that is over already stays as it is.</summary>
    [HttpPost("stand-ins/{id:int}/end")]
    [ProducesResponseType<OwnerStandInDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> End(int id, CancellationToken ct)
        => Ok(await commands.EndAsync(id, ct).ConfigureAwait(false));
}

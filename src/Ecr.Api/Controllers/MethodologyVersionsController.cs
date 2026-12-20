using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// A methodology version as a whole: coverage, comparison, deletion of a draft (<c>BE-25</c>).
/// </summary>
/// <remarks>
/// A separate controller on the same prefix as <see cref="MethodologiesController"/>:
/// that one already holds twenty-two actions, and new functionality goes into new files.
/// </remarks>
[ApiController]
[Route("api/v1/methodologies")]
[Authorize]
public sealed class MethodologyVersionsController(
    MethodologyCoverageHandler coverage,
    CompareMethodologyVersionsHandler compare,
    DeleteMethodologyVersionHandler delete) : ControllerBase
{
    /// <summary>
    /// Coverage matrix of a version: output -> columns. Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/versions/{vid:int}/coverage")]
    [ProducesResponseType<MethodologyCoverageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyCoverageDto>> Coverage(int id, int vid, CancellationToken ct)
        => Ok(await coverage.HandleAsync(id, vid, ct).ConfigureAwait(false));

    /// <summary>
    /// Difference of a version from the base: formulas, constants, tests. Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">The "after" version.</param>
    /// <param name="baseVersionId">The "before" version of the same methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/versions/{vid:int}/diff")]
    [ProducesResponseType<MethodologyVersionDiffDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyVersionDiffDto>> Diff(
        int id, int vid, [FromQuery] int baseVersionId, CancellationToken ct)
        => Ok(await compare.HandleAsync(id, vid, baseVersionId, ct).ConfigureAwait(false));

    /// <summary>
    /// Deletes a draft version. Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// A published, retired, or already used in a calculation version -
    /// <c>409 ECR-CALC-0409</c> with the reason in <c>reason</c> (domain decision).
    /// </remarks>
    [HttpDelete("{id:int}/versions/{vid:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, int vid, CancellationToken ct)
    {
        await delete.HandleAsync(id, vid, ct).ConfigureAwait(false);

        return NoContent();
    }
}

using Ecr.Application.DocumentDependencies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// B179 L4: document dependency graph for the administrator screen. Permission <c>Calculation.ManageSourceBinding</c> (of the built-in
/// roles — only <c>SystemAdministrator</c>).
/// </summary>
[ApiController]
[Route("api/v1/dependency-graph")]
[Authorize]
public sealed class DependencyGraphController(GetDependencyGraphHandler graph) : ControllerBase
{
    /// <summary>
    /// Graph: nodes (templates, reference books, methodologies), edges with kind and evidence, collapsed "source → consumer" links,
    /// calculation order levels, cycles and build remarks; <c>revision</c> — the input data revision. Permission
    /// <c>Calculation.ManageSourceBinding</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<DependencyGraphDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<DependencyGraphDto>> Get(CancellationToken ct)
        => Ok(await graph.HandleAsync(ct).ConfigureAwait(false));
}

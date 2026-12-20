using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window stage 7, batch 2 (P7b): state of the maintenance window for the nightly year-to-archive transfer - for the banner
/// in the application shell.
/// </summary>
[ApiController]
[Route("api/v1/maintenance/window")]
[Authorize]
public sealed class MaintenanceWindowController(IMaintenanceWindow window) : ControllerBase
{
    /// <summary>Current maintenance window; <c>window = null</c> means there is no window.</summary>
    /// <remarks>
    /// No permission needed: any signed-in user must know that saving may pause; the response carries
    /// nothing secret (state, year, time bounds). Read with a node cache of ~5 s (<see cref="IMaintenanceWindow"/>);
    /// an expired state = no window. <c>Cache-Control: no-store</c>.
    /// </remarks>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<MaintenanceWindowView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var status = await window.ReadAsync(ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        return Ok(MaintenanceWindowView.From(status));
    }
}

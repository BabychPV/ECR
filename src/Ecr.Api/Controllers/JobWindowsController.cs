// src/Ecr.Api/Controllers/JobWindowsController.cs
using Ecr.Application.Health.JobWindows;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-job-windows-screen (human decision 17.12): background job times (night windows and daily runs) - a list from
/// the server, preview and change with a reason; takes effect without restarting services.
/// </summary>
[ApiController]
[Route("api/v1/settings/job-windows")]
[Authorize]
public sealed class JobWindowsController(JobWindowHandlers handlers) : ControllerBase
{
    /// <summary>Jobs with the current time, source, next run and last run (<c>System.ViewHealth</c>).</summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<JobWindowsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await handlers.ListAsync(ct).ConfigureAwait(false));

    /// <summary>Consequences of a new value: next run, duration, overlap with the site's deployment windows (read-only).</summary>
    /// <param name="code">Job code.</param>
    /// <param name="request">New value.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{code}/preview")]
    [ProducesResponseType<JobWindowPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Preview(string code, [FromBody] JobWindowPreviewRequest request, CancellationToken ct)
        => Ok(await handlers.PreviewAsync(code, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Зберігає вікна викладки майданчика з причиною (<c>System.ManageJobSchedules</c>); 422 — недійсний перелік або немає
    /// причини. Порожній перелік — вікон немає.
    /// </summary>
    /// <param name="request">List of <c>HH:mm-HH:mm</c> comma-separated, and a reason.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("deployment-windows")]
    [ProducesResponseType<DeploymentWindowsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> PutDeploymentWindows([FromBody] SaveDeploymentWindowsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveDeploymentWindowsAsync(request, ct).ConfigureAwait(false));

    /// <summary>Saves a job's time with a reason (<c>System.ManageJobSchedules</c>); 422 - invalid format or no reason.</summary>
    /// <param name="code">Job code.</param>
    /// <param name="request">New value and reason.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("{code}")]
    [ProducesResponseType<JobWindowPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Put(string code, [FromBody] SaveJobWindowRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(code, request, ct).ConfigureAwait(false));
}

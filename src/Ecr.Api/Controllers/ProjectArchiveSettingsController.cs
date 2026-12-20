// src/Ecr.Api/Controllers/ProjectArchiveSettingsController.cs
using Ecr.Api.Security;
using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 7, batch 2, P1): system archive settings — auto-mark (<c>Projects.Archive.AutoMark</c>)
/// and nightly transfer (<c>Projects.Archive.Transfer.Enabled</c>).
/// </summary>
[ApiController]
[Route("api/v1/settings/project-archive")]
[Authorize]
public sealed class ProjectArchiveSettingsController(
    ProjectArchiveSettingsHandlers handlers, ArchiveTransferPreviewHandler preview) : ControllerBase
{
    /// <summary>Current system archive settings.</summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<ProjectArchiveSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await handlers.GetAsync(ct).ConfigureAwait(false));

    /// <summary>Saves the system archive settings; <c>null</c> means leave the value unchanged.</summary>
    /// <param name="request">New values.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut]
    [ProducesResponseType<ProjectArchiveSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Put([FromBody] SaveProjectArchiveSettingsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ archive-tails: what the nightly transfer would move tonight — years and projects (read-only; independent of
    /// the switch, <c>transferEnabled</c> is the current value).
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("transfer-preview")]
    // ⛔ S-9 (audit 17.12): a heavy query without a rate limit — the same limit as in search (30 per 10 s per user).
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)]
    [ProducesResponseType<ArchiveTransferPreviewView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> TransferPreview(CancellationToken ct)
        => Ok(await preview.GetAsync(ct).ConfigureAwait(false));
}

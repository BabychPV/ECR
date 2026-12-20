// src/Ecr.Api/Controllers/ProjectArchiveSettingsController.cs
using Ecr.Api.Security;
using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P1): системні налаштування архіву — автопозначка (<c>Projects.Archive.AutoMark</c>)
/// і нічне перенесення (<c>Projects.Archive.Transfer.Enabled</c>).
/// </summary>
[ApiController]
[Route("api/v1/settings/project-archive")]
[Authorize]
public sealed class ProjectArchiveSettingsController(
    ProjectArchiveSettingsHandlers handlers, ArchiveTransferPreviewHandler preview) : ControllerBase
{
    /// <summary>Чинні системні налаштування архіву.</summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet]
    [ProducesResponseType<ProjectArchiveSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Get(CancellationToken ct)
        => Ok(await handlers.GetAsync(ct).ConfigureAwait(false));

    /// <summary>Зберігає системні налаштування архіву; <c>null</c> — значення не змінювати.</summary>
    /// <param name="request">Нові значення.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut]
    [ProducesResponseType<ProjectArchiveSettingsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Put([FromBody] SaveProjectArchiveSettingsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ archive-tails: що нічне перенесення перенесло б найближчої ночі — роки й проєкти (лише читання; незалежно від
    /// перемикача, <c>transferEnabled</c> — чинне значення).
    /// </summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet("transfer-preview")]
    // ⛔ S-9 (audit 17.12): a heavy query without a rate limit — the same limit as in search (30 per 10 s per user).
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)]
    [ProducesResponseType<ArchiveTransferPreviewView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> TransferPreview(CancellationToken ct)
        => Ok(await preview.GetAsync(ct).ConfigureAwait(false));
}

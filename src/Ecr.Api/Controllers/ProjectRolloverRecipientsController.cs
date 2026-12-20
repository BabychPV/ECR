// src/Ecr.Api/Controllers/ProjectRolloverRecipientsController.cs
using Ecr.Application.Projects.Rollover;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ project-window (stage 6, §9): recipients of year rollover notifications — project and system defaults. Rights are checked by
/// the handler (<see cref="ProjectRolloverRecipientHandlers"/>).
/// </summary>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class ProjectRolloverRecipientsController(ProjectRolloverRecipientHandlers handlers) : ControllerBase
{
    /// <summary>Перелік отримувачів проєкту і хто отримає сповіщення зараз.</summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("projects/{id:int}/rollover/recipients")]
    [ProducesResponseType<ProjectRolloverRecipientsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
        => Ok(await handlers.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>Замінює перелік отримувачів проєкту (порожній — «як у системі»).</summary>
    /// <param name="id">Проєкт.</param>
    /// <param name="request">Новий перелік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut("projects/{id:int}/rollover/recipients")]
    [ProducesResponseType<ProjectRolloverRecipientsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Save(int id, [FromBody] SaveProjectRolloverRecipientsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Системні типові отримувачі (для проєктів без власного переліку).</summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet("settings/project-rollover/recipients")]
    [ProducesResponseType<ProjectRolloverRecipientsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetDefaults(CancellationToken ct)
        => Ok(await handlers.GetDefaultsAsync(ct).ConfigureAwait(false));

    /// <summary>Замінює системні типові отримувачі.</summary>
    /// <param name="request">Новий перелік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut("settings/project-rollover/recipients")]
    [ProducesResponseType<ProjectRolloverRecipientsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SaveDefaults([FromBody] SaveProjectRolloverRecipientsRequest request, CancellationToken ct)
        => Ok(await handlers.SaveDefaultsAsync(request, ct).ConfigureAwait(false));
}

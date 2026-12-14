// src/Ecr.Api/Controllers/UserSearchController.cs
using Ecr.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ project-window (етап 6, §9 п.7): пошук користувачів для вибору отримувача. Право — <c>Security.ManageUsers</c>.</summary>
[ApiController]
[Route("api/v1/users/search")]
[Authorize]
public sealed class UserSearchController(SearchUsersHandler handler) : ControllerBase
{
    /// <summary>Користувачі, у логіні, імені чи адресі яких є текст; активні першими.</summary>
    /// <param name="q">Текст; порожньо — перші за іменем.</param>
    /// <param name="limit">Скільки рядків (1–50; 0 — 20).</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<UserLookupView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] int limit, CancellationToken ct)
        => Ok(await handler.HandleAsync(q, limit, ct).ConfigureAwait(false));
}

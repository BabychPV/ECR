// src/Ecr.Api/Controllers/UserSearchController.cs
using Ecr.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ project-window (stage 6, §9 item 7): user search for choosing a recipient. Permission: <c>Security.ManageUsers</c> or <c>Project.Manage</c> (then without email addresses).</summary>
[ApiController]
[Route("api/v1/users/search")]
[Authorize]
public sealed class UserSearchController(SearchUsersHandler handler) : ControllerBase
{
    /// <summary>Users whose login, name or (for <c>Security.ManageUsers</c>) email contains the text; active ones first.</summary>
    /// <param name="q">Text; empty means the first ones by name.</param>
    /// <param name="limit">How many rows (1–50; 0 means 20).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<UserLookupView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] int limit, CancellationToken ct)
        => Ok(await handler.HandleAsync(q, limit, ct).ConfigureAwait(false));
}

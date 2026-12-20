// src/Ecr.Api/Controllers/SearchController.cs
using Ecr.Api.Security;
using Ecr.Application.Search;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Data search for the command palette (BE-19).</summary>
[ApiController]
[Route("api/v1/search")]
[Authorize]
public sealed class SearchController(SearchHandler search) : ControllerBase
{
    /// <summary>Documents, templates and registries by a substring of code or name — only those visible to the user.</summary>
    /// <param name="q">Substring; shorter than 2 characters — empty response.</param>
    /// <param name="limit">Ceiling; <c>0</c> — 10, more than 20 is truncated to 20.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)]
    [ProducesResponseType<IReadOnlyList<SearchHitDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] int limit, CancellationToken ct)
        => Ok(await search.HandleAsync(q, limit, ct).ConfigureAwait(false));
}

using Ecr.Application.Documents.Discussions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>"My tasks": unread mentions of the current user in table chats.</summary>
[ApiController]
[Route("api/v1/me/table-discussion-mentions")]
[Authorize]
public sealed class MeTableDiscussionMentionsController(TableDiscussionQueries queries) : ControllerBase
{
    /// <summary>Unread mentions, newest first; only tables the user can still see.</summary>
    /// <param name="limit">1..100, default 50.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<TableDiscussionMentionTasksDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get([FromQuery] int? limit, CancellationToken ct)
        => Ok(await queries.MyMentionsAsync(limit, ct).ConfigureAwait(false));
}

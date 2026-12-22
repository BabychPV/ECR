using Ecr.Application.Documents.TableQuery;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// doc-server-paging §2: filter, sort and the set filter list of a table larger than one page, on the server.
/// Same rights and masking as the slice and the page (<see cref="TableQueryHandler"/>).
/// </summary>
[ApiController]
[Route("api/v1/documents/{documentId:long}/tables/{tableInstanceId:long}")]
[Authorize]
public sealed class TableQueryController(
    TableQueryHandler handler,
    IAccessDecisionService access,
    Microsoft.Extensions.Options.IOptions<Options.DocumentPagingOptions> paging,
    Ecr.Api.Auth.CurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// One «Apply»: the whole table filtered and sorted with the #1415 semantics; the client keeps the order until
    /// «Refresh». POST keeps the filter values out of URLs.
    /// </summary>
    /// <remarks>
    /// 422 <c>err.ECR-REQ-0422.</c>: <c>tableQueryColumn</c> - a condition names a column the reader does not see;
    /// <c>tableQueryInvalid</c> - an empty item, an operator the column does not have, an unknown direction;
    /// <c>tableQueryTooLarge</c> - more filters, sort levels or values than <c>Documents:Paging</c> allows.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="query">Filters and sort.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("query")]
    [ProducesResponseType<TableQueryResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TableQueryResultDto>> Query(
        long documentId, long tableInstanceId, [FromBody] TableViewQuery query, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        return await handler
            .QueryAsync(documentId, tableInstanceId, query, paging.Value.QueryLimits(), profile, currentUser.Language, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Values of one column for the set filter list: the first N by count (N = <c>Documents:Paging:DistinctCap</c>),
    /// <c>truncated</c> and <c>totalDistinct</c> (M) for the note «showing N of M, refine by search».
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="code">Column code.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("columns/{code}/distinct")]
    [ProducesResponseType<ColumnDistinctDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ColumnDistinctDto>> Distinct(
        long documentId, long tableInstanceId, string code, CancellationToken ct)
        => await ListAsync(documentId, tableInstanceId, code, search: null, ct).ConfigureAwait(false);

    /// <summary>
    /// The same list with a search over ALL values: <c>totalDistinct</c> and <c>truncated</c> are those of the matches. POST,
    /// because the text may be document data: an address ends up in logs and in the browser history.
    /// </summary>
    /// <remarks>422 <c>err.ECR-REQ-0422.tableQuerySearchTooLong</c> - longer than <c>Documents:Paging:MaxSearchLength</c>.</remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="code">Column code.</param>
    /// <param name="request">Search text.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("columns/{code}/distinct")]
    [ProducesResponseType<ColumnDistinctDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ColumnDistinctDto>> SearchDistinct(
        long documentId, long tableInstanceId, string code, [FromBody] ColumnDistinctRequest request, CancellationToken ct)
        => await ListAsync(documentId, tableInstanceId, code, request.Search, ct).ConfigureAwait(false);

    private async Task<ColumnDistinctDto> ListAsync(
        long documentId, long tableInstanceId, string code, string? search, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        return await handler
            .DistinctAsync(
                documentId, tableInstanceId, code, Math.Max(1, paging.Value.DistinctCap), search,
                Math.Max(1, paging.Value.MaxSearchLength), profile, currentUser.Language, ct)
            .ConfigureAwait(false);
    }

    private Task<AccessProfile> ProfileAsync(CancellationToken ct)
        => access.BuildProfileAsync(
            currentUser.UserId ?? throw new Application.Errors.AccessDeniedException(
                ErrorCodes.Unauthorized, "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" }),
            ct);
}

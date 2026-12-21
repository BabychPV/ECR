using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Ecr.Api.Errors;

/// <summary>
/// ✎ debt-1109 x3: a PUT/POST without a body (and without <c>Content-Type</c>) or with a foreign content type was rejected by MVC before the action —
/// <see cref="UnsupportedMediaTypeResult"/>, which <c>[ApiController]</c> turned into a default
/// <c>ProblemDetails</c> 415 without <c>errorCode</c> and <c>messageKey</c>. The client (<c>problemOf</c>) distinguishes refusals only
/// by <c>errorCode</c>, so this read as "HTTP 415" and nothing more.
/// </summary>
/// <remarks>
/// ⚠ One point for all controllers, rather than patching every endpoint. A throw, not an assembled result — like
/// <c>InvalidModelStateResponseFactory</c> in <c>Program.cs</c>: the exception reaches
/// <see cref="ExceptionHandlingMiddleware"/> and gets the same shape and localization (415, the existing
/// <c>ECR-REQ-0422</c>, <c>err.ECR-REQ-0422.malformedRequest</c>).
/// ⚠ Only <see cref="UnsupportedMediaTypeResult"/>: a controller's own <c>StatusCode(415)</c> (CSP reports) is not touched.
/// ⚠ <see cref="IAlwaysRunResultFilter"/> with an order earlier than <c>ClientErrorResultFilter</c> (-2000): this way it sees both the
/// refusal of <c>UnsupportedContentTypeFilter</c> (action) and <c>[Consumes]</c> (resource filter).
/// </remarks>
internal sealed class UnsupportedMediaTypeRefusalFilter : IAlwaysRunResultFilter, IOrderedFilter
{
    /// <inheritdoc />
    public int Order => -3000;

    /// <inheritdoc />
    public void OnResultExecuting(ResultExecutingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // ⚠ A property pattern, not `context` + `.Result`: the LayerRulesTests guard (rule 5) looks for blocking calls
        // by text.
        if (context is { Result: UnsupportedMediaTypeResult })
        {
            throw new BadHttpRequestException(
                "Request body is missing or is not JSON.", StatusCodes.Status415UnsupportedMediaType);
        }
    }

    /// <inheritdoc />
    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}

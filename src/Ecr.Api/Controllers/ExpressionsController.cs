using Ecr.Application.Expressions;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Expression language: text validation and language composition for the editor (<c>FV-9.15a</c>).
/// </summary>
[ApiController]
[Route("api/v1/expressions")]
[Authorize]
public sealed class ExpressionsController(
    ValidateExpressionHandler validate,
    GetExpressionMetadataHandler metadata) : ControllerBase
{
    /// <summary>
    /// Ceiling for the expression-validation request body - 64 KiB.
    /// </summary>
    /// <remarks>
    /// ⛔ This is the SECOND line of defense, not the fix. The fix is the depth limit in
    /// <see cref="Ecr.Expressions.Parsing.Parser.MaxRecursionDepth"/>: it
    /// removes <c>StackOverflowException</c>, which in .NET cannot be
    /// caught and kills the process. But the depth guard sits AFTER the
    /// lexer, and the lexer builds one token per character: a body of hundreds of megabytes
    /// of parentheses turns into hundreds of millions of tokens and kills the process through memory before it
    /// even reaches the parser. Two different deaths - two different limits.
    ///
    /// ⚠ 64 KiB is roughly a thousandfold margin: the longest formula in the corpus
    /// has 55 characters. The cost of error is asymmetric: a ceiling that is too small would break
    /// legitimate work, one that is too large merely leaves the window wider than it could be.
    ///
    /// ⚠ The LIMIT itself is enforced by ASP.NET Core, not by us; the test
    /// <c>ExpressionEndpointLimitsTests</c> records that the endpoint DECLARES it
    /// and with what number - a unit test cannot prove more here, and pretending
    /// otherwise is not worth it.
    /// </remarks>
    public const int MaxExpressionBodyBytes = 64 * 1024;

    /// <summary>Validates an expression the same way publication will.</summary>
    /// <param name="request">Expression, dialect and place in the structure.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Remarks with positions, the result type and skipped checks.</returns>
    /// <remarks>
    /// ⛔ <c>200</c> means "validation ran", NOT "no remarks" -
    /// the same as in <c>POST /documents/{id}/validate</c>. Rejecting with
    /// <c>422</c> on every intermediate state of the text would be wrong in substance:
    /// the user types an expression character by character, and half of the states are syntactically
    /// invalid by construction. A transport error and an unfinished formula are different
    /// events, and an identical code would make them indistinguishable.
    /// </remarks>
    [HttpPost("validate")]
    [RequestSizeLimit(MaxExpressionBodyBytes)]
    [ProducesResponseType<ExpressionValidationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Validate(
        [FromBody] ValidateExpressionBody request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await validate
            .HandleAsync(
                new ExpressionValidationRequest(
                    request.Expression,
                    request.Dialect,
                    request.TemplateVersionId,
                    request.TableDefId,
                    request.RowKey,
                    request.ColumnDefId),
                ct)
            .ConfigureAwait(false);

        return Ok(result);
    }

    /// <summary>Language composition: dialect functions and context symbols.</summary>
    /// <param name="dialect">Dialect (<c>D-113</c>).</param>
    /// <param name="templateVersionId">Template version - source of the <c>HDR.</c> fields.</param>
    /// <param name="methodologyVersionId">Methodology version - source of <c>CST.</c>, <c>!</c>, <c>@</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Functions with signatures and symbols for autocompletion.</returns>
    [HttpGet("metadata")]
    [ProducesResponseType<ExpressionMetadataDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Metadata(
        [FromQuery] ExpressionDialect dialect,
        [FromQuery] int? templateVersionId,
        [FromQuery] int? methodologyVersionId,
        CancellationToken ct)
    {
        var result = await metadata
            .HandleAsync(dialect, templateVersionId, methodologyVersionId, ct)
            .ConfigureAwait(false);

        return Ok(result);
    }
}

/// <summary>Body of the expression-validation request.</summary>
/// <param name="Expression">Expression text.</param>
/// <param name="Dialect">Dialect (<c>D-113</c>).</param>
/// <param name="TemplateVersionId">
/// Template version; <c>null</c> - only syntax is checked.
/// </param>
/// <param name="TableDefId">The table the expression lives in.</param>
/// <param name="RowKey">Formula row; <c>null</c> for column-level formulas.</param>
/// <param name="ColumnDefId">Column - for substituting <c>{Month}</c>.</param>
public sealed record ValidateExpressionBody(
    string Expression,
    ExpressionDialect Dialect,
    int? TemplateVersionId,
    int? TableDefId,
    string? RowKey,
    int? ColumnDefId);

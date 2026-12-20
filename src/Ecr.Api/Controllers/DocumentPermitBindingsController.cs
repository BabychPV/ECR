using Ecr.Application.Permits.Bindings;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Sheet bindings to permits at the DOCUMENT level: "update from permit" (Permits, PM-10).
/// </summary>
[ApiController]
[Route("api/v1/documents/{documentId:long}")]
[Authorize]
public sealed class DocumentPermitBindingsController(
    RefreshPermitBindingHandler refresh,
    IAccessDecisionService access,
    Ecr.Api.Auth.CurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// Adds new permit rows to the document table and updates limits and reference values, without deleting rows.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="code">Binding code.</param>
    /// <param name="periodKey">Document period <c>YYYYMM</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The permission is the same as for adding a row to this table; a closed period and a submitted or approved sheet
    /// are rejected with <c>403 ECR-ACCS-0403</c> (<c>addRowDenied</c>). Values are overwritten only where the last cell change
    /// is from the permit. Rows that are no longer in the permit remain and are returned in <c>removedFromPermit</c>.
    /// </remarks>
    [HttpPost("permit-bindings/{code}/refresh")]
    [ProducesResponseType<PermitRefreshResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PermitRefreshResultDto>> Refresh(
        long documentId, string code, [FromQuery] int periodKey, CancellationToken ct)
    {
        var profile = await access.BuildProfileAsync(
            currentUser.UserId ?? throw new Application.Errors.AccessDeniedException(
                ErrorCodes.Unauthorized, "Сесія не містить користувача.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" }),
            ct).ConfigureAwait(false);

        return Ok(await refresh.HandleAsync(documentId, code, periodKey, profile, ct).ConfigureAwait(false));
    }
}

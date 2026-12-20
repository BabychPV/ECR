using Ecr.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Roles assigned to directory groups (FV-6.15). Right <c>Security.ManageUsers</c>.</summary>
[ApiController]
[Route("api/v1/security/group-assignments")]
[Authorize]
public sealed class GroupAssignmentsController(
    ListGroupRoleAssignmentsHandler list,
    AssignGroupRoleHandler assign,
    RevokeGroupRoleHandler revoke) : ControllerBase
{
    /// <summary>All group assignments with resolved group names.</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<GroupRoleAssignmentView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Assigns a role to a group by SID or by name <c>DOMAIN\Group</c>.</summary>
    /// <remarks>
    /// ⛔ A role with dangerous permissions - only with <c>confirmDangerous: true</c>,
    /// otherwise <c>409 ECR-SEC-0409</c> with a list in <c>details</c>. A duplicate -
    /// the same code; a name that does not resolve - <c>422 ECR-REQ-0422</c>.
    ///
    /// ⚠ <c>effectiveAfterNextSignIn: true</c> - this SID had no
    /// assignments before, so the cookie of already signed-in group members lacks it (`#419`),
    /// and the role will take effect for them from the next sign-in. Revocation takes effect immediately.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<GroupRoleAssignedResult>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Assign([FromBody] AssignGroupRoleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await assign
            .HandleAsync(
                request.RoleId, request.Principal, request.ValidFrom, request.ValidTo,
                request.ConfirmDangerous ?? false, request.Scope, ct)
            .ConfigureAwait(false);

        return Created(new Uri("/api/v1/security/group-assignments", UriKind.Relative), result);
    }

    /// <summary>Revokes a role from a group; takes effect immediately for those already signed in.</summary>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Revoke(int id, CancellationToken ct)
    {
        await revoke.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }
}

/// <summary>Body of a role assignment to a group.</summary>
/// <param name="RoleId">Role.</param>
/// <param name="Principal">SID (<c>S-1-…</c>) or name <c>DOMAIN\Group</c>.</param>
/// <param name="ValidFrom">Start of validity; <c>null</c> - from always.</param>
/// <param name="ValidTo">End of validity (inclusive); <c>null</c> - indefinite.</param>
/// <param name="ConfirmDangerous">Confirmation of granting a role with dangerous permissions.</param>
/// <param name="Scope">
/// Scope (FV-6.14): the role applies only in the listed projects; <c>null</c> -
/// in all. A non-existent or invisible project - <c>422 ECR-REQ-0422</c>, without
/// <c>Manage</c> on the project - <c>403 ECR-AUTH-0403</c>.
/// </param>
public sealed record AssignGroupRoleRequest(
    int RoleId, string Principal, DateOnly? ValidFrom = null, DateOnly? ValidTo = null, bool? ConfirmDangerous = null,
    RoleScopeDto? Scope = null);

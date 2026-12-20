using System.Globalization;
using System.Security.Claims;
using Ecr.Api.Auth;
using Ecr.Application.Common;
using Ecr.Application.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Roles, users, simulation, password change.</summary>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class SecurityController(
    ListRolesHandler listRoles,
    ListPermissionsHandler listPermissions,
    CreateRoleHandler createRole,
    RenameRoleHandler renameRole,
    DeleteRoleHandler deleteRole,
    CloneRoleHandler cloneRole,
    ListUsersHandler listUsers,
    CreateUserHandler createUser,
    StartSimulationHandler startSimulation,
    EndSimulationHandler endSimulation,
    ChangePasswordHandler changePassword,
    Ecr.Application.Security.ListResourceGrantsHandler listGrants,
    Ecr.Application.Security.ReplaceResourceGrantsHandler replaceGrants,
    Ecr.Application.Security.SetReceivesAlertsHandler setAlerts,
    Ecr.Application.Security.ListUserRolesHandler listUserRoles,
    Ecr.Application.Security.ReplaceUserRolesHandler replaceRoles,
    Ecr.Application.Security.SetUserEmailHandler setEmail,
    Ecr.Application.Security.GetAccessDiagnosticsHandler accessDiagnostics,
    Ecr.Application.Security.GetEffectiveAccessHandler effectiveAccess,
    Ecr.Application.Security.ResetUserPasswordHandler resetPassword,
    Ecr.Application.Security.SetUserLockHandler setLock,
    Ecr.Application.Security.CorrectWindowsSidHandler correctSid,
    Ecr.Application.Security.PreviewRolePermissionsHandler previewRolePermissions,
    Ecr.Application.Security.ReplaceRolePermissionsHandler replaceRolePermissions,
    Ecr.Domain.Abstractions.IClock clock,
    ICurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// Where the roles of the caller's OWN account came from (or did not). Requires no right.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The endpoint exists because a role model failure on a live domain
    /// <b>is indistinguishable from a healthy system</b>: a person signs in, sees
    /// empty lists and concludes there is no data. Here they see their SID,
    /// all group SIDs from their ticket, which of them gave roles and which did not.
    ///
    /// ⚠ Requires no right ON PURPOSE: demanding <c>Security.ManageUsers</c> for
    /// one's own groups would leave unanswered exactly those the
    /// route was created for — ordinary employees without any right. Other people's
    /// SIDs are not returned this way: the subject is always the caller.
    /// </remarks>
    [HttpGet("security/my-groups")]
    [ProducesResponseType<Ecr.Application.Security.AccessDiagnosticsView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyGroups(CancellationToken ct)
        => Ok(await accessDiagnostics.HandleAsync(subjectUserId: null, ct).ConfigureAwait(false));

    /// <summary>
    /// The same for SOMEONE ELSE'S account. Right <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="id">Account whose access we explain.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Needed so an administrator can answer "why do I have no
    /// access" <b>without signing in as the person</b>: simulation (`FR-6.16a`) is
    /// too heavy for that — it writes the session to the audit and shows other people's data, while
    /// the question concerns assignments alone.
    ///
    /// ⛔ Group membership comes from the ticket (`FR-6.15a`), and we do not have the
    /// ticket of someone else's session (`P-02`) — the response says so directly
    /// (<c>groupsFromTicket: false</c>) and instead lists which groups
    /// give anything at all. A silent empty list would read as "the person is in
    /// no groups at all", and that would be untrue.
    /// </remarks>
    [HttpGet("security/users/{id:int}/groups")]
    [ProducesResponseType<Ecr.Application.Security.AccessDiagnosticsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UserGroups(int id, CancellationToken ct)
        => Ok(await accessDiagnostics.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Breakdown "resource → resulting level → which grant of which role gave it" (FR-6.16, D-220).
    /// Right <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="id">Account whose access we explain.</param>
    /// <param name="resource">
    /// Resource: <c>Registry:{id}</c>, <c>Project:{id}</c>, <c>Sheet:{id}</c>, <c>Table:{id}</c> or <c>Column:{id}</c>.
    /// </param>
    /// <param name="projectId">Project whose template contains the sheet, table or column (mandatory for them).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Decides nothing: the resulting level is given by the same access profile as all decisions,
    /// and the contributions (role, assignment, scope, deny) only explain it. For a sheet, table and column
    /// the response carries <c>caveat</c>: document state and narrowing by periods are not taken into account.
    /// </remarks>
    [HttpGet("security/users/{id:int}/effective-access")]
    [ProducesResponseType<Ecr.Application.Security.EffectiveAccessView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UserEffectiveAccess(
        int id, [FromQuery] string? resource, [FromQuery] int? projectId, CancellationToken ct)
        => Ok(await effectiveAccess.HandleAsync(id, resource, projectId, ct).ConfigureAwait(false));

    /// <summary>List of roles. Right <c>Security.ManageRoles</c>.</summary>
    [HttpGet("roles")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.RoleView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListRoles(CancellationToken ct)
        // Dangerous rights are returned as a SEPARATE list: they are deliberately not
        // part of composite roles, and the administrator must see the difference (FR-6.12, D-40).
        => Ok(await listRoles.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Full catalog of system rights, including those no role has.
    /// Right <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Before this route the client composed the list of rights as the intersection of
    /// what is already declared in existing roles: a right with no holder could not be
    /// assigned to ANYONE — the role creation form simply did not show it
    /// (directive No. 11, track T2, `#19`).
    /// </remarks>
    [HttpGet("permissions")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.PermissionCatalogItem>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPermissions(CancellationToken ct)
        => Ok(await listPermissions.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Creates a role. Right <c>Security.ManageRoles</c>.</summary>
    [HttpPost("roles")]
    [ProducesResponseType<Contracts.RoleIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var roleId = await createRole
            .HandleAsync(request.Code, request.NameL10n, request.PermissionCodes, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/roles/{roleId}", new Contracts.RoleIdResponse(roleId));
    }

    /// <summary>
    /// Clones a role: a new code and a copy of the set of rights. Right <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>⚠ Grants and assignments are not copied — only rights.</remarks>
    [HttpPost("roles/{id:int}/clone")]
    [ProducesResponseType<Contracts.RoleIdResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CloneRole(int id, [FromBody] RenameRoleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var roleId = await cloneRole.HandleAsync(id, request.Code, request.NameL10n, ct).ConfigureAwait(false);

        return Created($"/api/v1/roles/{roleId}", new Contracts.RoleIdResponse(roleId));
    }

    /// <summary>Renames a role. Right <c>Security.ManageRoles</c>.</summary>
    /// <remarks>
    /// ⛔ A built-in role from the seed and a taken code — <c>409 ECR-SEC-0409</c>.
    /// </remarks>
    [HttpPut("roles/{id:int}/code")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RenameRole(int id, [FromBody] RenameRoleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await renameRole.HandleAsync(id, request.Code, request.NameL10n, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Deletes a role. Right <c>Security.ManageRoles</c>.</summary>
    /// <remarks>
    /// ⛔ A role with assignments or grants — <c>409 ECR-SEC-0409</c> with
    /// counts in <c>details</c> (<c>assignments</c>, <c>grants</c>);
    /// a built-in role — the same code with a different <c>messageKey</c>.
    /// </remarks>
    [HttpDelete("roles/{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRole(int id, CancellationToken ct)
    {
        await deleteRole.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Resource grants of a role. Right <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Without these two routes the system shows data to NOBODY (`A7-22`):
    /// access to a project, sheet or table requires a grant, and there was
    /// nothing to create a grant with. Rights answer the question "what can a person do", grants —
    /// "on what exactly"; without the second answer the first opens nothing.
    ///
    /// ⚠ The set version is in the <c>ETag</c> header (the body stays an array so as
    /// not to break existing consumers); it is returned in <c>If-Match</c> on
    /// <c>PUT</c>.
    /// </remarks>
    [HttpGet("roles/{id:int}/grants")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.ResourceGrantDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListGrants(int id, CancellationToken ct)
    {
        var grants = await listGrants.HandleAsync(id, ct).ConfigureAwait(false);

        Response.Headers[Microsoft.Net.Http.Headers.HeaderNames.ETag] =
            $"\"{Ecr.Application.Security.ResourceGrantsVersion.Of(grants)}\"";

        return Ok(grants);
    }

    /// <summary>
    /// Code and name of all projects — for issuing grants and the scope of a role
    /// assignment (FR-6.14). Right <c>Security.ManageRoles</c> or <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ D-207 item 2 (human decision 2026-09-29, option B): a security
    /// administrator without project grants saw no project and could not issue
    /// a grant on one. Here — only <c>id</c>, <c>code</c>, <c>nameL10n</c>:
    /// no states, periods or documents; project data stays behind grants.
    /// The right is global — a role with a scope (FR-6.14) does not give it.
    /// ✎ 2026-09-29: <c>Security.ManageUsers</c> alone is enough — the user's roles form
    /// picks the scope from this directory.
    /// </remarks>
    [HttpGet("security/projects")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.GrantableProject>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GrantableProjects(CancellationToken ct)
        => Ok(await listGrants.ListProjectsAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Project, code and name of sheets of the current template version of each project — for the
    /// scope of a role assignment by sheets (D-214). Right
    /// <c>Security.ManageRoles</c> or <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Only the sheet identity — no tables, columns or data; the same
    /// boundary as in <c>GET /security/projects</c>. Deleted sheets are excluded.
    /// </remarks>
    [HttpGet("security/project-sheets")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.GrantableSheet>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GrantableSheets(CancellationToken ct)
        => Ok(await listGrants.ListProjectSheetsAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Replaces a role's whole grant set. Right <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Exactly a set replacement, not an edit one by one: grants are the answer to the
    /// question "what does the role cover", and it must be visible at a glance.
    /// Partial edits leave a state in which the source of access cannot be reconstructed.
    ///
    /// ⛔ <c>If-Match</c> with the <c>ETag</c> of the <c>GET</c> response: the set was changed
    /// after reading — <c>409 ECR-SEC-0409</c> (the current version in
    /// <c>details.version</c>), not a silent overwrite of someone else's edit. Without the
    /// header — <c>422 ECR-REQ-0422</c> (<c>err.ECR-REQ-0422.roleGrantsIfMatch</c>).
    /// The new version is in the <c>ETag</c> of the <c>204</c> response.
    /// </remarks>
    [HttpPut("roles/{id:int}/grants")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceGrants(
        int id, [FromBody] ReplaceGrantsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();

        var version = await replaceGrants.HandleAsync(id, request.Grants, ifMatch, ct).ConfigureAwait(false);

        Response.Headers[Microsoft.Net.Http.Headers.HeaderNames.ETag] = $"\"{version}\"";

        return NoContent();
    }

    /// <summary>
    /// Preview of changing the rights set of an OWN role: added and removed rights, dangerous ones among the added,
    /// holders (users with resulting access from → to, groups) and the current set version. Changes nothing.
    /// Right <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Human decision 08.11 ((v)). A built-in role — <c>409 ECR-SEC-0409</c>
    /// (<c>err.ECR-SEC-0409.roleBuiltInPermissions</c>); an unknown right — <c>404 ECR-SEC-0404</c>.
    /// </remarks>
    [HttpPost("roles/{id:int}/permissions/preview")]
    [ProducesResponseType<Ecr.Application.Security.RolePermissionsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PreviewRolePermissions(
        int id, [FromBody] RolePermissionsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await previewRolePermissions.HandleAsync(id, request.PermissionCodes, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Replaces the whole rights set of an OWN role. Right <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>If-Match</c> with the <c>version</c> of the preview: the set was changed after reading — <c>409
    /// ECR-SEC-0409</c> (<c>err.ECR-SEC-0409.permissionsStale</c>, the current version in <c>details.version</c>); without the
    /// header — <c>422 ECR-REQ-0422</c> (<c>err.ECR-REQ-0422.rolePermissionsIfMatch</c>). An added dangerous right without
    /// <c>confirmDangerous: true</c> — <c>409</c> (<c>err.ECR-SEC-0409.dangerousPermissionsNeedConfirmation</c>).
    /// A built-in role — <c>409</c> (<c>roleBuiltInPermissions</c>); removing <c>Security.ManageUsers</c> from the last
    /// holder — <c>409</c> (<c>roleKeepsLastAdministrator</c>). The new version is in the <c>ETag</c> of the <c>204</c> response.
    /// </remarks>
    [HttpPut("roles/{id:int}/permissions")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceRolePermissions(
        int id, [FromBody] ReplaceRolePermissionsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();

        var version = await replaceRolePermissions
            .HandleAsync(id, request.PermissionCodes, request.ConfirmDangerous, ifMatch, ct)
            .ConfigureAwait(false);

        Response.Headers[Microsoft.Net.Http.Headers.HeaderNames.ETag] = $"\"{version}\"";

        return NoContent();
    }

    /// <summary>List of users. Right <c>Security.ManageUsers</c>.</summary>
    [HttpGet("users")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Security.UserView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListUsers(
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
    {
        // ⛔ The `page.IsValid` check moved to `ListUsersHandler`: here stood
        // `BadRequest(new { error = "limit out of range 1..N" })` — plain
        // JSON bypassing `ExceptionHandlingMiddleware`, a Ukrainian sentence and no
        // error code. The handler throws `ECR-REQ-0422` with a sentence from the catalog,
        // and the controller stays what it should be — delegation.
        var page = new CursorRequest(limit == 0 ? 50 : limit, cursor);

        // ⛔ The password hash and salt do not leave the store: the UserView projection
        // does not have them by construction, not because "they were not added" (FR-6.11).
        return Ok(await listUsers.HandleAsync(page, clock.UtcNow, ct).ConfigureAwait(false));
    }

    /// <summary>Creates a user. Right <c>Security.ManageUsers</c>.</summary>
    [HttpPost("users")]
    [ProducesResponseType<Contracts.UserIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var provider = string.Equals(request.Provider, "Windows", StringComparison.OrdinalIgnoreCase)
            ? Ecr.Domain.Enums.AuthProvider.Windows
            : Ecr.Domain.Enums.AuthProvider.Local;

        var userId = await createUser
            .HandleAsync(
                request.UserName, request.DisplayName ?? request.UserName, provider,
                request.Sid, request.InitialPassword, request.RoleCodes ?? [], request.Email, ct)
            .ConfigureAwait(false);

        // ⛔ The response contains neither the password nor its hash — only the identifier.
        return Created($"/api/v1/users/{userId}", new Contracts.UserIdResponse(userId));
    }

    /// <summary>User roles. Right <c>Security.ManageUsers</c>.</summary>
    [HttpGet("users/{id:int}/roles")]
    [ProducesResponseType<IReadOnlyList<string>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<string>>> UserRoles(int id, CancellationToken ct)
        => Ok(await listUserRoles.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Personal role assignments of a user with their limits and scope (FR-6.14).
    /// Right <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="id">User.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ <c>scope: null</c> — the role applies in all projects; an empty
    /// <c>scope.projects</c> — the stored scope is not parsed, the role applies
    /// nowhere. Group assignments — <c>GET /security/group-assignments</c>.
    /// </remarks>
    [HttpGet("users/{id:int}/role-assignments")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.UserRoleAssignmentView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UserRoleAssignments(int id, CancellationToken ct)
        => Ok(await listUserRoles.ListAssignmentsAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Replaces a user's set of roles. Right <c>Security.ManageUsers</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ There was no way at all to assign a role to an existing user:
    /// roles were issued only at creation, and the creation form sent
    /// an empty list. The account came out looking functional and
    /// actually powerless.
    ///
    /// ⚠ Replacement by a SET, not "add/remove": the set of roles is
    /// the person's authority, and it must be seen in full.
    /// </remarks>
    [HttpPut("users/{id:int}/roles")]
    [ProducesResponseType<Contracts.AffectedRolesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceUserRoles(
        int id, [FromBody] ReplaceUserRolesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var count = await replaceRoles
            .HandleAsync(id, request.RoleCodes, request.Validity, request.Scopes, ct)
            .ConfigureAwait(false);

        return Ok(new Contracts.AffectedRolesResponse(count));
    }

    /// <summary>
    /// Sets the user's address for notifications. Right <c>Security.ManageUsers</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ The field existed since Stage 3 and was assigned nowhere, so
    /// <c>NotificationJob</c> always received an empty list of recipients —
    /// notifications (<c>FR-12</c>) reached nobody.
    ///
    /// ⚠ An empty address ALSO CLEARS the alerts flag: a flag without an email
    /// would look like a configured recipient to whom nothing is sent.
    /// </remarks>
    [HttpPut("users/{id:int}/email")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetUserEmail(
        int id, [FromBody] SetUserEmailRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setEmail.HandleAsync(id, request.Email, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Enables or disables receiving alerts. Right <c>Security.ManageUsers</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Alert recipients are data, not configuration (`D-125`): a list in
    /// environment variables would have to be changed by a deployment every time someone goes
    /// on vacation.
    /// </remarks>
    [HttpPut("users/{id:int}/alerts")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetAlerts(
        int id, [FromBody] SetAlertsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setAlerts.HandleAsync(id, request.ReceivesAlerts, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Resets a local account password to a one-time one. Right <c>Security.ManageUsers</c> (BE-12).</summary>
    /// <remarks>
    /// The password is set by the administrator; it is not in the response. Then <c>MustChangePassword</c>,
    /// the target's sessions are terminated. Own account and the last administrator — <c>409 ECR-SEC-0409</c>,
    /// a domain account — <c>422 ECR-USR-0422</c>, shorter than the policy — <c>422 ECR-PWD-0422</c>.
    /// </remarks>
    [HttpPost("users/{id:int}/reset-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ResetPassword(
        int id, [FromBody] ResetPasswordRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await resetPassword.HandleAsync(id, request.NewPassword, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Blocks an account indefinitely and terminates its sessions. Right <c>Security.ManageUsers</c> (BE-12).</summary>
    /// <remarks>Oneself and the last administrator — <c>409 ECR-SEC-0409</c>; without a reason — <c>422 ECR-USR-0422</c>.</remarks>
    [HttpPost("users/{id:int}/lock")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> LockUser(int id, [FromBody] UserLockRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setLock.HandleAsync(id, locked: true, request.Reason, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Removes a block — administrative or after failed attempts. Right <c>Security.ManageUsers</c> (BE-12).
    /// </summary>
    [HttpPost("users/{id:int}/unlock")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UnlockUser(int id, [FromBody] UserLockRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setLock.HandleAsync(id, locked: false, request.Reason, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Fixes the SID of a domain account that has not signed in yet. Right <c>Security.ManageUsers</c> (X5-01).
    /// </summary>
    /// <remarks>
    /// Not a SID — <c>422 ECR-USR-0422</c>; the SID belongs to another account — <c>409 ECR-USR-0409</c>; the account has already signed in — <c>409 ECR-SEC-0409</c>.
    /// </remarks>
    [HttpPut("users/{id:int}/windows-sid")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CorrectWindowsSid(
        int id, [FromBody] CorrectWindowsSidRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await correctSid.HandleAsync(id, request.Sid, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Starts a simulation session. Right <c>Security.Simulate</c>.
    /// </summary>
    /// <remarks>
    /// The session is written to <c>aud.SimulationSession</c> <b>immediately</b> and is not
    /// batched: without the record "view through someone's eyes" would become a way to
    /// view other people's data without a trace. Any write under simulation is rejected with
    /// <c>EditDenyReason.SimulationReadOnly</c> — even with the
    /// <c>Manage</c> right (FR-6.16a).
    ///
    /// ⛔ D-210: the target — a bootstrap administrator or a holder of a dangerous right —
    /// <c>403 ECR-SIM-4031</c>; the session is not opened, the attempt is in the log.
    /// </remarks>
    [HttpPost("security/simulation")]
    [ProducesResponseType<Contracts.SimulationSessionResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> StartSimulation(
        [FromBody] StartSimulationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The right, self-simulation and an empty reason are checked in the handler:
        // the rule must apply regardless of where it was called from.
        var sessionId = await startSimulation
            .HandleAsync(request.SubjectUserId, request.Reason, ct)
            .ConfigureAwait(false);

        // ⛔ V-06: the session is bound to THIS sign-in — a claim in the cookie. Without
        // it the session was only written to the log, and the very next request (and `/me`)
        // built an administrator profile with all rights.
        await ReissueCookieAsync(sessionId).ConfigureAwait(false);

        // ⚠ The client must show the banner for the whole session — that is why
        // the response carries both the subject and the flag, not just the identifier.
        return Created(
            $"/api/v1/security/simulation/{sessionId}",
            new Contracts.SimulationSessionResponse(sessionId, request.SubjectUserId, ReadOnly: true));
    }

    /// <summary>Ends one's own simulation session.</summary>
    /// <param name="sessionId">Session; not set — the session of this sign-in.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("security/simulation")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> EndSimulation([FromQuery] long? sessionId, CancellationToken ct)
    {
        var own = currentUser.SimulationSessionId;
        var target = sessionId ?? own
            ?? throw new Ecr.Application.Errors.NotFoundException(
                "ECR-SIM-0422", "Активного сеансу симуляції не знайдено.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-SIM-0422.noSession" });

        try
        {
            // Someone else's session — 403 from the handler: terminating someone else's session spoils someone else's audit.
            await endSimulation.HandleAsync(target, ct).ConfigureAwait(false);
        }
        catch (Ecr.Application.Errors.NotFoundException) when (target == own)
        {
            // ⚠ The session of this sign-in is already closed (for example, in another tab before
            // this one received the new cookie): it should be removed from the cookie — and
            // that is the termination, not an error.
        }

        if (target == own)
        {
            await ReissueCookieAsync(sessionId: null).ConfigureAwait(false);
        }

        return NoContent();
    }

    /// <summary>
    /// Reissues the cookie of this sign-in with or without a simulation session (V-06).
    /// </summary>
    /// <remarks>
    /// ⚠ The rest of the claims are the same: stamp, groups, one-time password. The same technique
    /// as in <c>SecurityStampMiddleware</c>, which, seeing an already written
    /// cookie, does not reissue it itself.
    /// </remarks>
    private Task ReissueCookieAsync(long? sessionId)
    {
        var claims = User.Claims
            .Where(c => c.Type != AuthenticationSetup.SimulationSessionClaim)
            .Select(c => new Claim(c.Type, c.Value))
            .ToList();

        if (sessionId is { } id)
        {
            claims.Add(new Claim(
                AuthenticationSetup.SimulationSessionClaim, id.ToString(CultureInfo.InvariantCulture)));
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        return HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    /// <summary>Change of one's own password.</summary>
    /// <param name="request">Current and new password.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Available even under <c>MustChangePassword</c>, when the other requests
    /// are rejected with <c>ECR-PWD-0428</c> — otherwise the user would have no way
    /// to leave this state.
    /// </remarks>
    [HttpPost("auth/change-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    // S9: the account is blocked by failed attempts (a counter shared with sign-in) —
    // `ECR-AUTH-0423`; the per-user rate limit — `ECR-REQ-0429`.
    [ProducesResponseType(StatusCodes.Status423Locked)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ Neither the old nor the new password gets into a log, trace or
        // response (FR-6.11): they exist only as arguments of this call.
        await changePassword
            .HandleAsync(request.CurrentPassword, request.NewPassword, ct)
            .ConfigureAwait(false);

        // ⚠ The SecurityStamp in the cookie became stale together with the password, and the next request
        // would get 401 from SecurityStampMiddleware. An explicit sign-out is clearer
        // than a sudden refusal on a random screen.
        await HttpContext
            .SignOutAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
            .ConfigureAwait(false);

        return NoContent();
    }
}

/// <summary>Request to create a role.</summary>
/// <param name="Code">Role code.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
/// <param name="PermissionCodes">Rights that belong to the role.</param>
public sealed record CreateRoleRequest(
    string Code, IReadOnlyDictionary<string, string> NameL10n, IReadOnlyList<string> PermissionCodes);

/// <summary>New role code — for renaming and for cloning.</summary>
/// <param name="Code">Code.</param>
/// <param name="NameL10n">Name in the catalog languages; without it renaming keeps the current one.</param>
public sealed record RenameRoleRequest(string Code, IReadOnlyDictionary<string, string>? NameL10n = null);

/// <summary>Request to replace the set of a role's resource grants.</summary>
/// <param name="Grants">New set; an empty one removes the role's access entirely.</param>
public sealed record ReplaceGrantsRequest(
    IReadOnlyList<Ecr.Application.Security.ResourceGrantDto> Grants);

/// <summary>New full set of a role's rights — for the impact preview.</summary>
/// <param name="PermissionCodes">Right codes; an empty one — a role with no right.</param>
public sealed record RolePermissionsRequest(IReadOnlyList<string> PermissionCodes);

/// <summary>Request to replace the set of an own role's rights.</summary>
/// <param name="PermissionCodes">New full set of right codes.</param>
/// <param name="ConfirmDangerous">Separate confirmation of added dangerous rights; without it adding them is 409.</param>
public sealed record ReplaceRolePermissionsRequest(IReadOnlyList<string> PermissionCodes, bool ConfirmDangerous = false);

/// <summary>Request to create a user.</summary>
/// <param name="UserName">Sign-in name.</param>
/// <param name="Provider"><c>Windows</c> or <c>Local</c>.</param>
/// <param name="Sid">SID of a domain user; <c>null</c> for a local one.</param>
/// <param name="DisplayName">Display name; by default equals the sign-in name.</param>
/// <param name="InitialPassword">One-time password of a local account.</param>
/// <param name="RoleCodes">Roles to assign immediately.</param>
/// <param name="Email">Address for notifications; without it no emails arrive (`FR-12`).</param>
/// <remarks>
/// ⚠ The last three fields were added beyond the <c>05h</c> form: without a password a local
/// account cannot be created, and without roles a new user has no
/// right at all — and "created but does not work" would look like a system defect.
/// The positional prefix of the contract is not changed (<c>D3-18</c>).
/// </remarks>
public sealed record CreateUserRequest(
    string UserName,
    string Provider,
    string? Sid,
    string? DisplayName = null,
    string? InitialPassword = null,
    IReadOnlyList<string>? RoleCodes = null,
    string? Email = null);

/// <summary>Request to start a simulation.</summary>
/// <param name="SubjectUserId">Whose eyes we look through.</param>
/// <param name="Reason">Reason; goes to <c>aud.SimulationSession</c>.</param>
public sealed record StartSimulationRequest(int SubjectUserId, string Reason);

/// <summary>Request to change the password.</summary>
/// <param name="CurrentPassword">Current password.</param>
/// <param name="NewPassword">New password.</param>
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>Administrative password reset (BE-12).</summary>
/// <param name="NewPassword">One-time password; the owner will change it at first sign-in.</param>
public sealed record ResetPasswordRequest(string NewPassword);

/// <summary>Blocking or unblocking an account (BE-12).</summary>
/// <param name="Reason">Reason; mandatory, up to 400 characters, goes to the security log.</param>
public sealed record UserLockRequest(string Reason);

/// <summary>Fix of the SID of a domain account that has not signed in yet (X5-01).</summary>
/// <param name="Sid">Correct SID of the account in the domain (<c>S-1-…</c>).</param>
public sealed record CorrectWindowsSidRequest(string Sid);

/// <summary>Request to replace a user's set of roles.</summary>
/// <param name="RoleCodes">Role codes; an empty set removes all.</param>
/// <param name="Validity">
/// Validity limits by role code (FR-6.16) — a substitution for the vacation period; a code
/// without an entry here or a missing dictionary altogether — the role is indefinite, as
/// before (compatible with clients that do not know this field).
/// </param>
/// <param name="Scopes">
/// Scopes by role code (FR-6.14): the role applies only in the listed
/// projects. Field absent — the scopes of existing assignments are PRESERVED (a client
/// that does not know about it does not widen the role to all projects); passed —
/// a role without an entry in it applies in all projects.
/// </param>
public sealed record ReplaceUserRolesRequest(
    IReadOnlyList<string> RoleCodes,
    IReadOnlyDictionary<string, Ecr.Application.Security.RoleValidityWindow>? Validity = null,
    IReadOnlyDictionary<string, Ecr.Application.Security.RoleScopeDto>? Scopes = null);

/// <summary>Request to change a user's address.</summary>
/// <param name="Email">Address; empty — remove together with the alerts flag.</param>
public sealed record SetUserEmailRequest(string? Email);

/// <summary>Request to change alert receiving.</summary>
/// <param name="ReceivesAlerts">Whether the person receives failure alerts.</param>
public sealed record SetAlertsRequest(bool ReceivesAlerts);

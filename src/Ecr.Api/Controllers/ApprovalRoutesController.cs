using Ecr.Application.Workflow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ B155 (variant C, 16.11): approval routes of a TEMPLATE (all projects), a project exception for a template, and the site's default route;
/// the list of roles for steps and the project's templates with the route in effect.
/// </summary>
/// <remarks>
/// ⛔ A template route step is approved by the step's role OR the built-in general <c>Approver</c>. Changing the route returns
/// the submitted sheets that the scope decides on to the FIRST step (the <c>PUT</c> and <c>POST …/preview</c> response — how many).
/// A project route without a template — as before, <c>/projects/{id}/approval-route</c>.
/// </remarks>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class ApprovalRoutesController(
    GetScopedApprovalRouteHandler getRoute,
    ReplaceScopedApprovalRouteHandler replaceRoute,
    PreviewApprovalRouteImpactHandler previewRoute,
    ListProjectTemplateRoutesHandler projectTemplates,
    ListApproverRolesHandler approverRoles) : ControllerBase
{
    /// <summary>Template route in all projects. Permission <c>Template.Edit</c> or <c>Template.View</c>.</summary>
    /// <param name="id">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("templates/{id:int}/approval-route")]
    [ProducesResponseType<ScopedApprovalRouteDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ScopedApprovalRouteDto>> TemplateRoute(int id, CancellationToken ct)
        => await getRoute.HandleAsync(new ApprovalRouteScope(null, id), ct).ConfigureAwait(false);

    /// <summary>Replaces the template route in all projects. Permission <c>Template.Edit</c>.</summary>
    /// <param name="id">Template.</param>
    /// <param name="request">Step roles; empty — remove.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("templates/{id:int}/approval-route")]
    [ProducesResponseType<ApprovalRouteChangeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ApprovalRouteChangeDto>> ReplaceTemplateRoute(
        int id, [FromBody] ReplaceApprovalRouteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await replaceRoute.HandleAsync(new ApprovalRouteScope(null, id), request.RoleIds, ct).ConfigureAwait(false);
    }

    /// <summary>How many submitted sheets a template route change will return to the first step. Permission <c>Template.Edit</c>.</summary>
    /// <param name="id">Template.</param>
    /// <param name="request">Proposed roles; without them — any change.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("templates/{id:int}/approval-route/preview")]
    [ProducesResponseType<ApprovalRouteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ApprovalRouteImpactDto>> PreviewTemplateRoute(
        int id, [FromBody] ApprovalRoutePreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await previewRoute.HandleAsync(new ApprovalRouteScope(null, id), request.RoleIds, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Project exception for a template. Permission <c>Project.Manage</c> in the project and the <c>Manage</c> grant on the project.
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("projects/{id:int}/templates/{templateId:int}/approval-route")]
    [ProducesResponseType<ScopedApprovalRouteDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ScopedApprovalRouteDto>> ProjectTemplateRoute(
        int id, int templateId, CancellationToken ct)
        => await getRoute.HandleAsync(new ApprovalRouteScope(id, templateId), ct).ConfigureAwait(false);

    /// <summary>
    /// Replaces the project exception for a template. Permission <c>Project.Manage</c> in the project and the <c>Manage</c> grant on the project.
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="request">Step roles; empty — remove the exception.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("projects/{id:int}/templates/{templateId:int}/approval-route")]
    [ProducesResponseType<ApprovalRouteChangeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ApprovalRouteChangeDto>> ReplaceProjectTemplateRoute(
        int id, int templateId, [FromBody] ReplaceApprovalRouteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await replaceRoute.HandleAsync(new ApprovalRouteScope(id, templateId), request.RoleIds, ct)
            .ConfigureAwait(false);
    }

    /// <summary>How many submitted sheets an exception change will return to the first step. Permission <c>Project.Manage</c>.</summary>
    /// <param name="id">Project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="request">Proposed roles; without them — any change.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("projects/{id:int}/templates/{templateId:int}/approval-route/preview")]
    [ProducesResponseType<ApprovalRouteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ApprovalRouteImpactDto>> PreviewProjectTemplateRoute(
        int id, int templateId, [FromBody] ApprovalRoutePreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await previewRoute.HandleAsync(new ApprovalRouteScope(id, templateId), request.RoleIds, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Project templates (primary and attached) with the route in effect for each. Permission <c>Project.Manage</c> in the project and
    /// the <c>Manage</c> grant on the project.
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("projects/{id:int}/template-routes")]
    [ProducesResponseType<IReadOnlyList<ProjectTemplateRouteDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ProjectTemplateRouteDto>>> ProjectTemplateRoutes(
        int id, CancellationToken ct)
        => Ok(await projectTemplates.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Site default route (templates without their own route). Permission <c>Security.ManageRoles</c>.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("approval-route/default")]
    [ProducesResponseType<ScopedApprovalRouteDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ScopedApprovalRouteDto>> DefaultRoute(CancellationToken ct)
        => await getRoute.HandleAsync(ApprovalRouteScope.SiteDefault, ct).ConfigureAwait(false);

    /// <summary>Replaces the site default route. Permission <c>Security.ManageRoles</c>.</summary>
    /// <param name="request">Step roles; empty — remove.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("approval-route/default")]
    [ProducesResponseType<ApprovalRouteChangeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ApprovalRouteChangeDto>> ReplaceDefaultRoute(
        [FromBody] ReplaceApprovalRouteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await replaceRoute.HandleAsync(ApprovalRouteScope.SiteDefault, request.RoleIds, ct).ConfigureAwait(false);
    }

    /// <summary>How many submitted sheets a default route change will return to the first step. Permission <c>Security.ManageRoles</c>.</summary>
    /// <param name="request">Proposed roles; without them — any change.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("approval-route/default/preview")]
    [ProducesResponseType<ApprovalRouteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ApprovalRouteImpactDto>> PreviewDefaultRoute(
        [FromBody] ApprovalRoutePreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await previewRoute.HandleAsync(ApprovalRouteScope.SiteDefault, request.RoleIds, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Roles for route steps (identifier, code, name). Permission <c>Security.ManageRoles</c>, <c>Template.Edit</c> or
    /// <c>Project.Manage</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("roles/approvers")]
    [ProducesResponseType<IReadOnlyList<ApproverRoleDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<ApproverRoleDto>>> ApproverRoles(CancellationToken ct)
        => Ok(await approverRoles.HandleAsync(ct).ConfigureAwait(false));
}

/// <summary>✎ B155: restart count request (C-8).</summary>
/// <param name="RoleIds">Proposed step roles; <c>null</c> — any change; equal to the existing ones — 0.</param>
public sealed record ApprovalRoutePreviewRequest(IReadOnlyList<int>? RoleIds);

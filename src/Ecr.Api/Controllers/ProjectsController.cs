using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Periods;
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Projects: list, create, clone, current period, calendar.</summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectsController(
    ListProjectsHandler list,
    CreateProjectHandler create,
    BuildPeriodCalendarHandler buildCalendar,
    GetPeriodCalendarHandler getCalendar,
    SetCurrentPeriodHandler setCurrentPeriod,
    CurrentPeriodSettingHandlers currentPeriodSetting,
    CloneProjectHandler cloneProject,
    ActivateProjectHandler activate,
    ArchiveProjectHandler archive,
    DeleteProjectHandler delete,
    PurgeProjectHandler purge,
    ListPeriodPoliciesHandler policies,
    CreatePeriodPolicyHandler createPolicy,
    UpdatePeriodPolicyHandler updatePolicy,
    ChangeProjectTimeZoneHandler changeTimeZone,
    RunCalculationHandler recalculate,
    Ecr.Application.Workflow.GetApprovalRouteHandler getRoute,
    Ecr.Application.Workflow.ReplaceApprovalRouteHandler replaceRoute,
    Ecr.Application.Documents.GetDocumentTemplateHandler documentTemplate,
    Ecr.Application.Projects.GetProjectTemplateTimelineHandler templateTimeline,
    ListProjectTemplatesHandler listTemplates,
    AttachProjectTemplateHandler attachTemplate,
    DetachProjectTemplateHandler detachTemplate,
    ChangeDocumentAccessModeHandler changeAccessMode) : ControllerBase
{
    /// <summary>
    /// B74 P3 (D-576): project templates — the primary and attached ones, with the current version of each. Right <c>Document.View</c> in
    /// the project; an invisible project returns <c>404</c>, like a nonexistent one (S17).
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/templates")]
    [ProducesResponseType<IReadOnlyList<ProjectTemplateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ProjectTemplateDto>>> Templates(int id, CancellationToken ct)
        => Ok(await listTemplates.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// B74 P3 (D-576): attaches a template to the project with a chosen version. Right <c>Project.Manage</c> in the project and the grant
    /// <c>Manage</c>.
    /// </summary>
    /// <remarks>
    /// <c>409 ECR-PRD-0409</c>: <c>templateAlreadyAttached</c>, <c>projectArchivedTemplates</c>; <c>409 ECR-TMPL-0409</c> —
    /// archived template; <c>422 ECR-TMPL-0422 yearlyProjectNeedsYearLayout</c> — a yearly project and a "copy per
    /// month" version.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="request">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:int}/templates")]
    [ProducesResponseType<ProjectTemplateDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AttachTemplate(
        int id, [FromBody] AttachProjectTemplateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var attached = await attachTemplate.HandleAsync(id, request.TemplateVersionId, ct).ConfigureAwait(false);
        return Created($"/api/v1/projects/{id}/templates/{attached.TemplateId}", attached);
    }

    /// <summary>
    /// B74 P3 (D-576): detaches a template from the project. Right: same as attaching.
    /// </summary>
    /// <remarks>
    /// <c>404 ECR-TMPL-0404 templateNotInProject</c>; <c>409 ECR-PRD-0409</c>: <c>templateHasDocuments</c> (the count in
    /// <c>documentCount</c>), <c>primaryTemplate</c>, <c>templateHasRoute</c>, <c>projectArchivedTemplates</c>.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{id:int}/templates/{templateId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DetachTemplate(int id, int templateId, CancellationToken ct)
    {
        await detachTemplate.HandleAsync(id, templateId, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Timeline of project template versions (RPT-STABLE Part B): which version applies from which period. Right
    /// <c>Document.View</c> and a visible project.
    /// </summary>
    /// <remarks>
    /// An empty <c>items</c> means the project is on one (current) version for all periods. <c>currentVersionId</c> is the version for NEW
    /// periods. An invisible project returns the same <c>404</c> as a nonexistent one.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/template-versions")]
    [ProducesResponseType<Ecr.Application.Projects.ProjectTemplateTimelineDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Projects.ProjectTemplateTimelineDto>> TemplateVersions(
        int id, CancellationToken ct)
        => Ok(await templateTimeline.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>List of projects. Right <c>Document.View</c>.</summary>
    [HttpGet]
    // ⛔ The response type is declared explicitly — otherwise the client describes it with a handwritten
    // interface and gets a field name wrong (`A7-16`, `A7-32`).
    [ProducesResponseType<PagedResult<Ecr.Application.Projects.ProjectSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
        // Visibility by AccessProfile is in the handler: a list of projects the user
        // has no access to is already reconnaissance of the enterprise structure.
        => Ok(await list.HandleAsync(new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Period policies for the project creation form. Right <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Without this list the form has nothing to choose a policy from, sends
    /// a request without one — and the server rejects it with <c>ECR-PRD-0422</c>. So
    /// project creation, i.e. the FIRST step of working with the system, did not work
    /// from the UI at all (<c>A7-56</c>).
    /// </remarks>
    [HttpGet("period-policies")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Projects.PeriodPolicyDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<Ecr.Application.Projects.PeriodPolicyDto>>> PeriodPolicies(
        CancellationToken ct)
        => Ok(await policies.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Creates a period policy. Right <c>Project.Manage</c> (T6/#37).
    /// </summary>
    /// <remarks>
    /// ⛔ Before this there was no way to create a policy other than seeding or a
    /// DBA by hand: the project's yearly grace period (<c>Project.YearGraceOffsetDays</c>)
    /// was the literal <c>45</c> regardless of which policy was chosen.
    /// </remarks>
    [HttpPost("period-policies")]
    [ProducesResponseType<Ecr.Application.Projects.PeriodPolicyDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreatePeriodPolicy(
        [FromBody] CreatePeriodPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await createPolicy
            .HandleAsync(
                request.Code, request.OpenOffsetDays, request.GraceOffsetDays,
                request.HardCloseOffsetDays, request.YearGraceOffsetDays, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/projects/period-policies/{created.Id}", created);
    }

    /// <summary>
    /// Changes the offsets of an existing period policy. Right <c>Project.Manage</c>
    /// (T6/#37).
    /// </summary>
    /// <remarks>
    /// ⚠ Projects that already reference this policy pick up the new offsets
    /// on the next idempotent <c>GET …/periods</c> — the boundaries of existing
    /// periods are recomputed there every time (FR-1.5).
    /// </remarks>
    [HttpPut("period-policies/{id:int}")]
    [ProducesResponseType<Ecr.Application.Projects.PeriodPolicyDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdatePeriodPolicy(
        int id, [FromBody] UpdatePeriodPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var updated = await updatePolicy
            .HandleAsync(
                id, request.OpenOffsetDays, request.GraceOffsetDays,
                request.HardCloseOffsetDays, request.YearGraceOffsetDays, ct)
            .ConfigureAwait(false);

        return Ok(updated);
    }

    /// <summary>
    /// Project template version and sheets for a new document. Right
    /// <c>Document.Create</c> and the <c>Write</c> grant on the project (V-12).
    /// </summary>
    /// <remarks>
    /// ⚠ Does not require <c>Template.View</c>: this is not viewing a template but exactly what
    /// a document cannot be created without — the project determines the version.
    /// </remarks>
    [HttpGet("{id:int}/document-template")]
    [ProducesResponseType<Ecr.Application.Documents.DocumentTemplateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Documents.DocumentTemplateDto>> DocumentTemplate(
        int id, [FromQuery] int? templateId, CancellationToken ct)
        // ✎ B74 P3 (D-576): `templateId` — the project template for the wizard's "Template" step; without it, the primary template.
        => await documentTemplate.HandleAsync(id, templateId, ct).ConfigureAwait(false);

    /// <summary>
    /// Approval route of the project. Right <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ A response is always returned: "no route" is a configuration state, not an
    /// error, and `404` would force the client to distinguish it from "no project"
    /// by the same code.
    /// </remarks>
    [HttpGet("{id:int}/approval-route")]
    [ProducesResponseType<Ecr.Application.Workflow.ApprovalRouteDto>(StatusCodes.Status200OK)]
    // ⚠ S17: 404 only means "the project does not exist or is invisible" (`ECR-PRJ-0404`);
    // "no route" stays 200 with an empty set.
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Workflow.ApprovalRouteDto>> ApprovalRoute(
        int id, CancellationToken ct)
        => await getRoute.HandleAsync(id, ct).ConfigureAwait(false);

    /// <summary>
    /// Replaces the approval route of the project. Right <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Replacement is by a SET of steps, not an item-by-item edit: a route is a
    /// sequence, and "change the third step" means changing what comes after
    /// it.
    ///
    /// ⚠ An empty set REMOVES the route, and approval reverts to
    /// single-stage. Without this, a route created by mistake would stay forever.
    /// </remarks>
    [HttpPut("{id:int}/approval-route")]
    [ProducesResponseType<Contracts.AffectedStepsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceApprovalRoute(
        int id, [FromBody] ReplaceApprovalRouteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var steps = await replaceRoute.HandleAsync(id, request.RoleIds, ct).ConfigureAwait(false);

        return Ok(new Contracts.AffectedStepsResponse(steps));
    }

    /// <summary>Creates a project. Right <c>Project.Manage</c>.</summary>
    /// <remarks>
    /// <c>TimeZoneId</c> is set here and is **not changed** after the first
    /// period is opened (<c>ECR-PRD-0409</c>): period boundaries are computed in the
    /// site time zone, and changing the zone retroactively would shift already submitted reporting.
    ///
    /// ⛔ Only an IANA identifier (<c>Asia/Atyrau</c>). A Windows identifier
    /// (<c>Central Asia Standard Time</c>) and an offset (<c>+05:00</c>) are
    /// <c>ECR-CFG-4221</c>: an offset changes with daylight saving time, and
    /// a Windows identifier loses the country on the way back
    /// (<c>Asia/Aqtau</c> comes back as <c>Asia/Tashkent</c>).
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<Contracts.ProjectIdResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateProjectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.DocumentAccessMode is { } accessMode && !Enum.IsDefined(accessMode))
        {
            throw InvalidAccessMode();
        }

        var kind = Enum.TryParse<Ecr.Domain.Enums.PeriodKind>(request.PeriodKind, out var parsed)
            ? parsed
            : Ecr.Domain.Enums.PeriodKind.Monthly;

        var projectId = await create
            .HandleAsync(
                request.Code, request.NameL10n, request.TimeZoneId, kind,
                // ⛔ The default year is supplied by the HANDLER: time in the system
                // is taken only through IClock (an architectural rule), otherwise
                // a test on "now" would depend on the machine clock.
                request.Year,
                // ✎ B74 P3 (D-576): the primary template is `templateVersionId`, otherwise the first of `templateVersionIds`.
                request.TemplateVersionId ?? (request.TemplateVersionIds is { Count: > 0 } ids ? ids[0] : 0),
                request.PeriodPolicyId ?? 0,
                ct,
                request.CustomPeriodCount,
                request.TemplateVersionIds,
                request.DocumentAccessMode,
                excludeFromSources: request.ExcludeFromSources)
            .ConfigureAwait(false);

        return Created($"/api/v1/projects/{projectId}", new Contracts.ProjectIdResponse(projectId));
    }

    /// <summary>
    /// Activates the project. Right <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Without this route a project stays a draft forever, periods are not
    /// opened and the system accepts no value (`A7-25`).
    /// </remarks>
    [HttpPost("{id:int}/activate")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Activate(int id, CancellationToken ct)
    {
        await activate.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Marks the project as archived. Right <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ This is a mark, not a data transfer: a separate job physically moves
    /// the data to <c>arc.*</c>, as a deliberate human step.
    /// Allowed only when all periods are closed (`D-123`).
    /// </remarks>
    [HttpPost("{id:int}/archive")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Archive(int id, CancellationToken ct)
    {
        await archive.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Deletes the project. Right <c>Project.Manage</c> and the <c>Manage</c> grant on the project (UAT 08.11).
    /// </summary>
    /// <remarks>
    /// Only a DRAFT without documents and without history (calculation runs, snapshots, archivals); the deletion is written to the
    /// change log. Otherwise <c>409 ECR-PRD-0409</c> with a condition key: <c>deleteNotDraft</c> (state and number of
    /// documents in the details), <c>deleteHasDocuments</c>, <c>deleteHasHistory</c>. An invisible project returns <c>404</c>.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await delete.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// ✎ 25.11: preview of deleting a project WITH DATA — documents with keys, counts of cells, results,
    /// issues, approvals, months; archived periods (B69) and documents of other projects that read this one (B80) — then
    /// <c>blocker</c> names the reason. Right <c>Project.DeleteWithData</c> (global, SystemAdministrator only).
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/deletion-preview")]
    [ProducesResponseType<ProjectPurgePreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProjectPurgePreviewDto>> DeletionPreview(int id, CancellationToken ct)
        => Ok(await purge.PreviewAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ 25.11: deletes a project of any state with ALL its data — irreversible. Right <c>Project.DeleteWithData</c>.
    /// </summary>
    /// <remarks>
    /// The body is the typed project code (exact match) and a mandatory reason (<c>422 ECR-PRD-0422</c>: <c>purgeCodeMismatch</c>,
    /// <c>purgeReasonRequired</c>). Rejection <c>409 ECR-PRD-0409</c>: <c>purgeArchived</c> (the archive is immutable, B69),
    /// <c>purgeHasDependants</c> (documents of other projects read this one, B80). One transaction; security log event
    /// <c>ProjectDeletedWithData</c> with the reason and a summary.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="request">Code and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:int}/purge")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Purge(int id, [FromBody] PurgeProjectRequest request, CancellationToken ct)
    {
        await purge.HandleAsync(id, request, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Clones the project together with its settings. Right <c>Project.Manage</c>.</summary>
    [HttpPost("{id:int}/clone")]
    [ProducesResponseType<Contracts.ProjectIdResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Clone(
        int id, [FromBody] CloneProjectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var projectId = await cloneProject.HandleAsync(id, request.Code, ct).ConfigureAwait(false);
        return Created($"/api/v1/projects/{projectId}", new Contracts.ProjectIdResponse(projectId));
    }

    /// <summary>
    /// Sets the current period of the project. Right <c>Period.Configure</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>CurrentPeriod</c> is a UI hint, **not** an access rule
    /// (<c>D-77</c>): it does not affect the write-right decision at all.
    /// <c>null</c> in <c>PinnedPeriodId</c> returns the <c>Auto</c> mode.
    /// <para>✎ 2026-11-07 (Period clarity, item c): DEPRECATED — the setting moved to the project settings
    /// (<c>…/settings/current-period</c>); the route remains for the old client.</para>
    /// </remarks>
    [Obsolete("Use PUT /api/v1/projects/{id}/settings/current-period (Period clarity, 2026-11-07).")]
    [HttpPut("{id:int}/current-period")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetCurrentPeriod(
        int id, [FromBody] SetCurrentPeriodRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setCurrentPeriod
            .HandleAsync(id, request.PinnedPeriodId, request.Reason, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// The project's "current period" setting: mode <c>Auto</c> (by date) or <c>Pinned</c>. Right <c>Document.View</c>.
    /// </summary>
    /// <remarks>✎ 2026-11-07 (Period clarity, item c). The current period is a UI hint, not an access rule (<c>D-77</c>).</remarks>
    [HttpGet("{id:int}/settings/current-period")]
    [ProducesResponseType<CurrentPeriodSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCurrentPeriodSetting(int id, CancellationToken ct)
        => Ok(await currentPeriodSetting.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Changes the current period mode: <c>Pinned</c> (period + reason) or <c>Auto</c>. Right <c>Period.Configure</c>
    /// and Manage on the project.
    /// </summary>
    [HttpPut("{id:int}/settings/current-period")]
    [ProducesResponseType<CurrentPeriodSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetCurrentPeriodSetting(
        int id, [FromBody] CurrentPeriodSettingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await currentPeriodSetting
            .SetAsync(id, request.Mode, request.PinnedPeriodId, request.Reason, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// "Return to automatic": removes the pin, the current period is immediately by date. Right <c>Period.Configure</c>
    /// and Manage on the project.
    /// </summary>
    [HttpDelete("{id:int}/settings/current-period/pin")]
    [ProducesResponseType<CurrentPeriodSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResetCurrentPeriodToAutomatic(int id, CancellationToken ct)
        => Ok(await currentPeriodSetting
            .SetAsync(id, Domain.Enums.CurrentPeriodMode.Auto, null, null, ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Changes the site time zone of the project. Right <c>Project.Manage</c> (T6/#52).
    /// </summary>
    /// <remarks>
    /// ⚠ Allowed only while no project period has left the
    /// <c>Scheduled</c> state (FR-1.1a, <c>ECR-PRD-0409</c>) — the same rule as
    /// on creation (<c>ECR-CFG-4221</c> for an unknown IANA identifier).
    /// Checked by the entity (<see cref="Ecr.Domain.Entities.Documents.Project.ChangeTimeZone"/>),
    /// not by this endpoint.
    /// </remarks>
    [HttpPut("{id:int}/timezone")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangeTimeZone(
        int id, [FromBody] ChangeProjectTimeZoneRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await changeTimeZone.HandleAsync(id, request.TimeZoneId, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// ✎ P-1129-ACCESS: switches the document access mode of the project. Rights <c>Project.Manage</c> (and the Manage grant) and
    /// <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// <c>OwnerScoped</c>: roles apply only to own documents, others' — via transfers or <c>Document.ViewAll</c>; approved by the
    /// owner or a holder of <c>Document.ApproveAny</c>. Enabling rejects with <c>409 ECR-PRJ-4091 accessModeBusy</c> with reasons
    /// (<c>items</c>) while there are submitted sheets, transfers sent to the owner, or transfers from a non-owner. Takes effect from the next request.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="request">Mode.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:int}/document-access-mode")]
    [ProducesResponseType<Ecr.Application.Projects.ProjectDocumentAccessModeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangeDocumentAccessMode(
        int id, [FromBody] ChangeDocumentAccessModeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ JSON lets a number outside the list through: an unknown mode is 422, not "it will somehow be saved".
        if (request.Mode is not { } mode || !Enum.IsDefined(mode))
        {
            throw InvalidAccessMode();
        }

        return Ok(await changeAccessMode.HandleAsync(id, mode, ct).ConfigureAwait(false));
    }

    private static Ecr.Application.Errors.BusinessRuleException InvalidAccessMode()
        => new(
            Ecr.Domain.Errors.ErrorCodes.RequestInvalid, "Невідомий режим доступу до документів.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.documentAccessModeInvalid" });

    /// <summary>
    /// Recalculation of the WHOLE project. Right <c>Calculation.Recalculate</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Q-151/Q-162 (phase 1 audit). <c>RunCalculationHandler</c> existed,
    /// was tested and had nothing to call it: no controller
    /// referenced it. The job it enqueues
    /// (<c>IRecalculationJob</c>) now really recalculates all documents of the
    /// project when <c>periodKey</c> is <c>null</c> (full year) or the period
    /// spans several documents (Q-162: previously `DocumentId = 0` silently
    /// returned zero recalculated bindings).
    /// <para>
    /// A long operation — in the background, like document recalculation: returns
    /// <c>jobId</c>, not the result.
    /// </para>
    /// </remarks>
    [HttpPost("{id:int}/recalculate")]
    [ProducesResponseType<Contracts.ProjectRecalculationAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<Contracts.ProjectRecalculationAcceptedResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Recalculate(
        int id, [FromBody] ProjectRecalculationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ✎ 07.11 (D-468): approvals for recalculating a closed period are gone — a closed month is first
        // reopened (Reopen), then an ordinary recalculation; a closed period in the request is 422 periodClosed.
        var outcome = await recalculate
            .RequestAsync(id, request.PeriodKey, ct)
            .ConfigureAwait(false);

        // ⚠ 202 convention (ApiConventionTests): 202 carries a jobId; 200 only means "nothing to calculate", no job.
        var jobId = outcome.JobId;
        var body = new Contracts.ProjectRecalculationAcceptedResponse(
            jobId, id, request.PeriodKey, outcome.Skipped, outcome.SkippedTruncated, outcome.NothingToRecalculate);

        // ✎ UAT-recalc-ux: "nothing to calculate" is 200 without a job, with a list of skipped items.
        return outcome.NothingToRecalculate ? Ok(body) : Accepted(body);
    }

    /// <summary>Project period calendar. Right <c>Document.View</c>.</summary>
    /// <param name="id">Project.</param>
    /// <param name="withSheetCounts">
    /// Add to each period the number of unsubmitted sheets (<c>notSubmittedSheets</c>, UI-33); without the flag the field is
    /// <c>null</c>. A reader who has sheet-hiding tools gets <c>null</c> even with the flag.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/periods")]
    [ProducesResponseType<Ecr.Application.Periods.Dto.PeriodCalendarDto>(StatusCodes.Status200OK)]
    // ⚠ S17: an invisible project is 404, like a nonexistent one.
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Periods(int id, [FromQuery] bool withSheetCounts, CancellationToken ct)
    {
        // The calendar is completed before reading: the project may have been created before
        // the states job ran, and an empty list of periods
        // would look like "the project is broken". The call is idempotent — it creates
        // nothing again.
        // ⛔ A1-01: completion is only for someone who can write to the project (Write+ grant), and never in simulation; for
        // the rest (including a role narrowed by sheets or periods, D-214) GET only reads and does not fail at this step.
        await buildCalendar.HandleAsync(id, ct).ConfigureAwait(false);

        // ⚠ Boundaries are returned in the site time zone, not UTC (D-68).
        return Ok(await getCalendar.HandleAsync(id, ct, withSheetCounts).ConfigureAwait(false));
    }
}

/// <summary>✎ P-1129-ACCESS: request for the document access mode.</summary>
/// <param name="Mode"><c>Legacy</c> or <c>OwnerScoped</c>.</param>
public sealed record ChangeDocumentAccessModeRequest(Ecr.Domain.Enums.DocumentAccessMode? Mode);

/// <summary>Request to create a project.</summary>
/// <param name="Code">Project code.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
/// <param name="TimeZoneId">
/// Site time zone — an IANA identifier (`Asia/Atyrau`). Required; not changed after
/// a period is opened. A Windows identifier or an offset —
/// `ECR-CFG-4221`.
/// </param>
/// <param name="PeriodKind">Periodicity.</param>
/// <param name="Year">Reporting year; the current one by default.</param>
/// <param name="TemplateVersionId">Template version used to fill documents.</param>
/// <param name="PeriodPolicyId">Period offset policy.</param>
/// <param name="CustomPeriodCount">
/// Number of periods for <c>PeriodKind = "Custom"</c> (T6/#36); ignored for the other
/// periodicities. Must divide the year evenly (1..12), otherwise
/// <c>ECR-PRD-4224</c>.
/// </param>
/// <param name="TemplateVersionIds">
/// ✎ B74 P3 (D-576): versions of several templates of a "year · object" project; the first (or <c>TemplateVersionId</c>) is the primary
/// template, the rest are attached in the same commit. Each template once (<c>422 ECR-TMPL-0422 duplicateTemplate</c>).
/// </param>
/// <param name="DocumentAccessMode">
/// ✎ AC-35: document access mode; the owner mode by default. An explicit <c>Legacy</c> requires <c>Security.ManageRoles</c>.
/// </param>
/// <param name="ExcludeFromSources">
/// ✎ no-hardcode-templates PR6: project documents are not a data source for other templates (the golden-test project).
/// </param>
/// <remarks>
/// ⚠ The last four fields were added beyond the <c>05h</c> form: without a template version
/// the project has no structure, without a policy — no period boundaries, without a year the calendar
/// has nothing to build on, and without a count <c>Custom</c> stayed declared in the
/// domain and unreachable through the API (T6/#36). The positional prefix of the contract is not
/// changed (<c>D1-01</c>).
/// </remarks>
public sealed record CreateProjectRequest(
    string Code,
    IReadOnlyDictionary<string, string> NameL10n,
    string TimeZoneId,
    string PeriodKind,
    int? Year = null,
    int? TemplateVersionId = null,
    int? PeriodPolicyId = null,
    int? CustomPeriodCount = null,
    IReadOnlyList<int>? TemplateVersionIds = null,
    Ecr.Domain.Enums.DocumentAccessMode? DocumentAccessMode = null,
    bool ExcludeFromSources = false);

/// <summary>B74 P3 (D-576): attaching a template to a project.</summary>
/// <param name="TemplateVersionId">Template version — with it the template joins the project (new documents are created from it).</param>
public sealed record AttachProjectTemplateRequest(int TemplateVersionId);

/// <summary>Request to replace the approval route.</summary>
/// <param name="RoleIds">
/// Step roles in order of passage; an empty set removes the route and
/// returns single-stage approval.
/// </param>
public sealed record ReplaceApprovalRouteRequest(IReadOnlyList<int> RoleIds);

/// <summary>Request to clone a project.</summary>
/// <param name="Code">Code of the new project.</param>
public sealed record CloneProjectRequest(string Code);

/// <summary>Request to change the current period.</summary>
/// <param name="PinnedPeriodId">Pinned period; <c>null</c> means the <c>Auto</c> mode.</param>
/// <param name="Reason">Reason for pinning; goes to the audit.</param>
public sealed record SetCurrentPeriodRequest(int? PinnedPeriodId, string? Reason);

/// <summary>Request to change the "current period" setting (✎ 2026-11-07 Period clarity).</summary>
/// <param name="Mode">`Auto` — by date; `Pinned` — pin.</param>
/// <param name="PinnedPeriodId">Period for `Pinned`; ignored for `Auto`.</param>
/// <param name="Reason">Reason for `Pinned` (mandatory, goes to the audit).</param>
public sealed record CurrentPeriodSettingRequest(
    Ecr.Domain.Enums.CurrentPeriodMode Mode, int? PinnedPeriodId = null, string? Reason = null);

/// <summary>Request to recalculate the whole project (Q-151).</summary>
/// <param name="PeriodKey">Period; <c>null</c> means the full year, all project documents.</param>
/// <remarks>
/// ✎ 07.11 (D-468): the <c>approvalId</c> field is gone — approval of recalculating a closed period was removed
/// (there is one path — Reopen). An old client that still sends it gets the same response: the extra field is ignored.
/// </remarks>
public sealed record ProjectRecalculationRequest(int? PeriodKey);

/// <summary>Request to create a period policy (T6/#37).</summary>
/// <param name="Code">Policy code; must be unique.</param>
/// <param name="OpenOffsetDays">When the period opens relative to its start. May be negative.</param>
/// <param name="GraceOffsetDays">Grace period after the end of the period.</param>
/// <param name="HardCloseOffsetDays">When the period closes finally.</param>
/// <param name="YearGraceOffsetDays">Grace period after the end of the year.</param>
/// <remarks>
/// ✎ debt-1109 x2: like <see cref="UpdatePeriodPolicyRequest"/> — without <c>JsonRequired</c> a body with only <c>code</c>
/// created a policy with zero offsets (201). A missing field is 422 <c>err.ECR-REQ-0422.malformedRequest</c>.
/// </remarks>
public sealed record CreatePeriodPolicyRequest(
    [property: System.Text.Json.Serialization.JsonRequired] string Code,
    [property: System.Text.Json.Serialization.JsonRequired] int OpenOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int GraceOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int HardCloseOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int YearGraceOffsetDays);

/// <summary>Request to change the offsets of an existing period policy (T6/#37).</summary>
/// <param name="OpenOffsetDays">When the period opens relative to its start. May be negative.</param>
/// <param name="GraceOffsetDays">Grace period after the end of the period.</param>
/// <param name="HardCloseOffsetDays">When the period closes finally.</param>
/// <param name="YearGraceOffsetDays">Grace period after the end of the year.</param>
/// <remarks>
/// ⛔ UAT 08.11 (line f/g): without <c>JsonRequired</c> a body of <c>{}</c> or with some of the fields bound to
/// zeros, and PUT silently zeroed the policy offsets (200). Now a missing field is 422
/// <c>err.ECR-REQ-0422.malformedRequest</c> (<c>InvalidModelStateResponseFactory</c>, <c>Program.cs</c>).
/// </remarks>
public sealed record UpdatePeriodPolicyRequest(
    [property: System.Text.Json.Serialization.JsonRequired] int OpenOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int GraceOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int HardCloseOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int YearGraceOffsetDays);

/// <summary>Request to change the site time zone of a project (T6/#52).</summary>
/// <param name="TimeZoneId">New zone — an IANA identifier (<c>Asia/Atyrau</c>).</param>
public sealed record ChangeProjectTimeZoneRequest(string TimeZoneId);

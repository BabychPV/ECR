using Ecr.Application.Common;
using Ecr.Application.Templates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Reporting templates: list, creation, versions.</summary>
/// <remarks>
/// Permission is checked through <c>IAccessDecisionService</c>, not by an attribute with
/// a role name: a role check outside the single decision point is forbidden
/// by architecture rule 7 (`tz/03` §3.3).
/// </remarks>
[ApiController]
[Route("api/v1/templates")]
[Authorize]
public sealed class TemplatesController(
    ListTemplatesHandler list,
    CreateTemplateHandler create,
    ListTemplateVersionsHandler listVersions,
    CreateTemplateVersionHandler createVersion,
    GetTemplateCardHandler card,
    RenameTemplateHandler rename,
    SetTemplateArchivedHandler archive,
    SetTemplateDocumentPolicyHandler documentPolicy) : ControllerBase
{
    /// <summary>Template list. Permission <c>Template.View</c>.</summary>
    /// <remarks>A page, not "everything": no endpoint returns the whole set.</remarks>
    [HttpGet]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.TemplateSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] int limit, [FromQuery] string? cursor, [FromQuery] string? q, CancellationToken ct)
        // The handler checks the permission and the page bounds: the rule must hold
        // regardless of where it was called from.
        => Ok(await list.HandleAsync(new CursorRequest(limit == 0 ? 50 : limit, cursor), q, ct)
            .ConfigureAwait(false));

    /// <summary>Creates a template. Permission <c>Template.Edit</c>.</summary>
    [HttpPost]
    [ProducesResponseType<Contracts.TemplateIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create([FromBody] CreateTemplateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var templateId = await create.HandleAsync(request.Code, request.NameL10n, ct).ConfigureAwait(false);
        return Created($"/api/v1/templates/{templateId}", new Contracts.TemplateIdResponse(templateId));
    }

    /// <summary>
    /// Template card together with the dependents counter. Permission <c>Template.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ The counter travels HERE, not through a separate endpoint. Archiving without it is
    /// a blind decision: "stop offering" looks safe until you
    /// see that the template already has seven projects and four hundred documents.
    /// </remarks>
    [HttpGet("{id:int}")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Card(int id, CancellationToken ct)
        => Ok(await card.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Changes the template name. Permission <c>Template.Edit</c>.</summary>
    /// <remarks>
    /// ⚠ The request deliberately has NO code: it is a business key and immutable. A field that is
    /// accepted and silently ignored is worse than a missing one — it promises an action.
    /// The template model also has no per-language description (there is no column for it in
    /// <c>cfg.Template</c>), so the card edits just the name.
    /// </remarks>
    [HttpPut("{id:int}")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Rename(
        int id, [FromBody] RenameTemplateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await rename.HandleAsync(id, request.NameL10n, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Archives a template: it is no longer offered for new documents.
    /// Permission <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Existing documents keep working — a document stays on its
    /// template version forever (human decision on <c>Q15-05</c>). Repeated archiving is
    /// <c>409 ECR-TMPL-0409</c> from the domain, not from this controller.
    /// </remarks>
    [HttpPost("{id:int}/archive")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Archive(int id, CancellationToken ct)
        => Ok(await archive.HandleAsync(id, archived: true, ct).ConfigureAwait(false));

    /// <summary>Returns an archived template to circulation. Permission <c>Template.Edit</c>.</summary>
    /// <remarks>
    /// ⚠ The action exists so that archiving is not a one-way door: without it
    /// an accidental click would be fixed by a database query bypassing the product.
    /// A template that is already in circulation yields <c>409 ECR-TMPL-0409</c>.
    /// </remarks>
    [HttpPost("{id:int}/restore")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Restore(int id, CancellationToken ct)
        => Ok(await archive.HandleAsync(id, archived: false, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ B151: how many documents of a template are allowed in a project — one or as many as desired. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// Enabling "one document per project" when some project already has several documents of the template is
    /// <c>409 ECR-TMPL-0409</c> (<c>singleDocumentDuplicates</c>) with a list of the visible duplicates.
    /// ✎ P-1129-ACCESS (AC-7): <c>maxDocumentsPerProject</c> — a numeric limit (without both fields — no limit); less than the existing
    /// number of documents in the project — <c>409 ECR-TMPL-0409</c> (<c>documentLimitBelowExisting</c>).
    /// ✎ b14 (D-579): <c>yearEditWindow</c> — "edit window = project year + offset" (not passed — unchanged).
    /// </remarks>
    [HttpPut("{id:int}/document-policy")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetDocumentPolicy(
        int id, [FromBody] SetTemplateDocumentPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await documentPolicy
            .HandleAsync(
                id,
                // ✎ P-1129-ACCESS (AC-7) + access-med AC-5: the rule for parsing the limit fields is in Application (tested).
                Ecr.Application.Templates.TemplateDocumentLimit.FromRequest(
                    request.SingleDocumentPerProject, request.MaxDocumentsPerProject, request.YearEditWindow),
                request.YearEditWindow,
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>Page of template versions. Permission <c>Template.View</c>.</summary>
    /// <remarks>
    /// ⛔ Q-225: previously `new CursorRequest()`, always the default limit of 50,
    /// with no way for the client to pass `cursor` or `limit`. A template
    /// version beyond the 50th was permanently unreachable through this endpoint. The same
    /// pattern as already in <see cref="List"/> nearby.
    /// </remarks>
    [HttpGet("{id:int}/versions")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.TemplateVersionSummary>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListVersions(
        int id, [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await listVersions.HandleAsync(id, new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Versions of SEVERAL templates in ONE call — not one per template.
    /// Permission <c>Template.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ BR-07: the template list (`/admin/templates`) read versions with a SEPARATE
    /// request for EACH row (N+1 on the client) — a performance gap confirmed on 2026-09-25.
    /// Here it is one request for the whole visible list.
    ///
    /// ⚠ Repeated <c>ids=</c>, not comma-separated — the same pattern as already
    /// in <c>GET /api/v1/methodologies?ids=</c> (`RD-06`, the standard ASP.NET
    /// binding for an array in the query string). The route is the literal <c>versions</c>,
    /// not <c>{id:int}</c>, so there is no ambiguity with <see cref="ListVersions"/>
    /// nearby.
    /// </remarks>
    /// <param name="ids">Templates whose versions are of interest.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("versions")]
    [ProducesResponseType<IReadOnlyList<TemplateVersionsForTemplate>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListVersionsForTemplates([FromQuery] int[] ids, CancellationToken ct)
        => Ok(await listVersions.HandleBatchAsync(ids ?? [], ct).ConfigureAwait(false));

    /// <summary>Creates a template version. Permission <c>Template.Edit</c>.</summary>
    /// <remarks><c>CloneFromVersionId</c> requests cloning instead of an empty version.</remarks>
    [HttpPost("{id:int}/versions")]
    [ProducesResponseType<Contracts.VersionIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateVersion(
        int id, [FromBody] CreateTemplateVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var versionId = await createVersion
            .HandleAsync(id, request.VersionNumber, request.CloneFromVersionId, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/template-versions/{versionId}", new Contracts.VersionIdResponse(versionId));
    }
}

/// <summary>Request to create a template.</summary>
/// <param name="Code">Template code, unique in the system.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
public sealed record CreateTemplateRequest(string Code, IReadOnlyDictionary<string, string> NameL10n);

/// <summary>Request to change a template name.</summary>
/// <param name="NameL10n">Name in the catalog languages; at least one non-empty.</param>
public sealed record RenameTemplateRequest(IReadOnlyDictionary<string, string> NameL10n);

/// <summary>✎ B151 / P-1129-ACCESS (AC-7): request for the template's documents-per-project limit.</summary>
/// <param name="SingleDocumentPerProject">
/// ⚠ DEPRECATED (one more release): <c>true</c> — one template document per project; <c>false</c> — no limit. Applies only when
/// <paramref name="MaxDocumentsPerProject"/> is not passed.
/// </param>
/// <param name="YearEditWindow">
/// ✎ b14 (D-579): <c>true</c> — annual data is edited in the "project year + offset" window; <c>false</c> — by period state;
/// <c>null</c> (not passed) — unchanged.
/// </param>
/// <param name="MaxDocumentsPerProject">Limit ≥ 1; <c>null</c> (not passed, together with the boolean) — no limit.</param>
public sealed record SetTemplateDocumentPolicyRequest(
    bool? SingleDocumentPerProject = null, bool? YearEditWindow = null, int? MaxDocumentsPerProject = null);

/// <summary>Request to create a template version.</summary>
/// <param name="VersionNumber">Number of the new version.</param>
/// <param name="CloneFromVersionId">Source version; <c>null</c> — an empty version.</param>
public sealed record CreateTemplateVersionRequest(string VersionNumber, int? CloneFromVersionId);

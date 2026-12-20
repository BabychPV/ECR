using System.Text.Json;
using Ecr.Application.Localization;
using Ecr.Application.Templates;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>Operations on a template version: clone, publish, diff, structure.</summary>
[ApiController]
[Route("api/v1/template-versions/{id:int}")]
[Authorize]
public sealed class TemplateVersionsController(
    CloneTemplateVersionHandler clone,
    PublishTemplateVersionHandler publish,
    DiffTemplateVersionsHandler diff,
    PatchPresentationHandler patchPresentation,
    ReplaceHeaderGroupsHandler replaceHeaderGroups,
    GetTemplateStructureHandler structure,
    GetAccessMatrixHandler accessMatrix,
    ListTableRelationsHandler listRelations,
    SaveTableRelationHandler saveRelation,
    DeleteTableRelationHandler deleteRelation,
    SaveSheetDefHandler saveSheet,
    DeleteSheetDefHandler deleteSheet,
    SaveTableDefHandler saveTable,
    DeleteTableDefHandler deleteTable,
    SaveTableRowExclusionHandler saveRowExclusion,
    SaveColumnDefHandler saveColumn,
    SaveColumnDefsBatchHandler saveColumns,
    GetColumnDefHandler getColumn,
    DeleteColumnDefHandler deleteColumn,
    GetHeaderFieldDefsHandler headerFields,
    SaveHeaderFieldDefHandler saveHeaderField,
    SaveStyleDefHandler saveStyle,
    ListStyleDefsHandler listStyles,
    SaveRowDefHandler saveRow,
    DeleteRowDefHandler deleteRow,
    SaveFormulaDefHandler saveFormula,
    DeleteFormulaDefHandler deleteFormula,
    SaveValidationRuleHandler saveValidationRule,
    ListValidationRulesHandler listValidationRules,
    DeleteValidationRuleHandler deleteValidationRule,
    CreatePeriodAccessRuleHandler createPeriodAccessRule,
    SavePeriodAccessRuleHandler savePeriodAccessRule,
    DeletePeriodAccessRuleHandler deletePeriodAccessRule,
    DiscardTemplateVersionHandler discard,
    SetTemplateLayoutHandler setLayout,
    SetTemplateWorkflowModeHandler setWorkflowMode,
    MonthInputAliasesHandler monthInputAliases,
    Ecr.Api.Auth.CurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// ✎ LAND-YEAR L0b: aliases of the version's methodology monthly inputs (<c>cfg.MonthInputAlias</c>). Permission
    /// <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("month-input-aliases")]
    [ProducesResponseType<MonthInputAliasesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MonthInputAliasesDto>> GetMonthInputAliases(int id, CancellationToken ct)
        => Ok(await monthInputAliases.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ LAND-YEAR L0b (ADR-B74 Q3): replaces the WHOLE set of methodology monthly input aliases of a draft. Permission
    /// <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="request">The full new set (empty — remove all).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// A published/deprecated version — <c>409 ECR-TMPL-0409</c>. The set is checked by the publication rules: the target is a live
    /// monthly column of the same table with the same month, the name does not match a column code, the version is
    /// <c>YearWithMonthColumns</c>, the table is <c>MonthsInColumns</c>; an unknown address or a duplicate — also. Any defect —
    /// <c>422 ECR-TMPL-0422</c> (<c>monthInputAliasInvalid</c>), nothing is written.
    /// </remarks>
    [HttpPut("month-input-aliases")]
    [ProducesResponseType<MonthInputAliasesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MonthInputAliasesDto>> ReplaceMonthInputAliases(
        int id, [FromBody] ReplaceMonthInputAliasesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await monthInputAliases.ReplaceAsync(id, request.Items ?? [], ct).ConfigureAwait(false));
    }

    /// <summary>
    /// D-474: sets the draft layout — a document copy per month or per year with months in columns.
    /// Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="request">New layout.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// A published version rejects the edit (<c>ECR-TMPL-0409</c>); a version with documents —
    /// <c>ECR-SCHM-0409</c>: the layout determines which period a cell belongs to.
    /// </remarks>
    [HttpPut("layout")]
    [ProducesResponseType<TemplateLayoutDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TemplateLayoutDto>> SetLayout(
        int id, [FromBody] SetTemplateLayoutRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setLayout.HandleAsync(id, request.Layout, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ B75: sets the approval mode of a draft — with submission and approval (<c>SubmitApprove</c>) or without them
    /// (<c>None</c>: values are immediately available to reporting, submission/approval/recall — <c>422 workflowDisabled</c>).
    /// Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="request">New mode.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// A published version rejects the edit (<c>ECR-TMPL-0409</c>); a version with documents — <c>ECR-SCHM-0409</c>;
    /// <c>None</c> for a version with its own approval route — <c>ECR-TMPL-0422</c> (<c>workflowModeHasRoute</c>).
    /// </remarks>
    [HttpPut("workflow-mode")]
    [ProducesResponseType<TemplateWorkflowModeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TemplateWorkflowModeDto>> SetWorkflowMode(
        int id, [FromBody] SetTemplateWorkflowModeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setWorkflowMode.HandleAsync(id, request.WorkflowMode, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Discards an unfinished draft together with its structure. Permission <c>Template.Publish</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Only a <c>Draft</c> that nothing outside its configuration references (project, document,
    /// approval route, mapping, methodology input, a clone of it) — otherwise <c>409 ECR-TMPL-0409</c> with
    /// the list of usages. A published version is not deleted but taken out of circulation (<c>deprecate</c>).
    /// Sheets, tables, columns, rows, formulas, rules, styles, header fields and resource grants
    /// are deleted in one transaction together with a record in the security journal.
    /// </remarks>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Discard(int id, CancellationToken ct)
    {
        await discard.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Clones a version. Permission <c>Template.Edit</c>.</summary>
    [HttpPost("clone")]
    [ProducesResponseType<Contracts.VersionIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Clone(
        int id, [FromBody] CloneVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var versionId = await clone
            .CloneAsync(id, request.NewVersion, UserId, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/template-versions/{versionId}", new Contracts.VersionIdResponse(versionId));
    }

    /// <summary>
    /// Publishes a version. Permission <c>Template.Publish</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="request">Reason for publication.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// After publication the structure is immutable: a DB trigger rejects a structural
    /// <c>UPDATE</c> and lets a presentational one through. A cycle in the formula graph is an error of
    /// **publication** (<c>ECR-TMPL-4221</c>), not of runtime (FR-9.4).
    ///
    /// ⛔ The reason is mandatory — the same pattern as <c>PublishMethodologyRequest.ChangeReason</c>
    /// (`FR-14.7`, `MethodologiesController`) and the neighbouring <see cref="DeprecateVersionRequest"/>
    /// below: before this the field did not exist at all, and the publication journal carried
    /// the literal <c>"Publish"</c> — a string that LOOKS like a reason but is not one,
    /// and identical for every publication without exception. A year later "Publish" in
    /// the journal does not answer the question "why exactly was this version put into circulation".
    /// </remarks>
    [HttpPost("publish")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Publish(
        int id, [FromBody] PublishVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // A cycle in the formula graph, unresolved references, incompatible units and
        // an empty reason are PUBLICATION errors, and the handler throws them.
        // The controller only passes through.
        await publish.PublishAsync(id, UserId, request.Reason, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Takes a version out of circulation. Permission <c>Template.Publish</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ A rollback (<c>FR-7.8</c>) is a transition to <c>Deprecated</c>, NOT
    /// a deletion: projects, submitted forms, snapshots and the
    /// audit reference the version. The state existed since Stage 1 and was unreachable — nobody
    /// could move a version into it, i.e. a rollback was impossible in
    /// principle, and the only "rollback" left was deletion.
    /// </remarks>
    /// <param name="id">Version.</param>
    /// <param name="request">Reason for the rollback.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("deprecate")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Deprecate(
        int id, [FromBody] DeprecateVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await publish.DeprecateAsync(id, UserId, request.Reason, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Diff of two versions. Permission <c>Template.View</c>.</summary>
    /// <remarks>Matching by identity (<c>Code</c>, <c>RowKey</c>), not by position.</remarks>
    [HttpGet("diff/{otherId:int}")]
    [ProducesResponseType<TemplateDiffDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<TemplateDiffDto>> Diff(int id, int otherId, CancellationToken ct)
        => await diff.HandleAsync(id, otherId, ct).ConfigureAwait(false);

    /// <summary>
    /// Patch of the presentation layer of a published version. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// The only change allowed after publication. Increments
    /// <c>PresentationRevision</c> in a single statement with <c>OUTPUT</c> (R-B7) —
    /// which is why the cache key <c>v{id}:r{rev}</c> needs no invalidation.
    /// </remarks>
    [HttpPatch("presentation")]
    // ⛔ The response type is declared EXPLICITLY, and the body is a named record, not an
    // anonymous object. Otherwise the OpenAPI schema is left with an empty 200,
    // there is nothing to generate a client type from, and the client describes the response
    // with a handwritten interface — with an error in a field name that nobody
    // will notice (`A7-16`, `A7-32`).
    [ProducesResponseType<PresentationRevisionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    // `expectedPresentationRevision` — the bulk edit "Edit selected…" (PERMITES §3): the revision the client saw;
    // a different one — 409 `ECR-TMPL-0409` `presentationRevisionConflict`, nothing changed. Without the parameter — as before.
    public async Task<IActionResult> PatchPresentation(
        int id, [FromBody] JsonElement patch, [FromQuery] int? expectedPresentationRevision, CancellationToken ct)
    {
        var revision = await patchPresentation
            .PatchAsync(id, patch.GetRawText(), UserId, expectedPresentationRevision, ct)
            .ConfigureAwait(false);

        // A new revision is a new cache key v{id}:r{rev}. The client must
        // receive it, otherwise it will keep asking for the structure by the old key.
        return Ok(new PresentationRevisionResponse(revision));
    }

    /// <summary>
    /// Replaces the WHOLE tree of column header groups of a table (up to 3 levels). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// A presentational operation: works on a published version too, raises <c>PresentationRevision</c>.
    /// Groups are matched by code; removed groups release their columns. A group's columns must be adjacent by
    /// <c>Ordinal</c> (<c>ECR-TMPL-4229</c>). Assigning a column to a group is the ordinary field <c>ColumnDef.HeaderGroupId</c>
    /// in <c>PATCH …/presentation</c>.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/header-groups")]
    [ProducesResponseType<ReplaceHeaderGroupsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReplaceHeaderGroupsResponse>> ReplaceHeaderGroups(
        int id, int tableId, [FromBody] ReplaceHeaderGroupsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await replaceHeaderGroups
            .HandleAsync(id, tableId, request.Groups, UserId, ct)
            .ConfigureAwait(false);

        return Ok(new ReplaceHeaderGroupsResponse(result.PresentationRevision, result.Groups));
    }

    /// <summary>Version structure for the client. Permission <c>Template.View</c>.</summary>
    /// <remarks>
    /// Cached by the key <c>v{id}:r{rev}</c> (FR-2.5, <c>D-16</c>) — but
    /// only for a PUBLISHED version; returned with an <c>ETag</c>.
    /// </remarks>
    [HttpGet("structure")]
    [ProducesResponseType<TemplateStructureDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    public async Task<ActionResult<TemplateStructureDto>> Structure(int id, CancellationToken ct)
    {
        var dto = await structure.HandleAsync(id, ct).ConfigureAwait(false);

        // ⛔ `D-16` says "a published version is structurally immutable" — and that is exactly
        // why caching by `PresentationRevision` is safe: it is raised
        // on EVERY change a published version can undergo at all. But
        // `W5` added structural edits of a DRAFT (`PUT …/sheets`,
        // `…/tables`, `…/columns`…) — they do NOT raise `PresentationRevision`
        // (this is not a presentational edit), so the draft's `ETag` stays
        // "valid" for the client although the structure behind it is already different. Found
        // by a live run (`W5.9`): a sheet just added via `PUT` disappeared
        // from the very next `GET` — a 304 returned the old body out of trust in the ETag,
        // which the structural write did not change. The cache is valid only where the `D-16`
        // invariant is still true — on a published version.
        if (!dto.IsEditable)
        {
            var etag = $"\"v{dto.TemplateVersionId}:r{dto.PresentationRevision}\"";
            Response.Headers[HeaderNames.ETag] = etag;

            if (UiStringResolver.IsNotModified(Request.Headers[HeaderNames.IfNoneMatch], etag))
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }
        }

        return dto;
    }

    /// <summary>
    /// The <c>period × sheet</c> access matrix for the builder. Permission <c>Template.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ It is built by the same calculator as access in a document
    /// (<c>FR-2.18</c>): a second implementation "for viewing" would show not what
    /// the system actually does, and the view would stop catching an error in
    /// the rules — i.e. it would do exactly the opposite of what it exists for.
    /// </remarks>
    [HttpGet("access-matrix")]
    [ProducesResponseType<AccessMatrixDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AccessMatrixDto>> AccessMatrix(int id, CancellationToken ct)
        => await accessMatrix.HandleAsync(id, ct).ConfigureAwait(false);

    /// <summary>
    /// Relations between version tables. Permission <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ An empty list is a legitimate response: the mechanism is optional
    /// (<c>FR-2.12</c>), and a template without any relation works the same.
    ///
    /// ⛔ That is exactly why the response is an envelope with <c>isEditable</c>, not a bare array:
    /// with an empty list an array says nothing about the version state, and the client
    /// would show a "new relation" button on a published version, where the server
    /// will refuse anyway.
    /// </remarks>
    [HttpGet("relations")]
    [ProducesResponseType<TableRelationsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TableRelationsDto>> Relations(
        int id, CancellationToken ct)
        => Ok(await listRelations.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Writes a relation between draft tables. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Relation code.</param>
    /// <param name="request">Relation settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ This is <c>FR-2.13</c> itself: relations are configured on the web, not in configs
    /// or code. That is why the route exists separately from the presentation patch — the latter deliberately
    /// rejects everything structural, and a relation is structural.
    ///
    /// ⚠ <c>PUT</c> by code: creation and change are the same action, because the address is set by
    /// the caller (<c>D2-147</c>). The version state is checked by the domain, not by this action:
    /// a published one rejects the edit itself (<c>ECR-TMPL-0409</c>, <c>FR-7.1</c>).
    /// </remarks>
    [HttpPut("relations/{code}")]
    [ProducesResponseType<TableRelationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TableRelationDto>> SaveRelation(
        int id, string code, [FromBody] SaveTableRelationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveRelation
            .HandleAsync(
                id,
                code,
                new SaveTableRelationCommand(
                    request.SourceTableDefId,
                    request.TargetTableDefId,
                    request.RelationKind,
                    request.MatchJson,
                    request.MapJson,
                    request.OnSourceChange,
                    request.IsActive),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Removes a relation from a draft. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Relation code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("relations/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRelation(int id, string code, CancellationToken ct)
    {
        await deleteRelation.HandleAsync(id, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Writes a draft sheet. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Sheet code.</param>
    /// <param name="request">Sheet settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The first vertical slice of authoring template structure through the API
    /// (`FR-2.1`..`FR-2.5`): before this a sheet, table, column or row
    /// was created only by the offline test data generator.
    ///
    /// ⚠ <c>PUT</c> by code — the same form as <c>relations/{code}</c>
    /// above: creation and change are one action, because the address is set by the caller
    /// (<c>D2-147</c>). The version state is checked by the domain: a published one rejects
    /// the edit itself (<c>ECR-TMPL-0409</c>, <c>FR-7.1</c>).
    /// </remarks>
    [HttpPut("sheets/{code}")]
    [ProducesResponseType<SheetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SheetDto>> SaveSheet(
        int id, string code, [FromBody] SaveSheetDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveSheet
            .HandleAsync(
                id,
                code,
                new SaveSheetDefCommand(
                    request.NameL10n, request.Ordinal, request.SheetGroup,
                    request.IsMandatory, request.IsVisible, request.IsCopyable),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Removes a sheet from a draft (softly, <c>FR-7.6</c>). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Sheet code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("sheets/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteSheet(int id, string code, CancellationToken ct)
    {
        await deleteSheet.HandleAsync(id, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Writes a table on a draft sheet. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="sheetCode">Code of the sheet the table belongs to.</param>
    /// <param name="code">Table code.</param>
    /// <param name="request">Table settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The second vertical slice of authoring template structure through the API
    /// (<c>W5.1</c>), the same pattern as <c>sheets/{code}</c> above
    /// (<c>W5.0</c>).
    ///
    /// ⚠ A table is addressed by TWO codes — <c>{sheetCode}/tables/{code}</c>,
    /// not by a bare version code like a sheet: a table code is unique only within
    /// its sheet (<see cref="Ecr.Domain.Entities.Configuration.SheetDef.AddTable"/>),
    /// so without the sheet code in the address two tables with the same code on different
    /// sheets would be indistinguishable by route. The parent — the sheet — is addressed
    /// by its code, not its identifier, for the same reason as the sheet itself
    /// in `sheets/{code}`: the address is set by the caller (<c>D2-147</c>), and
    /// the sheet identifier is unknown to the client until the structure is first read.
    ///
    /// ⚠ <c>PUT</c> by code: creation and change are one idempotent action. The version
    /// state is checked by the domain: a published one rejects the edit itself
    /// (<c>ECR-TMPL-0409</c>, <c>FR-7.1</c>).
    /// </remarks>
    [HttpPut("sheets/{sheetCode}/tables/{code}")]
    [ProducesResponseType<TableDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TableDto>> SaveTable(
        int id, string sheetCode, string code, [FromBody] SaveTableDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveTable
            .HandleAsync(
                id,
                sheetCode,
                code,
                new SaveTableDefCommand(
                    request.NameL10n, request.Ordinal, request.LayoutKind, request.RowMode,
                    request.MaxDynamicRows),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ R3 row-active-condition F2 (AC-1): the table rule "Rows excluded when" in a DRAFT template version — the status column,
    /// the values at which a row counts, "empty = does not count", "status is mandatory". Permission <c>Template.Edit</c>.
    /// A published version — 409 <c>ECR-TMPL-0409</c> (change by a new version, AC-4).
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="sheetCode">Sheet code.</param>
    /// <param name="code">Table code.</param>
    /// <param name="request">Rule; <c>statusColumnCode = null</c> — remove.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("sheets/{sheetCode}/tables/{code}/row-exclusion")]
    [ProducesResponseType<TableRowExclusionStateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TableRowExclusionStateDto>> SaveTableRowExclusion(
        int id, string sheetCode, string code, [FromBody] SaveTableRowExclusionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var saved = await saveRowExclusion
            .HandleAsync(
                id, sheetCode, code,
                new SaveTableRowExclusionCommand(
                    request.StatusColumnCode, request.CountedEntryIds, request.EmptyIsExcluded, request.StatusRequired),
                ct)
            .ConfigureAwait(false);
        return Ok(new TableRowExclusionStateDto(saved));
    }

    /// <summary>
    /// Writes a column or row formula of a draft (<c>W5.3</c>). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableDefId">Table that owns the target.</param>
    /// <param name="scope"><c>column</c> or <c>row</c> — constrained by the route below.</param>
    /// <param name="target"><c>ColumnDefId</c> as a number for <c>column</c>; <c>RowKey</c> as text for <c>row</c>.</param>
    /// <param name="request">Expression and dialect.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The address is <c>(tableDefId, scope, target)</c>, not a code: <c>FormulaDef</c>
    /// has no identity of its own apart from the column or row it computes
    /// (see <c>FormulaDefHandlers.cs</c>).
    ///
    /// ⛔ <c>target</c> means DIFFERENT things depending on <c>scope</c>, deliberately:
    /// for <c>column</c> it is the numeric <c>ColumnDefId</c> already assigned by the server
    /// (the same as <c>TemplateColumnDto.Id</c>), and for
    /// <c>row</c> — the <c>RowKey</c> AS TEXT. <c>RowDef.Id</c> does not work as an
    /// address: the version structure (<c>TemplateRowDto</c>) does not show the client
    /// a numeric row identifier at all, only <c>RowKey</c> — addressing
    /// through <c>Id</c> would make this branch callable only from Swagger. Since
    /// <c>RowKey</c> is unique only WITHIN A TABLE (a business key, not a
    /// surrogate), the table is named in the address explicitly — the same
    /// <c>tableDefId</c> segment as for a column, for the sake of one address form for both
    /// scopes.
    ///
    /// ⚠ <c>PUT</c> — the same form as <c>sheets/{code}</c>: creation and
    /// change are one action, because the address is set by the caller, not the server (<c>D2-147</c>).
    /// </remarks>
    [HttpPut("tables/{tableDefId:int}/formulas/{scope:regex(^(column|row)$)}/{target}")]
    [ProducesResponseType<FormulaDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<FormulaDto>> SaveFormula(
        int id, int tableDefId, string scope, string target,
        [FromBody] SaveFormulaDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveFormula
            .HandleAsync(
                id,
                tableDefId,
                ParseFormulaScope(scope),
                target,
                new SaveFormulaDefCommand(request.Dialect, request.Expression),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Writes the formula of ONE cell of a draft version's table (scope
    /// <c>Cell</c>, D1). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableDefId">Table that owns the cell.</param>
    /// <param name="rowKey"><c>RowKey</c> of the cell's row (as text).</param>
    /// <param name="columnDefId">Numeric <c>ColumnDefId</c> of the cell's column.</param>
    /// <param name="request">Expression and dialect.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A separate route, not one more <c>{scope}</c> value: a cell address is
    /// a PAIR (row, column), and the single <c>{target}</c> segment cannot hold it without
    /// concatenation that would have to be parsed back. The cell's column must be
    /// computed (<c>ECR-TMPL-4227</c>, as for <c>column</c>); an overlap with a
    /// column or row formula of the same cell is rejected by PUBLICATION (V-03).
    /// </remarks>
    [HttpPut("tables/{tableDefId:int}/formulas/cell/{rowKey}/{columnDefId:int}")]
    [ProducesResponseType<FormulaDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<FormulaDto>> SaveCellFormula(
        int id, int tableDefId, string rowKey, int columnDefId,
        [FromBody] SaveFormulaDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveFormula
            .HandleAsync(
                id,
                tableDefId,
                Ecr.Domain.Enums.FormulaScope.Cell,
                rowKey,
                new SaveFormulaDefCommand(request.Dialect, request.Expression),
                ct,
                columnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ConfigureAwait(false));
    }

    /// <summary>
    /// The full content of one column — what the <c>PUT</c> below accepts and returns.
    /// Permission <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Template version.</param>
    /// <param name="tableId">Table that owns the column.</param>
    /// <param name="code">Column code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ X-02: the column edit form opens from this response, not from the
    /// poor column description in <c>GET …/structure</c>. Otherwise the <c>PUT</c> (full
    /// replacement) wiped the column's precision, unit, reference list, default value and
    /// style on every re-save.
    /// </remarks>
    [HttpGet("tables/{tableId:int}/columns/{code}")]
    [ProducesResponseType<ColumnDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ColumnDefDto>> GetColumn(
        int id, int tableId, string code, CancellationToken ct)
        => Ok(await getColumn.HandleAsync(id, tableId, code, ct).ConfigureAwait(false));

    /// <summary>
    /// Writes a draft table column. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableId">Table that owns the column.</param>
    /// <param name="code">Column code.</param>
    /// <param name="request">Column settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The second vertical slice of authoring template structure through the API
    /// (`W5.2`, modelled on <c>sheets/{code}</c> above, `W5.0`).
    ///
    /// ⚠ A table is addressed by the numeric <c>tableId</c>, not by a pair of sheet
    /// and table codes — the same form as <c>SaveTableRelationRequest</c>
    /// above (<c>SourceTableDefId</c>/<c>TargetTableDefId</c>): the client already has
    /// <c>TableDto.Id</c> from the previous <c>GET …/structure</c>.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/columns/{code}")]
    [ProducesResponseType<ColumnDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ColumnDefDto>> SaveColumn(
        int id, int tableId, string code, [FromBody] SaveColumnDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveColumn
            .HandleAsync(
                id,
                tableId,
                code,
                new SaveColumnDefCommand(
                    request.HeaderL10n, request.Ordinal, request.DataType,
                    request.IsRequired, request.IsReadOnly, request.IsHidden,
                    request.Precision, request.Scale,
                    request.DefaultValue, request.DisplayFormat, request.StyleId,
                    request.LookupRegistryDefId, request.LookupFilter, request.UnitId, request.WidthPx,
                    request.IsMonthColumn, request.MonthNumber),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Writes a batch of draft table columns in one request and one transaction. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableId">Table that owns the columns.</param>
    /// <param name="request">Batch columns: code and settings, as in <c>PUT …/columns/{code}</c>; up to 500.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ G13 (Land): writing 5000 template columns one by one took hours — every <c>PUT</c> reads the whole
    /// version structure. Here it is read once; the checks are the same as in a single <c>PUT</c>, and run BEFORE the write:
    /// the batch is applied entirely or changes nothing. Create or change — by code, as in a single write.
    /// The response — the columns in request order.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/columns")]
    [ProducesResponseType<IReadOnlyList<ColumnDefDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IReadOnlyList<ColumnDefDto>>> SaveColumns(
        int id, int tableId, [FromBody] SaveColumnsBatchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var items = (request.Columns ?? [])
            .Select(c => new SaveColumnDefItem(
                c.Code,
                new SaveColumnDefCommand(
                    c.HeaderL10n, c.Ordinal, c.DataType,
                    c.IsRequired, c.IsReadOnly, c.IsHidden,
                    c.Precision, c.Scale,
                    c.DefaultValue, c.DisplayFormat, c.StyleId,
                    c.LookupRegistryDefId, c.LookupFilter, c.UnitId, c.WidthPx,
                    c.IsMonthColumn, c.MonthNumber)))
            .ToList();

        return Ok(await saveColumns.HandleAsync(id, tableId, items, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Removes a table from a draft sheet (softly, <c>FR-7.6</c>). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="sheetCode">Code of the sheet the table belongs to.</param>
    /// <param name="code">Table code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("sheets/{sheetCode}/tables/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteTable(int id, string sheetCode, string code, CancellationToken ct)
    {
        await deleteTable.HandleAsync(id, sheetCode, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Removes a column from a draft (softly, <c>FR-7.6</c>). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableId">Table that owns the column.</param>
    /// <param name="code">Column code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("tables/{tableId:int}/columns/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteColumn(int id, int tableId, string code, CancellationToken ct)
    {
        await deleteColumn.HandleAsync(id, tableId, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Header fields of the version's document — a whole-document level, not a table level.
    /// Permission <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("header-fields")]
    [ProducesResponseType<IReadOnlyList<HeaderFieldDefDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<HeaderFieldDefDto>>> GetHeaderFields(int id, CancellationToken ct)
        => Ok(await headerFields.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates or changes a document header field of a draft version. Permission
    /// <c>Template.Edit</c>. The same draft→publish path as <c>PUT …/columns/{code}</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Field code.</param>
    /// <param name="request">Field settings.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("header-fields/{code}")]
    [ProducesResponseType<HeaderFieldDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<HeaderFieldDefDto>> SaveHeaderField(
        int id, string code, [FromBody] SaveHeaderFieldDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveHeaderField
            .HandleAsync(
                id,
                code,
                new SaveHeaderFieldDefCommand(
                    request.LabelL10n, request.Ordinal, request.DataType,
                    request.IsRequired, request.LookupRegistryDefId),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// List of version styles — for choosing an existing style while
    /// designing a template. Permission <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Directive registry-lookup / cell-style, Part B (PR B1).
    /// </remarks>
    [HttpGet("styles")]
    [ProducesResponseType<IReadOnlyList<StyleDefDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<StyleDefDto>>> ListStyles(int id, CancellationToken ct)
        => Ok(await listStyles.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Writes a draft version style (creates or changes by code). Permission
    /// <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="code">Style code.</param>
    /// <param name="request">Formatting.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Directive registry-lookup / cell-style, Part B (PR B1): CRUD
    /// of a style of which there was none before — the model and the consumer
    /// (`StyleMapper.cs`) already existed.
    /// </remarks>
    [HttpPut("styles/{code}")]
    [ProducesResponseType<StyleDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<StyleDefDto>> SaveStyle(
        int id, string code, [FromBody] SaveStyleDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveStyle
            .HandleAsync(
                id,
                code,
                new SaveStyleDefCommand(
                    request.FontName, request.FontSize, request.IsBold, request.IsItalic,
                    request.ForegroundArgb, request.BackgroundArgb, request.BorderJson,
                    request.HorizontalAlign, request.VerticalAlign, request.WrapText, request.NumberFormat),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Writes a fixed-table row of a draft. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableId">Table that owns the row.</param>
    /// <param name="code">Row key.</param>
    /// <param name="request">Row settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The third vertical slice of authoring template structure through the API
    /// (`W5.2`). A row and a column are siblings under the same table, so
    /// they are addressed the same way: <c>tables/{tableId}</c>, not by table code.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/rows/{code}")]
    [ProducesResponseType<RowDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RowDefDto>> SaveRow(
        int id, int tableId, string code, [FromBody] SaveRowDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveRow
            .HandleAsync(
                id,
                tableId,
                code,
                new SaveRowDefCommand(
                    request.LabelL10n, request.Ordinal, request.RowKind,
                    request.ParentRowKey, request.IsReadOnly, request.StyleId, request.CellDefaults,
                    request.ExportName, request.ExportAliases, request.CalculationRole),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Removes a row from a draft (softly, <c>FR-7.6</c>). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableId">Table that owns the row.</param>
    /// <param name="code">Row key.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("tables/{tableId:int}/rows/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRow(int id, int tableId, string code, CancellationToken ct)
    {
        await deleteRow.HandleAsync(id, tableId, code, ct).ConfigureAwait(false);

        return NoContent();
    }
    /// <summary>
    /// Removes a formula from a draft (softly, <c>FR-7.6</c>). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableDefId">Table that owns the target.</param>
    /// <param name="scope"><c>column</c> or <c>row</c>.</param>
    /// <param name="target"><c>ColumnDefId</c> as a number for <c>column</c>; <c>RowKey</c> as text for <c>row</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("tables/{tableDefId:int}/formulas/{scope:regex(^(column|row)$)}/{target}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteFormula(
        int id, int tableDefId, string scope, string target, CancellationToken ct)
    {
        await deleteFormula
            .HandleAsync(id, tableDefId, ParseFormulaScope(scope), target, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Removes a cell formula from a draft (softly, <c>FR-7.6</c>). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableDefId">Table that owns the cell.</param>
    /// <param name="rowKey"><c>RowKey</c> of the cell's row.</param>
    /// <param name="columnDefId">Numeric <c>ColumnDefId</c> of the cell's column.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("tables/{tableDefId:int}/formulas/cell/{rowKey}/{columnDefId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteCellFormula(
        int id, int tableDefId, string rowKey, int columnDefId, CancellationToken ct)
    {
        await deleteFormula
            .HandleAsync(
                id, tableDefId, Ecr.Domain.Enums.FormulaScope.Cell, rowKey, ct,
                columnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Parses a route segment into a formula scope.</summary>
    /// <remarks>
    /// ⚠ A safeguard in case the route constraint (<c>regex</c>) is ever
    /// loosened: without it an unknown value would fall through the switch silently.
    /// </remarks>
    private static Ecr.Domain.Enums.FormulaScope ParseFormulaScope(string scope) => scope switch
    {
        "column" => Ecr.Domain.Enums.FormulaScope.Column,
        "row" => Ecr.Domain.Enums.FormulaScope.Row,
        _ => throw new Application.Errors.BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Невідома область формули «{scope}»: очікується column або row.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.formulaScopeInvalid",
                ["scope"] = scope,
            }),
    };

    /// <summary>
    /// Validation rules of a table. Permission <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Template version.</param>
    /// <param name="tableId">Table.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ X-15: without this list the dialog deleted a rule by a code typed from memory,
    /// which the screen never showed anywhere.
    /// </remarks>
    [HttpGet("tables/{tableId:int}/validation-rules")]
    [ProducesResponseType<IReadOnlyList<ValidationRuleDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ValidationRuleDto>>> ListValidationRules(
        int id, int tableId, CancellationToken ct)
        => Ok(await listValidationRules.HandleAsync(id, tableId, ct).ConfigureAwait(false));

    /// <summary>
    /// Writes a validation rule of a draft table. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableId">Table that owns the rule.</param>
    /// <param name="code">Rule code; unique within the table.</param>
    /// <param name="request">Rule settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Nested under the TABLE (<c>tables/{tableId}</c>), not under a sheet or version:
    /// the entity itself is addressed by the table
    /// (<c>UQ_ValidationRule</c> on <c>(TableDefId, Code)</c>), and the same code
    /// in different tables of a version means different rules. <c>PUT</c> by code — the same
    /// form as <c>sheets/{code}</c> above (<c>D2-147</c>).
    /// </remarks>
    [HttpPut("tables/{tableId:int}/validation-rules/{code}")]
    [ProducesResponseType<ValidationRuleDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ValidationRuleDto>> SaveValidationRule(
        int id, int tableId, string code, [FromBody] SaveValidationRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveValidationRule
            .HandleAsync(
                id,
                tableId,
                code,
                new SaveValidationRuleCommand(
                    request.Severity, request.Scope, request.Expression, request.MessageL10n,
                    request.ColumnDefId, request.IsActive),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Removes a validation rule from a draft table (physically). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="tableId">Table that owns the rule.</param>
    /// <param name="code">Rule code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("tables/{tableId:int}/validation-rules/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteValidationRule(int id, int tableId, string code, CancellationToken ct)
    {
        await deleteValidationRule.HandleAsync(id, tableId, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Creates a new period access rule of a draft. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="request">Rule kind and settings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ <c>POST</c>, NOT <c>PUT</c> by code, unlike
    /// <c>sheets/{code}</c> and <c>validation-rules/{code}</c> above:
    /// <c>PeriodAccessRuleDef</c> has no <c>Code</c> field and no
    /// unique index (only <c>CK_PAR_Target</c>/<c>CK_PAR_Range</c>/
    /// <c>CK_PAR_Kind</c>) — the only address the entity has is its <c>Id</c>,
    /// assigned by the database only AFTER creation. In more detail —
    /// <c>PeriodAccessRuleHandlers.cs</c>.
    /// </remarks>
    [HttpPost("period-access-rules")]
    [ProducesResponseType<PeriodAccessRuleDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PeriodAccessRuleDto>> CreatePeriodAccessRule(
        int id, [FromBody] SavePeriodAccessRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await createPeriodAccessRule
            .HandleAsync(
                id,
                new CreatePeriodAccessRuleCommand(
                    request.RuleKind, request.OnOutOfWindow, request.SheetDefId, request.TableDefId,
                    request.RoleId, request.RowKind, request.FromSequence, request.ToSequence,
                    request.SourceColumnDefId, request.RelativeOffset, request.ConditionExpr),
                ct)
            .ConfigureAwait(false);

        return Created(
            $"/api/v1/template-versions/{id}/period-access-rules/{created.Id}", created);
    }

    /// <summary>
    /// Changes an existing period access rule. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="ruleId">Rule.</param>
    /// <param name="request">New binding and behaviour.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ <c>PUT</c> by <c>id</c>, not by code: <c>id</c> is the only address the
    /// rule has AFTER creation. The rule kind (<see cref="Ecr.Domain.Enums.PeriodAccessRuleKind"/>)
    /// and its specific parameter are not edited here — see
    /// <c>PeriodAccessRuleHandlers.cs</c>.
    /// </remarks>
    [HttpPut("period-access-rules/{ruleId:int}")]
    [ProducesResponseType<PeriodAccessRuleDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PeriodAccessRuleDto>> SavePeriodAccessRule(
        int id, int ruleId, [FromBody] UpdatePeriodAccessRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await savePeriodAccessRule
            .HandleAsync(
                id,
                ruleId,
                new UpdatePeriodAccessRuleCommand(
                    request.OnOutOfWindow, request.SheetDefId, request.TableDefId, request.RoleId,
                    request.RowKind),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Removes a period access rule (physically). Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Draft version.</param>
    /// <param name="ruleId">Rule.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("period-access-rules/{ruleId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeletePeriodAccessRule(int id, int ruleId, CancellationToken ct)
    {
        await deletePeriodAccessRule.HandleAsync(id, ruleId, ct).ConfigureAwait(false);

        return NoContent();
    }


    /// <summary>Current user; an anonymous one does not get here because of [Authorize].</summary>
    private int UserId => currentUser.UserId
        ?? throw new Application.Errors.AccessDeniedException(
            ErrorCodes.Unauthorized, "Сесія не містить користувача.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });
}

/// <summary>Request to publish a version.</summary>
/// <param name="Reason">
/// Reason; goes into the publication journal. Mandatory and non-empty —
/// the same pattern as <c>PublishMethodologyRequest.ChangeReason</c>
/// (FR-14.7): "why this version was put into circulation" is a question that a year later
/// must have an answer, not the literal <c>"Publish"</c>, identical for every
/// publication.
/// </param>
public sealed record PublishVersionRequest(string Reason);

/// <summary>Request to take a version out of circulation.</summary>
/// <param name="Reason">
/// Reason; goes into the publication journal. Mandatory: "why this version
/// is no longer used" is a question that a year later must have
/// an answer.
/// </param>
public sealed record DeprecateVersionRequest(string Reason);

/// <summary>Request to clone a version.</summary>
/// <param name="NewVersion">Number of the new version.</param>
public sealed record CloneVersionRequest(string NewVersion);

/// <summary>✎ R3 F2 (AC-1): body of <c>PUT …/tables/{code}/row-exclusion</c>.</summary>
/// <param name="StatusColumnCode">Status column code (Lookup); <c>null</c> — remove the rule.</param>
/// <param name="CountedEntryIds">Entries of the column's reference at which a row counts.</param>
/// <param name="EmptyIsExcluded">An empty status — the row does not count (the default).</param>
/// <param name="StatusRequired">The status is mandatory in a row with data (blocks submission).</param>
public sealed record SaveTableRowExclusionRequest(
    string? StatusColumnCode, IReadOnlyList<long>? CountedEntryIds, bool EmptyIsExcluded = true, bool StatusRequired = false);

/// <summary>✎ R3 F2: response — the saved table rule.</summary>
/// <param name="RowExclusion">The rule; <c>null</c> — there is no rule.</param>
public sealed record TableRowExclusionStateDto(TableRowExclusionDto? RowExclusion);

/// <summary>Relation settings between tables (<c>FR-2.12</c>).</summary>
/// <param name="SourceTableDefId">Source table; must belong to this version.</param>
/// <param name="TargetTableDefId">Target table; must belong to this version.</param>
/// <param name="RelationKind">Relation kind.</param>
/// <param name="MatchJson">How source and target rows are matched.</param>
/// <param name="MapJson">Which columns map to which; <c>null</c> — no transfer.</param>
/// <param name="OnSourceChange">Reaction to a source change: 0 Recalc, 1 Warn, 2 Block.</param>
/// <param name="IsActive">Whether the relation is in effect.</param>
public sealed record SaveTableRelationRequest(
    int SourceTableDefId,
    int TargetTableDefId,
    Ecr.Domain.Enums.TableRelationKind RelationKind,
    string MatchJson,
    string? MapJson,
    byte OnSourceChange,
    bool IsActive);

/// <summary>New revision of the presentation layer.</summary>
/// <param name="PresentationRevision">Revision; part of the metadata cache key (D-16).</param>
public sealed record PresentationRevisionResponse(int PresentationRevision);

/// <summary>Request to replace the tree of column header groups of a table.</summary>
/// <param name="Groups">The whole tree (flat list); an empty list removes all groups.</param>
public sealed record ReplaceHeaderGroupsRequest(IReadOnlyList<HeaderGroupInputDto> Groups);

/// <summary>Group tree after replacement and the new revision of the presentation layer.</summary>
/// <param name="PresentationRevision">New revision (metadata cache key).</param>
/// <param name="Groups">Table groups: <c>id</c>, <c>code</c>, <c>parentId</c>, <c>ordinal</c>, <c>labelL10n</c>.</param>
public sealed record ReplaceHeaderGroupsResponse(int PresentationRevision, IReadOnlyList<TemplateHeaderGroupDto> Groups);

/// <summary>Draft sheet settings (<c>FR-2.1</c>).</summary>
/// <param name="NameL10n">Sheet name in the catalog languages.</param>
/// <param name="Ordinal"><c>null</c> — a new sheet becomes the last in order.</param>
/// <param name="SheetGroup">Group for document composition rules; <c>null</c> — outside groups.</param>
/// <param name="IsMandatory">Whether the sheet is mandatory for the document composition.</param>
/// <param name="IsVisible">Sheet visibility.</param>
/// <param name="IsCopyable">
/// RS: the sheet can be copied in a document. <c>null</c> — do not change (a new sheet — no); this way an old client that does not know the field
/// does not reset the flag on save. Clearing the flag does not delete existing copies.
/// </param>
public sealed record SaveSheetDefRequest(
    IReadOnlyDictionary<string, string> NameL10n,
    int? Ordinal,
    string? SheetGroup,
    bool IsMandatory,
    bool IsVisible,
    bool? IsCopyable = null);

/// <summary>Layout of a draft version (D-474).</summary>
/// <param name="Layout">A document copy per month or per year with months in columns.</param>
public sealed record SetTemplateLayoutRequest(Ecr.Domain.Enums.TemplateLayout Layout);

/// <summary>Approval mode of a draft version (B75).</summary>
/// <param name="WorkflowMode">With submission and approval or without them.</param>
public sealed record SetTemplateWorkflowModeRequest(Ecr.Domain.Enums.WorkflowMode WorkflowMode);

/// <summary>Table settings on a draft sheet (<c>W5.1</c>).</summary>
/// <param name="NameL10n">Table name in the catalog languages.</param>
/// <param name="Ordinal"><c>null</c> — a new table becomes the last on the sheet in order.</param>
/// <param name="LayoutKind">Layout: how periods lay out on the structure.</param>
/// <param name="RowMode">How rows are formed.</param>
/// <param name="MaxDynamicRows">Ceiling on the number of rows if the table accepts user-added ones; <c>null</c> — no ceiling.</param>
public sealed record SaveTableDefRequest(
    IReadOnlyDictionary<string, string> NameL10n,
    int? Ordinal,
    Ecr.Domain.Enums.TableLayoutKind LayoutKind,
    Ecr.Domain.Enums.TableRowMode RowMode,
    int? MaxDynamicRows);

/// <summary>Draft table column settings (<c>W5.2</c>).</summary>
/// <param name="HeaderL10n">Column header in the catalog languages.</param>
/// <param name="Ordinal"><c>null</c> — a new column becomes the last in order.</param>
/// <param name="DataType">Data type; immutable after creation.</param>
/// <param name="IsRequired">Whether filling is mandatory.</param>
/// <param name="IsReadOnly">Manual input forbidden.</param>
/// <param name="IsHidden">Column visibility; a presentation field.</param>
/// <param name="Precision">Precision for <c>Decimal</c>.</param>
/// <param name="Scale">Scale for <c>Decimal</c>.</param>
/// <param name="DefaultValue">Default value of an empty cell.</param>
/// <param name="DisplayFormat">Display format; a presentation field.</param>
/// <param name="StyleId">Display style; a presentation field.</param>
/// <param name="LookupRegistryDefId">Reference; only for a <c>Lookup</c> column.</param>
/// <param name="LookupFilter">Narrowing of the reference list.</param>
/// <param name="UnitId">Unit of the column values (FR-16.1); not for the <c>Unit</c> type.</param>
/// <param name="WidthPx">Default width, px, 40..800 (D-234); <c>null</c> — the default for the type.</param>
/// <param name="IsMonthColumn">The column is bound to a calendar month; requires <c>MonthNumber</c>; without both fields the month does not change.</param>
/// <param name="MonthNumber">Month 1..12; only together with <c>IsMonthColumn</c>.</param>
public sealed record SaveColumnDefRequest(
    IReadOnlyDictionary<string, string> HeaderL10n,
    int? Ordinal,
    Ecr.Domain.Enums.CellDataType DataType,
    bool IsRequired,
    bool IsReadOnly,
    bool IsHidden,
    byte? Precision,
    byte? Scale,
    string? DefaultValue,
    string? DisplayFormat,
    int? StyleId,
    int? LookupRegistryDefId,
    string? LookupFilter,
    int? UnitId,
    int? WidthPx = null,
    bool? IsMonthColumn = null,
    byte? MonthNumber = null);

/// <summary>Body of the batch write of table columns (<c>PUT …/tables/{tableId}/columns</c>, G13).</summary>
/// <param name="Columns">Batch columns; at most 500; distinct codes.</param>
public sealed record SaveColumnsBatchRequest(IReadOnlyList<SaveColumnBatchItem> Columns);

/// <summary>Batch column: code and the same settings as in <see cref="SaveColumnDefRequest"/>.</summary>
/// <param name="Code">Column code.</param>
/// <param name="HeaderL10n">Column header in the catalog languages.</param>
/// <param name="Ordinal"><c>null</c> — a new column becomes the last in order.</param>
/// <param name="DataType">Data type; immutable after creation.</param>
/// <param name="IsRequired">Whether filling is mandatory.</param>
/// <param name="IsReadOnly">Manual input forbidden.</param>
/// <param name="IsHidden">Column visibility; a presentation field.</param>
/// <param name="Precision">Precision for <c>Decimal</c>.</param>
/// <param name="Scale">Scale for <c>Decimal</c>.</param>
/// <param name="DefaultValue">Default value of an empty cell.</param>
/// <param name="DisplayFormat">Display format; a presentation field.</param>
/// <param name="StyleId">Display style; a presentation field.</param>
/// <param name="LookupRegistryDefId">Reference; only for a <c>Lookup</c> column.</param>
/// <param name="LookupFilter">Narrowing of the reference list.</param>
/// <param name="UnitId">Unit of the column values (FR-16.1); not for the <c>Unit</c> type.</param>
/// <param name="WidthPx">Default width, px, 40..800; <c>null</c> — the default for the type.</param>
/// <param name="IsMonthColumn">The column is bound to a calendar month; requires <c>MonthNumber</c>.</param>
/// <param name="MonthNumber">Month 1..12; only together with <c>IsMonthColumn</c>.</param>
public sealed record SaveColumnBatchItem(
    string Code,
    IReadOnlyDictionary<string, string> HeaderL10n,
    int? Ordinal,
    Ecr.Domain.Enums.CellDataType DataType,
    bool IsRequired,
    bool IsReadOnly,
    bool IsHidden,
    byte? Precision,
    byte? Scale,
    string? DefaultValue,
    string? DisplayFormat,
    int? StyleId,
    int? LookupRegistryDefId,
    string? LookupFilter,
    int? UnitId,
    int? WidthPx = null,
    bool? IsMonthColumn = null,
    byte? MonthNumber = null);

/// <summary>Settings of a draft version's document header field.</summary>
/// <param name="LabelL10n">Field label in the catalog languages.</param>
/// <param name="Ordinal"><c>null</c> — a new field becomes the last in order.</param>
/// <param name="DataType">Data type; immutable after creation.</param>
/// <param name="IsRequired">Whether filling is mandatory.</param>
/// <param name="LookupRegistryDefId">Reference; only for a <c>Lookup</c> field.</param>
public sealed record SaveHeaderFieldDefRequest(
    IReadOnlyDictionary<string, string> LabelL10n,
    int? Ordinal,
    Ecr.Domain.Enums.CellDataType DataType,
    bool IsRequired,
    int? LookupRegistryDefId);

/// <summary>Draft style formatting (directive registry-lookup / cell-style, Part B).</summary>
/// <param name="FontName"><c>null</c>/empty — the theme's default font.</param>
/// <param name="FontSize"><c>null</c> — the theme's default size.</param>
/// <param name="IsBold">Bold.</param>
/// <param name="IsItalic">Italic.</param>
/// <param name="ForegroundArgb">Text color, ARGB.</param>
/// <param name="BackgroundArgb">Fill color, ARGB.</param>
/// <param name="BorderJson">Borders per side, thickness 0..3 (`StyleMapper.ApplyBorders`).</param>
/// <param name="HorizontalAlign">0 Left, 1 Center, 2 Right, 3 Justify.</param>
/// <param name="VerticalAlign">0 Top, 1 Center, 2 Bottom.</param>
/// <param name="WrapText">Text wrapping in the cell.</param>
/// <param name="NumberFormat">Excel number format; <c>null</c> — the theme format.</param>
public sealed record SaveStyleDefRequest(
    string? FontName,
    decimal? FontSize,
    bool IsBold,
    bool IsItalic,
    int? ForegroundArgb,
    int? BackgroundArgb,
    string? BorderJson,
    byte? HorizontalAlign,
    byte? VerticalAlign,
    bool WrapText,
    string? NumberFormat);

/// <summary>Settings of a draft fixed-table row (<c>W5.2</c>).</summary>
/// <param name="LabelL10n">Row label in the catalog languages.</param>
/// <param name="Ordinal"><c>null</c> — a new row becomes the last in order.</param>
/// <param name="RowKind">Row role; immutable after creation.</param>
/// <param name="ParentRowKey">Key of the parent row in the same table; <c>null</c> — the root.</param>
/// <param name="IsReadOnly">Manual input forbidden.</param>
/// <param name="StyleId">Row style (<c>cfg.StyleDef</c> of this version); <c>null</c> — no style.</param>
/// <param name="CellDefaults">
/// ✎ B175: default values of the row's cells, column code → text (Lookup — an entry code; <c>""</c> — remove
/// the column default). <c>null</c> — leave existing ones; <c>{}</c> — remove all.
/// </param>
/// <param name="ExportName">
/// ✎ no-hardcode-templates: "name for calculations" — the indicator name under which methodologies read the row from the source document
/// (<c>DOCVALUE</c>); <c>""</c> — the row is not exported; the row key is the default name. <c>null</c>/absent — do NOT
/// touch the existing one.
/// </param>
/// <param name="ExportAliases">
/// ✎ no-hardcode-templates: names that the row provides as a fallback source → priority (lower — earlier). <c>null</c> — do not touch;
/// <c>{}</c> — remove.
/// </param>
/// <param name="CalculationRole">
/// ✎ no-hardcode PR11: the row's role in the calculation of a "months in columns" table (input / calculated / calculated-guard whose
/// zero zeroes the month table). <c>null</c>/absent — do NOT touch the existing one.
/// </param>
public sealed record SaveRowDefRequest(
    IReadOnlyDictionary<string, string> LabelL10n,
    int? Ordinal,
    Ecr.Domain.Enums.RowKind RowKind,
    string? ParentRowKey,
    bool IsReadOnly,
    int? StyleId = null,
    IReadOnlyDictionary<string, string>? CellDefaults = null,
    string? ExportName = null,
    IReadOnlyDictionary<string, int>? ExportAliases = null,
    Ecr.Domain.Enums.RowCalculationRole? CalculationRole = null);

/// <summary>Draft formula settings (<c>W5.3</c>).</summary>
/// <param name="Dialect">Dialect in which the expression is read.</param>
/// <param name="Expression">Expression text.</param>
public sealed record SaveFormulaDefRequest(
    Ecr.Domain.Enums.ExpressionDialect Dialect,
    string Expression);


/// <summary>Validation rule settings (<c>FR-2.1</c>, continued onto <c>ValidationRule</c>).</summary>
/// <param name="Severity">Level: <c>Info</c>, <c>Warning</c>, <c>Error</c>.</param>
/// <param name="Scope">0 Cell, 1 Row, 2 Table, 3 Document.</param>
/// <param name="Expression">Predicate in our language.</param>
/// <param name="MessageL10n">Violation text in the catalog languages.</param>
/// <param name="ColumnDefId">Column the rule is bound to; <c>null</c> — to all columns of the table.</param>
/// <param name="IsActive">Whether the rule is in effect.</param>
public sealed record SaveValidationRuleRequest(
    ValidationSeverity Severity,
    byte Scope,
    string Expression,
    IReadOnlyDictionary<string, string> MessageL10n,
    int? ColumnDefId,
    bool IsActive);

/// <summary>Kind and settings of a new period access rule (<c>FR-2.15</c>).</summary>
/// <param name="RuleKind">Rule kind; determines the mandatory parameter below.</param>
/// <param name="OnOutOfWindow">Behaviour outside the window; not <c>Hide</c>.</param>
/// <param name="SheetDefId">Sheet the rule applies to.</param>
/// <param name="TableDefId">Table the rule applies to.</param>
/// <param name="RoleId"><c>null</c> — the rule applies to all roles.</param>
/// <param name="RowKind"><c>null</c> — to all row kinds.</param>
/// <param name="FromSequence">For <c>EditablePeriodOnly</c>: from which period number.</param>
/// <param name="ToSequence">For <c>EditablePeriodOnly</c>: up to which period number.</param>
/// <param name="SourceColumnDefId">For <c>SourceWindow</c>: the window source column; mandatory.</param>
/// <param name="RelativeOffset">For <c>RelativeWindow</c>: shift ±N periods; mandatory, positive.</param>
/// <param name="ConditionExpr">For <c>Expression</c>: boolean expression; mandatory.</param>
public sealed record SavePeriodAccessRuleRequest(
    PeriodAccessRuleKind RuleKind,
    OutOfWindowBehavior OnOutOfWindow,
    int? SheetDefId,
    int? TableDefId,
    int? RoleId,
    RowKind? RowKind,
    byte? FromSequence,
    byte? ToSequence,
    int? SourceColumnDefId,
    short? RelativeOffset,
    string? ConditionExpr);

/// <summary>Binding and behaviour of an existing period access rule (<c>FR-2.15</c>).</summary>
/// <param name="OnOutOfWindow">Behaviour outside the window; not <c>Hide</c>.</param>
/// <param name="SheetDefId">Sheet the rule applies to.</param>
/// <param name="TableDefId">Table the rule applies to.</param>
/// <param name="RoleId"><c>null</c> — the rule applies to all roles.</param>
/// <param name="RowKind"><c>null</c> — to all row kinds.</param>
public sealed record UpdatePeriodAccessRuleRequest(
    OutOfWindowBehavior OnOutOfWindow,
    int? SheetDefId,
    int? TableDefId,
    int? RoleId,
    RowKind? RowKind);

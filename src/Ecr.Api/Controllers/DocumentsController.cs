using Ecr.Api.Security;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Domain.ValueObjects;
using Ecr.Application.Workflow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>Documents: list, create, read, validation, workflow.</summary>
/// <remarks>
/// Cells and rows live in a separate <see cref="CellsController"/>: they have a different
/// load profile and their own time budget.
/// </remarks>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentsController(
    ListDocumentsHandler listDocuments,
    GetDocumentListSummaryHandler listSummary,
    ListDocumentYearsHandler listYears,
    GetDocumentHandler getDocument,
    CreateDocumentHandler create,
    ValidateDocumentHandler validate,
    GetValidationResultHandler validationResult,
    SubmitSheetHandler submit,
    ApproveSheetHandler approve,
    ReopenDocumentHandler reopen,
    GetSourceImpactHandler sourceImpact,
    RecalculateApprovedDependentsHandler recalculateApprovedDependents,
    RecalculateDocumentHandler recalculate,
    GetDocumentTablesHandler tables,
    GetTableStatusHandler tableStatus,
    GetCalculationResultsHandler calculationResults,
    Application.Documents.CalculationYear.GetCalculationYearHandler calculationYear,
    Application.Documents.CalculationYear.ExportCalculationYearHandler exportCalculationYear,
    GetCalculationRunStatusHandler calculationRunStatus,
    GetCalculationIssuesHandler calculationIssues,
    GetCalculationStepsHandler calculationSteps,
    ExportDocumentHandler export,
    DownloadExportHandler downloadExport,
    PreviewImportHandler previewImport,
    ApplyImportHandler applyImport,
    DeleteDocumentHandler delete,
    ChangeDocumentKeyHandler changeKey,
    GetDocumentHeaderHandler getHeader,
    PatchDocumentHeaderHandler patchHeader,
    Application.Documents.VersionMigration.MigrateDocumentVersionHandler migrateVersion,
    DocumentSheetCopyHandler sheetCopies) : ControllerBase
{
    /// <summary>
    /// Ceiling for the import-preview request body - exactly the standard Kestrel limit
    /// (<c>30 000 000</c>), declared explicitly on the endpoint (`S10`).
    /// </summary>
    /// <remarks>
    /// ⚠ Explicit - so the limit does not depend on server settings: a <c>MaxRequestBodySize</c> raised
    /// globally at some point would silently raise the size of the workbook accepted
    /// by the import. The unpacked size is restrained by <c>XlsxSafetyGate</c>
    /// (Adapters.Excel) - this ceiling is only for the compressed file.
    /// </remarks>
    public const long MaxImportBodyBytes = 30_000_000;
    /// <summary>List of documents. Right <c>Document.View</c>.</summary>
    /// <remarks>
    /// The aggregate document state is <b>computed by query</b> from <c>wf.ApprovalState</c>
    /// and is not stored as a field (<c>D-93</c>): a scalar status would be a second
    /// source of truth and sooner or later would show <c>Approved</c> on a document
    /// with half of its sheets in <c>Draft</c>.
    /// ✎ B147 (B75): the <c>state</c> filter also accepts <c>NoApproval</c> - documents whose template version for the period has no
    /// submission and approval (for a year - all started periods of the year are such). Such a document does not fall into the states
    /// <c>Draft|PartlySubmitted|Submitted|Approved|Rejected</c>; the row carries <c>workflowMode = None</c>
    /// (with <c>periodKey</c>), the year cell - <c>periodStates[].state = NoApproval</c>.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.DocumentSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] int limit,
        [FromQuery] string? cursor,
        [FromQuery] int? projectId,
        [FromQuery] int? periodKey,
        [FromQuery] string? state,
        [FromQuery] bool mine,
        [FromQuery] bool? hasLateEdits,
        [FromQuery] string? q,
        [FromQuery] bool? resultsStale,
        [FromQuery] string? staleBy,
        [FromQuery] int? ownerUserId,
        [FromQuery] string? sort,
        [FromQuery] string? templateVersions,
        [FromQuery] int? year,
        [FromQuery] bool? hasReopenedMonths,
        [FromQuery] string? templateCode,
        CancellationToken ct)
    {
        var page = new CursorRequest(limit == 0 ? 50 : limit, cursor);

        // ⛔ The `page.IsValid` check is NO LONGER here, and this is not a weakening.
        // The same `page` is checked by `ListDocumentsHandler` - and checks it
        // CORRECTLY: `BusinessRuleException(ErrorCodes.RequestInvalid, …)`,
        // i.e. `problem+json` with code `ECR-REQ-0422`, which the client can
        // distinguish, and with a sentence from the catalog
        // (`err.ECR-REQ-0422.pageSizeOutOfRange`).
        //
        // ⚠ Here there also stood `BadRequest(new { error = "limit out of range 1..N" })`
        // - plain JSON bypassing `ExceptionHandlingMiddleware`, a Ukrainian
        // sentence WITHOUT an error code, and it INTERCEPTED the correct refusal,
        // which simply never got reached (`UI-WALKTHROUGH.md`, F1/F4).
        // Two checks of the same thing are not double reliability, but a guarantee
        // that the worse of the two is the one that works.

        // ⛔ The aggregate state is computed by query over wf.ApprovalState and only when a
        // period is given: without a period the "document state" is not defined - sheets
        // for different periods can be in different states at the same time (D-93).
        // ✎ 2026-11-07 Period clarity: `year` - the `periodStates` strip over the periods of the year and the state for the year without a period
        // (the five-state rule over "sheet x started period" cells, `02-contracts.md`).
        // ✎ B109: `templateCode` - the template version current in the period / year has a template with this code ("Open HSE400").
        return Ok(await listDocuments
            .HandleAsync(
                projectId, periodKey, state, mine, hasLateEdits, q, resultsStale, staleBy, ownerUserId, sort, templateVersions,
                year, hasReopenedMonths, templateCode, page, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ D-450: owners of documents the user can see - for choosing in the "Owner" list filter. Right
    /// <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ The same visibility boundary as the list above (projects with a role + grant documents D-443 with computed bounds), and
    /// documents where anything is closed to the reader are not counted: the choice does not name people the list would not show.
    /// No more than 50 rows (<c>ListDocumentsHandler.MaxOwners</c>); the rest is found by <c>q</c> (name substring).
    /// </remarks>
    [HttpGet("owners")]
    [ProducesResponseType<DocumentOwnersResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Owners(
        [FromQuery] int? projectId, [FromQuery] int? periodKey, [FromQuery] string? q, CancellationToken ct)
        => Ok(await listDocuments.HandleOwnersAsync(projectId, periodKey, q, ct).ConfigureAwait(false));

    /// <summary>
    /// All template versions among documents the user can see - for choosing in the "Version" list filter. Right
    /// <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ The same visibility boundary as the list: a version present only in invisible documents is not named. The version is by
    /// <c>periodKey</c> (without it - the project's current version), as in the "Version" column. No more than 200 versions.
    /// </remarks>
    [HttpGet("template-versions")]
    [ProducesResponseType<DocumentTemplateVersionsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TemplateVersions(
        [FromQuery] int? projectId, [FromQuery] int? periodKey, CancellationToken ct)
        => Ok(await listDocuments.HandleTemplateVersionsAsync(projectId, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ b27: years in which projects visible to the reader have periods - options of the list's "Year" filter. Right
    /// <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ The boundary is the same as in the list (projects with a read grant and the <c>Document.View</c> right): a year of invisible
    /// projects only is not named. One query instead of each project's calendar.
    /// </remarks>
    [HttpGet("years")]
    [ProducesResponseType<DocumentYearsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Years(CancellationToken ct)
        => Ok(await listYears.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>List summary for a period (<c>BE-09</c>). Right <c>Document.View</c>.</summary>
    /// <remarks>
    /// ⚠ Counts only documents the user SEES - by the same grant boundary
    /// as the list above; otherwise the strip and the table under it would diverge.
    /// A month (<c>periodKey</c>) or ✎ 2026-11-07 (Period clarity) a year (<c>year</c> without <c>periodKey</c>) is required - by
    /// the same year rule as the list state filter; without both the document state is not defined (<c>D-93</c>), 422.
    /// For a year <c>staleResultsCount</c>/<c>staleResultsMineCount</c> are 0 (staleness belongs to a month).
    /// ✎ B147 (B75): documents of a template version without submission and approval - a separate number <c>noApproval</c>, outside
    /// the five state numbers (the same is given by the list filter <c>state=NoApproval</c>).
    /// </remarks>
    [HttpGet("summary")]
    [ProducesResponseType<Ecr.Application.Documents.Dto.DocumentListSummaryResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Summary(
        [FromQuery] int? periodKey, [FromQuery] int? projectId, [FromQuery] int? year, CancellationToken ct)
        => Ok(await listSummary.HandleAsync(projectId, periodKey, year, ct).ConfigureAwait(false));

    /// <summary>Creates a document. Right <c>Document.Create</c>.</summary>
    [HttpPost]
    [ProducesResponseType<Contracts.DocumentIdResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)] // ✎ B151: documentExistsForTemplate (+ other create 409s)
    public async Task<IActionResult> Create([FromBody] CreateDocumentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var documentId = await create
            .HandleAsync(request.ProjectId, request.TemplateId, request.TemplateVersionId, request.SheetDefIds, request.Name, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/documents/{documentId}", new Contracts.DocumentIdResponse(documentId));
    }

    /// <summary>A document and its sheets. Right <c>Document.View</c>.</summary>
    [HttpGet("{id:long}")]
    [ProducesResponseType<Ecr.Application.Ports.DocumentSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(long id, [FromQuery] int? periodKey, CancellationToken ct)
    {
        var document = await getDocument.HandleAsync(id, periodKey, includeStepApprovers: true, ct).ConfigureAwait(false);

        // ⛔ A throw, not `NotFound(new { errorCode })` - and this was found by walking the
        // interface as a user (`docs/build/UI-WALKTHROUGH.md`, F4).
        // An anonymous object is plain JSON, not `application/problem+json`:
        // `ExceptionHandlingMiddleware` does not see such a response at all,
        // so the body has neither `title` nor `detail`. The client substituted its own
        // fallback (`api/client.ts`, `problemOf`: `HTTP ${status}`), and
        // `EcrApiError` (`detail ?? title`) made text of it too - hence
        // "HTTP 404" TWICE on screen with a live `errorCode`.
        //
        // ⚠ The sentence had been in the catalog all along: `err.ECR-DOC-0404.document` =
        // "Document {documentId} was not found." The mechanism works - it just was not wired to
        // this path.
        return document is null
            ? throw new Ecr.Application.Errors.NotFoundException(
                "ECR-DOC-0404",
                $"Документ {id} не знайдено.",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messageKey"] = "err.ECR-DOC-0404.document",
                    ["documentId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
            : Ok(document);
    }

    /// <summary>Deletes a draft document. Right <c>Document.Delete</c>.</summary>
    /// <remarks>
    /// Drafts only: if at least one sheet is submitted, approved, rejected or has already
    /// gone through approval - <c>409</c> <c>ECR-DOC-0409</c> with a reason.
    /// Someone else's document - <c>404</c>, same as a non-existent one.
    /// </remarks>
    [HttpDelete("{id:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(long id, [FromQuery] bool confirmLostData, CancellationToken ct)
    {
        // ✎ P-1129-ACCESS (R1): in owner-edit mode, other people's edits - 409 deleteHasAssigneeData without confirmation.
        await delete.HandleAsync(id, confirmLostData, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Changes the document business key (FV-3.9). Right <c>Document.ChangeKey</c>.</summary>
    /// <remarks>
    /// A reason is required (<c>422</c>); a taken key, a stale <c>expectedBusinessKey</c>
    /// or a submitted/approved sheet - <c>409</c> <c>ECR-DOC-0409</c>.
    /// </remarks>
    [HttpPost("{id:long}/business-key")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangeKey(long id, [FromBody] ChangeDocumentKeyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await changeKey
            .HandleAsync(id, request.BusinessKey, request.ExpectedBusinessKey, request.Reason, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Current document header values. Right <c>Document.View</c>.</summary>
    [HttpGet("{id:long}/header")]
    [ProducesResponseType<DocumentHeaderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DocumentHeaderDto>> GetHeader(long id, CancellationToken ct)
        => Ok(await getHeader.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Updates the document header field values. Right - a <c>Write</c> grant on
    /// the document's project (through <c>IAccessDecisionService</c>, like <c>PATCH
    /// …/cells</c> - without a separate functional right).
    /// </summary>
    [HttpPatch("{id:long}/header")]
    [ProducesResponseType<DocumentHeaderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DocumentHeaderDto>> PatchHeader(
        long id, [FromBody] PatchDocumentHeaderRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await patchHeader.HandleAsync(id, request, ct).ConfigureAwait(false));
    }

    /// <summary>Document validation. Right <c>Document.View</c>.</summary>
    /// <remarks>
    /// Returns messages of three levels. Saving is blocked <b>only</b> by a cell-level
    /// <c>Error</c> (R-B3); row-level and table-level ones are returned in the response and
    /// do not prevent saving.
    /// </remarks>
    [HttpPost("{id:long}/validate")]
    [EnableRateLimiting(DocumentValidateRateLimitPolicy.PolicyName)] // P1-08: 100/min per user
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]

    // ⛔ The response type is declared explicitly, and the body is a named record, not an
    // anonymous object: an anonymous one has no name in the OpenAPI schema, so there is nothing
    // to generate a client type from and the client describes it by hand
    // (`A7-16`, `A7-32`).
    [ProducesResponseType<ValidationResultResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Validate(
        long id,
        [FromBody] DocumentPeriodRequest request,
        [FromServices] Ecr.Domain.Abstractions.IClock clock,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ The period is TAKEN FROM THE BODY and checked. Before `A7-28` it was read from the
        // query string, while the client sent it in the body: the parameter was not bound,
        // became zero, and validation went over a non-existent period - answering
        // "no errors". A green result that means nothing is worse than an
        // error: people rely on it when submitting reports.
        var periodKey = request.PeriodKey;
        var messages = await validate.HandleAsync(id, PeriodKey.Parse(periodKey), ct).ConfigureAwait(false);

        // ALL levels are returned. The decision "can it be submitted" is made by the client
        // by the presence of Error, not by the server by response code: 200 here means
        // "validation ran", not "no remarks".
        return Ok(new ValidationResultResponse(
            id,
            periodKey,
            [.. messages.Select(m => ValidationFindingDto.From(m))],
            Validated: true,
            // ✎ UAT 08.11 (d4): the moment of this run; the saved summary has the same one to millisecond precision.
            ValidatedAt: DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc)));
    }

    /// <summary>
    /// Latest validation result. Right <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ A read, not a rerun (directive no. 09 `W8` item 3, `S-19`).
    /// The summary had been stored for a long time (`FV-5.19`), and nobody could read it:
    /// <c>IValidationResultStore.GetLatestAsync</c> had no calls.
    /// The cost is visible on screen - the list of remarks lived exactly until the page
    /// reload, and to see it again the operator had to RUN
    /// the validation again.
    ///
    /// ⚠ "No remarks" and "not yet validated" are different answers, and showing
    /// the first instead of the second means telling an untruth about readiness. Therefore
    /// an unvalidated document returns <c>validated: false</c>, not an empty
    /// list on its own.
    ///
    /// ✎ `X-32`: until then this distinction was carried by a <c>404</c> response. But "not yet
    /// validated" is the normal state of every new document, not an error:
    /// EVERY opening of such a document produced a red line in the browser console
    /// ("Failed to load resource: 404") and a failed request in the network -
    /// noise that makes real failures stop being noticed. Now it is a <c>200</c>
    /// with the same meaning, in a named field.
    /// </remarks>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="year">
    /// ✎ LAND-YEAR L6: a yearly-layout document - the latest results of all months of the period's year together, each remark with the
    /// <c>periodKey</c> of the run that produced it; another layout - one period.
    /// </param>
    [HttpGet("{id:long}/validation")]
    [ProducesResponseType<ValidationResultResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> LastValidation(
        long id, [FromQuery] int periodKey, CancellationToken ct, [FromQuery] bool year = false)
    {
        // ✎ LAND-YEAR L6: `year=true` - the latest results of all months of the year (a yearly-layout document), each
        // remark with the `periodKey` of the run; another layout - one period, remarks with this period.
        if (year)
        {
            var yearResult = await validationResult
                .ReadYearAsync(id, PeriodKey.Parse(periodKey), ct)
                .ConfigureAwait(false);
            if (yearResult is null)
            {
                return Ok(new ValidationResultResponse(id, periodKey, [], Validated: false));
            }

            return Ok(new ValidationResultResponse(
                id,
                periodKey,
                [.. yearResult.Messages.Select(p => ValidationFindingDto.From(p.Message, p.PeriodKey))],
                Validated: true,
                ValidatedAt: DateTime.SpecifyKind(yearResult.RunAt, DateTimeKind.Utc),
                ValidatedPeriods: yearResult.ValidatedPeriods));
        }

        var stored = await validationResult
            .ReadAsync(id, PeriodKey.Parse(periodKey), ct)
            .ConfigureAwait(false);

        // ⚠ `X-32`: "not yet validated" - `200` with `validated: false`, not `404`
        // (comment above the action).
        if (stored is null)
        {
            return Ok(new ValidationResultResponse(id, periodKey, [], Validated: false));
        }

        var messages = stored.Messages;

        return Ok(new ValidationResultResponse(
                id,
                periodKey,
                // ⚠ Here the value comes from the SAVED summary, not from the
                // just computed one: `wf.ValidationResult.MessagesJson` is
                // a whole serialized `List<ValidationMessage>`
                // (`ValidateDocumentHandler.cs:106`), so the table is already
                // in it and no migration is needed for this field.
                [.. messages.Select(m => ValidationFindingDto.From(m))],
                Validated: true,
                ValidatedAt: DateTime.SpecifyKind(stored.RunAt, DateTimeKind.Utc)));
    }

    /// <summary>Recalculation of a document, or of just one of its sheets. Right <c>Document.View</c> in the document's project + visibility (Read); project recalculation - <c>Calculation.Recalculate</c>.</summary>
    /// <remarks>
    /// A long operation - goes to the background with progress; returns <c>jobId</c>, not the result.
    /// <c>SheetDefId</c> narrows the recalculation to one sheet (Q-331); without it -
    /// the whole document, as before.
    /// </remarks>
    [HttpPost("{id:long}/recalculate")]
    [Ecr.Api.Security.DocumentRecalculateQuota]
    [ProducesResponseType<Contracts.RecalculationAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<Contracts.RecalculationAcceptedResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Recalculate(
        long id, [FromBody] RecalculateDocumentRequest request, CancellationToken ct)
    {
        // The controller only delegates: decisions about the queue, payload and conditions are in
        // the application layer, otherwise the same rule would start living in two places.
        ArgumentNullException.ThrowIfNull(request);

        var periodKey = request.PeriodKey;
        var outcome = await recalculate
            .RequestAsync(id, PeriodKey.Parse(periodKey), request.SheetDefId, request.Full, ct)
            .ConfigureAwait(false);

        // ⚠ The 202 convention (ApiConventionTests): 202 carries jobId; 200 - only "nothing to calculate", there is no job.
        var jobId = outcome.JobId;
        var body = new Contracts.RecalculationAcceptedResponse(
            jobId, id, periodKey, outcome.Skipped, outcome.SkippedTruncated, outcome.NothingToRecalculate);

        // ✎ UAT-recalc-ux: "nothing to calculate" (everything submitted) - 200 without a job, with a list of skipped ones.
        return outcome.NothingToRecalculate ? Ok(body) : Accepted(body);
    }

    /// <summary>
    /// Versions the document can be moved to (FV-7.5). Right <c>Template.Edit</c>.
    /// </summary>
    [HttpGet("{id:long}/migrate-version")]
    [ProducesResponseType<Application.Documents.VersionMigration.DocumentVersionMigrationTargetsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Application.Documents.VersionMigration.DocumentVersionMigrationTargetsDto>> MigrationTargets(
        long id, CancellationToken ct)
        => Ok(await migrateVersion.ListTargetsAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Moves a document to a new template version (FV-7.5). Right <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ The template version lives on the project, so all documents of the project are moved
    /// together - the report says how many (<c>documentCount</c>). <c>dryRun = true</c>
    /// only counts the consequences and changes nothing. The <c>Safe</c> mode refuses if
    /// at least one entered value would disappear or change meaning,
    /// <c>Presentation</c> - on any structural difference between versions
    /// (<c>422 ECR-SCHM-0422</c>). Submitted or approved sheets - <c>409 ECR-DOC-0409</c>.
    /// Moving a large project (millions of values) takes tens of minutes, longer than proxy and
    /// browser timeouts. With <c>async = true</c> (not a dry run) it runs as a background job: <c>202</c> with <c>jobId</c>,
    /// progress and result - <c>GET /jobs/{jobId}</c>; rights and target checks are the same and immediate (<c>404</c>, <c>403</c>,
    /// <c>409</c>, <c>422</c>), data-based refusals (<c>ECR-SCHM-0422</c>) are returned by the job in state <c>Failed</c> with a code.
    /// A repeated request from the same author while the project move is running returns the same <c>jobId</c>; someone else's -
    /// <c>409 ECR-JOB-0409</c>. A dry run is always synchronous.
    /// </remarks>
    [HttpPost("{id:long}/migrate-version")]
    [ProducesResponseType<Application.Documents.VersionMigration.DocumentVersionMigrationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<Contracts.MigrationAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> MigrateVersion(
        long id, [FromBody] MigrateDocumentVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var mode = request.Mode ?? Application.Documents.VersionMigration.VersionMigrationMode.Safe;

        migrateVersion.BackupConfirmation = request.BackupConfirmation;
        migrateVersion.Range = request.Range ?? Application.Documents.VersionMigration.VersionMigrationRange.WholeProject;
        migrateVersion.FromPeriodKey = request.FromPeriodKey;
        if (request.Async && !request.DryRun)
        {
            var jobId = await migrateVersion
                .EnqueueAsync(
                    id, request.TargetVersionId, mode, request.TableRenames, request.AcceptGuardedOverwrite ?? false,
                    request.LookupRemaps, request.AllowLockedDocuments ?? false, ct)
                .ConfigureAwait(false);

            return Accepted(new Contracts.MigrationAcceptedResponse(jobId, id));
        }

        return Ok(await migrateVersion
            .HandleAsync(
                id, request.TargetVersionId, mode, request.DryRun, request.TableRenames,
                request.AcceptGuardedOverwrite ?? false, request.LookupRemaps, request.AllowLockedDocuments ?? false, ct)
            .ConfigureAwait(false));
    }

    /// <summary>Submitting a sheet for approval.</summary>
    /// <remarks>
    /// FV-5.19: with unconfirmed warnings - <c>422</c> <c>ECR-SUB-4221</c> with
    /// <c>messageKey = err.ECR-SUB-4221.warningsNeedConfirmation</c> and a list;
    /// a repeat with <c>acknowledgeWarnings = true</c> submits and writes the confirmation to the audit.
    /// </remarks>
    [HttpPost("{id:long}/submit")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Submit(
        long id, [FromBody] SheetWorkflowRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await submit
            .HandleAsync(id, request.SheetDefId, request.PeriodKey, request.AcknowledgeWarnings, request.SheetCopyId, ct)
            .ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Approval or rejection of a sheet.</summary>
    [HttpPost("{id:long}/approve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Approve(
        long id, [FromBody] ApproveSheetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await approve
            .HandleAsync(
                id, request.SheetDefId, request.PeriodKey, request.Approved, request.Reason, request.SheetCopyId,
                ToConfirmation(request.ConfirmedImpact), request.ExpectedStatusRevision, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// B80 N5 (D-554): what approving or returning to work a sheet of the source document will affect - dependent documents and
    /// months (already approved), the link policy (<c>None</c> | <c>Warn</c> | <c>ConfirmWithReason</c> | <c>Block</c>)
    /// and the impact fingerprint for <c>confirmedImpact</c>. Visibility - as for the action itself.
    /// </summary>
    /// <param name="id">Source document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="action"><c>approve</c>, <c>reopen</c> or <c>edit</c> (editing a source cell - information only).</param>
    /// <param name="sheetCopyId">Sheet copy; not <c>null</c> - no impact.</param>
    /// <param name="months">
    /// ✎ For <c>edit</c> of a yearly/quarterly source - months (1-12) of the MONTHLY columns being edited (<c>months=1&amp;months=3</c>):
    /// the cascade will carry only them if the PERF-06b proof passes; otherwise - the whole year.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/source-impact")]
    [ProducesResponseType<SourceImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SourceImpactDto>> GetSourceImpact(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, [FromQuery] string action,
        [FromQuery] long? sheetCopyId, [FromQuery] int[]? months, CancellationToken ct)
        => Ok(await sourceImpact.HandleAsync(id, sheetDefId, periodKey, action, sheetCopyId, ct, months).ConfigureAwait(false));

    /// <summary>
    /// B80 N5 (D-554, human decision 19.11): an administrator explicitly asks to recalculate also APPROVED dependent consumer documents
    /// of the source sheet. Right <c>Calculation.RecalculateApprovedDependents</c> (otherwise 403), a reason is required (422),
    /// the impact fingerprint is from <c>GET …/source-impact?action=edit</c> (stale - 409). Everything is logged.
    /// </summary>
    /// <param name="id">Source document.</param>
    /// <param name="request">Sheet, period, fingerprint and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/source-impact/recalculate-approved")]
    [ProducesResponseType<RecalculateApprovedDependentsResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RecalculateApprovedDependentsResult>> RecalculateApprovedDependents(
        long id, [FromBody] RecalculateApprovedDependentsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await recalculateApprovedDependents
            .HandleAsync(id, request.SheetDefId, request.PeriodKey, request.Hash, request.Reason, ct, request.Months).ConfigureAwait(false));
    }

    private static Application.Ports.SourceImpactConfirmation? ToConfirmation(ConfirmedImpactRequest? request)
        => request is null ? null : new Application.Ports.SourceImpactConfirmation(request.Hash, request.Reason, request.RecalculateApproved);

    /// <summary>
    /// Reopens a submitted document. Right <c>Document.Reopen</c>.
    /// </summary>
    /// <remarks>
    /// Reopening a document in a <b>closed period</b> is rejected
    /// (<c>ECR-PRD-4223</c>): the period is opened first, and that is a different right
    /// (<c>D-67</c>).
    /// </remarks>
    [HttpPost("{id:long}/reopen")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Reopen(
        long id, [FromBody] ReopenDocumentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await reopen
            .HandleAsync(
                id, request.SheetDefId, request.PeriodKey, request.Reason, request.SheetCopyId,
                ToConfirmation(request.ConfirmedImpact), ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Adds an empty sheet copy ("Add copy"): the same tables and formulas, without data, in EVERY period. Right
    /// <c>Document.Create</c> + write to the project.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Original sheet (the copy source is always the original).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <c>422</c> <c>ECR-DOC-0422</c> (<c>sheetNotCopyable</c>) - the template does not allow copying the sheet; <c>404</c> - the sheet is not in the
    /// composition; <c>409</c> - the project is archived. The response is the copy Id (also <c>sheetCopyId</c> in the data) and its number in the group
    /// ("&lt;Name&gt; N").
    /// </remarks>
    [HttpPost("{id:long}/sheets/{sheetDefId:int}/copies")]
    [ProducesResponseType<SheetCopyCreated>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SheetCopyCreated>> AddSheetCopy(long id, int sheetDefId, CancellationToken ct)
        => StatusCode(
            StatusCodes.Status201Created,
            await sheetCopies.AddAsync(id, sheetDefId, ct).ConfigureAwait(false));

    /// <summary>
    /// Renames a sheet group: the original and all copies become "&lt;Name&gt; N". Right <c>Document.Create</c> + write to the project.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Original sheet.</param>
    /// <param name="request">Name by language.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:long}/sheets/{sheetDefId:int}/name")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RenameSheetGroup(
        long id, int sheetDefId, [FromBody] RenameSheetGroupRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await sheetCopies.RenameGroupAsync(id, sheetDefId, request.NameL10n, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Deletes a sheet copy with data of all periods; the remaining copies of the group are renumbered. Right <c>Document.Create</c> + write to the project.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetCopyId">Copy (<c>sheetCopyId</c> from <c>GET …/tables</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <c>409</c> <c>ECR-DOC-0409</c>: <c>sheetCopyIsOriginal</c> - this is the original; <c>sheetCopyHasWorkflow</c> - the copy is submitted or
    /// approved in at least one period (<c>periodKey</c>, <c>status</c>). Submission snapshots remain.
    /// </remarks>
    [HttpDelete("{id:long}/sheet-copies/{sheetCopyId:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteSheetCopy(long id, long sheetCopyId, CancellationToken ct)
    {
        await sheetCopies.DeleteCopyAsync(id, sheetCopyId, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Document tables for a period. Right <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Grid reads and writes by <c>TableInstanceId</c>, and an instance exists <b>for
    /// each period separately</b> (R-A6). Neither <c>DocumentSummary</c> nor
    /// the template version structure carries it: the first describes the document,
    /// the second - the description of tables, not their instances (`A7-05`).
    /// </remarks>
    [HttpGet("{id:long}/tables")]
    [ProducesResponseType<IReadOnlyList<DocumentTableDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Tables(long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await tables.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Fill state of document tables for a period. Right <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period; table instances exist separately for each (R-A6).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A separate route, not fields in <c>DocumentTableDto</c> of the neighboring
    /// <c>GET …/tables</c>: that one returns the STRUCTURE (what is in the document) and
    /// is read once on opening, while this is the STATE (how much is entered), which
    /// changes after every write. Merging them would mean either
    /// rereading the structure for a counter, or showing the counter
    /// as of the moment the page was opened.
    ///
    /// ⛔ <c>errorCount</c>/<c>warningCount</c> arrive as <c>null</c> until the
    /// document for this period has been validated. A zero here would be the same
    /// untruth as "0 remarks" for an unvalidated document
    /// (<c>A7-28</c>): the client must be able to show "-", not
    /// a green zero. The neighboring <c>GET …/validation</c> keeps the same split
    /// with the field <c>validated: false</c> (`X-32`).
    /// </remarks>
    [HttpGet("{id:long}/tables/status")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Documents.Dto.TableStatusDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TablesStatus(long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await tableStatus.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Numbers produced by methodology calculation. Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period; results are partitioned by it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ A separate route, not a field of the table slice, and this is <c>D-69</c>: a methodology
    /// result does NOT go into <c>doc.CellValue</c> - otherwise the nightly
    /// recalculation would write tens of millions of rows into document partitions. It
    /// reaches the document by reference through <c>cfg.CalculationBinding</c>.
    ///
    /// ⛔ Until then there was NOWHERE to see this number: the recalculation ended in success,
    /// the value landed in <c>calc.CalculationResult</c>, and no route
    /// returned it. So the question "did the methodology calculate correctly" had exactly
    /// one answer - <c>SELECT</c> in the database.
    ///
    /// ⚠ The numbers of the CURRENT run are returned, not the latest by time: a run
    /// that failed leaves some rows behind, and a mix of two methodology versions
    /// on screen would look perfectly plausible.
    /// </remarks>
    [HttpGet("{id:long}/calculation-results")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Calculations.Dto.CalculationResultDto>>(
        StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationResults(
        long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await calculationResults.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// "Calculation results" summary for a year (CALC-RESULTS.md): months, tables with counters of outputs and "problems",
    /// filter options - without numbers. Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="year">Year (2000…2100).</param>
    /// <param name="q">Search: equipment, IDCode, row key (up to 200 characters).</param>
    /// <param name="sheet">Sheet (<c>sheetDefId</c>).</param>
    /// <param name="methodology">Methodology code; <c>formula</c> - template formulas.</param>
    /// <param name="substance">Substance code.</param>
    /// <param name="problems"><c>true</c> - only "problem" outputs.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A year overview in one request (all numbers) weighed 9 MB on the Land document; now the summary is kilobytes and the numbers are
    /// pages of the table (<c>…/year/rows</c>). Counters are computed with the same filters as the pages.
    /// </remarks>
    [HttpGet("{id:long}/calculation-results/year/summary")]
    [ProducesResponseType<Application.Documents.CalculationYear.CalculationYearSummaryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationResultsYearSummary(
        long id,
        [FromQuery] int year,
        [FromQuery] string? q,
        [FromQuery] int? sheet,
        [FromQuery] string? methodology,
        [FromQuery] string? substance,
        [FromQuery] bool? problems,
        CancellationToken ct)
        => Ok(await calculationYear
            .SummaryAsync(id, year, new(q, sheet, methodology, substance, problems ?? false), ct)
            .ConfigureAwait(false));

    /// <summary>
    /// A page of outputs of one year-overview table: 12 values as an array, reference data - only pages. Right
    /// <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="year">Year (2000…2100).</param>
    /// <param name="table">Table key from the summary (<c>tables[].key</c>).</param>
    /// <param name="cursor">
    /// Cursor of the next page (<c>nextCursor</c> of the previous); empty - the first. A corrupted one, or one issued before
    /// a recalculation or with different filters - 422, the client reads the table from the start.
    /// </param>
    /// <param name="limit">Page size (1…1000, default 200).</param>
    /// <param name="q">Search.</param>
    /// <param name="sheet">Sheet.</param>
    /// <param name="methodology">Methodology code or <c>formula</c>.</param>
    /// <param name="substance">Substance code.</param>
    /// <param name="problems">Only "problem" ones.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ A table the reader cannot see - 200 with <c>total = 0</c>, like a table without outputs (no existence oracle).
    /// </remarks>
    [HttpGet("{id:long}/calculation-results/year/rows")]
    [ProducesResponseType<Application.Documents.CalculationYear.CalculationYearRowsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationResultsYearRows(
        long id,
        [FromQuery] int year,
        [FromQuery] string? table,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        [FromQuery] string? q,
        [FromQuery] int? sheet,
        [FromQuery] string? methodology,
        [FromQuery] string? substance,
        [FromQuery] bool? problems,
        CancellationToken ct)
        => Ok(await calculationYear
            .RowsAsync(id, year, table, new(q, sheet, methodology, substance, problems ?? false), cursor, limit, ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Export of the year overview to <c>.xlsx</c> (in the background, like document export). Right <c>Document.Export</c> and
    /// <c>Calculation.View</c>; the workbook is fetched through <c>GET …/export/{exportId}</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="request">Year, layout, outputs "as filtered".</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/calculation-results/year/export")]
    [EnableRateLimiting(DocumentExportRateLimitPolicy.PolicyName)] // PT-6: 6/min per user, the bucket is shared with document export
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ExportCalculationResultsYear(
        long id, [FromBody] CalculationYearExportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var filter = request.Filtered
            ? new Application.Documents.CalculationYear.CalculationYearFilter(
                request.Query, request.Sheet, request.Methodology, request.Substance, request.ProblemsOnly)
            : null;
        var jobId = await exportCalculationYear
            .HandleAsync(id, request.Year, request.Layout, filter, request.Language, ct)
            .ConfigureAwait(false);
        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>
    /// State of the document's current run for a period: rows without a rule (D14). Right <c>Calculation.View</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Information, not an error: a row that matched no rule (e.g. status not Running) does not take part
    /// in the calculation. The response contains no per-module timing profile and no other documents of the run.
    /// </remarks>
    [HttpGet("{id:long}/calculation-run")]
    [ProducesResponseType<Ecr.Application.Calculations.Dto.CalculationRunStatusDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationRun(
        long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await calculationRunStatus.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Current calculation problems of a document for a period and sheet copy: rows without a rule (AN-69). Right <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Only current problems of the latest pass; without <c>sheetCopyId</c> - the original sheet. Rows of hidden tables
    /// are absent from the response; an invisible document - 404.
    ///
    /// ✎ LAND-YEAR L6: a yearly-layout document - each row carries <c>monthNumber</c> (month of the run); with
    /// <c>year=true</c> - problems of all months of the period's year together (read bounds - of its own month). Another layout -
    /// <c>monthNumber = null</c>, the flag changes nothing.
    /// </remarks>
    [HttpGet("{id:long}/calculation-issues")]
    [ProducesResponseType<Ecr.Application.Calculations.Dto.CalculationIssuesDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationIssues(
        long id, [FromQuery] int periodKey, [FromQuery] long? sheetCopyId, CancellationToken ct,
        [FromQuery] bool year = false)
        => Ok(await calculationIssues.HandleAsync(id, periodKey, sheetCopyId, ct, year).ConfigureAwait(false));

    /// <summary>
    /// ✎ D-565 (PERF-03): calculation steps of one row in the current run - "which step failed and with which inputs" for a
    /// <c>StepError</c> problem. Right <c>Calculation.View</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ There may be no steps because the run did not record them (methodology tracing disabled): the fact of the run is in the response
    /// (<c>notRecordedMethodologyIds</c>), not an empty result. An invisible document or hidden table - 404.
    /// </remarks>
    [HttpGet("{id:long}/calculation-steps")]
    [ProducesResponseType<CalculationStepsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CalculationSteps(
        long id, [FromQuery] int periodKey, [FromQuery] long tableInstanceId, [FromQuery] string rowKey,
        CancellationToken ct)
        => Ok(await calculationSteps.HandleAsync(id, periodKey, tableInstanceId, rowKey, ct).ConfigureAwait(false));

    /// <summary>Export to <c>.xlsx</c>. Right <c>Document.Export</c>.</summary>
    [HttpPost("{id:long}/export")]
    [EnableRateLimiting(DocumentExportRateLimitPolicy.PolicyName)] // PT-6: 6/min per user
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Export(long id, [FromBody] ExportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ 202 with jobId, not a file in the response. The export budget is 10 s p95, and
        // that is an average: a 500x60x12 workbook takes longer to build than any
        // reasonable proxy timeout.
        var jobId = await export
            .HandleAsync(
                id,
                new Ecr.Application.Ports.ExcelExportOptions(
                    request.IncludeFormulas, request.IncludeStyles, request.Language, request.PeriodKey),
                ct,
                request.Format)
            .ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>
    /// Returns the built workbook. Right <c>Document.Export</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ The export identifier arrives in the job's progress message:
    /// that is why the build returns <c>202</c> with <c>jobId</c>, not a file.
    /// The workbook lives for an hour - there is no point in keeping it longer, it is a snapshot of the data at
    /// the moment of the build.
    /// </remarks>
    [HttpGet("{id:long}/export/{exportId}")]
    // ⚠ Here the response is a FILE, not JSON, so it has no schema and cannot
    // have one. The form `Type = typeof(FileResult)` says this directly; the generic
    // `ProducesResponseType<T>` would describe a non-existent object.
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces(
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "application/zip",
        "application/json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadExport(long id, string exportId, CancellationToken ct)
    {
        var book = await downloadExport.HandleAsync(exportId, ct).ConfigureAwait(false);
        var (contentType, extension) = Ecr.Application.Documents.DocumentExportFormat.OfContent(book.Content);

        // ⛔ X-1 (audit 2026-11): human-readable name from the workbook; id - from the workbook, not from the route (the route may name another
        // document). The header is EXPLICIT: `filename*=UTF-8''…` (RFC 5987, full name) + ASCII `filename` (fallback for
        // old clients); `File` does not write a name header.
        _ = id;
        var fallbackName = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"document-{book.DocumentId}");
        Response.Headers.ContentDisposition =
            ExportAttachment.Header(book.FileBaseName ?? fallbackName, fallbackName, extension);

        return File(book.Content, contentType);
    }

    /// <summary>Import preview. Right <c>Document.Import</c>.</summary>
    /// <remarks>Import **always** goes through a diff preview (FV-4.3): applying is a separate call.</remarks>
    [HttpPost("{id:long}/import/preview")]
    [RequestSizeLimit(MaxImportBodyBytes)]
    [ProducesResponseType<Ecr.Application.Ports.ImportPreview>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ImportPreview(
        long id, IFormFile file, [FromServices] Ecr.Api.Security.ImportPreviewGate previewGate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(previewGate);

        // ⛔ P1-04 = S1-02: parsing the workbook is a full ClosedXML model in process memory; concurrent
        // parses are limited, beyond the queue - 429 (`ImportPreviewGate`).
        //
        // ⛔ AN-123 (R1-04 = R2-02): the slot is taken HERE, after binding `IFormFile`, - the body is already
        // accepted. Until then `[EnableRateLimiting]` took it in middleware before binding, and a
        // slow upload (up to 30 MB) occupied a parse slot without parsing anything.
        using var parsePermit = await previewGate.EnterAsync(ct).ConfigureAwait(false);

        // ⛔ The preview applies NOTHING. This is not an intermediate wizard step, but
        // the protection mechanism itself: an import without a preview silently overwrites
        // someone else's work (FV-4.3).
        await using var stream = file.OpenReadStream();

        return Ok(await previewImport.HandleAsync(id, stream, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Applying a previously previewed import. Right <c>Document.Import</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ 202 with jobId - only for a diff exceeding the threshold
    /// <see cref="Ecr.Application.Documents.ApplyImportHandler.LargeImportThreshold"/>
    /// (directive no. 11, T10 #45); an ordinary, small import stays 200 with
    /// the result immediately, as before.
    /// </remarks>
    [HttpPost("{id:long}/import/apply")]
    [ProducesResponseType<Ecr.Application.Documents.Dto.PatchCellsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ImportApply(
        long id, [FromBody] ImportApplyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // A row-version conflict is raised from the ordinary write path as
        // ECR-CELL-0409 and turned into 409 by the error handling environment:
        // a separate check here would be a second one that can diverge from the first.
        var result = await applyImport
            .HandleAsync(id, request.PreviewToken, request.OverwriteRows, ct)
            .ConfigureAwait(false);

        return result.JobId is { } jobId
            ? Accepted(new Contracts.JobAcceptedResponse(jobId))
            : Ok(result.Response);
    }
}

/// <summary>Request to create a document.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="TemplateVersionId">
/// Optional. ⛔ `V-11`: a document is created on the PROJECT's template version;
/// the field, if set, must match it (otherwise <c>422</c>
/// <c>err.ECR-DOC-0422.versionNotProject</c>). The client does not need to send it:
/// the sheet composition for the dialog is given by <c>GET /projects/{id}/document-template</c>.
/// </param>
/// <param name="SheetDefIds">Sheets included in the document.</param>
/// <param name="Name">
/// Human-readable document name in the catalog languages; <c>null</c> - no name.
/// Optional and purely presentational: <c>BusinessKey</c> remains the technical
/// key regardless of it (directive "human-readable document name").
/// </param>
/// <param name="TemplateId">
/// ✎ B74 P3 (D-576): the project template the document is created under; <c>null</c> - the main template. The version is the current version
/// of this template in the project; a template outside the project - <c>422 err.ECR-DOC-0422.templateNotInProject</c>.
/// </param>
public sealed record CreateDocumentRequest(
    int ProjectId,
    IReadOnlyList<int> SheetDefIds,
    IReadOnlyDictionary<string, string>? Name = null,
    int? TemplateVersionId = null,
    int? TemplateId = null);

/// <summary>An action on a document within one period.</summary>
/// <param name="PeriodKey">Period; <c>Year*100 + Number</c> (R-A6).</param>
public sealed record DocumentPeriodRequest(int PeriodKey);

/// <summary>Request to recalculate a document (Q-331).</summary>
/// <param name="PeriodKey">Period; <c>Year*100 + Number</c> (R-A6).</param>
/// <param name="SheetDefId">
/// Sheet; <c>null</c> - the whole document (behavior before Q-331). If set -
/// narrows the recalculation to ONE sheet (parity directive with the old
/// system, gap 2): input data is read as before from the whole
/// document, only WHAT IS WRITTEN is narrowed.
/// </param>
/// <param name="Full">
/// ✎ PERF-01 (D-564a): a yearly-layout document - "Full recalculation" of all open months of the year (right
/// <c>Calculation.Recalculate</c>, otherwise 403). <c>false</c> (default) - only months with changed inputs and the month on screen.
/// </param>
public sealed record RecalculateDocumentRequest(int PeriodKey, int? SheetDefId = null, bool Full = false);

/// <summary>Sheet x period - the address of a workflow operation.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="AcknowledgeWarnings">
/// The submitter confirmed validation warnings (FV-5.19); without this, submission
/// of a sheet with warnings is rejected with their list.
/// </param>
/// <param name="SheetCopyId">RS: sheet copy (<c>sheetCopyId</c> from <c>GET …/tables</c>); <c>null</c> - the original.</param>
public sealed record SheetWorkflowRequest(
    int SheetDefId, int PeriodKey, bool AcknowledgeWarnings = false, long? SheetCopyId = null);

/// <summary>Request to approve a sheet.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Approved"><c>true</c> - approve, <c>false</c> - reject.</param>
/// <param name="Reason">Reason; required on rejection.</param>
/// <param name="SheetCopyId">RS: sheet copy; <c>null</c> - the original.</param>
/// <param name="ConfirmedImpact">B80 N5: confirmation of the impact on dependent documents (required by the source link policy).</param>
/// <param name="ExpectedStatusRevision">
/// ✎ Audit BL-1: the approval-state revision the approver saw (<c>statusRevision</c> from <c>GET …/changes</c>); a different one at
/// the moment of the decision - <c>409 err.ECR-DOC-0409.approvalStateChanged</c> (with the current <c>statusRevision</c>). Optional:
/// without it the server does not compare (old client; a month of a yearly sheet the approver did not open).
/// </param>
public sealed record ApproveSheetRequest(
    int SheetDefId, int PeriodKey, bool Approved, string? Reason, long? SheetCopyId = null,
    ConfirmedImpactRequest? ConfirmedImpact = null, string? ExpectedStatusRevision = null);

/// <summary>B80 N5: request for an explicit recalculation of approved dependents.</summary>
/// <param name="SheetDefId">Source sheet.</param>
/// <param name="PeriodKey">Sheet period.</param>
/// <param name="Hash">Impact fingerprint (<c>GET …/source-impact?action=edit</c>).</param>
/// <param name="Reason">Reason (required).</param>
/// <param name="Months">✎ Edit months with which the person saw the impact (the same as in <c>GET …/source-impact?months=</c>).</param>
public sealed record RecalculateApprovedDependentsRequest(int SheetDefId, int PeriodKey, string? Hash, string? Reason, int[]? Months = null);

/// <summary>B80 N5 (D-554): confirmation of the impact of an action on a source document on dependent documents.</summary>
/// <param name="Hash">Impact fingerprint from <c>GET …/source-impact</c> (<c>impactHash</c>); stale - <c>409 impactChanged</c>.</param>
/// <param name="Reason">Reason; required under the <c>ConfirmWithReason</c> policy, goes to the security journal.</param>
/// <param name="RecalculateApproved">
/// B80 N5 (human decision 19.11): "also recalculate approved dependents" - only with the right
/// <c>Calculation.RecalculateApprovedDependents</c> (otherwise 403), a reason is required (otherwise 422), everything is journaled.
/// </param>
public sealed record ConfirmedImpactRequest(string? Hash, string? Reason, bool RecalculateApproved = false);

/// <summary>Request to reopen a submitted document.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Reason">Reason; required.</param>
/// <param name="SheetCopyId">RS: sheet copy; <c>null</c> - the original.</param>
/// <param name="ConfirmedImpact">B80 N5: confirmation of the impact on dependent documents (return from an approved source).</param>
public sealed record ReopenDocumentRequest(
    int SheetDefId, int PeriodKey, string Reason, long? SheetCopyId = null, ConfirmedImpactRequest? ConfirmedImpact = null);

/// <summary>New name of a sheet group (original and copies).</summary>
/// <param name="NameL10n">Name by language - the same form as <c>SaveSheetDefRequest.NameL10n</c>.</param>
public sealed record RenameSheetGroupRequest(IReadOnlyDictionary<string, string> NameL10n);

/// <summary>Request to change a document business key (FV-3.9).</summary>
/// <param name="BusinessKey">New key.</param>
/// <param name="ExpectedBusinessKey">The current key the person saw; a mismatch - 409.</param>
/// <param name="Reason">Reason; required, goes to the audit.</param>
public sealed record ChangeDocumentKeyRequest(string? BusinessKey, string? ExpectedBusinessKey, string? Reason);

/// <summary>Request to move a document to a new template version (FV-7.5).</summary>
/// <param name="TargetVersionId">Published version of the same template.</param>
/// <param name="Mode">Mode; without it - <c>Safe</c>.</param>
/// <param name="DryRun"><c>true</c> - report only, no changes (always synchronous: it is fast).</param>
/// <param name="Async">
/// <c>true</c> - the move (not a dry run) runs as a BACKGROUND job: the response is <c>202</c> with <c>jobId</c>, state -
/// <c>GET /jobs/{jobId}</c>. Default <c>false</c> - as before, synchronous with <c>200</c> and a report
/// (backward compatibility for external callers; the web client passes <c>true</c>).
/// </param>
/// <param name="TableRenames">
/// Optional "was -> became" map of table (and column) codes for a structure renamed in the target version
/// (e.g. <c>T9a_03 → T9a_17a</c>): without it a table with a new code is "new" and the old one is "gone", and values entered in it
/// block the move (<c>dataLoss</c>). Applies only where there is no match by code; a contradiction with the version
/// pair - <c>422 ECR-SCHM-0422</c> (<c>renameConflict</c>). Rights are the same as for the move.
/// </param>
/// <param name="AcceptGuardedOverwrite">
/// ACC-OW (optional; absent or <c>null</c> = <c>false</c>): <c>true</c> - do not refuse <c>guardedWithData</c> where the "changed interpretation" is only a NEW cell
/// formula of the target version on a cell with an already entered value (the <c>CellFormula</c> field in the report): the value
/// moves over, and the recalculation after the move replaces it with the formula result. Default <c>false</c> (behavior without
/// the flag is unchanged). Other <c>guardedWithData</c> classes (narrowing, type, unit, reference book, required-ness, row
/// mode) and submitted/approved sheets (<c>409 sheetsLocked</c>) are NOT lifted by the flag. What will be overwritten,
/// the dry run shows before consent: <c>guardedOverwritable</c>, <c>guardedOverwrittenItems</c>.
/// </param>
/// <param name="LookupRemaps">
/// Optional maps of Lookup entries by HEADER fields: <c>[{target:{kind:"header",code}, mappings:[{from,to}]}]</c>, where
/// <c>from</c> is an entry of the source reference book, <c>to</c> - of the target version's reference book. They apply only to a field whose
/// reference book changed between versions (otherwise the target in the report has <c>applied = false</c>). A full map (every used value
/// has a suitable counterpart: exists, in the new reference book, active, not deleted, valid in the project window) removes
/// <c>guardedWithData</c> from the field and rewrites the header value in the same transaction; a partial one - <c>422 ECR-SCHM-0422</c>
/// (<c>migrateLookupNotMapped</c>), nothing written. Extra pairs are ignored. Lookup columns (<c>kind = column</c>)
/// are not supported (<c>422 migrateLookupRemapInvalid</c>). No recalculation is queued. Without the field the behavior is unchanged.
/// </param>
/// <param name="BackupConfirmation">
/// Confirmation of a database backup before the move (path and/or backup time, up to 500 characters). Optional for small
/// projects; when 500,000 values or more are moved - required: without it <c>422 ECR-SCHM-0422</c>
/// (<c>migrateBackupRequired</c>), nothing written. The value is written to the security journal (start and end of the move).
/// </param>
/// <param name="AllowLockedDocuments">
/// Optional (absent or <c>null</c> = <c>false</c>): consent to rewrite Lookup values in the HEADER of documents that have
/// submitted or approved sheets (<c>lookupRemaps</c>). Without consent such documents - <c>422 ECR-SCHM-0422</c>
/// (<c>migrateLookupLockedDocuments</c>), nothing written; their count is shown by the dry run before consent
/// (<c>lockedDocumentCount</c>). Does not affect submitted/approved sheets (<c>409 sheetsLocked</c>) or a move without maps.
/// </param>
/// <param name="Range">
/// RPT-STABLE Part B. Move scope: <c>WholeProject</c> (default; behavior as before - all project periods, at any
/// time) or <c>FromMonth</c> (from period <c>fromPeriodKey</c>). For <c>FromMonth</c> periods &lt; X stay on the old
/// structure identifiers, INCLUDING submitted/approved ones; periods ≥ X move to the new version; new project
/// periods go to the new version; submitted/approved are checked only for periods ≥ X. If the project has a table with
/// months in columns (Q-17) and X is not January, the whole year moves from JANUARY of that year: the response carries
/// <c>effectiveFromPeriodKey</c> and the warning <c>effectiveFromShiftedToJanuary</c>. X must be ≥ the start of the last
/// segment of the project's version scale (<c>GET /projects/{id}/template-versions</c>); <c>WholeProject</c> is possible only when
/// the scale has one segment. Errors (<c>422 ECR-SCHM-0422</c>): <c>migrateFromMonthRequired</c>,
/// <c>migrateFromMonthInvalid</c>, <c>migrateFromMonthBeforeSegment</c>, <c>migrateWholeProjectMultiVersion</c>,
/// <c>migrateTargetNotPublished</c>.
/// </param>
/// <param name="FromPeriodKey">Period X (<c>Year*100+No</c>) for <c>Range = FromMonth</c>; ignored for <c>WholeProject</c>.</param>
public sealed record MigrateDocumentVersionRequest(
    int TargetVersionId,
    Application.Documents.VersionMigration.VersionMigrationMode? Mode,
    bool DryRun,
    bool Async = false,
    IReadOnlyList<Application.Documents.VersionMigration.VersionMigrationTableRename>? TableRenames = null,
    bool? AcceptGuardedOverwrite = null,
    IReadOnlyList<Application.Documents.VersionMigration.VersionMigrationLookupRemap>? LookupRemaps = null,
    bool? AllowLockedDocuments = null,
    string? BackupConfirmation = null,
    Application.Documents.VersionMigration.VersionMigrationRange? Range = null,
    int? FromPeriodKey = null);

/// <summary>Export request.</summary>
/// <param name="IncludeFormulas">
/// Add formulas to the export (FV-4.2): <c>xlsx</c> - translate expressions into
/// Excel syntax; <c>csv</c>/<c>json</c> - the raw expression in the language of the project's
/// expression editor (no translation, since there is no cell grid there).
/// </param>
/// <param name="IncludeStyles">Carry over template styles.</param>
/// <param name="Language">Language of headings.</param>
/// <param name="PeriodKey">Export period (R-A6).</param>
/// <param name="Format"><c>xlsx</c> (default), <c>csv</c> (zip, a file per table) or <c>json</c> - FV-4.2.</param>
/// <remarks>
/// ⚠ The period is required: submission, approval and recalculation work per
/// period, and "export of the whole document" would mean a workbook in which it is impossible to
/// say which column belongs to which month.
/// </remarks>
public sealed record ExportRequest(
    bool IncludeFormulas, bool IncludeStyles, string Language, int PeriodKey, string? Format = null);

/// <summary>Request to export the "Calculation results" overview for a year.</summary>
/// <param name="Year">Year.</param>
/// <param name="Layout"><c>pivot</c> (months as columns, default) or <c>long</c> (a row per output x month).</param>
/// <param name="Language">Language of labels (<c>en</c>, <c>ru</c>, <c>kz</c>).</param>
/// <param name="Filtered"><c>true</c> - "as filtered" (the fields below are the same filters as on screen); otherwise the whole document.</param>
/// <param name="Query">Search.</param>
/// <param name="Sheet">Sheet (<c>sheetDefId</c>).</param>
/// <param name="Methodology">Methodology code or <c>formula</c>.</param>
/// <param name="Substance">Substance code.</param>
/// <param name="ProblemsOnly">Only "problem" ones.</param>
public sealed record CalculationYearExportRequest(
    int Year,
    string? Layout = null,
    string? Language = null,
    bool Filtered = false,
    string? Query = null,
    int? Sheet = null,
    string? Methodology = null,
    string? Substance = null,
    bool ProblemsOnly = false);

/// <summary>Request to apply an import.</summary>
/// <param name="PreviewToken">Token of the previously built diff.</param>
/// <param name="OverwriteRows">
/// ✎ AN-114 (D-338). Rows for which the person deliberately overwrites other people's edits
/// made after the workbook export (preview conflicts
/// <c>err.ECR-CELL-0409.importRowChangedSinceExport</c>, their values -
/// <c>ImportPreview.overwritable</c>). Absent/empty - conflicting rows are not
/// applied, the rest are (AN-103). A row that was not such a conflict -
/// 422 <c>ECR-IMP-0422</c> (<c>overwriteNotConflict</c>).
/// </param>
public sealed record ImportApplyRequest(
    string PreviewToken, IReadOnlyList<Ecr.Application.Ports.ImportOverwriteRow>? OverwriteRows = null);

/// <summary>Result of validating a document for a period.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">The period the validation was run for.</param>
/// <param name="Messages">Remarks of ALL levels.</param>
/// <param name="Validated">
/// Whether the document has been validated at all for this period. <c>false</c> - validation has not yet
/// been run, and an empty <c>Messages</c> then does NOT mean "no remarks"
/// (`X-32`, `A7-28`).
/// </param>
/// <remarks>
/// ⚠ <c>200</c> means "validation ran", not "no remarks": the decision
/// whether it can be submitted is made by the client by the presence of an <c>Error</c> level.
/// </remarks>
/// <param name="ValidatedAt">
/// ✎ UAT 08.11 (d4): when the validation ran (UTC); <c>null</c> - validation has not yet been run. An empty list
/// of Issues without this moment does not say WHEN exactly "nothing was found".
/// </param>
/// <param name="ValidatedPeriods">
/// ✎ LAND-YEAR L6: only <c>year=true</c> - the months of the year that were validated (ascending); <c>null</c> - a single period.
/// </param>
public sealed record ValidationResultResponse(
    long DocumentId,
    int PeriodKey,
    IReadOnlyList<ValidationFindingDto> Messages,
    bool Validated,
    DateTime? ValidatedAt = null,
    IReadOnlyList<int>? ValidatedPeriods = null);

/// <summary>One validation remark.</summary>
/// <param name="Severity">Level: <c>Error</c>, <c>Warning</c>, <c>Info</c>.</param>
/// <param name="RuleCode">Rule code.</param>
/// <param name="Message">Text, already localized.</param>
/// <param name="TableDefId">
/// The table in which the remark was found.
/// </param>
/// <param name="RowKey">Row; <c>null</c> - a table remark.</param>
/// <param name="ColumnCode">Column; <c>null</c> - a row remark.</param>
/// <param name="BlocksSave">Whether it blocks saving.</param>
/// <remarks>
/// ⛔ <c>TableDefId</c> is part of the ADDRESS, not a reference field. A sheet contains
/// several tables, and a row key is unique only within its own: without the table
/// the pair <c>(RowKey, ColumnCode)</c> points to as many cells as the sheet's tables
/// have such a row. <c>ValidationMessage.TableDefId</c> had carried this address for a long
/// time - the mapping to the DTO dropped it, so the client received
/// a remark from which it could not navigate to the cell unambiguously.
/// </remarks>
/// <param name="DisplayCode">
/// Code for showing to a person (A3): for a Check finding - the relation code without the service <c>REL-</c> and the suffix
/// <c>_vN</c> (version number) appended by the template clone; for other rules - the same <c>RuleCode</c>.
/// ⛔ <c>RuleCode</c> is NOT changed: <c>GetValidationResultHandler</c> matches stored findings with
/// relations by it, and the client - the finding's address.
/// </param>
/// <param name="ColumnHeader">
/// ✎ D-584: column heading in the reader's language (from the template version snapshot); <c>null</c> - no column or unknown.
/// </param>
/// <param name="Methodologies">
/// ✎ D-584: codes of methodologies that need the column (<c>ECR-CALC-0437</c>); <c>null</c> - for other remarks.
/// </param>
/// <param name="PeriodKey">
/// ✎ LAND-YEAR L6: only <c>GET …/validation?year=true</c> - the period of the validation run that produced the remark (a month of the year);
/// <c>null</c> - a single-period response.
/// </param>
/// <param name="MessageKey">
/// ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0): the catalog key of an engine/submission-gate message (<c>err.ECR-SUB-4221.…</c>) -
/// the KIND of the finding without parsing text and without <c>tableDefId</c>; <c>null</c> - a table-rule finding. The key parameters are not
/// returned outward (the Check source values are only in the stored result). The anonymized "hidden" one is returned by the key
/// <c>err.ECR-SUB-4221.hiddenIssues</c>.
/// </param>
public sealed record ValidationFindingDto(
    string Severity, string RuleCode, string Message, int TableDefId, string? RowKey, string? ColumnCode, bool BlocksSave,
    string? DisplayCode = null, int? PeriodKey = null, string? ColumnHeader = null, IReadOnlyList<string>? Methodologies = null,
    string? MessageKey = null)
{
    /// <summary>
    /// A response finding from a validation message - ONE mapping for "Validate", the stored result and the year.
    /// </summary>
    /// <param name="message">Validation message (already localized for the reader).</param>
    /// <param name="periodKey">Run period - yearly read only.</param>
    public static ValidationFindingDto From(Ecr.Application.Validation.ValidationMessage message, int? periodKey = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        return new ValidationFindingDto(
            message.Severity.ToString(), message.RuleCode, message.Message,
            message.TableDefId, message.RowKey, message.ColumnCode, message.BlocksSave,
            DisplayCodeOf(message.RuleCode), periodKey, message.ColumnHeader, message.Methodologies,
            Ecr.Application.Validation.HiddenValidationIssues.PublicKeyOf(message));
    }

    private const string RelationPrefix = "REL-";

    /// <summary>
    /// Code for showing: <c>REL-CHK_TOT_v5</c> → <c>CHK_TOT</c>. Only the trailing <c>_v</c> + digits suffix;
    /// codes of non-relations (<c>cfg.ValidationRule</c>, <c>ECR-…</c>) - as is.
    /// </summary>
    /// <param name="ruleCode">Rule code.</param>
    public static string DisplayCodeOf(string ruleCode)
    {
        ArgumentNullException.ThrowIfNull(ruleCode);

        if (!ruleCode.StartsWith(RelationPrefix, StringComparison.Ordinal))
        {
            return ruleCode;
        }

        var relation = ruleCode[RelationPrefix.Length..];
        var digits = relation.Length;

        while (digits > 0 && relation[digits - 1] is >= '0' and <= '9')
        {
            digits--;
        }

        if (digits < relation.Length && digits >= 2 && relation[digits - 2] == '_' && relation[digits - 1] == 'v')
        {
            relation = relation[..(digits - 2)];
        }

        return relation.Length > 0 ? relation : ruleCode;
    }
}

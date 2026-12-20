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
    /// <summary>Перелік документів. Право <c>Document.View</c>.</summary>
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
    /// ✎ D-450: власники документів, які користувач бачить, — для вибору у фільтрі переліку «Власник». Право
    /// <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Та сама межа видимості, що й перелік вище (проєкти з роллю + документи-надання D-443 з порахованими межами), а
    /// документи, де читачеві закрито хоч щось, не рахуються: вибір не називає людей, яких перелік не показав би.
    /// Не більше 50 рядків (<c>ListDocumentsHandler.MaxOwners</c>); решту знаходить <c>q</c> (підрядок імені).
    /// </remarks>
    [HttpGet("owners")]
    [ProducesResponseType<DocumentOwnersResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Owners(
        [FromQuery] int? projectId, [FromQuery] int? periodKey, [FromQuery] string? q, CancellationToken ct)
        => Ok(await listDocuments.HandleOwnersAsync(projectId, periodKey, q, ct).ConfigureAwait(false));

    /// <summary>
    /// Усі версії шаблону серед документів, які користувач бачить, — для вибору у фільтрі переліку «Version». Право
    /// <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Та сама межа видимості, що й перелік: версія, наявна лише в невидимих документах, не називається. Версія — за
    /// <c>periodKey</c> (без нього — чинна версія проєкту), як у колонці «Version». Не більше 200 версій.
    /// </remarks>
    [HttpGet("template-versions")]
    [ProducesResponseType<DocumentTemplateVersionsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TemplateVersions(
        [FromQuery] int? projectId, [FromQuery] int? periodKey, CancellationToken ct)
        => Ok(await listDocuments.HandleTemplateVersionsAsync(projectId, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ b27: роки, у яких видимі читачеві проєкти мають періоди, — варіанти фільтра «Year» переліку. Право
    /// <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Межа — та сама, що в переліку (проєкти з грантом читання і правом <c>Document.View</c>): рік лише невидимих
    /// проєктів не називається. Один запит замість календаря кожного проєкту.
    /// </remarks>
    [HttpGet("years")]
    [ProducesResponseType<DocumentYearsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Years(CancellationToken ct)
        => Ok(await listYears.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Зведення переліку за період (<c>BE-09</c>). Право <c>Document.View</c>.</summary>
    /// <remarks>
    /// ⚠ Лічить лише документи, які користувач БАЧИТЬ, — тією самою межею
    /// грантів, що й перелік вище; інакше смуга й таблиця під нею розійдуться.
    /// Потрібен місяць (<c>periodKey</c>) або ✎ 2026-11-07 (Period clarity) рік (<c>year</c> без <c>periodKey</c>) — за
    /// тим самим правилом року, що й фільтр стану переліку; без обох стан документа не визначений (<c>D-93</c>), 422.
    /// За рік <c>staleResultsCount</c>/<c>staleResultsMineCount</c> — 0 (застарілість належить місяцю).
    /// ✎ B147 (B75): документи версії шаблону без подання й затвердження — окреме число <c>noApproval</c>, поза
    /// п'ятьма числами стану (те саме дає фільтр <c>state=NoApproval</c> переліку).
    /// </remarks>
    [HttpGet("summary")]
    [ProducesResponseType<Ecr.Application.Documents.Dto.DocumentListSummaryResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Summary(
        [FromQuery] int? periodKey, [FromQuery] int? projectId, [FromQuery] int? year, CancellationToken ct)
        => Ok(await listSummary.HandleAsync(projectId, periodKey, year, ct).ConfigureAwait(false));

    /// <summary>Створює документ. Право <c>Document.Create</c>.</summary>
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

    /// <summary>Документ і його аркуші. Право <c>Document.View</c>.</summary>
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

    /// <summary>Видаляє документ-чернетку. Право <c>Document.Delete</c>.</summary>
    /// <remarks>
    /// Лише чернетку: хоч один аркуш поданий, погоджений, відхилений або вже
    /// проходив погодження — <c>409</c> <c>ECR-DOC-0409</c> із причиною.
    /// Чужий документ — <c>404</c>, як і неіснуючий.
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

    /// <summary>Змінює бізнес-ключ документа (ФВ-3.9). Право <c>Document.ChangeKey</c>.</summary>
    /// <remarks>
    /// Причина обов'язкова (<c>422</c>); ключ зайнятий, застарілий <c>expectedBusinessKey</c>
    /// або аркуш поданий/погоджений — <c>409</c> <c>ECR-DOC-0409</c>.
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

    /// <summary>Поточні значення шапки документа. Право <c>Document.View</c>.</summary>
    [HttpGet("{id:long}/header")]
    [ProducesResponseType<DocumentHeaderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DocumentHeaderDto>> GetHeader(long id, CancellationToken ct)
        => Ok(await getHeader.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Оновлює значення полів шапки документа. Право — грант <c>Write</c> на
    /// проєкт документа (через <c>IAccessDecisionService</c>, як і <c>PATCH
    /// …/cells</c> — без окремого функціонального права).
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

    /// <summary>Валідація документа. Право <c>Document.View</c>.</summary>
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
    /// Останній результат перевірки. Право <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Читання, а не повторний прогін (директива №09 `W8` п.3, `S-19`).
    /// Підсумок зберігався давно (`ФВ-5.19`), і прочитати його не міг ніхто:
    /// <c>IValidationResultStore.GetLatestAsync</c> не мав жодного виклику.
    /// Ціна видна на екрані — перелік зауважень жив рівно до перезавантаження
    /// сторінки, і щоб побачити його знову, оператор мусив ЗАПУСТИТИ
    /// перевірку заново.
    ///
    /// ⚠ «Зауважень немає» і «ще не перевіряли» — різні відповіді, і показувати
    /// першу замість другої означає повідомити неправду про готовність. Тому
    /// неперевірений документ віддає <c>validated: false</c>, а не порожній
    /// перелік сам по собі.
    ///
    /// ✎ `X-32`: доти це розрізнення несла відповідь <c>404</c>. Але «ще не
    /// перевіряли» — звичайний стан кожного нового документа, а не помилка:
    /// КОЖНЕ відкриття такого документа давало червоний рядок у консолі
    /// браузера («Failed to load resource: 404») і невдалий запит у мережі —
    /// шум, за яким справжні відмови перестають помічати. Тепер це <c>200</c>
    /// з тим самим змістом, названим полем.
    /// </remarks>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="year">
    /// ✎ LAND-YEAR L6: документ річної розкладки — останні результати всіх місяців року періоду разом, кожне зауваження з
    /// <c>periodKey</c> прогону, що його дав; інша розкладка — один період.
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

    /// <summary>Перерахунок документа, або лише одного його аркуша. Право <c>Document.View</c> у проєкті документа + видимість (Read); проєктний перерахунок — <c>Calculation.Recalculate</c>.</summary>
    /// <remarks>
    /// Довга операція — у фон із прогресом; повертає <c>jobId</c>, а не результат.
    /// <c>SheetDefId</c> звужує перерахунок до одного аркуша (Q-331); без нього —
    /// увесь документ, як і раніше.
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
    /// Версії, на які можна перенести документ (ФВ-7.5). Право <c>Template.Edit</c>.
    /// </summary>
    [HttpGet("{id:long}/migrate-version")]
    [ProducesResponseType<Application.Documents.VersionMigration.DocumentVersionMigrationTargetsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Application.Documents.VersionMigration.DocumentVersionMigrationTargetsDto>> MigrationTargets(
        long id, CancellationToken ct)
        => Ok(await migrateVersion.ListTargetsAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Переносить документ на нову версію шаблону (ФВ-7.5). Право <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Версія шаблону живе на проєкті, тож переносяться всі документи проєкту
    /// разом — звіт каже скільки (<c>documentCount</c>). <c>dryRun = true</c>
    /// лише рахує наслідки й нічого не змінює. Режим <c>Safe</c> відмовляє, якщо
    /// зникло б або змінило тлумачення бодай одне введене значення,
    /// <c>Presentation</c> — на будь-яку структурну різницю версій
    /// (<c>422 ECR-SCHM-0422</c>). Подані чи затверджені аркуші — <c>409 ECR-DOC-0409</c>.
    /// Перенос великого проєкту (мільйони значень) триває десятки хвилин, що довше за таймаути проксі й
    /// браузера. З <c>async = true</c> (не сухий прогін) він іде фоновою задачею: <c>202</c> з <c>jobId</c>,
    /// прогрес і підсумок — <c>GET /jobs/{jobId}</c>; перевірки прав і цілі — ті самі й одразу (<c>404</c>, <c>403</c>,
    /// <c>409</c>, <c>422</c>), відмови за даними (<c>ECR-SCHM-0422</c>) задача повертає станом <c>Failed</c> з кодом.
    /// Повторний запит того самого автора, поки перенос проєкту йде, повертає той самий <c>jobId</c>; чужий —
    /// <c>409 ECR-JOB-0409</c>. Сухий прогін завжди синхронний.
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

    /// <summary>Подання аркуша на погодження.</summary>
    /// <remarks>
    /// ФВ-5.19: при непідтверджених попередженнях — <c>422</c> <c>ECR-SUB-4221</c> з
    /// <c>messageKey = err.ECR-SUB-4221.warningsNeedConfirmation</c> і переліком;
    /// повтор із <c>acknowledgeWarnings = true</c> подає й пише підтвердження в аудит.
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

    /// <summary>Погодження або відхилення аркуша.</summary>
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
    /// B80 N5 (D-554): що зачепить затвердження чи повернення в роботу аркуша документа-джерела — залежні документи й
    /// місяці (які вже затверджено), політика зв'язки (<c>None</c> | <c>Warn</c> | <c>ConfirmWithReason</c> | <c>Block</c>)
    /// і відбиток впливу для <c>confirmedImpact</c>. Видимість — як у самої дії.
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
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:long}/source-impact")]
    [ProducesResponseType<SourceImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SourceImpactDto>> GetSourceImpact(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, [FromQuery] string action,
        [FromQuery] long? sheetCopyId, [FromQuery] int[]? months, CancellationToken ct)
        => Ok(await sourceImpact.HandleAsync(id, sheetDefId, periodKey, action, sheetCopyId, ct, months).ConfigureAwait(false));

    /// <summary>
    /// B80 N5 (D-554, рішення людини 19.11): адміністратор явно просить перерахувати і ЗАТВЕРДЖЕНІ залежні документи-споживачі
    /// аркуша-джерела. Право <c>Calculation.RecalculateApprovedDependents</c> (інакше 403), причина обов'язкова (422),
    /// відбиток впливу — з <c>GET …/source-impact?action=edit</c> (застарілий — 409). Усе логується.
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
    /// Відкриває поданий документ. Право <c>Document.Reopen</c>.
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
    /// Додає порожню копію аркуша («Додати копію»): ті самі таблиці й формули, без даних, у КОЖНОМУ періоді. Право
    /// <c>Document.Create</c> + запис у проєкт.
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
    /// Видаляє копію аркуша з даними всіх періодів; решта копій групи перенумеровується. Право <c>Document.Create</c> + запис у проєкт.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetCopyId">Copy (<c>sheetCopyId</c> from <c>GET …/tables</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <c>409</c> <c>ECR-DOC-0409</c>: <c>sheetCopyIsOriginal</c> — це оригінал; <c>sheetCopyHasWorkflow</c> — копія подана чи
    /// затверджена хоч в одному періоді (<c>periodKey</c>, <c>status</c>). Зрізи подань лишаються.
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
    /// Таблиці документа за період. Право <c>Document.View</c>.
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
    /// Заповненість таблиць документа за період. Право <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period; table instances exist separately for each (R-A6).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Окремий маршрут, а не поля в <c>DocumentTableDto</c> сусіднього
    /// <c>GET …/tables</c>: той віддає СТРУКТУРУ (що є в документі) і
    /// читається один раз на відкриття, а це — СТАН (скільки введено), який
    /// змінюється після кожного запису. Склеїти їх означало б або
    /// перечитувати структуру заради лічильника, або показувати лічильник
    /// із моменту відкриття сторінки.
    ///
    /// ⛔ <c>errorCount</c>/<c>warningCount</c> приходять <c>null</c>, доки
    /// документ за цей період не перевіряли. Нуль тут був би тією самою
    /// неправдою, що й «0 зауважень» у неперевіреного документа
    /// (<c>A7-28</c>): у клієнта має лишитися змога показати «—», а не
    /// зелений нуль. Сусідній <c>GET …/validation</c> тримає той самий поділ
    /// полем <c>validated: false</c> (`X-32`).
    /// </remarks>
    [HttpGet("{id:long}/tables/status")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Documents.Dto.TableStatusDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> TablesStatus(long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await tableStatus.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Числа, які дав розрахунок методологій. Право <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period; results are partitioned by it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Окремий маршрут, а не поле зрізу таблиці, і це <c>D-69</c>: результат
    /// методології НЕ потрапляє в <c>doc.CellValue</c> — інакше нічний
    /// перерахунок писав би десятки мільйонів рядків у партиції документів. У
    /// документ він приходить посиланням через <c>cfg.CalculationBinding</c>.
    ///
    /// ⛔ Доти побачити це число було НІДЕ: перерахунок завершувався успіхом,
    /// значення лягало в <c>calc.CalculationResult</c>, і жоден маршрут його не
    /// віддавав. Тобто питання «чи порахувала методологія правильно» мало рівно
    /// одну відповідь — <c>SELECT</c> у базі.
    ///
    /// ⚠ Віддаються числа АКТУАЛЬНОГО прогону, не останнього за часом: прогін,
    /// який упав, лишає по собі частину рядків, і суміш двох версій методології
    /// на екрані виглядала б цілком правдоподібно.
    /// </remarks>
    [HttpGet("{id:long}/calculation-results")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Calculations.Dto.CalculationResultDto>>(
        StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationResults(
        long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await calculationResults.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Зведення «Calculation results» за рік (CALC-RESULTS.md): місяці, таблиці з лічильниками виходів і «проблем»,
    /// варіанти фільтрів — без чисел. Право <c>Calculation.View</c>.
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
    /// ⚠ Огляд року одним запитом (усі числа) важив 9 МБ на документі Land; тепер зведення — кілобайти, а числа —
    /// сторінками таблиці (<c>…/year/rows</c>). Лічильники рахуються з тими самими фільтрами, що й сторінки.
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
    /// Сторінка виходів однієї таблиці огляду року: 12 значень масивом, довідники — лише сторінки. Право
    /// <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="year">Year (2000…2100).</param>
    /// <param name="table">Table key from the summary (<c>tables[].key</c>).</param>
    /// <param name="cursor">
    /// Курсор наступної сторінки (<c>nextCursor</c> попередньої); порожньо — перша. Зіпсований або виданий до
    /// перерахунку чи з іншими фільтрами — 422, клієнт читає таблицю з початку.
    /// </param>
    /// <param name="limit">Page size (1…1000, default 200).</param>
    /// <param name="q">Search.</param>
    /// <param name="sheet">Sheet.</param>
    /// <param name="methodology">Methodology code or <c>formula</c>.</param>
    /// <param name="substance">Substance code.</param>
    /// <param name="problems">Only "problem" ones.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Таблиця, якої читач не бачить, — 200 із <c>total = 0</c>, як таблиця без виходів (без оракула існування).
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
    /// Експорт огляду року в <c>.xlsx</c> (фоном, як експорт документа). Право <c>Document.Export</c> і
    /// <c>Calculation.View</c>; книгу забирають через <c>GET …/export/{exportId}</c>.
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
    /// Стан актуального прогону документа за період: рядки без правила (D14). Право <c>Calculation.View</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Інформація, а не помилка: рядок, якому не підійшло жодне правило (напр. статус не Running), у розрахунку
    /// не бере участі. Відповідь не містить профілю часу по модулях і чужих документів прогону.
    /// </remarks>
    [HttpGet("{id:long}/calculation-run")]
    [ProducesResponseType<Ecr.Application.Calculations.Dto.CalculationRunStatusDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationRun(
        long id, [FromQuery] int periodKey, CancellationToken ct)
        => Ok(await calculationRunStatus.HandleAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// Поточні проблеми розрахунку документа за період і копію аркуша: рядки без правила (AN-69). Право <c>Document.View</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Лише поточні проблеми останнього проходу; без <c>sheetCopyId</c> — оригінал аркуша. Рядки схованих таблиць
    /// у відповіді відсутні; невидимий документ — 404.
    ///
    /// ✎ LAND-YEAR L6: документ річної розкладки — кожен рядок несе <c>monthNumber</c> (місяць прогону); з
    /// <c>year=true</c> — проблеми всіх місяців року періоду разом (межі читання — свого місяця). Інша розкладка —
    /// <c>monthNumber = null</c>, прапор нічого не змінює.
    /// </remarks>
    [HttpGet("{id:long}/calculation-issues")]
    [ProducesResponseType<Ecr.Application.Calculations.Dto.CalculationIssuesDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CalculationIssues(
        long id, [FromQuery] int periodKey, [FromQuery] long? sheetCopyId, CancellationToken ct,
        [FromQuery] bool year = false)
        => Ok(await calculationIssues.HandleAsync(id, periodKey, sheetCopyId, ct, year).ConfigureAwait(false));

    /// <summary>
    /// ✎ D-565 (PERF-03): кроки розрахунку одного рядка в актуальному прогоні — «який крок упав і з якими входами» для
    /// проблеми <c>StepError</c>. Право <c>Calculation.View</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Кроків може не бути, бо прогін їх не записав (трасування методології вимкнено): факт прогону — у відповіді
    /// (<c>notRecordedMethodologyIds</c>), а не порожнеча. Невидимий документ чи схована таблиця — 404.
    /// </remarks>
    [HttpGet("{id:long}/calculation-steps")]
    [ProducesResponseType<CalculationStepsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CalculationSteps(
        long id, [FromQuery] int periodKey, [FromQuery] long tableInstanceId, [FromQuery] string rowKey,
        CancellationToken ct)
        => Ok(await calculationSteps.HandleAsync(id, periodKey, tableInstanceId, rowKey, ct).ConfigureAwait(false));

    /// <summary>Експорт у <c>.xlsx</c>. Право <c>Document.Export</c>.</summary>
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
    /// Віддає побудовану книгу. Право <c>Document.Export</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Ідентифікатор експорту приходить у повідомленні прогресу задачі:
    /// саме тому побудова повертає <c>202</c> з <c>jobId</c>, а не файл.
    /// Книга живе годину — довше тримати немає сенсу, це знімок даних на
    /// момент побудови.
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
    /// <remarks>Import **always** goes through a diff preview (FR-4.3): applying is a separate call.</remarks>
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
        // someone else's work (FR-4.3).
        await using var stream = file.OpenReadStream();

        return Ok(await previewImport.HandleAsync(id, stream, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Застосування раніше переглянутого імпорту. Право <c>Document.Import</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ 202 з jobId — лише для diff, що перевищує поріг
    /// <see cref="Ecr.Application.Documents.ApplyImportHandler.LargeImportThreshold"/>
    /// (директива №11, T10 #45); звичайний, невеликий імпорт лишається 200 із
    /// результатом одразу, як і раніше.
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
/// Необов'язкове. ⛔ `V-11`: документ заводиться на версії шаблону ПРОЄКТУ;
/// поле, якщо задане, мусить із нею збігатися (інакше <c>422</c>
/// <c>err.ECR-DOC-0422.versionNotProject</c>). Клієнту його надсилати не треба:
/// склад аркушів для діалогу дає <c>GET /projects/{id}/document-template</c>.
/// </param>
/// <param name="SheetDefIds">Аркуші, які входять у документ.</param>
/// <param name="Name">
/// Людське ім'я документа мовами каталогу; <c>null</c> — без імені.
/// Опційне і суто презентаційне: <c>BusinessKey</c> лишається технічним
/// ключем незалежно від нього (директива "людське ім'я документа").
/// </param>
/// <param name="TemplateId">
/// ✎ B74 P3 (D-576): шаблон проєкту, за яким заводиться документ; <c>null</c> — основний шаблон. Версія — чинна версія
/// цього шаблону в проєкті; шаблон поза проєктом — <c>422 err.ECR-DOC-0422.templateNotInProject</c>.
/// </param>
public sealed record CreateDocumentRequest(
    int ProjectId,
    IReadOnlyList<int> SheetDefIds,
    IReadOnlyDictionary<string, string>? Name = null,
    int? TemplateVersionId = null,
    int? TemplateId = null);

/// <summary>Дія над документом у межах одного періоду.</summary>
/// <param name="PeriodKey">Період; <c>Рік*100 + Номер</c> (R-A6).</param>
public sealed record DocumentPeriodRequest(int PeriodKey);

/// <summary>Request to recalculate a document (Q-331).</summary>
/// <param name="PeriodKey">Period; <c>Year*100 + Number</c> (R-A6).</param>
/// <param name="SheetDefId">
/// Аркуш; <c>null</c> — увесь документ (поведінка до Q-331). Заданий —
/// звужує перерахунок до ОДНОГО аркуша (директива паритету зі старою
/// системою, прогалина 2): вхідні дані читаються як і раніше з усього
/// документа, звужується лише те, ЩО ЗАПИСУЄТЬСЯ.
/// </param>
/// <param name="Full">
/// ✎ PERF-01 (D-564a): документ річної розкладки — «Повний перерахунок» усіх відкритих місяців року (право
/// <c>Calculation.Recalculate</c>, інакше 403). <c>false</c> (типово) — лише місяці зі зміненими входами й місяць на екрані.
/// </param>
public sealed record RecalculateDocumentRequest(int PeriodKey, int? SheetDefId = null, bool Full = false);

/// <summary>Sheet x period - the address of a workflow operation.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="AcknowledgeWarnings">
/// Подавач підтвердив попередження валідації (ФВ-5.19); без цього подання
/// аркуша з попередженнями відхиляється з їхнім переліком.
/// </param>
/// <param name="SheetCopyId">RS: копія аркуша (<c>sheetCopyId</c> з <c>GET …/tables</c>); <c>null</c> — оригінал.</param>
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
/// ✎ Аудит BL-1: ревізія стану погодження, яку бачив погоджувач (<c>statusRevision</c> з <c>GET …/changes</c>); інша на
/// момент рішення — <c>409 err.ECR-DOC-0409.approvalStateChanged</c> (з поточною <c>statusRevision</c>). Необов'язкова:
/// без неї сервер не порівнює (старий клієнт; місяць річного аркуша, який погоджувач не відкривав).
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
/// B80 N5 (рішення людини 19.11): «перерахувати також затверджені залежні» — лише з правом
/// <c>Calculation.RecalculateApprovedDependents</c> (інакше 403), причина обов'язкова (інакше 422), усе в журналі.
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

/// <summary>Request to change a document business key (FR-3.9).</summary>
/// <param name="BusinessKey">New key.</param>
/// <param name="ExpectedBusinessKey">The current key the person saw; a mismatch - 409.</param>
/// <param name="Reason">Reason; required, goes to the audit.</param>
public sealed record ChangeDocumentKeyRequest(string? BusinessKey, string? ExpectedBusinessKey, string? Reason);

/// <summary>Request to move a document to a new template version (FR-7.5).</summary>
/// <param name="TargetVersionId">Published version of the same template.</param>
/// <param name="Mode">Mode; without it - <c>Safe</c>.</param>
/// <param name="DryRun"><c>true</c> - report only, no changes (always synchronous: it is fast).</param>
/// <param name="Async">
/// <c>true</c> — перенос (не сухий прогін) іде ФОНОВОЮ задачею: відповідь <c>202</c> з <c>jobId</c>, стан —
/// <c>GET /jobs/{jobId}</c>. Типово <c>false</c> — як і раніше, синхронно з <c>200</c> і звітом
/// (зворотна сумісність зовнішніх викликачів; веб-клієнт передає <c>true</c>).
/// </param>
/// <param name="TableRenames">
/// Необов'язкова мапа «було → стало» кодів таблиць (і колонок) для структури, перейменованої в цільовій версії
/// (напр. <c>T9a_03 → T9a_17a</c>): без неї таблиця з новим кодом — «нова», а стара — «зникла», і введені в неї
/// значення блокують перенос (<c>dataLoss</c>). Діє лише там, де відповідника за кодом немає; суперечність парі
/// версій — <c>422 ECR-SCHM-0422</c> (<c>renameConflict</c>). Права ті самі, що й у переносу.
/// </param>
/// <param name="AcceptGuardedOverwrite">
/// ACC-OW (необов'язкове; відсутнє або <c>null</c> = <c>false</c>): <c>true</c> — не відмовляти <c>guardedWithData</c> там, де «змінене тлумачення» — це лише НОВА комірочна
/// формула цільової версії на комірці з уже введеним значенням (поле <c>CellFormula</c> у звіті): значення
/// переїздить, а перерахунок після переносу замінює його результатом формули. Типово <c>false</c> (поведінка без
/// прапора незмінна). Інші класи <c>guardedWithData</c> (звуження, тип, одиниця, довідник, обов'язковість, режим
/// рядків) і подані/затверджені аркуші (<c>409 sheetsLocked</c>) прапор НЕ знімає. Те, що буде перезаписано,
/// сухий прогін показує до згоди: <c>guardedOverwritable</c>, <c>guardedOverwrittenItems</c>.
/// </param>
/// <param name="LookupRemaps">
/// Необов'язкові мапи записів Lookup по полях ШАПКИ: <c>[{target:{kind:"header",code}, mappings:[{from,to}]}]</c>, де
/// <c>from</c> — запис вихідного довідника, <c>to</c> — запису довідника цільової версії. Діють лише для поля, чий
/// довідник між версіями змінився (інакше ціль у звіті має <c>applied = false</c>). Повна мапа (кожне вжите значення
/// має придатний відповідник: існує, у новому довіднику, активний, не видалений, чинний у вікні проєкту) знімає з поля
/// <c>guardedWithData</c> і переписує значення в шапці в тій самій транзакції; часткова — <c>422 ECR-SCHM-0422</c>
/// (<c>migrateLookupNotMapped</c>), нічого не записано. Зайві пари ігноруються. Колонки Lookup (<c>kind = column</c>)
/// не підтримуються (<c>422 migrateLookupRemapInvalid</c>). Перерахунок не ставиться. Без поля поведінка незмінна.
/// </param>
/// <param name="BackupConfirmation">
/// Підтвердження резервної копії бази перед переносом (шлях і/або час бекапу, до 500 символів). Необов'язкове для малих
/// проєктів; коли переноситься 500 000 значень і більше — обов'язкове: без нього <c>422 ECR-SCHM-0422</c>
/// (<c>migrateBackupRequired</c>), нічого не записано. Значення пишеться в журнал безпеки (початок і завершення переносу).
/// </param>
/// <param name="AllowLockedDocuments">
/// Необов'язкове (відсутнє або <c>null</c> = <c>false</c>): згода переписати значення Lookup у ШАПЦІ документів, що мають
/// подані чи затверджені аркуші (<c>lookupRemaps</c>). Без згоди такі документи — <c>422 ECR-SCHM-0422</c>
/// (<c>migrateLookupLockedDocuments</c>), нічого не записано; їх кількість сухий прогін показує до згоди
/// (<c>lockedDocumentCount</c>). Не впливає на подані/затверджені аркуші (<c>409 sheetsLocked</c>) і на перенос без мап.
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
/// <param name="FromPeriodKey">Період X (<c>Рік*100+№</c>) для <c>Range = FromMonth</c>; для <c>WholeProject</c> ігнорується.</param>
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

/// <summary>Запит на експорт.</summary>
/// <param name="IncludeFormulas">
/// Додати формули у вивантаження (ФВ-4.2): <c>xlsx</c> — транслювати вирази в
/// Excel-синтаксис; <c>csv</c>/<c>json</c> — сирий вираз мовою редактора
/// виразів проєкту (без трансляції, бо там немає сітки клітинок).
/// </param>
/// <param name="IncludeStyles">Carry over template styles.</param>
/// <param name="Language">Language of headings.</param>
/// <param name="PeriodKey">Export period (R-A6).</param>
/// <param name="Format"><c>xlsx</c> (default), <c>csv</c> (zip, a file per table) or <c>json</c> - FR-4.2.</param>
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
/// ✎ AN-114 (D-338). Рядки, для яких людина свідомо перезаписує чужі правки,
/// зроблені після експорту книги (конфлікти перегляду
/// <c>err.ECR-CELL-0409.importRowChangedSinceExport</c>, їхні значення —
/// <c>ImportPreview.overwritable</c>). Відсутнє/порожнє — конфліктні рядки не
/// застосовуються, решта — так (AN-103). Рядок, що не був таким конфліктом, —
/// 422 <c>ECR-IMP-0422</c> (<c>overwriteNotConflict</c>).
/// </param>
public sealed record ImportApplyRequest(
    string PreviewToken, IReadOnlyList<Ecr.Application.Ports.ImportOverwriteRow>? OverwriteRows = null);

/// <summary>Result of validating a document for a period.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">The period the validation was run for.</param>
/// <param name="Messages">Remarks of ALL levels.</param>
/// <param name="Validated">
/// Чи документ за цей період узагалі перевіряли. <c>false</c> — перевірку ще не
/// запускали, і порожній <c>Messages</c> тоді НЕ означає «зауважень немає»
/// (`X-32`, `A7-28`).
/// </param>
/// <remarks>
/// ⚠ <c>200</c> means "validation ran", not "no remarks": the decision
/// whether it can be submitted is made by the client by the presence of an <c>Error</c> level.
/// </remarks>
/// <param name="ValidatedAt">
/// ✎ UAT 08.11 (d4): коли виконано перевірку (UTC); <c>null</c> — перевірку ще не запускали. Порожній перелік
/// Issues без цього моменту не каже, КОЛИ саме «нічого не знайдено».
/// </param>
/// <param name="ValidatedPeriods">
/// ✎ LAND-YEAR L6: лише <c>year=true</c> — місяці року, які перевіряли (за зростанням); <c>null</c> — один період.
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
/// Таблиця, у якій знайдено зауваження.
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
/// Код для показу людині (A3): для знахідки Check — код зв'язку без службових <c>REL-</c> і суфікса
/// <c>_vN</c> (номер версії), який дописує клон шаблону; для решти правил — той самий <c>RuleCode</c>.
/// ⛔ <c>RuleCode</c> НЕ змінюється: за ним <c>GetValidationResultHandler</c> зіставляє збережені знахідки
/// із зв'язками, а клієнт — адресу знахідки.
/// </param>
/// <param name="ColumnHeader">
/// ✎ D-584: заголовок колонки мовою читача (зі знімка версії шаблону); <c>null</c> — без колонки чи невідомо.
/// </param>
/// <param name="Methodologies">
/// ✎ D-584: коди методологій, яким потрібна колонка (<c>ECR-CALC-0437</c>); <c>null</c> — для решти зауважень.
/// </param>
/// <param name="PeriodKey">
/// ✎ LAND-YEAR L6: лише <c>GET …/validation?year=true</c> — період прогону перевірки, що дав зауваження (місяць року);
/// <c>null</c> — відповідь одного періоду.
/// </param>
/// <param name="MessageKey">
/// ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0): ключ каталогу повідомлення двигуна/воріт подання (<c>err.ECR-SUB-4221.…</c>) —
/// ВИД знахідки без розбору тексту й без <c>tableDefId</c>; <c>null</c> — знахідка правила таблиці. Параметри ключа назовні
/// не віддаються (значення джерела Check — лише в збереженому результаті). Знеособлене «приховане» віддається ключем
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
    /// <param name="ruleCode">Код правила.</param>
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

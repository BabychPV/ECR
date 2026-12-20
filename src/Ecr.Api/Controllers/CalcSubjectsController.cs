using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-calc-subject: calculations without a document — subjects (flaring calculation types FLERT_INT_SG…), their periods,
/// run and approval (DESIGN-pi-composition-methodology §4, human 09.12 Q4 "separate entities").
/// </summary>
/// <remarks>
/// Permissions: read <c>Calculation.View</c>, run <c>Calculation.Recalculate</c>, approval <c>Document.ApproveAny</c>,
/// returning an approved month to work <c>Calculation.ReopenSubjectPeriod</c>, "year → source project" entries —
/// <c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c> (like changing a stream).
/// ⛔ An approved period is immutable: run and repeated approval — 409.
/// </remarks>
[ApiController]
[Route("api/v1/calc-subjects")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.CalcSubject)] // ✎ L-review #1300 MED-4: in the trash — neither changed nor run
public sealed class CalcSubjectsController(
    CalcSubjectService service,
    ExportCalcSubjectResultsHandler export,
    CalcSubjectStreamService streams,
    Ecr.Application.Sources.SourceStreamFromRolesHandler inputs,
    ReopenCalcSubjectPeriodHandler reopen) : ControllerBase
{
    /// <summary>
    /// ✎ integ-pi-source-wizard lane 5: "Add input from PI" — a collection entity with column roles becomes a stream input (source,
    /// event ID, key, range, date, watermark and the <c>Input</c> view columns — from the roles; the rest of the configuration unchanged).
    /// Permission <c>Integration.Manage</c>; columns are checked on the first rows of the view, as when changing a stream.
    /// </summary>
    /// <param name="id">Stream.</param>
    /// <param name="body">Collection entity.</param>
    /// <param name="ct">Cancellation.</param>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost("{id:int}/inputs")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AddInput(
        int id, [FromBody] Ecr.Application.Sources.AddCalcSubjectInputRequest body, CancellationToken ct)
        => Ok(await inputs.AddInputAsync(id, body, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: PI stream configuration (<c>Calculation.View</c>; the query text — only with <c>Integration.View</c>/<c>Integration.Manage</c>, SRC-4).</summary>
    /// <param name="id">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/stream")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStream(int id, CancellationToken ct)
        => Ok(await streams.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: creates a stream (<c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c>, SRC-4); columns are checked on the first rows of the view.</summary>
    /// <param name="body">Configuration.</param>
    /// <param name="ct">Cancellation.</param>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "DataSourceId")]
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost("streams")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateStream([FromBody] CalcSubjectStreamDto body, CancellationToken ct)
    {
        var created = await streams.CreateAsync(body, ct).ConfigureAwait(false);
        return Created($"/api/v1/calc-subjects/{created.Id}/stream", created);
    }

    /// <summary>✎ integ-calc-pi-1: replaces a stream entirely (<c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c>, SRC-4).</summary>
    /// <param name="id">Stream.</param>
    /// <param name="body">Configuration.</param>
    /// <param name="ct">Cancellation.</param>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "DataSourceId")]
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPut("{id:int}/stream")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateStream(int id, [FromBody] CalcSubjectStreamDto body, CancellationToken ct)
        => Ok(await streams.UpdateAsync(id, body, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: queues a stream sync (<c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c>, SRC-4): 202 with <c>jobId</c>.</summary>
    /// <param name="id">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/sync")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Sync(int id, CancellationToken ct)
    {
        var jobId = await streams.StartSyncAsync(id, ct).ConfigureAwait(false);
        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>✎ integ-calc-pi-1: stream sync state (<c>Calculation.View</c>).</summary>
    /// <param name="id">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/sync-state")]
    [ProducesResponseType<CalcSubjectSyncStateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SyncState(int id, CancellationToken ct)
        => Ok(await streams.SyncStateAsync(id, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: stream state chain with counters, including "outside projects" (<c>Calculation.View</c>).</summary>
    /// <param name="id">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/pipeline")]
    [ProducesResponseType<CalcSubjectPipelineDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Pipeline(int id, CancellationToken ct)
        => Ok(await streams.PipelineAsync(id, ct).ConfigureAwait(false));

    /// <summary>List of subjects and the current user's permissions.</summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<CalcSubjectListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await service.ListAsync(ct).ConfigureAwait(false));

    /// <summary>Subject periods (state, last run), newest to oldest.</summary>
    /// <param name="id">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/periods")]
    [ProducesResponseType<IReadOnlyList<CalcSubjectPeriodDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Periods(int id, CancellationToken ct)
        => Ok(await service.ListPeriodsAsync(id, ct).ConfigureAwait(false));

    /// <summary>Results of the subject's current run for a period.</summary>
    /// <param name="id">Subject.</param>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/periods/{periodKey:int}/results")]
    [ProducesResponseType<CalcSubjectResultsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Results(int id, int periodKey, CancellationToken ct)
        => Ok(await service.ResultsAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>Queues a subject run for a period: 202 with <c>jobId</c>.</summary>
    /// <param name="id">Subject.</param>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/run")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Run(int id, int periodKey, CancellationToken ct)
    {
        var jobId = await service.StartRunAsync(id, periodKey, ct).ConfigureAwait(false);
        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>Approves a period: afterwards the results are immutable.</summary>
    /// <param name="id">Subject.</param>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/approve")]
    [ProducesResponseType<CalcSubjectPeriodDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Approve(int id, int periodKey, CancellationToken ct)
        => Ok(await service.ApproveAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ project-window (stage 4, §7.6): returns an approved period to work (Approved → Open) with a mandatory reason. Permission
    /// <c>Calculation.ReopenSubjectPeriod</c>; 409 — the period is not approved, the month has no single owner project, the owner
    /// is outside the project window or in the archive; 422 — no reason. The entry goes to the structural change log.
    /// </summary>
    /// <param name="id">Subject.</param>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="request">Reason.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/reopen")]
    [ProducesResponseType<CalcSubjectPeriodDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Reopen(
        int id, int periodKey, [FromBody] ReopenCalcSubjectPeriodRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await reopen.HandleAsync(id, periodKey, request.Reason, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ project-window ("year → source project" screen): source project entries of the calculation documents by the period's years
    /// (<c>Calculation.View</c>); <c>canManage</c> — whether the caller can change them.
    /// </summary>
    /// <param name="id">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/source-projects")]
    [ProducesResponseType<CalcSubjectSourceYearsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SourceProjects(int id, CancellationToken ct)
        => Ok(await service.ListSourceYearsAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ project-window: projects that can be set as the source for a year — visible to the caller, not in the archive and matching
    /// the year (permissions — as when changing a stream). 422 — year out of range.
    /// </summary>
    /// <param name="id">Subject.</param>
    /// <param name="year">Period year.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/source-projects/{year:int}/candidates")]
    [ProducesResponseType<IReadOnlyList<CalcSubjectSourceCandidateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SourceProjectCandidates(int id, int year, CancellationToken ct)
        => Ok(await service.ListSourceYearCandidatesAsync(id, year, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ project-window: sets the source project for a year — adds an entry or replaces the project (<c>Integration.Manage</c> +
    /// <c>Calculation.ManageSourceBinding</c>, like changing a stream). 422 — year out of range, no such project, project does not match
    /// the year, no change reason (<c>reason</c> is mandatory, up to 400 characters, goes to the log); 409 — project in the archive, the year
    /// has approved months or the entry for this year was just created by another request. The same project again — no change. The entry goes to the
    /// structural change log.
    /// </summary>
    /// <param name="id">Subject.</param>
    /// <param name="year">Period year.</param>
    /// <param name="request">Project and change reason.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("{id:int}/source-projects/{year:int}")]
    [ProducesResponseType<CalcSubjectSourceYearsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetSourceProject(
        int id, int year, [FromBody] SetCalcSubjectSourceYearRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await service.SetSourceYearAsync(id, year, request.ProjectId, request.Reason, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ project-window: removes the source project entry for a year (permissions — as when changing a stream). 409 — the year has approved months;
    /// 422 — no reason (<c>reason</c> in the request body is mandatory, up to 400 characters, goes to the log) or the year is out of range;
    /// no entry — no change. The entry goes to the structural change log.
    /// </summary>
    /// <param name="id">Subject.</param>
    /// <param name="year">Period year.</param>
    /// <param name="request">Deletion reason; without a body — the same 422 denial as without a reason.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("{id:int}/source-projects/{year:int}")]
    [ProducesResponseType<CalcSubjectSourceYearsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RemoveSourceProject(
        int id, int year, [FromBody] RemoveCalcSubjectSourceYearRequest? request, CancellationToken ct)
        => Ok(await service.RemoveSourceYearAsync(id, year, request?.Reason, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ integ-flert-ui: Excel workbook of subject results for a period ("Flaring" filter: all subjects or one), with
    /// <c>rpt.v_FlaringResults</c>.
    /// </summary>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="subjectId">Subject; without it — all.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("export")]
    // ✎ AZ-7: a workbook of up to 200,000 rows per request synchronously — the same bucket of 6/min per user as the other downloads (PT-6).
    [EnableRateLimiting(Security.DocumentExportRateLimitPolicy.PolicyName)]
    // ⚠ The response is a FILE, not JSON.
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces(ExportCalcSubjectResultsHandler.ContentType)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Export([FromQuery] int periodKey, [FromQuery] int? subjectId, CancellationToken ct)
    {
        var file = await export.HandleAsync(periodKey, subjectId, ct).ConfigureAwait(false);

        // ⚠ A stream, not bytes: the workbook lies in a temporary file, and FileResult closes it itself.
        return File(file.Content, file.ContentType, file.FileName);
    }
}

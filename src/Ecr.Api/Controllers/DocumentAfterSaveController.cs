// src/Ecr.Api/Controllers/DocumentAfterSaveController.cs
using Ecr.Api.Security;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ perf phase 2 (human: "the most productive solution for all cases"): what the document page reads AFTER
/// saving a cell — with two requests instead of six. Until then PATCH was followed by: recalculation job polling (2 s, ×2),
/// <c>calc-status</c>, a quiet check, another <c>calc-status</c>, <c>tables/status</c> and the yearly check result.
/// </summary>
/// <remarks>
/// ⛔ Separate endpoints, not new fields on the old ones: <c>GET /jobs/{id}</c>, <c>calc-status</c>, <c>validate</c>,
/// <c>validation</c>, <c>tables/status</c> stay as they were for the remaining consumers. Permissions — the same handlers, i.e. the same
/// checks and denials. The check stays under the same per-user limit (<see cref="DocumentValidateRateLimitPolicy"/>),
/// waiting for the job is a read, with no limit.
/// </remarks>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentAfterSaveController(
    GetJobStatusHandler jobStatus,
    GetDocumentCalcStatusHandler calcStatus,
    ValidateDocumentHandler validate,
    GetValidationResultHandler validationResult,
    GetTableStatusHandler tableStatusHandler,
    IBackgroundJobScheduler scheduler,
    GetTableSliceHandler slices,
    GetCalculationIssuesHandler calculationIssues,
    Ecr.Application.Security.IAccessDecisionService access,
    Ecr.Api.Auth.CurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// ✎ fx-cell-commit-3-requests: the largest number of slices that <c>settle</c> returns together with the job end. The grid re-reads only
    /// the visible mounted tables of the sheet; beyond the limit the client does not ask for them and re-reads them as before.
    /// </summary>
    public const int MaxSettleTables = 8;

    /// <summary>The longest the server holds the request while waiting for the job to end.</summary>
    public const int MaxWaitMs = 20_000;

    /// <summary>First pause between job state reads while the server waits; then doubles, up to <see cref="MaxPollStep"/>.</summary>
    internal static readonly TimeSpan FirstPollStep = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest pause between job state reads.</summary>
    internal static readonly TimeSpan MaxPollStep = TimeSpan.FromSeconds(2);

    /// <summary>The most months in one quiet check (year + margin).</summary>
    public const int MaxMonths = 13;

    /// <summary>
    /// End of a recalculation queued by an edit: the job state (waits up to <paramref name="waitMs"/> while it is queued or
    /// running) together with the document calculation state for the period, read AFTER the job ended. Permission — as in
    /// <c>GET /jobs/{jobId}</c> and <c>calc-status</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="jobId">The edit's recalculation job.</param>
    /// <param name="periodKey">Screen period.</param>
    /// <param name="waitMs">How long to wait for the end (0..20000); 0 — respond immediately.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="tables">
    /// ✎ fx-cell-commit-3-requests: table instances whose slices the grid would re-read after the job ends (≤ <see cref="MaxSettleTables"/>,
    /// the rest is dropped) — then they are in <see cref="JobSettleResponse.Slices"/> (compact form, like <c>GET …/tables/{id}/compact</c>).
    /// </param>
    /// <param name="issues">Return the calculation issues too (like <c>GET …/calculation-issues</c> with <paramref name="sheetCopyId"/> and <paramref name="year"/>).</param>
    /// <param name="sheetCopyId">Sheet copy for <paramref name="issues"/>; <c>null</c> — the original.</param>
    /// <param name="year">Issues of all months of the year (a "year" document), like <c>calculation-issues?year=true</c>.</param>
    /// <param name="tableStatus">Return the table state for the period too (like <c>GET …/tables/status</c>).</param>
    /// <remarks>
    /// Did not wait for the end — a response with the current job state (<c>Queued</c>/<c>Running</c>), the client asks again. No job —
    /// <c>404</c>, like <c>GET /jobs/{jobId}</c>.
    ///
    /// ✎ fx-cell-commit-3-requests (cell commit ≤ 3 requests): what the page used to re-read with SEPARATE requests after the job ended
    /// (slices, calculation issues, table state) — in this same response, read AFTER the job ended by the same
    /// handlers (the same permissions: a table the person cannot see is simply absent from the response). Only when the job has finished and
    /// written something (<c>writtenCount</c> ≠ 0 or unknown): nothing written — the client re-reads nothing. A read without
    /// side effects — therefore it stays a <c>GET</c>.
    /// </remarks>
    [HttpGet("{id:long}/jobs/{jobId}/settle")]
    [ProducesResponseType<JobSettleResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Settle(
        long id,
        string jobId,
        [FromQuery] int periodKey,
        [FromQuery] int? waitMs,
        CancellationToken ct,
        [FromQuery] long[]? tables = null,
        [FromQuery] bool issues = false,
        [FromQuery] long? sheetCopyId = null,
        [FromQuery] bool year = false,
        [FromQuery] bool tableStatus = false)
    {
        var wait = Math.Clamp(waitMs ?? 0, 0, MaxWaitMs);
        var timer = System.Diagnostics.Stopwatch.StartNew();

        // Full state (permission, message, queue position) — at the start and at the end; in between — only the job state, in one
        // read (review #1078 (1): the full handler counted the queue position every time too — SQL every 200 ms). The pause grows
        // 250 ms → 2 s: an edit job usually ends within a second, and a long queue does not cost frequent reads.
        var job = await jobStatus.HandleAsync(jobId, ct).ConfigureAwait(false);

        // ⛔ S-5 (audit 17.12): a job of ANOTHER document — the same response as "no job" (404): otherwise an old job
        // could be "waited for" from any document, each time triggering heavy reads.
        if (job?.DocumentId is { } jobDocument && jobDocument != id)
        {
            return NotFound();
        }

        var step = FirstPollStep;
        while (job is not null && IsPending(job) && timer.ElapsedMilliseconds < wait)
        {
            var left = TimeSpan.FromMilliseconds(wait - timer.ElapsedMilliseconds);
            await Task.Delay(step < left ? step : left, ct).ConfigureAwait(false);
            step = step * 2 < MaxPollStep ? step * 2 : MaxPollStep;
            var state = (await scheduler.GetStatusAsync(jobId, ct).ConfigureAwait(false)).State;
            if (!IsPendingState(state) || timer.ElapsedMilliseconds >= wait)
            {
                job = await jobStatus.HandleAsync(jobId, ct).ConfigureAwait(false);
            }
        }

        if (job is null)
        {
            return NotFound();
        }

        var status = await calcStatus.HandleAsync(id, periodKey, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        if (IsPending(job) || job.WrittenCount == 0)
        {
            return Ok(new JobSettleResponse(job, status));
        }

        var fresh = await SlicesAsync(id, tables, ct).ConfigureAwait(false);
        var calcIssues = issues
            ? await calculationIssues.HandleAsync(id, periodKey, sheetCopyId, ct, year).ConfigureAwait(false)
            : null;
        var tablesStatus = tableStatus
            ? await tableStatusHandler.HandleAsync(id, periodKey, ct).ConfigureAwait(false)
            : null;
        return Ok(new JobSettleResponse(job, status, fresh, calcIssues, tablesStatus));
    }

    /// <summary>
    /// Slices of the named tables after the job ends; a table the person cannot see or that is not in the document is skipped
    /// (the client re-reads it itself — and gets the same denial as before).
    /// </summary>
    private async Task<IReadOnlyList<CompactTableSliceDto>?> SlicesAsync(long documentId, long[]? tables, CancellationToken ct)
    {
        if (tables is not { Length: > 0 })
        {
            return null;
        }

        // Without a user in the session — no slices (the client re-reads them itself and gets the same denial as before).
        if (currentUser.UserId is not { } userId)
        {
            return null;
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var read = new List<CompactTableSliceDto>();
        foreach (var tableInstanceId in tables.Distinct().Take(MaxSettleTables))
        {
            try
            {
                var slice = await slices.HandleAsync(documentId, tableInstanceId, profile, currentUser.Language, ct).ConfigureAwait(false);
                read.Add(CompactTableSliceDto.From(slice));
            }
            catch (Ecr.Application.Errors.EcrException)
            {
                // Denial (permission, foreign table) — no slice: the client re-reads it separately, as before.
            }
        }

        return read;
    }

    /// <summary>
    /// Quiet check after saving: checks the months of the saved cells (like <c>POST …/validate</c> for each), and in the same
    /// response — the table state, the calculation state and, for a "year" document, the yearly check result. Permission — as in
    /// <c>validate</c>.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="request">Screen period, months to check, whether the document is a "year".</param>
    /// <param name="clock">Clock (the run moment).</param>
    /// <param name="budget">Shared counter of check runs: months beyond the first are charged from it.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:long}/revalidate")]
    [EnableRateLimiting(DocumentValidateRateLimitPolicy.PolicyName)]
    [ProducesResponseType<RevalidateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Revalidate(
        long id,
        [FromBody] RevalidateRequest request,
        [FromServices] Ecr.Domain.Abstractions.IClock clock,
        [FromServices] DocumentValidateBudget budget,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(budget);

        var anchor = PeriodKey.Parse(request.PeriodKey);
        var months = (request.Months is { Count: > 0 } asked ? asked : [request.PeriodKey])
            .Distinct()
            .Order()
            .Take(MaxMonths)
            .Select(PeriodKey.Parse)
            .ToList();

        // ✎ review #1078 (2): each month is a check run, like a separate `validate`: the first was paid for by the request limiter, the rest —
        // from the same user counter. Not enough — 429 by the same path as the limiter, with nothing checked.
        if (!budget.TryCharge(HttpContext, months.Count - 1))
        {
            await LoginRateLimiting.RejectAsync(
                    new Microsoft.AspNetCore.RateLimiting.OnRejectedContext { HttpContext = HttpContext, Lease = RefusedLease.Instance },
                    Ecr.Domain.Errors.ErrorCodes.TooManyRequests,
                    DocumentValidateRateLimitPolicy.DetailKey,
                    DocumentValidateRateLimitPolicy.DetailFallback,
                    ct)
                .ConfigureAwait(false);
            return new EmptyResult();
        }

        // Like the client's `validateMonths`: sequentially (the check is heavy), a month's error does not stop the rest, the first one — after all.
        var validations = new List<ValidationResultResponse>(months.Count);
        Exception? failure = null;
        foreach (var month in months)
        {
            try
            {
                var messages = await validate.HandleAsync(id, month, ct).ConfigureAwait(false);
                validations.Add(new ValidationResultResponse(
                    id,
                    month.Value,
                    [.. messages.Select(m => ValidationFindingDto.From(m))],
                    Validated: true,
                    ValidatedAt: DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc)));
            }
            catch (Ecr.Application.Errors.NotFoundException) when (month != anchor)
            {
                // ⛔ S-3 (audit 17.12): a month outside the scope of a role narrowed by months is neither checked nor returned
                // (the check denied with 404 before the run). The anchor — as before: its denial is the response to the request.
            }
            catch (Exception ex) when (ex is Ecr.Application.Errors.EcrException && failure is null)
            {
                failure = ex;
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        ValidationResultResponse? year = null;
        if (request.Year)
        {
            var stored = await validationResult.ReadYearAsync(id, anchor, ct).ConfigureAwait(false);
            year = stored is null
                ? new ValidationResultResponse(id, anchor.Value, [], Validated: false)
                : new ValidationResultResponse(
                    id,
                    anchor.Value,
                    [.. stored.Messages.Select(p => ValidationFindingDto.From(p.Message, p.PeriodKey))],
                    Validated: true,
                    ValidatedAt: DateTime.SpecifyKind(stored.RunAt, DateTimeKind.Utc),
                    ValidatedPeriods: stored.ValidatedPeriods);
        }

        var tables = await tableStatusHandler.HandleAsync(id, anchor.Value, ct).ConfigureAwait(false);
        var status = await calcStatus.HandleAsync(id, anchor.Value, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Ok(new RevalidateResponse(validations, year, tables, status));
    }

    private static bool IsPending(JobStatus job)
        => job.State is "Queued" or "Running" || string.Equals(job.EffectiveState, "FannedOut", StringComparison.Ordinal);

    private static bool IsPendingState(string? state) => state is "Queued" or "Running";
}

/// <summary>End of an edit's recalculation (<c>GET …/jobs/{jobId}/settle</c>).</summary>
/// <param name="Job">Job state — the same as <c>GET /jobs/{jobId}</c>.</param>
/// <param name="CalcStatus">Document calculation state for the period — the same as <c>calc-status</c>, read after the job.</param>
/// <param name="Slices">
/// ✎ fx-cell-commit-3-requests: slices of the tables named in the request (<c>tables</c>), read after the job ended — only when it
/// finished and wrote something; otherwise <c>null</c>. A table the person cannot see is absent here.
/// </param>
/// <param name="CalculationIssues">Calculation issues (request <c>issues=true</c>) after the job ended; otherwise <c>null</c>.</param>
/// <param name="TableStatus">Table state for the period (request <c>tableStatus=true</c>) after the job ended; otherwise <c>null</c>.</param>
public sealed record JobSettleResponse(
    JobStatus Job,
    DocumentCalcStatusDto CalcStatus,
    IReadOnlyList<CompactTableSliceDto>? Slices = null,
    Ecr.Application.Calculations.Dto.CalculationIssuesDto? CalculationIssues = null,
    IReadOnlyList<TableStatusDto>? TableStatus = null);

/// <summary>Quiet check after saving (<c>POST …/revalidate</c>).</summary>
/// <param name="PeriodKey">Screen period (anchor).</param>
/// <param name="Months">Months of the saved cells; empty — anchor only. More than 13 are dropped.</param>
/// <param name="Year">A "year" document: also return the yearly check result.</param>
public sealed record RevalidateRequest(int PeriodKey, IReadOnlyList<int>? Months = null, bool Year = false);

/// <summary>Quiet check response.</summary>
/// <param name="Validations">Result of each checked month (like <c>POST …/validate</c>), in ascending month order.</param>
/// <param name="YearValidation">Only <c>Year</c>: like <c>GET …/validation?year=true</c>; otherwise <c>null</c>.</param>
/// <param name="TableStatus">Like <c>GET …/tables/status</c> for the anchor.</param>
/// <param name="CalcStatus">Like <c>calc-status</c> for the anchor.</param>
public sealed record RevalidateResponse(
    IReadOnlyList<ValidationResultResponse> Validations,
    ValidationResultResponse? YearValidation,
    IReadOnlyList<TableStatusDto> TableStatus,
    DocumentCalcStatusDto CalcStatus);

/// <summary>Denial of topping up check permits — for the shared 429 response path (<c>Retry-After</c> — the minute window).</summary>
internal sealed class RefusedLease : System.Threading.RateLimiting.RateLimitLease
{
    /// <summary>The single instance.</summary>
    public static readonly RefusedLease Instance = new();

    /// <inheritdoc />
    public override bool IsAcquired => false;

    /// <inheritdoc />
    public override IEnumerable<string> MetadataNames => [System.Threading.RateLimiting.MetadataName.RetryAfter.Name];

    /// <inheritdoc />
    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
        if (string.Equals(metadataName, System.Threading.RateLimiting.MetadataName.RetryAfter.Name, StringComparison.Ordinal))
        {
            metadata = TimeSpan.FromMinutes(1);
            return true;
        }

        metadata = null;
        return false;
    }
}

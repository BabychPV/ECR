using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-archive-test-trigger (owner decision 16.12): FOR TEST STANDS ONLY — manual run of the nightly archive-transfer
/// conductor with a compressed schedule (L9 check without waiting for 03:45).
/// </summary>
/// <remarks>
/// ⛔ Off by default: enabled only by the configuration key <c>Testing:ArchiveTransferManualRun = true</c> in the stand's appsettings
/// (<see cref="ArchiveTransferManualRunOptions"/>), not by the UI or the database. Off — <c>404</c> with no body, as if the route did not exist; the permission
/// is then not even checked.
/// </remarks>
[ApiController]
[Route("api/v1/maintenance/archive-transfer")]
[Authorize]
public sealed class ArchiveTransferManualRunController(ArchiveTransferManualRunHandler handler) : ControllerBase
{
    /// <summary>
    /// Queues the nightly transfer conductor now, with a compressed schedule. Permission <c>System.RunJob</c>. Test
    /// stands only.
    /// </summary>
    /// <remarks>
    /// The same path as at night: plan → announcement (banner, emails) → after <c>Testing:ArchiveTransferManualRunAnnounceSeconds</c>
    /// (default 30 s) a pause → waiting for running jobs up to <c>Testing:ArchiveTransferManualRunDrainSeconds</c> (default 120 s)
    /// → restore from the archive by queue → transfer of ready years → <c>finally</c>: the pause state is cleared. The <c>itg.MaintenanceRun</c>
    /// (<c>archive-transfer</c>) journal steps have <c>manual: true</c>; security event
    /// <c>ArchiveTransferManualRunRequested</c>. State — <c>GET /api/v1/jobs/{jobId}</c>.
    /// <para>
    /// <c>404</c> — manual run disabled by configuration; <c>403</c> — no <c>System.RunJob</c>; <c>409</c>
    /// (<c>ECR-JOB-0409</c>) — the conductor is already running (maintenance window announced or pause, or a job is queued/running).
    /// </para>
    /// </remarks>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("run-now")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(void), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RunNow(CancellationToken ct)
    {
        if (!handler.Enabled)
        {
            // ⚠ Not NotFound(): [ApiController] would wrap it in ProblemDetails, while a route that does not exist answers 404 with no
            // body — a disabled endpoint must look exactly like that.
            Response.StatusCode = StatusCodes.Status404NotFound;
            return new EmptyResult();
        }

        var jobId = await handler.HandleAsync(ct).ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }
}

using Ecr.Application.Projects.Archive;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-archive-test-trigger (рішення власника 16.12): ЛИШЕ ДЛЯ ТЕСТОВИХ СТЕНДІВ — ручний запуск нічного диригента
/// перенесення в архів зі стиснутим розкладом (перевірка L9 без очікування 03:45).
/// </summary>
/// <remarks>
/// ⛔ Типово вимкнено: вмикає лише ключ конфігурації <c>Testing:ArchiveTransferManualRun = true</c> в appsettings стенда
/// (<see cref="ArchiveTransferManualRunOptions"/>), ні UI, ні база. Вимкнено — <c>404</c> без тіла, як маршруту немає; право
/// тоді навіть не перевіряється.
/// </remarks>
[ApiController]
[Route("api/v1/maintenance/archive-transfer")]
[Authorize]
public sealed class ArchiveTransferManualRunController(ArchiveTransferManualRunHandler handler) : ControllerBase
{
    /// <summary>
    /// Ставить нічний диригент перенесення в чергу зараз, зі стиснутим розкладом. Право <c>System.RunJob</c>. Лише тестові
    /// стенди.
    /// </summary>
    /// <remarks>
    /// Той самий шлях, що вночі: план → оголошення (банер, листи) → через <c>Testing:ArchiveTransferManualRunAnnounceSeconds</c>
    /// (типово 30 с) пауза → очікування запущених задач до <c>Testing:ArchiveTransferManualRunDrainSeconds</c> (типово 120 с)
    /// → повернення з архіву за чергою → перенесення готових років → <c>finally</c>: стан паузи знято. Кроки журналу
    /// <c>itg.MaintenanceRun</c> (<c>archive-transfer</c>) мають <c>manual: true</c>; подія безпеки
    /// <c>ArchiveTransferManualRunRequested</c>. Стан — <c>GET /api/v1/jobs/{jobId}</c>.
    /// <para>
    /// <c>404</c> — ручний запуск вимкнено конфігурацією; <c>403</c> — немає <c>System.RunJob</c>; <c>409</c>
    /// (<c>ECR-JOB-0409</c>) — диригент уже йде (вікно обслуговування оголошено чи пауза, або задача в черзі/виконується).
    /// </para>
    /// </remarks>
    /// <param name="ct">Скасування.</param>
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

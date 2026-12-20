using System.Diagnostics;
using System.Reflection;
using Ecr.Api.Startup;
using Ecr.Application.Health;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Facts about the running process and a command for the DBA (<c>BE-18</c>).</summary>
/// <remarks>
/// ⚠ The prefix is <c>/api/v1/health</c>, not <c>/health</c>: <c>/health/*</c> is the
/// monitoring checks middleware (<c>Program.cs</c>), which knows nothing about
/// functional rights. Here the handler checks the right, as in the rest of the API.
/// </remarks>
[ApiController]
[Route("api/v1/health")]
[Authorize]
public sealed class SystemHealthController(
    GetSystemFactsHandler facts,
    GetPartitionScriptHandler partitionScript,
    Ecr.Application.Documents.EditAssignments.ListOrphanedEditAssignmentsHandler orphans,
    Ecr.Application.Documents.EditAssignments.ReassignOrphanedEditAssignmentsHandler reassignOrphans,
    IHostEnvironment environment,
    Ecr.Api.Observability.FileLogStatus fileLog,
    IAuthenticationSchemeProvider schemes) : ControllerBase
{
    /// <summary>
    /// Версія, час старту, середовище, транспорт сповіщень, тека журналу. Право <c>System.ViewHealth</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("facts")]
    [ProducesResponseType<SystemFactsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<SystemFactsResponse>> Facts(CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();

        // The sign-in mode follows the actually registered schemes, as in the anonymous
        // `/public/bootstrap`, not the configuration key.
        var registered = await schemes.GetAllSchemesAsync().ConfigureAwait(false);
        var names = registered.Select(scheme => scheme.Name).ToHashSet(StringComparer.Ordinal);

        var host = new SystemHostFacts(
            typeof(SystemHealthController).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion,
            process.StartTime.ToUniversalTime(),
            environment.EnvironmentName,
            fileLog.Directory,
            SystemHostFacts.SignInModeOf(
                names.Contains(NegotiateDefaults.AuthenticationScheme),
                names.Contains(CookieAuthenticationDefaults.AuthenticationScheme)));

        return Ok(await facts.HandleAsync(host, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Готова команда для DBA на створення наступних партицій. Право <c>System.ViewHealth</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Лише ТЕКСТ (<c>D15-12</c>): застосунок не виконує DDL (<c>D-66</c>).
    /// </remarks>
    [HttpGet("partitions/script")]
    [Produces("text/plain")]
    [ProducesResponseType<string>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> PartitionScript(CancellationToken ct)
        => Content(await partitionScript.HandleAsync(ct).ConfigureAwait(false), "text/plain");

    /// <summary>
    /// ✎ access-gaps AC-19: передачі з вимкненим видавцем (за R7 не діють) — лічильник і перелік до 200. Право
    /// <c>System.ViewHealth</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("orphaned-edit-assignments")]
    [ProducesResponseType<Ecr.Application.Documents.EditAssignments.OrphanedEditAssignmentsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> OrphanedEditAssignments(CancellationToken ct)
        => Ok(await orphans.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ access-gaps AC-19: переприв'язати всі такі передачі (порцією до 200) до власників документів; вимкнений власник —
    /// пропуск. Право <c>Document.AdministerAll</c>; кожна — подія аудиту <c>EditAssignmentIssuerReassigned</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("orphaned-edit-assignments/reassign")]
    [ProducesResponseType<Ecr.Application.Documents.EditAssignments.OrphanedReassignResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ReassignOrphanedEditAssignments(CancellationToken ct)
        => Ok(await reassignOrphans.HandleAsync(ct).ConfigureAwait(false));
}

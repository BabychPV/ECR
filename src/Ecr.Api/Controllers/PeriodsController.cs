using Ecr.Application.Periods;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Operations on a period.</summary>
[ApiController]
[Route("api/v1/periods")]
[Authorize]
public sealed class PeriodsController(ReopenPeriodHandler reopen) : ControllerBase
{
    /// <summary>
    /// Відкриває закритий період. Право <c>Period.Reopen</c>.
    /// </summary>
    /// <remarks>
    /// Reopening a period and reopening a document are <b>different</b> operations with
    /// different rights (<c>D-67</c>). A reason is required: a closed period
    /// is a submitted reporting state, and changing it must be explained in the audit.
    /// <para>
    /// ⚠ Це <b>єдина</b> ручна зміна стану періоду (рішення людини
    /// <c>Q15-02</c>, директива №15 <c>BE-29</c>). <c>Open</c>, <c>Close</c> і
    /// <c>Archive</c> лишаються за <c>PeriodStateJob</c> — стан періоду має
    /// один календар, а не два джерела.
    /// </para>
    /// <para>
    /// ⛔ Відкриття не закритого періоду — <c>409 ECR-PRD-0409</c>, причина з
    /// самих пробілів — <c>422 ECR-PRD-0422</c>. Обидві відмови ухвалює домен
    /// (<c>Period.Reopen</c>), а не цей контролер.
    /// </para>
    /// </remarks>
    [HttpPost("{id:int}/reopen")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Reopen(
        int id, [FromBody] ReopenPeriodRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The Period.Reopen right is checked by the handler: it is dangerous, and the decision
        // must be made in the same place where the action is performed.
        await reopen.HandleAsync(id, request.Reason, request.Until, ct).ConfigureAwait(false);
        return NoContent();
    }
}

/// <summary>Запит на відкриття періоду.</summary>
/// <param name="Reason">Причина; обов'язкова, потрапляє в аудит.</param>
/// <param name="Until">
/// До якого моменту період лишається відкритим; <c>null</c> — до кінця
/// поточної доби в поясі майданчика.
/// </param>
/// <remarks>
/// ⛔ <c>null</c> is NOT "indefinitely", although that very word stood here.
/// <c>ReopenPeriodHandler</c> substitutes the end of the site day
/// (<c>EndOfSiteDay</c>, <c>D-68</c>), and an indefinite reopening does not exist
/// at all: <c>PeriodStateJob</c> returns the period to <c>Closed</c> as soon as
/// <c>ReopenedUntil</c> passes. A description promising otherwise reaches the client
/// in <c>openapi.snapshot.json</c> and <c>schema.d.ts</c> - i.e. it misleads
/// exactly the person building the button.
/// </remarks>
public sealed record ReopenPeriodRequest(string Reason, DateTime? Until);

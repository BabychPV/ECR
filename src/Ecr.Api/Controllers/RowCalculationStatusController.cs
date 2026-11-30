// src/Ecr.Api/Controllers/RowCalculationStatusController.cs
using Ecr.Application.Documents;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-8): «counted by / not counted by» of a row in the current calculation run (row
/// inspector). Separate controller: <see cref="DocumentsController"/> is a hot file of other lanes.
/// </summary>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class RowCalculationStatusController(GetRowCalculationStatusHandler handler) : ControllerBase
{
    /// <summary>Calculation status of one row in the current run. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="tableInstanceId">Table instance of the row.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:long}/calculation-row-status")]
    [ProducesResponseType<RowCalculationStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(
        long id, [FromQuery] int periodKey, [FromQuery] long tableInstanceId, [FromQuery] string rowKey, CancellationToken ct)
        => Ok(await handler.HandleAsync(id, periodKey, tableInstanceId, rowKey, ct).ConfigureAwait(false));
}

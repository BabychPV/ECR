using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>✎ integ-calc-pi-1: вʼюхи зовнішнього джерела (RTQP PI SQL Client) — лише читання.</summary>
/// <remarks>Запису в джерело немає (<c>D-44</c>); попередній перегляд потрібен для налаштування потоку розрахунку.</remarks>
[ApiController]
[Route("api/v1/sources")]
[Authorize]
public sealed class SourceViewsController(CalcSubjectStreamService streams) : ControllerBase
{
    /// <summary>✎ integ-calc-pi-1: перші рядки вʼюхи джерела (<c>Integration.Manage</c>).</summary>
    /// <param name="id">Джерело.</param>
    /// <param name="name">Вʼюха.</param>
    /// <param name="rangeColumn">Колонка часу; без неї — типова.</param>
    /// <param name="fromUtc">Від; без нього — останні 31 день.</param>
    /// <param name="toUtc">До; без нього — зараз.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/views/{name}/preview")]
    [ProducesResponseType<CalcSubjectViewPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> PreviewView(
        int id, string name, [FromQuery] string? rangeColumn, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct)
        => Ok(await streams.PreviewAsync(id, name, rangeColumn, fromUtc, toUtc, ct).ConfigureAwait(false));
}

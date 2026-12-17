using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-source-delete-cascade: видалення з'єднання, сутності збору й потоку — перегляд наслідків, м'яке видалення в кошик
/// (202 із задачею стирання після утримання), відновлення, кошик.
/// </summary>
/// <remarks>
/// <para>
/// Права: <c>Integration.Manage</c>; потік (і з'єднання/сутність, що тягнуть потоки) — ще й
/// <c>Calculation.ManageSourceBinding</c>. Порядок перевірок і коди відмов — <see cref="SourceDeleteHandler"/>.
/// </para>
/// <para>
/// ⚠ Тіло DELETE необов'язкове для моделі: без права — 403 раніше за розбір тіла; без назви — 422 <c>sourceDeleteNameMismatch</c>.
/// </para>
/// </remarks>
[ApiController]
[Authorize]
public sealed class SourceDeletionController(SourceDeleteHandler handler) : ControllerBase
{
    /// <summary>Наслідки видалення з'єднання.</summary>
    /// <param name="id">З'єднання.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("api/v1/data-sources/{id:int}/delete-impact")]
    [ProducesResponseType<SourceDeleteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DataSourceImpact(int id, CancellationToken ct)
        => await ImpactAsync(SourceDeletionKind.DataSource, id, ct).ConfigureAwait(false);

    /// <summary>Видаляє з'єднання (з усіма сутностями й потоками) у кошик.</summary>
    /// <param name="id">З'єднання.</param>
    /// <param name="request">Назва, причина, хеш наслідків.</param>
    /// <param name="ct">Скасування.</param>
    [HttpDelete("api/v1/data-sources/{id:int}")]
    [ProducesResponseType<SourceDeleteAccepted>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteDataSource(
        int id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] SourceDeleteRequest? request, CancellationToken ct)
        => await DeleteAsync(SourceDeletionKind.DataSource, id, request, ct).ConfigureAwait(false);

    /// <summary>Відновлює з'єднання з кошика.</summary>
    /// <param name="id">З'єднання.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("api/v1/data-sources/{id:int}/restore")]
    [ProducesResponseType<SourceDeletionView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestoreDataSource(int id, CancellationToken ct)
        => Ok(await handler.RestoreAsync(SourceDeletionKind.DataSource, id, ct).ConfigureAwait(false));

    /// <summary>Наслідки видалення сутності збору.</summary>
    /// <param name="id">Сутність.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("api/v1/sources/{id:int}/delete-impact")]
    [ProducesResponseType<SourceDeleteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EntityImpact(int id, CancellationToken ct)
        => await ImpactAsync(SourceDeletionKind.SourceEntity, id, ct).ConfigureAwait(false);

    /// <summary>Видаляє сутність збору (з підлеглими й потоками, що її читають) у кошик.</summary>
    /// <param name="id">Сутність.</param>
    /// <param name="request">Назва, причина, хеш наслідків.</param>
    /// <param name="ct">Скасування.</param>
    [HttpDelete("api/v1/sources/{id:int}")]
    [ProducesResponseType<SourceDeleteAccepted>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteEntity(
        int id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] SourceDeleteRequest? request, CancellationToken ct)
        => await DeleteAsync(SourceDeletionKind.SourceEntity, id, request, ct).ConfigureAwait(false);

    /// <summary>Відновлює сутність збору з кошика.</summary>
    /// <param name="id">Сутність.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("api/v1/sources/{id:int}/restore")]
    [ProducesResponseType<SourceDeletionView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestoreEntity(int id, CancellationToken ct)
        => Ok(await handler.RestoreAsync(SourceDeletionKind.SourceEntity, id, ct).ConfigureAwait(false));

    /// <summary>Наслідки видалення потоку.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("api/v1/calc-subjects/{id:int}/delete-impact")]
    [ProducesResponseType<SourceDeleteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> StreamImpact(int id, CancellationToken ct)
        => await ImpactAsync(SourceDeletionKind.CalcSubject, id, ct).ConfigureAwait(false);

    /// <summary>Видаляє потік у кошик.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="request">Назва, причина, хеш наслідків.</param>
    /// <param name="ct">Скасування.</param>
    [HttpDelete("api/v1/calc-subjects/{id:int}")]
    [ProducesResponseType<SourceDeleteAccepted>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteStream(
        int id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] SourceDeleteRequest? request, CancellationToken ct)
        => await DeleteAsync(SourceDeletionKind.CalcSubject, id, request, ct).ConfigureAwait(false);

    /// <summary>Відновлює потік з кошика.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("api/v1/calc-subjects/{id:int}/restore")]
    [ProducesResponseType<SourceDeletionView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestoreStream(int id, CancellationToken ct)
        => Ok(await handler.RestoreAsync(SourceDeletionKind.CalcSubject, id, ct).ConfigureAwait(false));

    /// <summary>Кошик: видалені, що стираються, стерті й відновлені (останні 200).</summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet("api/v1/source-deletions")]
    [ProducesResponseType<IReadOnlyList<SourceDeletionView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await handler.ListAsync(ct).ConfigureAwait(false));

    private async Task<IActionResult> ImpactAsync(SourceDeletionKind kind, int id, CancellationToken ct)
    {
        var impact = await handler.PreviewAsync(kind, id, ct).ConfigureAwait(false);
        Response.Headers[HeaderNames.ETag] = $"\"{impact.Version}\"";
        return Ok(impact);
    }

    private async Task<IActionResult> DeleteAsync(SourceDeletionKind kind, int id, SourceDeleteRequest? request, CancellationToken ct)
    {
        var ifMatch = Request.Headers[HeaderNames.IfMatch].ToString();
        var accepted = await handler.DeleteAsync(
                kind, id, ifMatch, request ?? new SourceDeleteRequest(string.Empty, string.Empty, string.Empty), ct)
            .ConfigureAwait(false);
        return Accepted(accepted);
    }
}

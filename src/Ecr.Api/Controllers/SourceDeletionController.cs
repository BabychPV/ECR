using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-source-delete-cascade: deleting a connection, a collection entity and a stream — consequence preview, soft deletion into the trash
/// (202 with an erase job after retention), restore, the trash.
/// </summary>
/// <remarks>
/// <para>
/// Rights: <c>Integration.Manage</c>; a stream (and a connection/entity that pull streams) — also
/// <c>Calculation.ManageSourceBinding</c>. The order of checks and refusal codes — <see cref="SourceDeleteHandler"/>.
/// </para>
/// <para>
/// ⚠ The DELETE body is optional for the model: without the right — 403 before body parsing; without the name — 422 <c>sourceDeleteNameMismatch</c>.
/// </para>
/// </remarks>
[ApiController]
[Authorize]
public sealed class SourceDeletionController(SourceDeleteHandler handler) : ControllerBase
{
    /// <summary>Consequences of deleting a connection.</summary>
    /// <param name="id">Connection.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("api/v1/data-sources/{id:int}/delete-impact")]
    [ProducesResponseType<SourceDeleteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DataSourceImpact(int id, CancellationToken ct)
        => WithETag(await handler.PreviewAsync(SourceDeletionKind.DataSource, id, ct).ConfigureAwait(false));

    /// <summary>Deletes a connection (with all entities and streams) into the trash.</summary>
    /// <param name="id">Connection.</param>
    /// <param name="request">Name, reason, consequence hash.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("api/v1/data-sources/{id:int}")]
    [ProducesResponseType<SourceDeleteAccepted>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteDataSource(
        int id, [FromBody] SourceDeleteRequest? request, CancellationToken ct)
    {
        var accepted = await handler.DeleteAsync(SourceDeletionKind.DataSource, id, IfMatch(), request ?? EmptyRequest, ct).ConfigureAwait(false);
        var jobId = accepted.JobId; // erase job: the client polls it via Location
        return Accepted(JobLocation(jobId), accepted);
    }

    /// <summary>Restores a connection from the trash.</summary>
    /// <param name="id">Connection.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("api/v1/data-sources/{id:int}/restore")]
    [ProducesResponseType<SourceDeletionView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestoreDataSource(int id, CancellationToken ct)
        => Ok(await handler.RestoreAsync(SourceDeletionKind.DataSource, id, ct).ConfigureAwait(false));

    /// <summary>Consequences of deleting a collection entity.</summary>
    /// <param name="id">Entity.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("api/v1/sources/{id:int}/delete-impact")]
    [ProducesResponseType<SourceDeleteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EntityImpact(int id, CancellationToken ct)
        => WithETag(await handler.PreviewAsync(SourceDeletionKind.SourceEntity, id, ct).ConfigureAwait(false));

    /// <summary>Deletes a collection entity (with subordinates and the streams that read it) into the trash.</summary>
    /// <param name="id">Entity.</param>
    /// <param name="request">Name, reason, consequence hash.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("api/v1/sources/{id:int}")]
    [ProducesResponseType<SourceDeleteAccepted>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteEntity(
        int id, [FromBody] SourceDeleteRequest? request, CancellationToken ct)
    {
        var accepted = await handler.DeleteAsync(SourceDeletionKind.SourceEntity, id, IfMatch(), request ?? EmptyRequest, ct).ConfigureAwait(false);
        var jobId = accepted.JobId; // erase job: the client polls it via Location
        return Accepted(JobLocation(jobId), accepted);
    }

    /// <summary>Restores a collection entity from the trash.</summary>
    /// <param name="id">Entity.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("api/v1/sources/{id:int}/restore")]
    [ProducesResponseType<SourceDeletionView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestoreEntity(int id, CancellationToken ct)
        => Ok(await handler.RestoreAsync(SourceDeletionKind.SourceEntity, id, ct).ConfigureAwait(false));

    /// <summary>Consequences of deleting a stream.</summary>
    /// <param name="id">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("api/v1/calc-subjects/{id:int}/delete-impact")]
    [ProducesResponseType<SourceDeleteImpactDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> StreamImpact(int id, CancellationToken ct)
        => WithETag(await handler.PreviewAsync(SourceDeletionKind.CalcSubject, id, ct).ConfigureAwait(false));

    /// <summary>Deletes a stream into the trash.</summary>
    /// <param name="id">Stream.</param>
    /// <param name="request">Name, reason, consequence hash.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("api/v1/calc-subjects/{id:int}")]
    [ProducesResponseType<SourceDeleteAccepted>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteStream(
        int id, [FromBody] SourceDeleteRequest? request, CancellationToken ct)
    {
        var accepted = await handler.DeleteAsync(SourceDeletionKind.CalcSubject, id, IfMatch(), request ?? EmptyRequest, ct).ConfigureAwait(false);
        var jobId = accepted.JobId; // erase job: the client polls it via Location
        return Accepted(JobLocation(jobId), accepted);
    }

    /// <summary>Restores a stream from the trash.</summary>
    /// <param name="id">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("api/v1/calc-subjects/{id:int}/restore")]
    [ProducesResponseType<SourceDeletionView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RestoreStream(int id, CancellationToken ct)
        => Ok(await handler.RestoreAsync(SourceDeletionKind.CalcSubject, id, ct).ConfigureAwait(false));

    /// <summary>Trash: deleted, being erased, erased and restored (the last 200).</summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("api/v1/source-deletions")]
    [ProducesResponseType<IReadOnlyList<SourceDeletionView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await handler.ListAsync(ct).ConfigureAwait(false));

    private static readonly SourceDeleteRequest EmptyRequest = new(string.Empty, string.Empty, string.Empty);

    private OkObjectResult WithETag(SourceDeleteImpactDto impact)
    {
        Response.Headers[HeaderNames.ETag] = $"\"{impact.Version}\"";
        return Ok(impact);
    }

    private string IfMatch() => Request.Headers[HeaderNames.IfMatch].ToString();

    /// <summary>Address of the erase job (the <c>Location</c> header of the 202 response).</summary>
    /// <param name="jobId">Job.</param>
    private static Uri JobLocation(string jobId)
        => new($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", UriKind.Relative);
}

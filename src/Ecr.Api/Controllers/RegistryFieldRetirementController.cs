using Ecr.Application.Registries.Retirement;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Retiring a published registry field and bringing it back.</summary>
[ApiController]
[Route("api/v1/registries/{code}/fields/{fieldCode}")]
[Authorize]
public sealed class RegistryFieldRetirementController(RegistryFieldRetirementHandler retirement) : ControllerBase
{
    /// <summary>What uses the field and why it cannot be retired. Right <c>Registry.EditDefinition</c>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="fieldCode">Field code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("usage")]
    [ProducesResponseType<RegistryFieldUsageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryFieldUsageDto>> Usage(string code, string fieldCode, CancellationToken ct)
        => Ok(await retirement.UsageAsync(code, fieldCode, ct).ConfigureAwait(false));

    /// <summary>
    /// Retires the field: no value is changed, new entries don't have it. Rights <c>Registry.EditDefinition</c> and
    /// <c>Registry.Publish</c>; <c>If-Match</c> = <c>definitionVersion</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="fieldCode">Field code.</param>
    /// <param name="request">Reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("retire")]
    [ProducesResponseType<RegistryDefinitionVersionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Retire(
        string code, string fieldCode, [FromBody] RetireRegistryFieldRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();
        return Ok(new RegistryDefinitionVersionResponse(
            await retirement.RetireAsync(code, fieldCode, request.Reason, ifMatch, ct).ConfigureAwait(false)));
    }

    /// <summary>Brings a retired field back; it returns as optional. Rights and <c>If-Match</c> as for retiring.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="fieldCode">Field code.</param>
    /// <param name="request">Reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("bring-back")]
    [ProducesResponseType<RegistryDefinitionVersionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BringBack(
        string code, string fieldCode, [FromBody] RetireRegistryFieldRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();
        return Ok(new RegistryDefinitionVersionResponse(
            await retirement.BringBackAsync(code, fieldCode, request.Reason, ifMatch, ct).ConfigureAwait(false)));
    }
}

/// <summary>Body of retiring a field and of bringing it back.</summary>
/// <param name="Reason">Reason for the journal.</param>
public sealed record RetireRegistryFieldRequest(string Reason);

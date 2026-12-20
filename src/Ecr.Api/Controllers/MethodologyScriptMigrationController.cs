using Ecr.Api.Security;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Calculations.Scripting.Migration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// Migration of existing methodologies to "ECR Script" on a live database (MS, plan 8.5): writing shadow texts from the
/// <c>pack</c> package and switching the engine of a version group. Right <c>Calculation.Publish</c>, every change is journaled.
/// </summary>
[ApiController]
[Route("api/v1/methodologies")]
[Authorize]
public sealed class MethodologyScriptMigrationController(
    ApplyScriptPackageHandler apply,
    SwitchScriptEngineHandler switchEngine,
    FinalizeFormulasHandler finalizeFormulas,
    ParityMethodologyScriptHandler parity,
    MethodologyVersionScope scope,
    ScriptRunGate gate) : ControllerBase
{
    /// <summary>
    /// Reconciles the <c>package.json</c> package with the database and writes shadow texts. Right <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="request">Package: versions with text and source fingerprint.</param>
    /// <param name="dryRun"><c>true</c> - only check, write nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// For each version the source fingerprint is recomputed FROM THE DATABASE with the same algorithm as in the tool
    /// (<c>Fingerprint</c>); if it does not match - refusal for that version. The text must compile without diagnostics, together with
    /// environment checks. Versions are processed independently: the response lists the status of each
    /// (<c>applied</c>, <c>wouldApply</c>, <c>refused</c> with a reason key). The version engine does not change.
    /// </remarks>
    [HttpPost("script-migration/apply")]
    [ProducesResponseType<ApplyScriptPackageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ApplyScriptPackageResponse>> Apply(
        [FromBody] ApplyScriptPackageRequest request, [FromQuery] bool dryRun, CancellationToken ct)
        => Ok(await apply.HandleAsync(request, dryRun, ct).ConfigureAwait(false));

    /// <summary>
    /// Switches the engine of a group of published versions in one transaction. Right <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="request">Versions, engine (<c>Script</c> or <c>Formulas</c>), reason.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// To <c>Script</c>: every version has text that compiles without diagnostics, and the composition derived from the script
    /// (outputs with unit and a "by substances" flag, substances, imports) matches the existing one - otherwise
    /// <c>422 switchChecksFailed</c> with a list of discrepancies; the library and all its importers - in one request
    /// (<c>422 switchGroupIncomplete</c> names the missing versions). Then read tables and dependencies are written.
    /// To <c>Formulas</c>: a simple switch, read tables are removed. Old formulas are not deleted.
    /// </remarks>
    [HttpPost("script-migration/switch")]
    [ProducesResponseType<SwitchScriptEngineResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SwitchScriptEngineResponse>> Switch(
        [FromBody] SwitchScriptEngineRequest request, CancellationToken ct)
        => Ok(await switchEngine.HandleAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ P-1124-2: one-time final migration of NON-current versions (superseded and drafts) from formulas to script with the same version
    /// Id. Right <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="request">Versions with the hash of the proven text and the source of proof, reason.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Atomic: any problem (current version, different hash, unproven, does not compile, different composition) -
    /// <c>422 finalizeRefused</c>, nothing is changed. Before switching, the formula content is written to the journal
    /// (<c>aud.PublicationEvent</c>, <c>scriptMigration.finalize</c>). When no versions remain on formulas -
    /// <c>409 finalizeNothingLeft</c>.
    /// </remarks>
    [HttpPost("script-migration/finalize")]
    [ProducesResponseType<FinalizeFormulasResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<FinalizeFormulasResponse>> Finalize(
        [FromBody] FinalizeFormulasRequest request, CancellationToken ct)
        => Ok(await finalizeFormulas.HandleAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Version parity on a document: the saved (shadow) script against the formula engine on all document tables for
    /// the period to which the methodology is bound. Right <c>Calculation.Publish</c> and access to the document.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="request">Document and period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Writes nothing. Exact comparison without tolerances: row selection, values, units, missing arguments,
    /// step errors. <c>mismatchCount = 0</c> with <c>targets &gt; 0</c> - the paths match on this data.
    /// </remarks>
    [HttpPost("{id:int}/versions/{vid:int}/script/parity")]
    [EnableRateLimiting(ScriptAuthoringRateLimitPolicy.PolicyName)] // PSS-21: the runs bucket, shared with preview
    [ProducesResponseType<ScriptParityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ScriptParityDto>> Parity(
        int id, int vid, [FromBody] ScriptParityRequestDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, ParityMethodologyScriptHandler.Permission, ct).ConfigureAwait(false);

        using var lease = await gate.EnterAsync(ct).ConfigureAwait(false);
        return Ok(await parity.HandleAsync(vid, request, ct).ConfigureAwait(false));
    }
}

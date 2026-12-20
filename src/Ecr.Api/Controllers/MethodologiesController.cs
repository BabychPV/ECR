using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Calculation methodologies: list, versions, formulas, publication, simulation.
/// </summary>
/// <remarks>
/// ⛔ The two halves of this controller answer different questions. Reading for
/// CALCULATION sees only the published (<c>GET /methodologies</c>), because calculating
/// with a draft is never allowed. Reading for EDITING sees drafts
/// (<c>GET /methodologies/{id}/versions</c>), because only they can be edited
/// (FV-9.15). Merging them into one route with a flag would mean that one
/// careless filter change lets an unfinished version into the report numbers.
/// </remarks>
[ApiController]
[Route("api/v1/methodologies")]
[Authorize]
public sealed class MethodologiesController(
    ListMethodologiesHandler listMethodologies,
    PublishMethodologyHandler publish,
    SimulateMethodologyHandler simulate,
    ListMethodologyVersionsHandler listVersions,
    CreateMethodologyVersionHandler createVersion,
    ListMethodologyFormulasHandler listFormulas,
    CreateMethodologyHandler createMethodology,
    ListMethodologyRulesHandler listRules,
    SaveMethodologyRuleHandler saveRule,
    ListMethodologyRequiredInputsHandler listRequiredInputs,
    ListDerivedRequiredInputsHandler listDerivedInputs,
    SaveMethodologyRequiredInputHandler saveRequiredInput,
    DeleteMethodologyRequiredInputHandler deleteRequiredInput,
    ListMethodologyTestCasesHandler listTests,
    SaveMethodologyTestCaseHandler saveTest,
    SetMethodologyModesHandler setModes,
    SetMethodologyRowActivityFilterHandler setRowActivityFilter,
    GetMethodologyTraceStepsHandler getTraceSteps,
    SetMethodologyTraceStepsHandler setTraceSteps,
    RenameMethodologyHandler rename,
    ListCalculationBindingsHandler listBindings,
    SaveCalculationBindingHandler saveBinding,
    ListMethodologySubstancesHandler listSubstances,
    SaveMethodologySubstancesHandler saveSubstances,
    MethodologyVersionScope scope) : ControllerBase
{
    // ⛔ B-07 (UX pass, fourth round): every action with `{vid}` first
    // verifies that the version belongs to methodology `{id}` (`MethodologyVersionScope`,
    // right -> ownership). Handlers accept only `vid`, and without this
    // `{id}` in the route was decorative: formulas, publication, deletion and
    // constants of another methodology worked through any address.

    /// <summary>
    /// Creates a container methodology. Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="request">Code, name, nature and group.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The action did not exist, and this was the root, not an inconvenience: <c>POST
    /// …/{id}/versions</c> requires a methodology identifier, and there was nowhere to
    /// get one. The whole version configurator worked only on what the offline
    /// test-data generator brought in.
    ///
    /// ⚠ Only the CONTAINER is created, with no version. The first version is a separate
    /// action (<c>POST …/{id}/versions</c> with <c>copyFromVersionId = null</c>): it has
    /// its own expressiveness-ladder level and its own modes, and merging the two actions
    /// would mean making these decisions for the methodologist at a moment when they have not even
    /// named the methodology.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<MethodologySummaryDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologySummaryDto>> Create(
        [FromBody] CreateMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await createMethodology
            .HandleAsync(request.Code, request.NameL10n, request.Kind, request.Group, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/methodologies/{created.Id}/versions", created);
    }

    /// <summary>List of methodologies. Right <c>Calculation.View</c>.</summary>
    /// <param name="ids">Methodologies of interest.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The three versioning axes are not mixed (FV-13.2): definition version, validity
    /// window and data version. The last one does not appear here at all - it lives in
    /// the reference books.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<MethodologyDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<MethodologyDto>>> List(
        [FromQuery] int[] ids, CancellationToken ct)
        => Ok(await listMethodologies.HandleAsync(ids ?? [], ct).ConfigureAwait(false));

    /// <summary>
    /// All versions of a methodology, including drafts. Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ This is where you see what <c>GET /methodologies</c> does not show: a version
    /// not yet published. Until then the "Publish" button stood in the list
    /// for versions that the list by construction did not contain.
    /// </remarks>
    [HttpGet("{id:int}/versions")]
    [ProducesResponseType<IReadOnlyList<MethodologyDraftVersionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyDraftVersionDto>>> Versions(
        int id, CancellationToken ct)
        => Ok(await listVersions.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates a draft version. Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="request">Version number and, if needed, the source version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ **The only way to change a published version** (FV-9.1): it is
    /// immutable, because already submitted forms reference its numbers. A "change" is a
    /// clone with its own validity window, and that is why cloning is part of
    /// editing, not a convenience.
    /// </remarks>
    [HttpPost("{id:int}/versions")]
    [ProducesResponseType<MethodologyDraftVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MethodologyDraftVersionDto>> CreateVersion(
        int id, [FromBody] CreateMethodologyVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await createVersion
            .HandleAsync(id, request.VersionNumber, request.CopyFromVersionId, request.Level, request.Engine, ct)
            .ConfigureAwait(false));
    }

    /// <summary>Version formulas. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/versions/{vid:int}/formulas")]
    [ProducesResponseType<IReadOnlyList<MethodologyFormulaDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyFormulaDto>>> Formulas(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyFormulasHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listFormulas.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>Row selection rules of a version. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ DISABLED rules are returned too, unlike what a run sees:
    /// a disabled rule invisible in the editor can neither be enabled back nor
    /// named as the cause of an empty calculation.
    /// </remarks>
    [HttpGet("{id:int}/versions/{vid:int}/rules")]
    [ProducesResponseType<IReadOnlyList<MethodologyRuleDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyRuleDto>>> Rules(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyRulesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listRules.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Writes a row selection rule. Right <c>Calculation.EditRule</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Draft version.</param>
    /// <param name="code">Rule code.</param>
    /// <param name="request">Predicate, priority, activity.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ A rule and a binding are DIFFERENT things and both are required. A binding
    /// (<c>PUT …/bindings/…</c>) says WHICH table and into which column the number goes;
    /// a rule - WHICH rows of that table to calculate. Without rules
    /// <c>MethodologyResolver</c> matches no row, and the recalculation
    /// finishes successfully without calculating anything.
    ///
    /// ⚠ The predicate is STRUCTURED, not an expression (<c>Q-026</c>): the methodology dialect
    /// has no references to document cells by construction, and a third dialect is not
    /// created (<c>D-92</c>). "The whole table" is written as <c>{}</c>.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/rules/{code}")]
    [ProducesResponseType<MethodologyRuleDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyRuleDto>> SaveRule(
        int id, int vid, string code, [FromBody] SaveMethodologyRuleRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologyRuleHandler.Permission, ct).ConfigureAwait(false);

        // ✎ c11-10: the ban on manual editing of a script version is held by the handler - which also lets through the one exception (disabling
        // an existing rule with the same predicate), which the controller could not distinguish without reading the rule.
        return Ok(await saveRule
            .HandleAsync(vid, code, request.MatchJson, request.Priority, request.IsActive, ct)
            .ConfigureAwait(false));
    }

    /// <summary>Substance composition of a version. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ An empty composition is a legitimate state (<c>200</c> with empty <c>items</c>); <c>404</c> - no such version.
    /// </remarks>
    [HttpGet("{id:int}/versions/{vid:int}/substances")]
    [ProducesResponseType<MethodologySubstancesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologySubstancesDto>> Substances(int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologySubstancesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listSubstances.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Replaces the substance composition of a draft version. Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Draft version.</param>
    /// <param name="request">Substance reference book entries in list order.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ This is a set, not a delta: whatever is absent from the request is removed from the composition (idempotent). Substances
    /// are needed by form B (constant key <c>{key}_{substance code}</c>) - without a composition iteration over substances
    /// is empty. A substance to which a version constant is narrowed cannot be removed (<c>409 ECR-CALC-0409</c>).
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/substances")]
    [ProducesResponseType<MethodologySubstancesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologySubstancesDto>> SaveSubstances(
        int id, int vid, [FromBody] SaveMethodologySubstancesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologySubstancesHandler.Permission, ct).ConfigureAwait(false);
        await scope.RequireHandEditableAsync(vid, ct).ConfigureAwait(false);

        return Ok(await saveSubstances.HandleAsync(vid, request.SubstanceEntryIds, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Required input columns of a version. Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/versions/{vid:int}/required-inputs")]
    [ProducesResponseType<IReadOnlyList<MethodologyRequiredInputDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyRequiredInputDto>>> RequiredInputs(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyRequiredInputsHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listRequiredInputs.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ D-578: DERIVED required inputs of a version - fields read by its script, with the methodologist's exception (Block/Warn/Optional), if
    /// entered in <c>required-inputs</c>. Read-only; right <c>Calculation.View</c>. <c>status</c> ≠ <c>available</c> -
    /// there is no automatic list (only the methodologist's list applies).
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/versions/{vid:int}/derived-inputs")]
    [ProducesResponseType<DerivedRequiredInputsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DerivedRequiredInputsDto>> DerivedInputs(int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyRequiredInputsHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listDerivedInputs.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Creates or changes a required input column. Right
    /// <c>Calculation.ManageRequiredInputs</c> (directive "required input
    /// columns of a methodology").
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Draft version.</param>
    /// <param name="columnDefId">Document column required as an input.</param>
    /// <param name="request">Criticality and hint.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ A separate right from <c>Calculation.EditRule</c>/<c>EditFormula</c>
    /// on purpose: the gate before saving a cell (<c>PatchCellsHandler</c>)
    /// applies to ALL who enter data, while who decides WHICH columns are
    /// required is a separate, narrower responsibility.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/required-inputs/{columnDefId:int}")]
    [ProducesResponseType<MethodologyRequiredInputDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MethodologyRequiredInputDto>> SaveRequiredInput(
        int id, int vid, int columnDefId, [FromBody] SaveMethodologyRequiredInputRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologyRequiredInputHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await saveRequiredInput
            .HandleAsync(vid, columnDefId, request.Severity, request.HintL10n, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Removes a required input column of a draft (✎ P-1124-1). Right <c>Calculation.ManageRequiredInputs</c> -
    /// the same as for writing.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Draft version.</param>
    /// <param name="columnDefId">Requirement column.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{id:int}/versions/{vid:int}/required-inputs/{columnDefId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRequiredInput(int id, int vid, int columnDefId, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, DeleteMethodologyRequiredInputHandler.Permission, ct).ConfigureAwait(false);
        await deleteRequiredInput.HandleAsync(vid, columnDefId, ct).ConfigureAwait(false);

        return NoContent();
    }
    /// <summary>Golden set of a version. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/versions/{vid:int}/tests")]
    [ProducesResponseType<IReadOnlyList<MethodologyTestCaseDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyTestCaseDto>>> Tests(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyTestCasesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listTests.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Writes a golden-set test. Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Draft version.</param>
    /// <param name="code">Test code.</param>
    /// <param name="request">Input, expected outputs, tolerance.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Not "tests for the sake of tests" but a publication condition (FV-9.12): an empty set is
    /// NOT green, and a version without it is not published at all. While there was nothing
    /// to fill the set with, publishing a methodology created from scratch was impossible in
    /// principle - the rule worked, but it was of no use.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/tests/{code}")]
    [ProducesResponseType<MethodologyTestCaseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyTestCaseDto>> SaveTest(
        int id, int vid, string code, [FromBody] SaveMethodologyTestCaseRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologyTestCaseHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await saveTest
            .HandleAsync(vid, code, request.InputJson, request.ExpectedJson, request.Tolerance, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Sets the calculation modes of a draft version. Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Draft version.</param>
    /// <param name="request">Arithmetic, calendar convention, journal volume.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Until then <c>SetModes</c> was called only by <c>CloneAsDraft</c>, which CARRIES OVER the
    /// source modes: the constructor sets <c>Legacy</c>/<c>Actual</c>, the clone
    /// carries over, there was no third way. So <c>NumericMode.Strict</c>
    /// could not be enabled in principle - even though it is what distinguishes
    /// <c>null</c> from a silent zero on division by zero (FV-9.14).
    ///
    /// ⚠ The first two modes silently change ALL numbers of a version without changing a single
    /// formula. That is why they are mandatory in the publication diff (<c>D-78</c>), and the change itself
    /// is a separate action, not a field in version creation.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/modes")]
    [ProducesResponseType<MethodologyDraftVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MethodologyDraftVersionDto>> SaveModes(
        int id, int vid, [FromBody] SetMethodologyModesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SetMethodologyModesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await setModes
            .HandleAsync(vid, request.NumericMode, request.CalendarMode, request.TraceLevel, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Sets or removes the row-activity filter of a methodology ("Running only" for Land, D-425).
    /// Right <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="request">Filter <c>REFERENCE_CODE:ENTRY_CODE</c> or <c>null</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Changes the numbers of published versions without a new version (the filter lives on the container and is not part of
    /// <c>ContentHash</c>), hence the right is <c>Calculation.Publish</c>. Recalculation is not started.
    /// </remarks>
    [HttpPut("{id:int}/row-activity-filter")]
    [ProducesResponseType<MethodologyRowActivityFilterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyRowActivityFilterDto>> SetRowActivityFilter(
        int id, [FromBody] SetRowActivityFilterRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setRowActivityFilter.HandleAsync(id, request.Filter, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Renames a methodology: one name for each language (ms-rename). Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="request">New name; empty or <c>null</c> - the code becomes the name; up to 200 characters after trimming.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The code does not change, no new version is created, recalculation is not started. The change goes to the structural-change journal.
    /// </remarks>
    [HttpPut("{id:int}/name")]
    [ProducesResponseType<MethodologyNameDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyNameDto>> Rename(
        int id, [FromBody] RenameMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await rename.HandleAsync(id, request.Name, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The "trace intermediate steps" flag of a methodology (D-565). Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ It is what lets the number-explanation screen distinguish "steps not recorded because tracing is disabled" from "there are no steps".
    /// </remarks>
    [HttpGet("{id:int}/trace-steps")]
    [ProducesResponseType<MethodologyTraceStepsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyTraceStepsDto>> TraceSteps(int id, CancellationToken ct)
        => Ok(await getTraceSteps.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Enables or disables recording of intermediate trace steps of a methodology (D-565, PERF-03). Right <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="request">New flag value.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The flag lives on the container and does not change numbers (results and inputs are written the same way), hence no new version and
    /// publication. Recalculation is not started: steps will appear in the next run. The change goes to the structural-change journal.
    /// </remarks>
    [HttpPut("{id:int}/trace-steps")]
    [ProducesResponseType<MethodologyTraceStepsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyTraceStepsDto>> SetTraceSteps(
        int id, [FromBody] SetTraceStepsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setTraceSteps.HandleAsync(id, request.Enabled, ct).ConfigureAwait(false));
    }

    /// <summary>Methodology bindings to columns. Right <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A binding lives on the METHODOLOGY, not on a version: it survives all its
    /// versions at once and is not copied by cloning. Hence the route has no <c>vid</c>.
    /// </remarks>
    [HttpGet("{id:int}/bindings")]
    [ProducesResponseType<IReadOnlyList<CalculationBindingDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<CalculationBindingDto>>> Bindings(
        int id, CancellationToken ct)
        => Ok(await listBindings.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Binds a methodology output to a document column. Right <c>Calculation.EditRule</c>.
    /// </summary>
    /// <param name="id">Source methodology.</param>
    /// <param name="columnDefId">Receiving column.</param>
    /// <param name="outputCode">Which methodology output goes into the column.</param>
    /// <param name="request">Row-narrowing predicate and activity.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ <b>The main blocker of calculation.</b> <c>cfg.CalculationBinding</c> was not
    /// created by ANYTHING - neither a handler nor a test - and the consequence was completely
    /// silent: <c>RecalculationJob</c> returned an empty list of bindings,
    /// the orchestrator immediately returned an empty profile, the job finished
    /// <c>Succeeded</c> and calculated nothing. An empty set of bindings is not
    /// an error, so neither the job state nor the journal said anything about it.
    ///
    /// ⛔ The address is the triple <c>(column, methodology, output code)</c>
    /// (<c>UQ_CalculationBinding</c>), so there is one action: <c>PUT</c> creates and
    /// changes. There is NO <c>TableDefId</c> in the request - it is derived from the column: two
    /// fields about the same thing diverge silently, and a binding with a foreign table simply
    /// does not fire.
    /// </remarks>
    [HttpPut("{id:int}/bindings/{columnDefId:int}/{outputCode}")]
    [ProducesResponseType<CalculationBindingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CalculationBindingDto>> SaveBinding(
        int id, int columnDefId, string outputCode,
        [FromBody] SaveCalculationBindingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveBinding
            .HandleAsync(id, columnDefId, outputCode, request.MatchJson, request.IsActive, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Publishes a methodology version. Right <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="request">Reason for the change and effective date.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ <b>The most dangerous operation in the system</b> (FV-9.6): it silently changes
    /// the numbers in forms already submitted. Therefore mandatory are: a reason for the change (FV-14.7)
    /// and a green test (FV-9.12, otherwise <c>ECR-CALC-0422</c>). Who publishes
    /// is decided only by the right <c>Calculation.Publish</c>: the version author publishes it
    /// themselves (<c>D-440</c>, four-eyes cancelled).
    /// </remarks>
    [HttpPost("{id:int}/versions/{vid:int}/publish")]
    [ProducesResponseType<MethodologyPublicationDiff>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyPublicationDiff>> Publish(
        int id, int vid, [FromBody] PublishMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, PublishMethodologyHandler.Permission, ct).ConfigureAwait(false);

        // The RESULTS diff is returned to the client, not only written to the journal:
        // whoever has just published must see what exactly changed in the numbers.
        var diff = await publish
            .HandleAsync(vid, request.ChangeReason, request.EffectiveFrom, ct)
            .ConfigureAwait(false);

        return Ok(diff);
    }

    /// <summary>
    /// Run of a methodology <b>without writing</b>. Right <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="request">Version and period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Shows what will result if published (FV-13.5). Stores nothing:
    /// that is why it is available with the view right, not the publish right.
    /// </remarks>
    [HttpPost("{id:int}/simulate")]
    [ProducesResponseType<SimulationResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SimulationResultDto>> Simulate(
        int id, [FromBody] SimulateMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ The same class as the routes with `{vid}` (B-07): the version is in the body here.
        await scope.RequireAsync(id, request.MethodologyVersionId, SimulateMethodologyHandler.Permission, ct)
            .ConfigureAwait(false);

        return Ok(await simulate
            .HandleAsync(request.MethodologyVersionId, request.PeriodKey, ct)
            .ConfigureAwait(false));
    }
}

/// <summary>Request to publish a methodology version.</summary>
/// <param name="ChangeReason">Reason for the change; required and non-empty (FV-14.7).</param>
/// <param name="EffectiveFrom">
/// Effective date. Required: without it it is unknown which periods to calculate
/// with this version and which with the previous one.
/// </param>
public sealed record PublishMethodologyRequest(string ChangeReason, DateOnly? EffectiveFrom);

/// <summary>Request to create a draft version.</summary>
/// <param name="VersionNumber">
/// Number of the new version; unique within the methodology (<c>UQ_MethodologyVersion</c>).
/// </param>
/// <param name="CopyFromVersionId">
/// Source version. <c>null</c> - an empty draft; this is legitimate only for a
/// methodology in which nothing exists yet.
/// </param>
/// <param name="Level">
/// Expressiveness-ladder level for an EMPTY draft. A clone takes the level from the
/// source: a version that changed the level is already a different methodology, not its new
/// revision (FV-9.2).
/// </param>
/// <param name="Engine">
/// Engine of an EMPTY draft (MS): <c>Script</c> - the methodology text with a template. Not specified - <c>Script</c>.
/// <c>Formulas</c> is rejected (<c>err.ECR-CALC-0422.formulaEngineRetired</c>): formula authoring was retired (P-1124-1,
/// 17.12). A clone does not change the engine: it takes it with the script from the source; cloning a formula version is rejected.
/// </param>
public sealed record CreateMethodologyVersionRequest(
    string VersionNumber, int? CopyFromVersionId, CalculationLevel Level, MethodologyEngine? Engine = null);

/// <summary>Request to create a container methodology.</summary>
/// <param name="Code">
/// Code, unique in the system: what imports reference a methodology by
/// (<c>!Name</c> through <c>calc.MethodologyImport</c>) and bindings.
/// </param>
/// <param name="NameL10n">Name in the catalog languages.</param>
/// <param name="Kind">
/// Methodology nature. ⛔ Not a descriptive field: <c>Bespoke</c> modules by
/// principle have no binding rules, and <c>Library</c> calculates for nobody - and the publication check
/// rests on exactly this, which until then was unreachable.
/// </param>
/// <param name="Group">Group in the list; <c>null</c> - outside groups.</param>
public sealed record CreateMethodologyRequest(
    string Code,
    Dictionary<string, string> NameL10n,
    MethodologyKind Kind,
    string? Group);

/// <summary>Request to write a row selection rule.</summary>
/// <param name="MatchJson">
/// Structured predicate "column -> expected value"; <c>{}</c> - the whole
/// table. ⚠ Not an expression: the methodology dialect has no cell references
/// (<c>Q-026</c>).
/// </param>
/// <param name="Priority">Lower value - higher priority; the first match wins (FV-13.4).</param>
/// <param name="IsActive">A disabled rule takes part neither in matching nor in the coverage matrix.</param>
public sealed record SaveMethodologyRuleRequest(string MatchJson, int Priority, bool IsActive);

/// <summary>Request to replace the substance composition of a draft version.</summary>
/// <param name="SubstanceEntryIds">
/// Substance reference book entries in list order; an empty list clears the composition, an absent one - 422.
/// </param>
public sealed record SaveMethodologySubstancesRequest(IReadOnlyList<long>? SubstanceEntryIds);

/// <summary>Request to write a required input column.</summary>
/// <param name="Severity">Whether it blocks or only warns on save.</param>
/// <param name="HintL10n">
/// Text on top of the default template "Column 'X' is required for methodology 'Y'";
/// <c>null</c> - the default template is enough (ASK of the directive "required input
/// columns of a methodology").
/// </param>
public sealed record SaveMethodologyRequiredInputRequest(
    RequiredInputSeverity Severity, Dictionary<string, string>? HintL10n);

/// <summary>Request to write a golden-set test.</summary>
/// <param name="InputJson">Run input in the form of <c>CalculationInput</c>.</param>
/// <param name="ExpectedJson">Expected outputs: <c>{"tons":12.5}</c>.</param>
/// <param name="Tolerance">
/// Comparison tolerance; zero - exact equality. ⚠ It is needed precisely because numbers
/// are calculated with rounding: expecting bitwise equality would mean a red
/// test from a change in the order of summands.
/// </param>
public sealed record SaveMethodologyTestCaseRequest(
    string InputJson, string ExpectedJson, decimal Tolerance);

/// <summary>Request to change the calculation modes of a draft version.</summary>
/// <param name="NumericMode">
/// Arithmetic: <c>Legacy</c> reproduces the numbers of the current system, <c>Strict</c>
/// returns <c>null</c> where that one silently gave zero (FV-9.9, FV-9.14).
/// </param>
/// <param name="CalendarMode">Source of period duration (FV-16.11).</param>
/// <param name="TraceLevel">Calculation journal volume (FV-9.13).</param>
public sealed record SetMethodologyModesRequest(
    NumericMode NumericMode, CalendarMode CalendarMode, TraceLevel TraceLevel);

/// <summary>Request for the row-activity filter of a methodology (D-425).</summary>
/// <param name="Filter"><c>REFERENCE_CODE:ENTRY_CODE</c>, for example <c>LAND_GENERIC_EQUIPSTATUS:Running</c>; <c>null</c> - remove.</param>
public sealed record SetRowActivityFilterRequest(string? Filter);

/// <summary>Body of <c>PUT /api/v1/methodologies/{id}/name</c> (ms-rename).</summary>
/// <param name="Name">New name; empty or <c>null</c> - the code becomes the name.</param>
public sealed record RenameMethodologyRequest(string? Name);

/// <summary>Body of <c>PUT /api/v1/methodologies/{id}/trace-steps</c> (D-565).</summary>
/// <param name="Enabled"><c>true</c> - methodology runs write intermediate trace steps.</param>
public sealed record SetTraceStepsRequest(bool Enabled);

/// <summary>Request to bind a methodology output to a document column.</summary>
/// <param name="MatchJson">
/// How to narrow table rows; <c>{}</c> - all. ⚠ An empty string is rejected: it
/// matches no row, and the binding would silently never fire.
/// </param>
/// <param name="IsActive">
/// A disabled binding takes no part in a run. Legitimate right away: it is created
/// in advance while the methodology is still being edited.
/// </param>
public sealed record SaveCalculationBindingRequest(string MatchJson, bool IsActive);

/// <summary>Simulation request.</summary>
/// <param name="MethodologyVersionId">The version being run.</param>
/// <param name="PeriodKey">The period whose data is used for the run.</param>
public sealed record SimulateMethodologyRequest(int MethodologyVersionId, int PeriodKey);

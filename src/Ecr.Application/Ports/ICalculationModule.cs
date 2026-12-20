// src/Ecr.Application/Ports/ICalculationModule.cs

using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Emission calculation module. <b>A separate extension point from</b>
/// <see cref="IFormulaEngine"/>: not every calculation is a formula (FR-9.2).
/// </summary>
public interface ICalculationModule
{
    /// <summary>Module code, unique in the system.</summary>
    public string Code { get; }

    /// <summary>Level of the expressiveness ladder implemented by the module.</summary>
    public CalculationLevel Level { get; }

    /// <summary>Whether the module can process this methodology.</summary>
    public bool CanHandle(MethodologyDescriptor methodology);

    /// <summary>
    /// Reads everything that does NOT depend on the row: the composition of the methodology version and
    /// the calendar context of the period (`CAL-06`).
    /// </summary>
    /// <remarks>
    /// ⛔ A separate step, not a lazy field inside the module. The version composition
    /// (formulas, substances, outputs, constants) and the period boundaries are the same for the whole
    /// "methodology × period" binding, while <see cref="ExecuteAsync(
    /// CalculationBindingContext, CalculationInput, CancellationToken)"/>
    /// is called for EVERY table row. Before this, three storage reads and one
    /// walk over the period boundary were done 4 × N times per binding: with 300 rows
    /// that is 1200 queries for an answer that does not change.
    ///
    /// ⚠ A cache inside the module would not replace this: the module is resolved from the
    /// package branch scope (<c>Q-249</c>), i.e. it lives exactly as long as the
    /// branch, and it would have to tell by itself which binding its cache is valid for.
    /// An explicit context makes this boundary visible — and verifiable.
    /// </remarks>
    /// <param name="methodology">Methodology version being executed.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period — it defines the calendar context.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The binding context, suitable for all of its rows.</returns>
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology, long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, CancellationToken)"/>,
    /// but the snapshot of reference registries is taken from the RUN cache (RT-23a, FEATURE-REGISTRY-TABLES §5.7).
    /// </summary>
    /// <remarks>
    /// ⚠ The cache is a separate parameter, not a module field: the module lives exactly as long as the
    /// package branch (<c>Q-249</c>), while the snapshot is shared by ALL bindings of the run. The same
    /// argument as stated above about the version composition.
    ///
    /// ⚠ The default implementation discards the cache: a module that does not read registries overrides
    /// nothing, and the behavior stays what it was before this step.
    /// </remarks>
    /// <param name="methodology">Methodology version being executed.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="registries">Run snapshot cache; <c>null</c> — the module loads on its own.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        CancellationToken ct)
        => PrepareAsync(methodology, documentId, periodKey, ct);

    /// <summary>
    /// Performs the calculation of a single row in an already prepared binding context.
    /// Does not write to the DB — returns the result.
    /// </summary>
    /// <param name="binding">
    /// Context from <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, CancellationToken)"/>.
    /// </param>
    /// <param name="input">Document row with arguments.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CalculationOutput> ExecuteAsync(
        CalculationBindingContext binding, CalculationInput input, CancellationToken ct);

    /// <summary>
    /// Performs the calculation of a single row, preparing the context right here.
    /// </summary>
    /// <remarks>
    /// ⚠ A form for a SINGLE call — publishing the golden set,
    /// simulation in the configurator — where there is one row and nobody to share
    /// the context with. Using it in a run (<c>CalculationOrchestrator</c>) would be
    /// a return to the 4 × N reads that `CAL-06` got rid of.
    /// </remarks>
    /// <param name="input">Document row with arguments.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CalculationOutput> ExecuteAsync(CalculationInput input, CancellationToken ct);
}

/// <summary>
/// Everything the module reads ONCE PER "methodology × period" BINDING (`CAL-06`).
/// </summary>
/// <remarks>
/// ⛔ The context carries its own <see cref="Methodology"/>, <see cref="DocumentId"/>
/// and <see cref="PeriodKey"/> not for convenience, but so that execution can
/// VERIFY that the row and the context come from one binding. Substituting a foreign
/// context would mean calculating a row with the formulas of another version or dividing
/// by the days of another period: the number would stay plausible, and there would be
/// no error anywhere.
/// </remarks>
/// <param name="Methodology">Methodology version whose composition was read.</param>
/// <param name="DocumentId">Binding document.</param>
/// <param name="PeriodKey">Binding period.</param>
/// <param name="Formulas">
/// The version's formulas <b>already in evaluation order</b> (<c>EvaluationOrder</c> from
/// <c>Publish</c>, FR-9.4) — sorting them again on a row is forbidden.
/// </param>
/// <param name="Substances">Version substances; empty — a single run without a substance.</param>
/// <param name="Outputs">Declared outputs of the version.</param>
/// <param name="Period">Calendar context of the period per the version's mode (FR-16.11).</param>
/// <param name="OutputScales">
/// Output code → scale of the receiving column (<c>cfg.ColumnDef.Scale</c>):
/// how many decimal places this particular output carries. If the output is not in the dictionary or the value is
/// <c>null</c> — the column does not declare a scale, and the default is taken:
/// <c>NumericPolicy.DefaultOutputScale</c>.
/// </param>
/// <param name="Constants">
/// Constant code → ALL its candidates in the version (temporal, by substance, by
/// category), read in one query (audit P1). The choice among them is made in
/// <c>ConstantResolver.Resolve</c>, in memory, per substance. If the code is not
/// in the dictionary — there is no constant, and the formula reads <c>#REF</c>.
/// </param>
/// <param name="Registries">
/// Snapshot of the registries read by the version's formulas (RT-23a, <c>D-162</c>); <c>null</c> —
/// the formulas do not read registries, and the <c>REG*</c> functions would give <c>#REF</c>.
/// ⛔ Loaded here, in preparation, not on the row: during evaluation there are no
/// DB accesses at all.
/// </param>
/// <param name="Libraries">
/// ✎ HSE301 L: formulas of imported methodologies that the version references transitively,
/// with the library versions in force on the binding's business date; <c>null</c> — the version does not reference anything
/// beyond its own formulas.
/// </param>
/// <param name="CategoryRule">
/// ✎ L-2 (<c>calc.CategoryRule</c>): an expression that yields the constant category key from the row; <c>null</c> —
/// there is no rule, and constants are resolved without a category, as before L-2. Read once per binding.
/// </param>
/// <param name="SubstanceCodes">
/// ✎ LP-07 (form B): <c>SubstanceEntryId</c> → code of the substance registry entry; the constant category
/// <c>{key}_{code}</c> takes priority over <c>{key}</c>. <c>null</c> — there are no codes, and the behavior is the same as before form B.
/// </param>
/// <param name="Script">
/// MS (plan §4.1): the compiled script of a version with <c>Engine = Script</c>; <c>null</c> — the version is formula-based.
/// </param>
/// <param name="SubstanceIds">MS: substance code → registry entry Id (for <c>foreach substance</c>); <c>null</c> — none.</param>
/// <param name="ScriptRuntime">
/// MS: a payload of the script engine that is opaque to the application (libraries, <c>entry()</c> entry Ids, alias tables,
/// monthly column maps); its type lives in <c>Ecr.Calculations</c>, the application layer does not parse it.
/// </param>
/// <param name="StepDependencies">
/// MS Stage 7: for each script step (top-level <c>var</c>/<c>output</c>) — the steps its expression reads
/// (<c>CompiledScript.StepDependencies</c>); the monthly column module takes dependencies from it instead of parsing the text of
/// formulas. <c>null</c> — a formula-based version (dependencies from the text).
/// </param>
/// <param name="KnownCategories">
/// ✎ F13 RC #806 (doc 95): constant categories of the version and its libraries (without <c>Common</c>, without spaces) — a category
/// rule key that is not among them (neither exactly nor by the <c>{key}_</c> prefix) rejects the row instead of silently giving an
/// empty result. <c>null</c> — there is no rule or the only categories are <c>Common</c>: no check.
/// </param>
/// <param name="SourceDocuments">
/// ✎ hse400-direct-ref P1: values of the source document of the PROJECT of the binding document for <c>DOCVALUE</c>; <c>null</c> —
/// the version does not call <c>DOCVALUE</c> or the run has no document (test case): "no project" (AC-10).
/// </param>
public sealed record CalculationBindingContext(
    MethodologyDescriptor Methodology,
    long DocumentId,
    PeriodKey PeriodKey,
    IReadOnlyList<MethodologyFormula> Formulas,
    IReadOnlyList<MethodologySubstance> Substances,
    IReadOnlyList<MethodologyOutput> Outputs,
    Ecr.Expressions.PeriodContext Period,
    IReadOnlyDictionary<string, byte?> OutputScales,
    IReadOnlyDictionary<string, IReadOnlyList<MethodologyConstant>> Constants,
    Ecr.Expressions.Evaluation.IRegistrySnapshot? Registries = null,
    CalculationLibraries? Libraries = null,
    string? CategoryRule = null,
    IReadOnlyDictionary<long, string>? SubstanceCodes = null,
    IReadOnlySet<string>? KnownCategories = null,
    Ecr.Scripting.CompiledScript? Script = null,
    IReadOnlyDictionary<string, long>? SubstanceIds = null,
    object? ScriptRuntime = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? StepDependencies = null,
    Ecr.Expressions.Evaluation.ISourceDocumentLookup? SourceDocuments = null)
{
    /// <summary>
    /// ✎ calc-pi-2b: reference calculation streams for <c>STREAMVALUE</c> — stream rows that the version reads as a literal, up to
    /// the end of the binding period; <c>null</c> — the version does not call <c>STREAMVALUE</c> or there is no stream store.
    /// </summary>
    public Ecr.Expressions.Evaluation.IReferenceStreamLookup? ReferenceStreams { get; init; }
}

/// <summary>
/// Closure of the version's library formulas (HSE301 L): what from the imported methodologies
/// is calculated in the context of the caller's row.
/// </summary>
/// <remarks>
/// ⛔ A library formula is calculated IN THE CONTEXT OF THE CALLER'S ROW: arguments come from the
/// caller's row, constants from the library version (with candidates for the current substance),
/// references are in the library's namespace. A library result written by its own
/// run is not read: the library has no rows, and the number would depend on
/// who was calculated first.
/// </remarks>
/// <param name="Imports">Caller's <c>!Code</c> names that lead beyond its version.</param>
/// <param name="Versions">Library versions in the order in which they were found.</param>
public sealed record CalculationLibraries(
    IReadOnlyDictionary<string, LibraryLink> Imports,
    IReadOnlyList<CalculationLibrary> Versions);

/// <summary>One library version in the closure — only the needed formulas.</summary>
/// <param name="MethodologyId">Library methodology.</param>
/// <param name="MethodologyCode">Its code — the source of the step in the trace.</param>
/// <param name="MethodologyVersionId">Version in force on the date.</param>
/// <param name="NumericMode">Version arithmetic (publishing checks it against the caller).</param>
/// <param name="CalendarMode">Version calendar (publishing checks it against the caller).</param>
/// <param name="Formulas">Needed formulas in the library's <c>EvaluationOrder</c>.</param>
/// <param name="Constants">Constant code → all candidates of the library version.</param>
/// <param name="Imports">Names of this library that lead further — into its own imports.</param>
public sealed record CalculationLibrary(
    int MethodologyId,
    string MethodologyCode,
    int MethodologyVersionId,
    NumericMode NumericMode,
    CalendarMode CalendarMode,
    IReadOnlyList<MethodologyFormula> Formulas,
    IReadOnlyDictionary<string, IReadOnlyList<MethodologyConstant>> Constants,
    IReadOnlyDictionary<string, LibraryLink> Imports);

/// <summary>Where <c>!Code</c> leads beyond its version.</summary>
/// <param name="MethodologyId">Methodology whose formula the name leads to.</param>
/// <param name="MethodologyCode">Its code.</param>
/// <param name="MethodologyVersionId">Its version in force on the date.</param>
/// <param name="IsCycle">
/// The import leads back into a methodology that is already on the path from the caller: the evaluation will give
/// <c>#CYCLE</c>, not recursion. This is what a library looks like when it is republished with a back reference
/// after the caller was already published.
/// </param>
public sealed record LibraryLink(
    int MethodologyId,
    string MethodologyCode,
    int MethodologyVersionId,
    bool IsCycle);

/// <summary>
/// Cache of registry snapshots of ONE run: the key is (registries, business date, moment
/// <c>AS OF</c>) (RT-23a, FEATURE-REGISTRY-TABLES §5.7).
/// </summary>
/// <remarks>
/// ⛔ One moment per run (<c>CalculationRun.RegistryAsOfUtc</c>, <c>D-158</c>): all
/// bindings see the registry in the same state, so rerunning the run reproduces the numbers
/// bit for bit (AC-7). The moment is set by whoever creates the cache — the module does not choose it.
///
/// ⚠ Thread-safe: bindings of one package run in parallel
/// (<c>CalculationOrchestrator</c>, <c>MaxParallelism</c>), and two branches with the same
/// key wait for ONE load rather than doing two. The load is performed by the branch that came
/// first, with its own loader (its own scope, <c>Q-249</c>); the snapshot is
/// immutable, so sharing it between branches is safe (<c>IRegistrySnapshot</c>).
///
/// ⚠ A failed load is removed from the cache: the next binding tries again rather than
/// receiving someone else's exception.
/// </remarks>
/// <param name="registryAsOfUtc">
/// System moment of the snapshot; <c>null</c> — current data (a run without a moment, §3.5).
/// </param>
public sealed class RegistrySnapshotCache(DateTime? registryAsOfUtc)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>>> _snapshots =
        new(StringComparer.Ordinal);

    /// <summary>System moment of this run's snapshots.</summary>
    public DateTime? RegistryAsOfUtc { get; } = registryAsOfUtc;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<int>>>> _registryIds =
        new(StringComparer.Ordinal);

    /// <summary>How many distinct snapshots were loaded (to verify the cache is shared).</summary>
    public int Count => _snapshots.Count;

    /// <summary>
    /// The binding's list of registries — once per run for the same key
    /// (review AN-38, P3-7).
    /// </summary>
    /// <param name="key">What defines the list: the methodology and the registry codes in the formulas.</param>
    /// <param name="resolve">How to obtain the list if it is not there yet.</param>
    /// <remarks>
    /// ⛔ The snapshot was cached, but the queries that build its key (<c>FindDefinitionsAsync</c>,
    /// <c>ListLookupRegistryIdsAsync</c>) ran for EVERY document of the run: 300 documents —
    /// 300 identical pairs of queries per methodology. A failed resolution is removed, like the snapshot.
    /// </remarks>
    public async Task<IReadOnlyList<int>> GetOrResolveRegistryIdsAsync(
        string key, Func<Task<IReadOnlyList<int>>> resolve)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(resolve);

        // ✎ DESIGN-calc-speedup P4: in a recalculation job the list is once per JOB (it does not depend on the period: methodology,
        // formula registry codes, lookup columns of its bindings), not per run-period.
        var job = CalculationJobCache.Current;
        var entry = _registryIds.GetOrAdd(
            key,
            _ => new Lazy<Task<IReadOnlyList<int>>>(job is null
                ? resolve
                : () => job.GetOrAddAsync("registryIds|" + key, resolve)));
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _registryIds.TryRemove(new KeyValuePair<string, Lazy<Task<IReadOnlyList<int>>>>(key, entry));
            throw;
        }
    }

    /// <summary>Snapshot from the cache or loaded by the given loader.</summary>
    /// <param name="registryDefIds">Registries read by the formulas.</param>
    /// <param name="businessDate">Business date — the last day of the period.</param>
    /// <param name="loader">Loader of the branch that asks.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<Ecr.Expressions.Evaluation.IRegistrySnapshot> GetOrLoadAsync(
        IReadOnlyCollection<int> registryDefIds,
        DateOnly businessDate,
        IRegistrySnapshotLoader loader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(loader);

        var ids = registryDefIds.Distinct().Order().ToList();
        var key = string.Join(',', ids) + "|" + businessDate.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                  + "|" + (RegistryAsOfUtc?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-");

        var entry = _snapshots.GetOrAdd(
            key,
            _ => new Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>>(CalculationJobCache.Current is { } job
                // ✎ DESIGN-calc-speedup P2-fix: in a job — a snapshot for a date from the job's source (one DB read per set
                // of registries and moment for all dates and runs), LoadAsync ≡ LoadSourceAsync + Build(date).
                ? () => job.GetOrLoadSnapshotAsync(ids, businessDate, RegistryAsOfUtc, loader, ct)
                : () => loader.LoadAsync(ids, businessDate, RegistryAsOfUtc, ct)));

        return AwaitAsync(key, entry);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Registries.DatedRegistrySnapshots>>> _sources =
        new(StringComparer.Ordinal);

    /// <summary>How many distinct "as of the row date" snapshot sources were loaded (AC-8: one per registry set per run).</summary>
    public int SourceCount => _sources.Count;

    /// <summary>
    /// ✎ DESIGN-sg-flaring §5.2a (E3): a source of snapshots for ANY date for <c>registry as of</c> — one DB read per set of
    /// registries per run (shared by all documents), then the snapshot is built in memory once per validity interval
    /// (<see cref="Registries.DatedRegistrySnapshots"/>).
    /// </summary>
    /// <param name="registryDefIds">Registries read by the formulas.</param>
    /// <param name="loader">Loader of the branch that asks.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<Registries.DatedRegistrySnapshots> GetOrLoadSourceAsync(
        IReadOnlyCollection<int> registryDefIds,
        IRegistrySnapshotLoader loader,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(loader);

        var ids = registryDefIds.Distinct().Order().ToList();
        var key = string.Join(',', ids) + "|"
                  + (RegistryAsOfUtc?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-");

        var entry = _sources.GetOrAdd(
            key,
            _ => new Lazy<Task<Registries.DatedRegistrySnapshots>>(CalculationJobCache.Current is { } job
                ? () => job.GetOrLoadDatedAsync(ids, RegistryAsOfUtc, loader, ct)
                : async () => new Registries.DatedRegistrySnapshots(
                    await loader.LoadSourceAsync(ids, RegistryAsOfUtc, ct).ConfigureAwait(false))));

        return AwaitSourceAsync(key, entry);
    }

    private async Task<Registries.DatedRegistrySnapshots> AwaitSourceAsync(
        string key, Lazy<Task<Registries.DatedRegistrySnapshots>> entry)
    {
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _sources.TryRemove(new KeyValuePair<string, Lazy<Task<Registries.DatedRegistrySnapshots>>>(key, entry));
            throw;
        }
    }

    private async Task<Ecr.Expressions.Evaluation.IRegistrySnapshot> AwaitAsync(
        string key, Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>> entry)
    {
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            _snapshots.TryRemove(new KeyValuePair<string, Lazy<Task<Ecr.Expressions.Evaluation.IRegistrySnapshot>>>(key, entry));
            throw;
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Types that were not in the package (Q-014). Draft for approval.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Description of a methodology version — what the module uses to decide whether it can
/// process it, and what the engine uses to know exactly how to calculate.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, the justification is partial.</b> The set of fields is defined by two
/// sources. First, <c>GenericCalculationModule.CanHandle</c> in its
/// <c>TODO</c> requires <c>methodology.Level == Configuration</c> — hence
/// <see cref="Level"/> is mandatory. Second, <c>MethodologyVersion</c>
/// (`05b`) names three modes, each of which <b>determines the numbers</b>:
/// <c>NumericMode</c> (rounding moment, FR-9.9), <c>CalendarMode</c>
/// (period length, FR-16.11) and <c>TraceLevel</c> (log volume, FR-9.13).
/// The module cannot calculate without knowing them, and it has no right to read the entity itself —
/// hence they are here.
/// The description does <b>not</b> contain formulas, constants and substances: the module takes them through
/// its own dependencies, and the descriptor stays light — it is passed on
/// every row.
/// </remarks>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="MethodologyVersionId">Version — what is actually calculated.</param>
/// <param name="Code">Methodology code.</param>
/// <param name="VersionNumber">Version number.</param>
/// <param name="Level">Level of the expressiveness ladder.</param>
/// <param name="NumericMode">Arithmetic; <c>Legacy</c> reproduces the numbers of the current system.</param>
/// <param name="CalendarMode">Source of the period length.</param>
/// <param name="TraceLevel">How much to write to <c>calc.CalculationStep</c>.</param>
/// <param name="Engine">Version engine; old versions — <c>Formulas</c> (MS).</param>
public sealed record MethodologyDescriptor(
    int MethodologyId,
    int MethodologyVersionId,
    string Code,
    string VersionNumber,
    CalculationLevel Level,
    NumericMode NumericMode,
    CalendarMode CalendarMode,
    TraceLevel TraceLevel,
    MethodologyEngine Engine = MethodologyEngine.Formulas)
{
    /// <summary>
    /// ✎ D-565 (PERF-03): the methodology flag "trace intermediate steps" (<c>Methodology.TraceSteps</c>).
    /// <c>false</c> (default) — the run does not write <c>calc.CalculationStep</c>; results and inputs are written as before.
    /// </summary>
    /// <remarks>
    /// ⚠ Does not affect the calculation: the module calculates and collects the trace in memory per <see cref="TraceLevel"/> the same way
    /// (inputs of <c>calc.CalculationInput</c> and the row issue <c>StepError</c> are derived from the steps), and only
    /// the write (<c>CalculationOutputWriter</c>) discards the steps. So the numbers with and without the flag are bit-for-bit the same.
    /// Set by the orchestrator with one read per run (<c>MethodologyResolver.TraceStepMethodologiesAsync</c>).
    /// </remarks>
    public bool TraceSteps { get; init; }
}

/// <summary>
/// Calculation input — <b>one document row</b> with all arguments.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, the justification is partial.</b> The "one row" granularity
/// is set by <c>CalculationInputBuilder.BuildAsync</c>: "for each row assemble a
/// CalculationInput" — and by the fact that the method returns
/// <c>IReadOnlyList&lt;CalculationInput&gt;</c> for a set of <c>rowKeys</c>.
/// The composition of <see cref="CalculationArgument"/> repeats verbatim the columns of
/// <c>calc.CalculationInput</c> (`02a-db-schema.md` line 1158):
/// <c>ArgumentCode</c>, <c>Value</c>, <c>ValueString</c>, <c>UnitId</c>.
/// <c>DocumentId</c> and <c>SourceRowKey</c> are also columns of that table.
/// <see cref="TableInstanceId"/> and <see cref="PeriodKey"/> were added by me:
/// without them the module has no calendar context, and <c>CalendarMode</c> does not work
/// without a period (D-78).
/// </remarks>
/// <param name="Methodology">Methodology version being executed.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="TableInstanceId">Document table the row was taken from.</param>
/// <param name="PeriodKey">Period — needed for the calendar context.</param>
/// <param name="SourceRowKey">Document row; <c>null</c> for a table-level calculation.</param>
/// <param name="Arguments">Arguments in source units.</param>
public sealed record CalculationInput(
    MethodologyDescriptor Methodology,
    long DocumentId,
    long TableInstanceId,
    PeriodKey PeriodKey,
    string? SourceRowKey,
    IReadOnlyList<CalculationArgument> Arguments)
{
    /// <summary>
    /// ✎ integ-missing-inputs-optional: names of month aliases (<c>cfg.MonthInputAlias</c>) that are MONTHLY DATA (the alias column is
    /// editable; if there are none in the table — all aliases). <c>null</c>/empty - a table without aliases, the rule does not apply.
    /// A row whose monthly data are all empty is not a <c>MissingInputs</c> issue: no activity - nothing to calculate.
    /// </summary>
    public IReadOnlySet<string>? ActivityAliases { get; init; }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (step 8): the trace steps of this row will not be written (an orchestrator run without
    /// <c>MethodologyDescriptor.TraceSteps</c>, D-565), so the module does not serialize the step JSON (<see cref="CalculationTraceStep.Detail"/>).
    /// The steps themselves (code, value, error, mask) remain — row issues read them. Default <c>false</c>: view,
    /// simulation, parity and other callers get the trace as before.
    /// </summary>
    public bool OmitTraceDetail { get; init; }
}

/// <summary>One calculation argument — a <c>calc.CalculationInput</c> row.</summary>
/// <remarks>
/// The value is stored <b>in the source unit</b>: conversion at the boundary, not in
/// the store, otherwise a repeated recalculation from the archive would give a different result (FR-16.9).
/// </remarks>
/// <param name="ArgumentCode">Argument name — what <c>@Arg</c> refers to.</param>
/// <param name="Value">Numeric value; <c>null</c> — empty.</param>
/// <param name="ValueString">Text value for non-numeric arguments.</param>
/// <param name="UnitId">Value unit; <c>null</c> — dimensionless.</param>
/// <param name="EntryId">
/// Registry entry from a <c>Lookup</c> cell — the argument's <c>EntryRef</c> (RT-23a, §5.3).
/// ⛔ Filled ONLY for <c>Strict</c> versions (<c>D-161</c>): in <c>Legacy</c> the argument
/// stays bit-for-bit as it was before this step, because the current system did not
/// pass the entry id to the formula, and <c>Legacy</c> must reproduce exactly its numbers.
/// </param>
/// <param name="ValueDate">
/// ✎ DESIGN-sg-flaring §5.2a: a date from a <c>Date</c> cell (the event time <c>$start</c> — in the project's time zone, as
/// <c>SourceEventRowBuilder</c> writes it). Seen only by the script engine (<c>row.X</c> → a date value, <c>registry as of</c>);
/// the formula engine does not read it, and it is not written to <c>calc.CalculationInput</c>.
/// </param>
public sealed record CalculationArgument(
    string ArgumentCode,
    decimal? Value,
    string? ValueString,
    int? UnitId,
    long? EntryId = null,
    DateTime? ValueDate = null);

/// <summary>
/// Result of calculating one row: <b>all</b> outputs of the methodology plus the trace.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, the justification is partial.</b> A container rather than a single row, because
/// <c>GenericCalculationModule.ExecuteAsync</c> returns <b>one</b>
/// <c>CalculationOutput</c> per input, yet it must calculate "for EACH substance of the
/// methodology … outputs (tons, gsec)" — i.e. several values.
/// <see cref="CalculationOutputValue"/> maps 1:1 to <c>calc.CalculationResult</c>
/// (`02a` line 1131), <see cref="CalculationTraceStep"/> — to
/// <c>calc.CalculationStep</c> (`02a` line 1179).
/// The module does not write to the DB (D-69) — the write is done by the implementation
/// <c>ICalculationResultStore</c>.
/// </remarks>
/// <param name="DocumentId">Document.</param>
/// <param name="SourceRowKey">Document row.</param>
/// <param name="Values">Calculated outputs.</param>
/// <param name="Trace">Trace steps; an empty list if <c>TraceLevel = Off</c>.</param>
/// <param name="Inputs">
/// Row arguments read by the written steps — <c>calc.CalculationInput</c> rows
/// (HSE301 A3b, FEATURE-HSE301-VIEW §7.1), in source units. <c>null</c> or empty — inputs
/// are not written (<c>TraceLevel = Off</c> or no steps at all).
/// </param>
/// <param name="TableInstanceId">
/// Document table instance the row was taken from (D-401); <c>null</c> — unknown. RowKey is unique
/// only within an instance, so without this the results of two tables with the same key cannot be told apart.
/// </param>
public sealed record CalculationOutput(
    long DocumentId,
    string? SourceRowKey,
    IReadOnlyList<CalculationOutputValue> Values,
    IReadOnlyList<CalculationTraceStep> Trace,
    IReadOnlyList<CalculationArgument>? Inputs = null,
    long? TableInstanceId = null)
{
    /// <summary>
    /// AN-164: <c>@Code</c> arguments of the version's formulas that are missing from the row (the cell is missing or empty) — only when the row
    /// produced NO value. <c>null</c> or empty — the row produced a value or the cause is not in the arguments.
    /// </summary>
    /// <remarks>
    /// ⛔ Without this, a row closed by a rule but without formula inputs (Land doc 96, LTD-A41 C12_02: optional
    /// arguments → <c>null</c> → outputs <c>#NULL</c>) gave 0 results, 0 failed steps and no issue —
    /// a silent zero. The orchestrator writes a <c>MissingInputs</c> row issue from this.
    /// </remarks>
    public IReadOnlyList<string>? MissingArguments { get; init; }

    /// <summary>
    /// B66: the first row OUTPUT without a result because of an error (<c>#VALUE</c>, <c>#ARG</c>, <c>#DIV/0</c>; not <c>#NULL</c>), and
    /// how many distinct outputs of the row are without a result — regardless of <c>TraceLevel</c>. <c>null</c> — all outputs have a
    /// result (an error of an unused library formula or IF branch does not get here).
    /// </summary>
    /// <remarks>
    /// ⛔ Without this, step errors remained only in the trace (doc 96: 64 <c>#VALUE</c>, 0 issues), and on <c>TraceLevel.Off</c>
    /// — nowhere. The orchestrator writes ONE <c>StepError</c> row issue from this.
    /// </remarks>
    public CalculationStepError? StepError { get; init; }
}

/// <summary>B66: summary of a row's outputs without a result because of an error.</summary>
/// <param name="StepCode">Code of the first such output.</param>
/// <param name="ErrorCode">Error code that reached the output (<c>#VALUE</c>…).</param>
/// <param name="FailedSteps">How many distinct outputs of the row are without a result (≥ 1).</param>
/// <param name="AllMissingArgument">All such outputs failed with <c>#ARG</c> (the argument is missing): when the row is also named in
/// MissingInputs, StepError would repeat the same cause.</param>
public sealed record CalculationStepError(
    string StepCode, string ErrorCode, int FailedSteps, bool AllMissingArgument = false);

/// <summary>One calculated output — a <c>calc.CalculationResult</c> row.</summary>
/// <param name="MethodologyVersionId">Version that produced the number.</param>
/// <param name="SubstanceEntryId">Substance; <c>null</c> for outputs without a substance.</param>
/// <param name="OutputCode">
/// Output code from <c>calc.MethodologyOutput</c>; for an intermediate value — the code of the visible formula.
/// </param>
/// <param name="Value">Value. <c>float</c> is forbidden (D-30).</param>
/// <param name="UnitId">Result unit — mandatory (FR-16.6).</param>
/// <param name="Kind">
/// Output or value of a visible formula (<c>D-175</c>, V-6). ⚠ The default is an output: a module that
/// knows nothing about intermediate values writes exactly what it wrote before step A3a.
/// </param>
public sealed record CalculationOutputValue(
    int MethodologyVersionId,
    int? SubstanceEntryId,
    string OutputCode,
    decimal Value,
    int UnitId,
    CalculationResultKind Kind = CalculationResultKind.Output);

/// <summary>Trace step — a <c>calc.CalculationStep</c> row.</summary>
/// <remarks>
/// The trace volume is governed by the version's <c>TraceLevel</c>: we control <b>what</b>
/// we write, not how much we keep (ZBR-3).
/// </remarks>
/// <param name="StepOrder">Step order.</param>
/// <param name="StepCode">Step code — usually the formula or output code.</param>
/// <param name="Expression">Expression as the engine saw it.</param>
/// <param name="Value">Step value.</param>
/// <param name="TraceJson">
/// Error-value code of the step (<c>#ARG</c>, <c>#REF</c>); <c>null</c> — the step was calculated.
/// ⚠ The name is historical: only the code was ever put here, and that is how the simulation reads it
/// (<c>MethodologyQueryHandlers</c>). The full detail is in <paramref name="Detail"/>.
/// </param>
/// <param name="Masked">
/// Why the value became zero (<c>H-24d-1</c>). The current system silently masks
/// <c>NaN</c> and <c>±∞</c> to zero; we return the same number, but
/// we write the reason — it is what lets such cases be enumerated.
/// </param>
/// <param name="Detail">
/// Step in the <c>TraceJson</c> v1 schema (HSE301 A3b, FEATURE-HSE301-VIEW §7.2): expression, result,
/// unit, error and inputs. It is what goes into <c>calc.CalculationStep.TraceJson</c>;
/// <c>null</c> — the module does not know the schema, and <paramref name="TraceJson"/> is written, as before this step.
/// </param>
/// <param name="SubstanceEntryId">
/// Step substance; <c>null</c> — the row level. Together with the document and the row,
/// <see cref="CalculationOutput"/> this is the step address (<c>calc.CalculationStep</c>, HSE301 A3b),
/// by which it finds its result.
/// </param>
public sealed record CalculationTraceStep(
    int StepOrder,
    string StepCode,
    string? Expression,
    decimal? Value,
    string? TraceJson,
    Domain.Enums.MaskedZeroReason Masked = Domain.Enums.MaskedZeroReason.None,
    string? Detail = null,
    long? SubstanceEntryId = null);

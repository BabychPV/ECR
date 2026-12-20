// src/Ecr.Application/Ports/ICalculationResultStore.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Writing the results of a calculation run.
/// </summary>
/// <remarks>
/// ⚠ <b>The port was introduced by decision Q-018 (option B).</b> Before that,
/// <c>Ecr.Calculations.CalculationOutputWriter</c> was typed directly against
/// <c>EcrDbContext</c> and <c>BulkCellLoader</c>.
///
/// Writes <b>only</b> to <c>calc.CalculationResult</c> and <c>calc.CalculationStep</c>.
/// Methodology results never get into <c>doc.CellValue</c> (D-69):
/// otherwise the nightly recalculation would write tens of millions of rows into the document
/// partitions and bloat <c>aud.CellChange</c>.
/// </remarks>
public interface ICalculationResultStore
{
    /// <summary>
    /// B85 (tail of B13): above this many results per <see cref="WriteResultsAsync"/> call the implementation writes them with
    /// <c>SqlBulkCopy</c> in the caller's transaction; up to the limit — a regular <c>SaveChanges</c>. The writer opens
    /// a transaction for such a chunk itself, so that results and trace land atomically, as with a single <c>SaveChanges</c>.
    /// </summary>
    public const int BulkWriteThreshold = 300;

    /// <summary>
    /// Writes results in batches (<c>SqlBulkCopy</c>). <c>SaveChanges</c> in a loop is
    /// forbidden: the annual recalculation budget is 10 minutes (PRD-13).
    /// </summary>
    public Task WriteResultsAsync(long calculationRunId, IReadOnlyList<CalculationOutput> outputs, CancellationToken ct);

    /// <summary>
    /// Writes the trace — only what <paramref name="traceLevel"/> prescribes.
    /// We control <b>what</b> we write, not how much we keep (ZBR-3).
    /// </summary>
    public Task WriteTraceAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs,
        TraceLevel traceLevel, CancellationToken ct);

    /// <summary>
    /// Makes the run current: the previous one stops being current **in the same
    /// transaction** (FR-9.11).
    /// </summary>
    /// <param name="calculationRunId">Run that becomes current.</param>
    /// <param name="modulesProfileJson">Per-module profile; always written.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The flag lives on the RUN, not on each result: the
    /// <c>calc.CalculationResult</c> schema has no <c>IsCurrent</c> column, and that is
    /// correct — otherwise "switching the current run" would mean
    /// updating tens of millions of rows, and the "one transaction" requirement would become
    /// a partition lock for minutes. A result is current when
    /// its run is current.
    /// <para>
    /// The two halves — unset on the old one and set on the new one — must be
    /// inseparable: between them there is a state with zero or two
    /// current runs, and a report built at that moment has no correct answer.
    /// The caller opens the transaction; the implementation first unsets the current flag
    /// on older runs, then sets it on the new one.
    /// </para>
    /// <para>
    /// ⛔ A run OLDER than the already-current run of the same scope (smaller Id)
    /// does not become current: it finishes in the <c>Superseded</c> state with reason
    /// <c>jobs.calculationRunSupersededByNewer</c>, without an exception.
    /// </para>
    /// </remarks>
    /// <returns>
    /// Runs that this call made NON-current (Q-17, human decision 28.10: only the results of the current
    /// run stay in the database). For a run rejected as older than the current one — itself. Empty — none.
    /// After the commit the caller passes them to <see cref="PurgeSupersededRunsAsync"/>.
    /// </returns>
    public Task<IReadOnlyList<SupersededRun>> SwitchCurrentRunAsync(
        long calculationRunId, string modulesProfileJson, CancellationToken ct);

    /// <summary>
    /// Purges the runs that stopped being current (Q-17; <c>D-560</c>): results, steps, inputs and the <c>calc.CalculationRun</c>
    /// row itself (it stays when steps and inputs are not purged — <c>IncludeTrace=false</c>).
    /// </summary>
    /// <param name="runs">Runs from <see cref="SwitchCurrentRunAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many rows of results, steps and inputs were deleted (0 if purging is disabled).</returns>
    /// <remarks>
    /// ⛔ Call ONLY AFTER the switch commit: before the commit the runs are still current for readers. A purge failure
    /// does not fail the run (the implementation writes to the log and returns 0): the nightly job
    /// <c>SupersededResultsSweepJob</c> picks up the rest. Invariant: <c>Current</c>/<c>Running</c> runs are never purged;
    /// <c>Superseded</c> — immediately, <c>Failed</c> — only if older than the current one of the same chain and older than a day.
    /// </remarks>
    public Task<int> PurgeSupersededRunsAsync(IReadOnlyList<SupersededRun> runs, CancellationToken ct);

    /// <summary>
    /// Carries over into run <paramref name="calculationRunId"/> the results of methodologies that this run
    /// did NOT recalculate (RC14, acceptance #10, P2-4): the run of a single sheet's scope becomes current for
    /// the WHOLE document and period, so without the carry-over the results of other sheets would disappear from
    /// <see cref="ReadCurrentAsync"/>.
    /// </summary>
    /// <param name="calculationRunId">New run (not current yet).</param>
    /// <param name="documentId">Document.</param>
    /// <param name="methodologyIds">Methodologies (not versions) whose results are carried over.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many results were carried over.</returns>
    /// <remarks>
    /// ⚠ The source is the same rows that <see cref="ReadCurrentAsync"/> would return BEFORE the currency switch,
    /// so call it before <see cref="SwitchCurrentRunAsync"/> in the same transaction. Rows are only
    /// added to the context — the caller saves them. The trace (steps, inputs) is not carried over: it stays with
    /// the run that calculated it.
    /// <para>
    /// ⛔ N2-04: above the implementation ceiling — <c>BusinessRuleException</c> <c>ECR-CALC-0422</c>
    /// <c>err.ECR-CALC-0422.carryOverTooLarge</c>, not a silent truncation: the run becomes <c>Failed</c>, the previous one
    /// stays current.
    /// </para>
    /// </remarks>
    /// <param name="tableInstanceIds">
    /// ✎ D-557: only the results of these table instances (a methodology SHARED with an approved sheet, recalculated on
    /// other tables, while the approved ones keep the old numbers); <c>null</c> — all methodology instances.
    /// </param>
    public Task<int> CarryOverResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct,
        IReadOnlyCollection<long>? tableInstanceIds = null);

    /// <summary>
    /// ✎ B79: where the numbers of the new run DIFFER from the current ones — the only basis for the "recalculated after
    /// submission" mark for methodology results (<see cref="Recalculation.SubmittedSheetChanges"/>).
    /// </summary>
    /// <param name="calculationRunId">New run (not current yet).</param>
    /// <param name="documentId">Document.</param>
    /// <param name="methodologyIds">
    /// Methodologies (not versions) that the run RECALCULATED for this document. Carried-over ones (<see cref="CarryOverResultsAsync"/>)
    /// are not included: they are not in the new run yet, and the comparison would show them as "disappeared".
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// "Methodology × table instance" pairs where at least one number was added, disappeared or changed; empty — the run
    /// changed nothing.
    /// </returns>
    /// <remarks>
    /// ⚠ Call BEFORE <see cref="SwitchCurrentRunAsync"/> and before the carry-over, in the same transaction: "current" is the same
    /// selection of runs as in <see cref="ReadCurrentAsync"/> (without the new run itself), and after the switch and
    /// purge there is nothing left to compare with. The number is compared as the reader sees it: table instance, row, output
    /// code, kind, substance, unit, value. The methodology VERSION is not part of the comparison — a new revision with the same
    /// numbers changed nothing. The document's first run (no current one yet) is a change: the numbers appeared.
    /// </remarks>
    public Task<IReadOnlyList<ChangedResultScope>> ChangedResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    /// <summary>
    /// Numbers of the <b>current</b> run for the document and period.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results ordered by row and output code; empty — there is no run.</returns>
    /// <remarks>
    /// ⛔ The read lives in the same port as the write, because the subject is the same:
    /// <c>calc.CalculationResult</c> is partitioned by period, and "currency"
    /// lives on the RUN (<c>CalculationRun.CurrentStatus</c>), not on the row. A second
    /// port would have to repeat both pieces of knowledge — and that is exactly where they would diverge.
    ///
    /// ⛔ The current run is taken, not the latest by time. A run that
    /// failed leaves some rows behind; returning them would mean showing in the
    /// report numbers half of which were calculated by an old methodology version.
    ///
    /// ⚠ Without this method a methodology result was not visible ANYWHERE (<c>D-69</c>:
    /// it does not get into <c>doc.CellValue</c>). The recalculation finished
    /// successfully, the number landed in the database — and the only way to see it was
    /// <c>SELECT</c>.
    /// </remarks>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// Profile of the document's <b>current</b> run for a period (D14): the "row without a rule" diagnostic is read from it.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period; <c>0</c> — a run without a period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> — there is no current run for this period.</returns>
    /// <remarks>
    /// ⚠ The same selection of runs as in <see cref="ReadCurrentAsync"/> (the document's own run takes priority
    /// over the project's), narrowed to the run of exactly this period: numbers are read from the period partition, and project
    /// runs live one per period.
    /// </remarks>
    public Task<CurrentRunProfile?> ReadCurrentRunProfileAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: profiles of the current runs of several periods — two queries for all periods (previously three per period).
    /// For each period — the same run as <see cref="ReadCurrentRunProfileAsync"/>; no run — no key.
    /// </summary>
    /// <remarks>The default implementation issues one query per period (test doubles).</remarks>
    public async Task<IReadOnlyDictionary<int, CurrentRunProfile>> ReadCurrentRunProfilesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var result = new Dictionary<int, CurrentRunProfile>();
        foreach (var periodKey in periodKeys.Distinct())
        {
            if (await ReadCurrentRunProfileAsync(documentId, periodKey, ct).ConfigureAwait(false) is { } profile)
            {
                result[periodKey] = profile;
            }
        }

        return result;
    }

    /// <summary>
    /// Results of a SPECIFIC document run for a period — what the methodologies of this run have already written
    /// (MS, plan §13.9: a reader methodology sees the source's result from the same run).
    /// </summary>
    /// <param name="calculationRunId">Run.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="filter">Narrowing: table instances, output codes, methodology versions.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Run rows per the filter; empty — the run wrote nothing of the kind.</returns>
    /// <remarks>
    /// ⚠ The default implementation is empty: port doubles in tests that do not know it remain functional.
    /// </remarks>
    public Task<IReadOnlyList<CalculationResultRow>> ReadRunAsync(
        long calculationRunId, long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<CalculationResultRow>>([]);
}

/// <summary>A run that stopped being current (Q-17): what exactly to purge from <c>calc.*</c>.</summary>
/// <param name="RunId">Run.</param>
/// <param name="PeriodKey">Partition of its rows (<c>0</c> — a run without a period).</param>
/// <param name="DocumentId">Document of the document run; <c>null</c> — a whole-project run.</param>
public sealed record SupersededRun(long RunId, int PeriodKey, long? DocumentId);

/// <summary>✎ B79: where the new run changed the methodology numbers compared with the current ones.</summary>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="TableInstanceId">
/// Table instance of the changed number (D-401); <c>null</c> — a result without an instance: the caller attributes the change to all
/// tables the methodology is bound to.
/// </param>
public sealed record ChangedResultScope(int MethodologyId, long? TableInstanceId);

/// <summary>The document's current run and the stored profile (D14).</summary>
/// <param name="RunId">Run.</param>
/// <param name="FinishedAt">When it finished (UTC); <c>null</c> — none.</param>
/// <param name="ModulesProfileJson">Profile; format — <c>ModuleProfile.ToJson</c> or an array of the old format.</param>
public sealed record CurrentRunProfile(long RunId, DateTime? FinishedAt, string? ModulesProfileJson);

/// <summary>Which results of the previous current run to carry over into the new one (RC14, P2-4).</summary>
/// <param name="DocumentId">Run document.</param>
/// <param name="MethodologyIds">Methodologies that the scope run did not recalculate.</param>
/// <param name="TableInstanceIds">
/// ✎ D-557: narrow the carry-over to table instances (approved sheets whose SHARED methodology the run recalculated on
/// other tables); <c>null</c> — all methodology results.
/// </param>
public sealed record ResultCarryOver(
    long DocumentId, IReadOnlyCollection<int> MethodologyIds, IReadOnlyCollection<long>? TableInstanceIds = null);

/// <summary>One row of a current calculation result.</summary>
/// <param name="MethodologyVersionId">Version that produced the number: without it the number cannot be explained.</param>
/// <param name="SourceRowKey">Document row; <c>null</c> — table level.</param>
/// <param name="OutputCode">Methodology output code.</param>
/// <param name="Value">Value; <c>decimal</c>, never <c>float</c> (<c>D-30</c>).</param>
/// <param name="UnitId">Result unit — mandatory (FR-16.6).</param>
/// <param name="SubstanceEntryId">Substance; <c>null</c> — an output without a substance.</param>
/// <param name="TableInstanceId">Table instance that produced the number (D-401); <c>null</c> — a pre-D-401 result.</param>
public sealed record CalculationResultRow(
    int MethodologyVersionId,
    string? SourceRowKey,
    string OutputCode,
    decimal Value,
    int UnitId,
    long? SubstanceEntryId,
    long? TableInstanceId = null);

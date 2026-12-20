// src/Ecr.Application/Ports/ICalculationTrigger.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Automatic recalculation of a document's methodologies for a period after
/// new data landed in its cells without human involvement (HSE301 §4.5, V-5 → <c>D-174</c>).
/// </summary>
/// <remarks>
/// ⛔ The port exists so that enqueueing an auto-recalculation lives in ONE place. Callers are
/// <c>MaterializeCollectedDataJob</c> (A4), then <c>RowWindowFetchJob</c> (A1) and
/// event synchronization (A5b).
/// <para>
/// ⚠ The trigger has NO deduplication of its own: the job is enqueued by a marker
/// (<see cref="IRecalculationJob"/>) with a stable target for "document × period"
/// (✎ B83: its own, <c>CalculationTrigger.AutoTargetOf</c>, not the button's target — so that merging
/// does not lose the submitted-sheets mark), and duplicates are merged by the queue itself without displacement
/// (<see cref="IBackgroundJobScheduler.EnqueueCoalescedAsync{TJob}"/>): a running
/// job is not interrupted, the new one goes AFTER it.
/// </para>
/// <para>
/// ⛔ Call ONCE per run of the caller job, not per entity, field or
/// cell: even with merging, a call in a loop is extra database round-trips, and
/// <see cref="IBackgroundJobScheduler.EnqueueExclusiveAsync{TJob}"/> is forbidden here altogether —
/// it displaces a running recalculation of a hot document.
/// </para>
/// </remarks>
public interface ICalculationTrigger
{
    /// <summary>
    /// Whether enqueueing goes into the CURRENT transaction of the caller's context (a database queue,
    /// <see cref="IBackgroundJobScheduler.EnlistsInCallerTransaction"/>, MI-02 (c)).
    /// </summary>
    /// <remarks>
    /// ⛔ F2-04 (audit R11): <c>true</c> — enqueueing is done INSIDE the transaction that changed the data (deletion of
    /// event rows), as the last statement: a failure rolls back the data too, and what is committed always has a job. <c>false</c>
    /// (in-memory Quartz) — the job starts before the commit and would read old data, so enqueue AFTER the
    /// commit. Default <c>false</c> — the behavior that existed before F2-04.
    /// </remarks>
    public bool EnlistsInCallerTransaction => false;

    /// <summary>
    /// Enqueues a document recalculation for a period after a PI collection or event sync, if the period is writable.
    /// ✎ B83: like dependents (B63) — only approved sheets are skipped, submitted ones are recalculated with a mark.
    /// </summary>
    /// <param name="documentId">Document whose cells received new data.</param>
    /// <param name="periodKey">Period of the write.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Identifier of the enqueued job; <c>null</c> — no job was enqueued: the period
    /// was not found, it is still <c>Scheduled</c>, closed, the project is archived (B97) or all sheets are approved.
    /// </returns>
    public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-trigger-batch (D-118, batch): <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/> for many
    /// "document × period" pairs in one call — a PI sync batch, opening a project period. Which pairs are enqueued and with what —
    /// the same as one by one (B79/B83: only approved ones are not recalculated); only HOW the decision data is read differs:
    /// a constant number of round-trips per batch, not per document.
    /// </summary>
    /// <param name="targets">Pairs; duplicates are merged (the queue would merge them into one job anyway).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Enqueued jobs by pair; pairs without a job are absent.</returns>
    /// <remarks>The default implementation is one by one (test fakes); the real one is <c>CalculationTrigger</c>.</remarks>
    public async Task<IReadOnlyDictionary<CalculationTarget, string>> RequestManyAsync(
        IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var queued = new Dictionary<CalculationTarget, string>();
        foreach (var target in targets.Distinct())
        {
            if (await RequestAsync(target.DocumentId, target.PeriodKey, ct).ConfigureAwait(false) is { } jobId)
            {
                queued[target] = jobId;
            }
        }

        return queued;
    }

    /// <summary>
    /// ✎ D-577 (Q2, human decision 26.11: "auto-recalculation of methodologies after edits — yes, quietly"): the same as
    /// <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>, after a human EDIT, with a delay (the merge window
    /// of an edit burst). The target is the same <c>-auto</c>: one job in the queue per document and period, however many edits.
    /// </summary>
    /// <param name="documentId">Edited document.</param>
    /// <param name="periodKey">Edited period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Job identifier; <c>null</c> — the period cannot be written to (closed, not open, archive, all approved).</returns>
    /// <remarks>The default implementation (test stubs) enqueues nothing.</remarks>
    public Task<string?> RequestAfterEditAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ M5 (D-442, human decision 26.11): the same with the sheets edited by the approver of the current step — auto-recalculation does not
    /// put "recalculated after submission" marks on them.
    /// </summary>
    /// <param name="documentId">Edited document.</param>
    /// <param name="periodKey">Edited period.</param>
    /// <param name="approverSheetDefIds">Sheets edited by the approver; <c>null</c> — an ordinary edit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Job identifier; <c>null</c> — not enqueued.</returns>
    public Task<string?> RequestAfterEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => RequestAfterEditAsync(documentId, periodKey, ct);

    /// <summary>
    /// ✎ P-1201-LIMITS (human decision 01.12): the same for an ADMINISTRATOR edit in a closed period — only this document and period are calculated without
    /// reopening; archive and "all approved" refuse, as always.
    /// </summary>
    /// <param name="documentId">Edited document.</param>
    /// <param name="periodKey">Closed period of the edit.</param>
    /// <param name="approverSheetDefIds">Sheets edited by the approver; <c>null</c> — an ordinary edit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Job identifier; <c>null</c> — not enqueued.</returns>
    /// <remarks>The default implementation (test stubs) enqueues nothing.</remarks>
    public Task<string?> RequestAfterClosedEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (AC-3, invariant): auto-recalculation after an edit in a period a human actually WROTE to.
    /// The edit is committed ⇒ it is allowed ⇒ recalculating the edit's sheets for this period is allowed
    /// (<c>RecalculationWritePolicy.Check</c>; ✎ recalc-window: a month in the project window, including one closed for input — the whole
    /// document for the period): open — as <see cref="RequestAfterEditAsync(long, PeriodKey, IReadOnlyCollection{int}?, CancellationToken)"/>;
    /// closed outside the window — only the <paramref name="editedSheetDefIds"/> sheets (one job per sheet), other closed months are not touched.
    /// </summary>
    /// <param name="documentId">Edited document.</param>
    /// <param name="periodKey">Edited period (seed).</param>
    /// <param name="editedSheetDefIds">Edited sheets; <c>null</c> — unknown (closed — the whole document for the period).</param>
    /// <param name="approverSheetDefIds">Sheets edited by the approver; <c>null</c> — an ordinary edit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Identifier of the (last) job; <c>null</c> — not enqueued.</returns>
    /// <remarks>The default implementation (test stubs) — as an ordinary edit.</remarks>
    public Task<string?> RequestAfterEditInPeriodAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? editedSheetDefIds,
        IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => RequestAfterEditAsync(documentId, periodKey, approverSheetDefIds, ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): the same as <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>, for the own
    /// recalculation of a YEARLY/QUARTERLY source document after an edit — with the edit months that the run will carry to the cascade of
    /// consumers (merging enqueues — by union; an enqueue without months — the whole year).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sourceMonths">Edit months (1–12) within the period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>As in <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>.</returns>
    /// <remarks>An implementation without month support (test stubs) — without them: the whole year, as before.</remarks>
    public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, IReadOnlyCollection<int> sourceMonths, CancellationToken ct)
        => RequestAsync(documentId, periodKey, ct);

    /// <summary>
    /// B63: enqueues a recalculation of a document DEPENDENT on a changed registry or source document (RT-25, HSE400 3b,
    /// FLERT F6) — only approved sheets are skipped, submitted ones are recalculated with a mark for the approver.
    /// </summary>
    /// <param name="documentId">Dependent document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Job identifier; <c>null</c> — the period was not found, <c>Scheduled</c>, closed, the project is archived (B97)
    /// or all sheets are approved.
    /// </returns>
    /// <remarks>The default implementation — as <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/> (for test fakes); the real one is <c>CalculationTrigger</c>.</remarks>
    public Task<string?> RequestDependentsAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        => RequestAsync(documentId, periodKey, ct);

    /// <summary>
    /// B179 L2: the same as <see cref="RequestDependentsAsync(long, PeriodKey, CancellationToken)"/>, but with a link
    /// of the source chain: the recalculation of a consumer that is itself a source will carry it further (the ceiling
    /// <see cref="RegistryImpactRecalculationRequest.MaxHops"/>).
    /// </summary>
    /// <param name="documentId">Dependent document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sourceHop">Link (≥ 1 for a document dependent on a changed source).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>As in <see cref="RequestDependentsAsync(long, PeriodKey, CancellationToken)"/>.</returns>
    /// <remarks>The default implementation discards the link (test fakes); the real one is <c>CalculationTrigger</c>.</remarks>
    public Task<string?> RequestDependentsAsync(long documentId, PeriodKey periodKey, int sourceHop, CancellationToken ct)
        => RequestDependentsAsync(documentId, periodKey, ct);

    /// <summary>
    /// B80 N5 (D-554, human decision 19.11): the same as
    /// <see cref="RequestDependentsAsync(long, PeriodKey, int, CancellationToken)"/>, but with an EXPLICIT override
    /// by an administrator: APPROVED sheets are recalculated too. The right to override is checked by the endpoint that enabled it.
    /// </summary>
    /// <param name="documentId">Dependent document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sourceHop">Link of the source chain.</param>
    /// <param name="approvedOverride">Override: who and why (the sheet write log); <c>null</c> — as without it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>As in <see cref="RequestDependentsAsync(long, PeriodKey, CancellationToken)"/>.</returns>
    /// <remarks>The default implementation discards the override (test fakes); the real one is <c>CalculationTrigger</c>.</remarks>
    public Task<string?> RequestDependentsAsync(
        long documentId, PeriodKey periodKey, int sourceHop, ApprovedRecalculationOverride? approvedOverride, CancellationToken ct)
        => RequestDependentsAsync(documentId, periodKey, sourceHop, ct);

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>): whether the trigger enqueues the cascade from an edit of a source document as ONE job per consumer document and
    /// year with the periods merged (<see cref="RequestSourceCascadeAsync"/>); <c>false</c> — period by period
    /// (<see cref="RequestDependentsAsync(long, PeriodKey, int, CancellationToken)"/>), as before D-566.
    /// </summary>
    /// <remarks>Default <c>false</c> (test fakes); the real trigger — depends on the queue (<see cref="IBackgroundJobScheduler.MergesCascadePeriods"/>).</remarks>
    public bool CoalescesCascadePeriods => false;

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): whether the own recalculation of a yearly/quarterly source carries the edit months (merging — by union).
    /// </summary>
    /// <remarks>Default <c>false</c> (test fakes); the real trigger — depends on the queue (<see cref="IBackgroundJobScheduler.MergesSourceMonths"/>).</remarks>
    public bool CarriesSourceMonths => false;

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>, human decision 22.11): the B179 cascade from an edit of a source document — ONE job per consumer document
    /// and year, which calculates only <paramref name="periodKeys"/> (the periods that read the changed source months) and later months that
    /// read their calculated numbers. Enqueues within the cascade window (<c>CalculationTrigger.CascadeDebounce</c>) are merged with a
    /// UNION of periods; a chain that is already running appends new periods without going back to the first month.
    /// </summary>
    /// <param name="documentId">Consumer document.</param>
    /// <param name="year">Calendar year of the periods.</param>
    /// <param name="periodKeys">Consumer periods (<c>yyyyMM</c> keys of year <paramref name="year"/>).</param>
    /// <param name="sourceHop">Link of the source chain (≥ 1).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The job and the periods it will calculate; without a job — no period allows writing.</returns>
    /// <remarks>The default implementation — period by period (test fakes).</remarks>
    public async Task<SourceCascadeEnqueued> RequestSourceCascadeAsync(
        long documentId, int year, IReadOnlyCollection<int> periodKeys, int sourceHop, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        string? last = null;
        var queued = new List<int>();
        foreach (var period in periodKeys.Distinct().Order())
        {
            if (await RequestDependentsAsync(documentId, new PeriodKey(period), sourceHop, ct).ConfigureAwait(false) is { } jobId)
            {
                last = jobId;
                queued.Add(period);
            }
        }

        return new SourceCascadeEnqueued(last, queued);
    }
}

/// <summary>✎ integ-calc-trigger-batch: a "document × period" pair of a batch enqueue (<see cref="ICalculationTrigger.RequestManyAsync"/>).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period.</param>
public readonly record struct CalculationTarget(long DocumentId, PeriodKey PeriodKey);

/// <summary>✎ PERF-06 (<c>D-566</c>): result of enqueueing the cascade from an edit of a source document.</summary>
/// <param name="JobId">Job; <c>null</c> — not enqueued (no period allows writing).</param>
/// <param name="Periods">Periods the job will calculate (allowed for writing, without those covered "with approved").</param>
public sealed record SourceCascadeEnqueued(string? JobId, IReadOnlyList<int> Periods);

/// <summary>
/// B80 N5 (D-554): explicit override "also recalculate approved dependents" — only an administrator with the
/// <c>Calculation.RecalculateApprovedDependents</c> right; the reason is mandatory and goes into the sheet write log.
/// </summary>
/// <param name="UserId">Who enabled the override.</param>
/// <param name="Reason">Reason (not empty).</param>
public sealed record ApprovedRecalculationOverride(int UserId, string Reason);

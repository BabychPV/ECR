using Ecr.Application.Calculations;

namespace Ecr.Application.Ports;

/// <summary>
/// integ-recalc-self-heal (E1): a recalculation intent — what has to be recalculated because of a change, stored in the
/// SAME transaction as the change (<c>itg.RecalcOutbox</c>).
/// </summary>
/// <param name="Kind">Handler name (<see cref="IRecalcIntentHandler.Kind"/>), at most 40 characters.</param>
/// <param name="DedupKey">
/// Merge key, at most 200 characters: a pending, unclaimed intent of the same kind and key absorbs this one, so it must
/// identify everything the payload decides. ⛔ Same kind and key = the same work: the dispatcher also closes a failed intent
/// when a newer one with its key is waiting.
/// </param>
/// <param name="PayloadJson">Kind-specific payload (JSON).</param>
public sealed record RecalcIntent(string Kind, string DedupKey, string PayloadJson);

/// <summary>A stored intent (its outbox row).</summary>
/// <param name="Id">Row id.</param>
public readonly record struct RecalcIntentRef(long Id);

/// <summary>Document-years held by a change (<see cref="IRecalcOutbox.HoldAsync"/>), one stored intent each.</summary>
/// <param name="Stamp">Who holds them: only the holder may take them away again.</param>
/// <param name="Parts">The document-years with the periods that have to be recalculated.</param>
public sealed record RecalcHold(string Stamp, IReadOnlyList<PublishRecalculationPart> Parts);

/// <summary>What a handler did with an intent.</summary>
/// <param name="Done">
/// <c>true</c> — every job of the intent is enqueued, the intent is dispatched; <c>false</c> — retry it later (backoff).
/// </param>
/// <param name="Detail">Kind-specific result for the fast path (e.g. what a methodology publish queued); may be <c>null</c>.</param>
/// <param name="ClosedReason">
/// With <paramref name="Done"/> = <c>true</c>: nothing was enqueued and never will be (the target is deleted or archived); the
/// reason stays in <c>itg.RecalcOutbox.LastError</c>. <c>null</c> — dispatched normally.
/// </param>
/// <param name="Note">Dispatched, but not as it was asked for: what is different and why; kept in the same column.</param>
public sealed record RecalcIntentOutcome(bool Done, object? Detail = null, string? ClosedReason = null, string? Note = null)
{
    /// <summary>Closes the intent without a recalculation.</summary>
    /// <param name="reason">Why, for the admin.</param>
    public static RecalcIntentOutcome Closed(string reason) => new(true, null, reason);
}

/// <summary>Turns one kind of intent into ordinary (coalesced) recalculation jobs.</summary>
/// <remarks>
/// ⚠ A failure either throws or returns <see cref="RecalcIntentOutcome.Done"/> = <c>false</c>: the intent stays pending and
/// is retried. Handlers are called again for the same intent after a failure or a crash between enqueue and mark, so every
/// enqueue they make must be coalesced (merging with a job that is still waiting).
/// </remarks>
public interface IRecalcIntentHandler
{
    /// <summary>Intent kind this handler dispatches.</summary>
    public string Kind { get; }

    /// <summary>Enqueues the jobs of one intent.</summary>
    /// <param name="payloadJson">The intent payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether everything is enqueued, and the kind-specific result.</returns>
    public Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct);
}

/// <summary>
/// integ-recalc-self-heal (E1): transactional outbox of recalculation intents. A change that needs a recalculation after
/// its commit writes the intent INSIDE its transaction (both or neither); the dispatcher enqueues the jobs after the commit
/// and retries until it succeeds, so a failed after-commit enqueue is repaired instead of only logged.
/// </summary>
public interface IRecalcOutbox
{
    /// <summary>
    /// Writes the intent in the caller's CURRENT transaction (the last statement before the commit).
    /// </summary>
    /// <param name="intent">The intent.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored intent: a new row, or the pending row it merged into.</returns>
    /// <exception cref="InvalidOperationException">No open transaction: an intent outside one would not be atomic.</exception>
    public Task<RecalcIntentRef> AddAsync(RecalcIntent intent, CancellationToken ct);

    /// <summary>
    /// Writes the parts of an intent, all with one statement and due at once: there is no fast path for them. A part that already waits
    /// is left as it is, so a handler that runs again after a crash adds nothing twice.
    /// </summary>
    /// <param name="kind">Kind of every part.</param>
    /// <param name="parts">The parts, with different keys; empty - nothing is written.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task AddDueAsync(string kind, IReadOnlyList<RecalcIntent> parts, CancellationToken ct);

    /// <summary>
    /// For a change that enqueues its own jobs after the commit (a batch, a formula recalculation with its cells): holds the documents
    /// whose numbers it makes old, in the caller's CURRENT transaction. Submit and approval of these documents and of their consumers are
    /// refused from the commit on. The caller enqueues its jobs and calls <see cref="ReleaseAsync"/>; when it cannot, the
    /// dispatcher recalculates the held document-years, and a recalculation of the whole document by a person frees them too.
    /// </summary>
    /// <remarks>One statement, one intent per document and year. Call it only when something changed.</remarks>
    /// <param name="targets">Documents × periods; duplicates are merged, empty — nothing is written.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="stamp">The same stamp for several transactions of one caller; <c>null</c> — a new one.</param>
    /// <param name="grace">How long the caller has before the dispatcher does the work; <c>null</c> — 10 seconds.</param>
    /// <returns>What is held; <c>null</c> — nothing.</returns>
    /// <exception cref="InvalidOperationException">No open transaction.</exception>
    public Task<RecalcHold?> HoldAsync(
        IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct, string? stamp = null, TimeSpan? grace = null);

    /// <summary>
    /// The jobs are enqueued: removes the held document-years, except those another change needs too or the dispatcher has taken.
    /// A failure is only logged: what stays is recalculated once more.
    /// </summary>
    /// <param name="hold">Result of <see cref="HoldAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ReleaseAsync(RecalcHold hold, CancellationToken ct);

    /// <summary>
    /// Fast path right after the commit: dispatches this intent now instead of waiting for the dispatcher cycle.
    /// </summary>
    /// <param name="intent">The stored intent.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The handler outcome (<see cref="RecalcIntentOutcome.Done"/> = <c>false</c> — it stays pending and is retried);
    /// <c>null</c> — the intent is already dispatched or claimed by another dispatcher, or the dispatch threw (it stays
    /// pending too). Never throws except on cancellation.
    /// </returns>
    public Task<RecalcIntentOutcome?> DispatchNowAsync(RecalcIntentRef intent, CancellationToken ct);
}

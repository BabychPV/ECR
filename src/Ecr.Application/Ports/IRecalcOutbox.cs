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

/// <summary>An intent stored by a caller that queues the recalculation itself right after its commit.</summary>
/// <param name="Id">Row id.</param>
/// <param name="PayloadJson">The payload as it was stored: another one means that a later change relies on the same row.</param>
public sealed record RecalcIntentTicket(long Id, string PayloadJson);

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
    /// Writes the parts like <see cref="AddDueAsync"/>, for a caller that queues the recalculation itself after its commit, as fast as
    /// ever. Until then the parts hold submit and approval; the dispatcher takes them only when the caller has not come back
    /// (<see cref="DoneByCallerAsync"/>) in time, because its enqueue failed or the process ended.
    /// </summary>
    /// <param name="kind">Kind of every part.</param>
    /// <param name="parts">The parts, with different keys; empty - nothing is written.</param>
    /// <param name="held">Tickets the caller holds already: it may write the same document twice before it queues the recalculation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// What the caller may close. A part that already waited is here when it waited for another caller and asks for the same work: the recalculation of this
    /// caller does both, and the other one cannot close it any more (F439). Any other part that already waited is not here.
    /// </returns>
    public Task<IReadOnlyList<RecalcIntentTicket>> AddForCallerAsync(
        string kind, IReadOnlyList<RecalcIntent> parts, IReadOnlyCollection<RecalcIntentTicket> held, CancellationToken ct);

    /// <summary>
    /// <see cref="AddForCallerAsync"/> for documents and periods, one intent per project; the outbox finds the projects itself.
    /// </summary>
    /// <param name="targets">Documents and periods whose numbers the change of the caller makes old.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// What the caller may close. A part that already waited is not here, whatever it asks for: the caller may calculate only the cells it has changed.
    /// </returns>
    public Task<IReadOnlyList<RecalcIntentTicket>> HoldForCallerAsync(IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct);

    /// <summary>
    /// The caller has queued the recalculation: its intents are done, unless a later change has written into them or the dispatcher has
    /// them already. Never throws except on cancellation: an intent that stays is dispatched, and the numbers are calculated once more.
    /// </summary>
    /// <param name="tickets">What <see cref="AddForCallerAsync"/> returned.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task DoneByCallerAsync(IReadOnlyCollection<RecalcIntentTicket> tickets, CancellationToken ct);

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

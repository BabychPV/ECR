using Ecr.Application.Ports;

namespace Ecr.Application.Calculations;

/// <summary>
/// The recalculation a change queues itself: the one place that knows when, for the queue in the database and for the one in memory.
/// </summary>
/// <remarks>
/// <para>
/// Queue in the database: the job is queued by the last statement of the transaction. Both are committed or neither, and whoever submits or
/// approves sees the job from the commit on. Nothing else is written.
/// </para>
/// <para>
/// Queue in memory: the job may start only after the commit, or it reads the old numbers. ⛔ Until it is queued nothing told submit and
/// approval that the numbers are about to change, and a month could be approved with the old ones. So the transaction stores what has to be
/// recalculated (<see cref="IRecalcOutbox"/>): it holds the months from the commit on, and is closed when the job is queued. When that never
/// happens - the queue fails, the request is cancelled, the process ends - it is not closed, and the dispatcher queues the recalculation.
/// A process that ends later loses the queued job: the stop and the next start store such work again.
/// </para>
/// <para>
/// ⚠ <c>BeforeCommitAsync</c> belongs to
/// every pass of the transaction body, also when nothing is to be recalculated: the execution strategy may repeat the body.
/// </para>
/// </remarks>
/// <param name="jobs">The queue.</param>
/// <param name="outbox">Outbox; <c>null</c> (handlers built by hand in tests) - nothing is stored.</param>
public sealed class ChangeRecalculation(IBackgroundJobScheduler jobs, IRecalcOutbox? outbox)
{
    private Func<CancellationToken, Task>? _enqueue;
    private IReadOnlyCollection<RecalcIntentTicket> _stored = [];

    /// <summary>Forgets an earlier pass of the transaction body.</summary>
    public void Reset()
    {
        _enqueue = null;
        _stored = [];
    }

    /// <summary>The last statement of the transaction: queues the recalculation, or stores that it is needed.</summary>
    /// <param name="targets">Documents and periods whose numbers the change makes old; empty - nothing is recalculated.</param>
    /// <param name="enqueue">Queues the job or jobs.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task BeforeCommitAsync(
        IReadOnlyCollection<CalculationTarget> targets, Func<CancellationToken, Task> enqueue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return BeforeCommitAsync(targets.Count > 0, targets, enqueue, ct);
    }

    /// <summary>The same when some of the work is stored by somebody else, so it is queued but not among the targets.</summary>
    /// <param name="needed">Something is to be queued.</param>
    /// <param name="targets">Documents and periods to store.</param>
    /// <param name="enqueue">Queues the job or jobs.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task BeforeCommitAsync(
        bool needed, IReadOnlyCollection<CalculationTarget> targets, Func<CancellationToken, Task> enqueue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return KeepAsync(
            needed, targets.Count == 0 ? null : (stored, token) => stored.HoldForCallerAsync(targets, token), enqueue, ct);
    }

    /// <summary>The same for a recalculation that has its own kind of intent.</summary>
    /// <param name="intent">What the dispatcher does when the caller does not come back.</param>
    /// <param name="enqueue">Queues the job.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task BeforeCommitAsync(RecalcIntent intent, Func<CancellationToken, Task> enqueue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return KeepAsync(true, (stored, token) => stored.AddForCallerAsync(intent.Kind, [intent], [], token), enqueue, ct);
    }

    /// <summary>After the commit: queues what the last pass has stored and closes it.</summary>
    /// <remarks>An exception leaves the stored work to the dispatcher.</remarks>
    /// <param name="ct">Cancellation token.</param>
    public async Task AfterCommitAsync(CancellationToken ct)
    {
        if (_enqueue is not { } enqueue)
        {
            return;
        }

        await enqueue(ct).ConfigureAwait(false);
        if (outbox is not null && _stored.Count > 0)
        {
            await outbox.DoneByCallerAsync(_stored, ct).ConfigureAwait(false);
        }
    }

    private async Task KeepAsync(
        bool needed,
        Func<IRecalcOutbox, CancellationToken, Task<IReadOnlyList<RecalcIntentTicket>>>? store,
        Func<CancellationToken, Task> enqueue,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(enqueue);
        Reset();
        if (!needed)
        {
            return;
        }

        if (jobs.EnlistsInCallerTransaction)
        {
            await enqueue(ct).ConfigureAwait(false);
            return;
        }

        if (outbox is not null && store is not null)
        {
            _stored = await store(outbox, ct).ConfigureAwait(false);
        }

        _enqueue = enqueue;
    }
}

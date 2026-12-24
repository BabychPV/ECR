using System.Data.Common;
using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// integ-recalc-self-heal: holds the documents whose cells a background job writes (<see cref="IRecalcOutbox.HoldAsync"/>) in the
/// transaction of that write.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ The jobs of PI write cells through the single write path (<see cref="ICellPatcher"/>), whose transaction is its own and may be
/// repeated without a refused table. So the job only says which table instances are its own (<see cref="Expect"/>); the cell store
/// reports what it really wrote (<c>Written</c>), and <see cref="UnitOfWork"/> writes ONE statement as the last one before the
/// commit (<see cref="BeforeCommitAsync"/>), whatever the number of instances and cells. A transaction without cells writes nothing.
/// </para>
/// <para>
/// Per context, as the changed registries of <see cref="UnitOfWork"/>: several units of work over one context share a transaction.
/// Without a started hold (every other writer) both calls are a look into a table by reference.
/// </para>
/// </remarks>
internal sealed class WrittenCellsHold : IDisposable
{
    private static readonly ConditionalWeakTable<EcrDbContext, WrittenCellsHold> Active = new();

    private readonly EcrDbContext _db;
    private readonly IRecalcOutbox? _outbox;
    private readonly TimeSpan? _grace;
    private readonly string _stamp = Guid.NewGuid().ToString("N");
    private readonly Dictionary<long, CalculationTarget> _expected = [];
    private readonly HashSet<CalculationTarget> _written = [];
    private readonly Dictionary<string, PublishRecalculationPart> _held = new(StringComparer.Ordinal);
    private DbTransaction? _transaction;

    private WrittenCellsHold(EcrDbContext db, IRecalcOutbox? outbox, TimeSpan? grace) => (_db, _outbox, _grace) = (db, outbox, grace);

    /// <summary>Starts to watch the writes of a context.</summary>
    /// <param name="db">Context of the job, the one its patcher writes with.</param>
    /// <param name="outbox">Outbox; <c>null</c> — nothing is held (direct construction, or the job enqueues no recalculation).</param>
    /// <param name="grace">How long the job may take from a write to its enqueue; <c>null</c> — the usual one.</param>
    public static WrittenCellsHold Begin(EcrDbContext db, IRecalcOutbox? outbox, TimeSpan? grace = null)
    {
        var hold = new WrittenCellsHold(db, outbox, grace);
        if (outbox is not null)
        {
            Active.AddOrUpdate(db, hold);
        }

        return hold;
    }

    /// <summary>The job is going to write into this instance; writes into others (the owner of a shared month) are of the same document.</summary>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="target">Its document and period.</param>
    public void Expect(long tableInstanceId, CalculationTarget target)
    {
        if (_outbox is not null)
        {
            _expected[tableInstanceId] = target;
        }
    }

    /// <summary>Cells of these instances were written in the current transaction of the context.</summary>
    /// <param name="db">Context.</param>
    /// <param name="tableInstanceIds">Table instances.</param>
    public static void Written(EcrDbContext db, IEnumerable<long> tableInstanceIds)
    {
        if (!Active.TryGetValue(db, out var hold) || db.Database.CurrentTransaction?.GetDbTransaction() is not { } transaction)
        {
            return;
        }

        // A repeated or rolled back transaction: what it wrote is gone.
        if (!ReferenceEquals(hold._transaction, transaction))
        {
            hold._transaction = transaction;
            hold._written.Clear();
        }

        hold._written.UnionWith(tableInstanceIds.Where(hold._expected.ContainsKey).Select(id => hold._expected[id]));
    }

    /// <summary>Writes the intents of the current transaction; the last statement before its commit.</summary>
    /// <param name="db">Context.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task BeforeCommitAsync(EcrDbContext db, CancellationToken ct)
        => Active.TryGetValue(db, out var hold) && hold._written.Count > 0
           && ReferenceEquals(hold._transaction, db.Database.CurrentTransaction?.GetDbTransaction())
            ? hold.HoldWrittenAsync(ct)
            : Task.CompletedTask;

    /// <summary>
    /// The recalculation of these documents × periods is enqueued (or nothing of them had to be recalculated): they are free again. A
    /// document-year with a period that is not among them stays held.
    /// </summary>
    /// <param name="done">Documents × periods.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task ReleaseAsync(IReadOnlyCollection<CalculationTarget> done, CancellationToken ct)
    {
        if (_outbox is null || _held.Count == 0)
        {
            return;
        }

        var free = done.Select(t => (t.DocumentId, t.PeriodKey.Value)).ToHashSet();
        var parts = _held.Where(h => h.Value.PeriodKeys.All(p => free.Contains((h.Value.DocumentId, p)))).ToList();
        if (parts.Count == 0)
        {
            return;
        }

        await _outbox.ReleaseAsync(new RecalcHold(_stamp, [.. parts.Select(p => p.Value)]), ct).ConfigureAwait(false);
        foreach (var (key, _) in parts)
        {
            _held.Remove(key);
        }
    }

    /// <summary>Forgets the instances of a finished portion, so a long job does not collect them.</summary>
    public void Forget()
    {
        _expected.Clear();
        _held.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Active.TryGetValue(_db, out var current) && ReferenceEquals(current, this))
        {
            Active.Remove(_db);
        }
    }

    private async Task HoldWrittenAsync(CancellationToken ct)
    {
        var hold = await _outbox!.HoldAsync([.. _written], ct, _stamp, _grace).ConfigureAwait(false);
        _written.Clear();
        foreach (var part in hold?.Parts ?? [])
        {
            _held[RecalcIntents.ForMethodologyDocument(part).DedupKey] = part;
        }
    }
}

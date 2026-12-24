using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// integ-recalc-self-heal: the recalculation of the documents an integration writes, as intents in the transaction of the write.
/// </summary>
/// <remarks>
/// <para>
/// The integration writes cells through the single write path, which opens its own transaction and repeats it without a refused
/// table. So the writer only names the documents, and <see cref="UnitOfWork"/> stores the intents as the last command before EVERY
/// commit of the context meanwhile. A document whose table was refused in a batch is recalculated once for nothing; none is missed.
/// </para>
/// <para>Per context, as the changed registries of <see cref="UnitOfWork"/>; for every other writer it is one look into a table by reference.</para>
/// </remarks>
internal sealed class RecalcIntentsAtCommit : IDisposable
{
    private static readonly ConditionalWeakTable<EcrDbContext, RecalcIntentsAtCommit> Active = new();

    private readonly EcrDbContext _db;
    private readonly IRecalcOutbox _outbox;
    private readonly List<(int ProjectId, CalculationTarget Target)> _targets;

    private RecalcIntentsAtCommit(EcrDbContext db, IRecalcOutbox outbox, List<(int ProjectId, CalculationTarget Target)> targets)
        => (_db, _outbox, _targets) = (db, outbox, targets);

    /// <summary>Until the result is disposed, every commit of the context carries the intents of these documents.</summary>
    /// <param name="db">Context of the write.</param>
    /// <param name="outbox">Outbox; <c>null</c> - nothing is written.</param>
    /// <param name="targets">Documents × periods with their projects.</param>
    public static RecalcIntentsAtCommit? Begin(
        EcrDbContext db, IRecalcOutbox? outbox, IEnumerable<(int ProjectId, CalculationTarget Target)> targets)
    {
        if (outbox is null)
        {
            return null;
        }

        var intents = new RecalcIntentsAtCommit(db, outbox, [.. targets]);
        Active.AddOrUpdate(db, intents);
        return intents;
    }

    /// <summary>The last command before a commit.</summary>
    /// <param name="db">Context of the transaction.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task BeforeCommitAsync(EcrDbContext db, CancellationToken ct)
        => Active.TryGetValue(db, out var intents) ? intents._outbox.AddDocumentsAsync(intents._targets, ct) : Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose() => Active.Remove(_db);
}

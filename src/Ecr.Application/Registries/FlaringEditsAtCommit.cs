// src/Ecr.Application/Registries/FlaringEditsAtCommit.cs
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;

namespace Ecr.Application.Registries;

/// <summary>
/// H06: what this request changes in the lists of the flares, asked about once more at the very end of its transaction. The first answer of
/// <see cref="FlaringRegistryLock"/> is given before anything is written; a month approved or closed after it would keep a number of an
/// entry that is no longer there. The unit of work asks, so no writer of a list can forget to.
/// </summary>
/// <remarks>
/// Costs nothing for a registry without such a role. Approvals are waited for at the BEGINNING of the transaction, when it holds nothing yet:
/// a save that waits with the row of its registry in hand would keep every other save of that list waiting too. At the end there is little left
/// to wait for (<see cref="WaitAtCommit"/>).
/// </remarks>
public sealed class FlaringEditsAtCommit(IGasCompositionStore store)
{
    /// <summary>
    /// How long the end of the transaction waits: only for a sheet submitted since its beginning, or for a change that is asked about with its
    /// registry already locked (the save of a definition). After it, the refusal says to try again in a moment.
    /// </summary>
    public static readonly TimeSpan WaitAtCommit = TimeSpan.FromSeconds(2);

    private readonly SortedDictionary<int, HashSet<GasDateRange>> _edits = [];

    /// <summary>Remembers a change that was found allowed.</summary>
    /// <param name="registryDefId">List.</param>
    /// <param name="ranges">Dates the change touches.</param>
    public void Add(int registryDefId, IEnumerable<GasDateRange> ranges)
    {
        if (!_edits.TryGetValue(registryDefId, out var known))
        {
            known = [];
            _edits.Add(registryDefId, known);
        }

        known.UnionWith(ranges);
    }

    /// <summary>Waits for the approvals and closings under way that a remembered change touches. First thing in the transaction of the change.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">409: an approval has not ended in time.</exception>
    public Task WaitForApprovalsAsync(CancellationToken ct) => WaitForApprovalsAsync(atMost: null, ct);

    private async Task WaitForApprovalsAsync(TimeSpan? atMost, CancellationToken ct)
    {
        foreach (var (registryDefId, ranges) in _edits.Where(e => e.Value.Count > 0))
        {
            DateOnly? to = ranges.Any(r => r.To is null) ? null : ranges.Max(r => r.To);
            await store.WaitForApprovalsAsync([registryDefId], ranges.Min(r => r.From), to, ct, atMost).ConfigureAwait(false);
        }
    }

    /// <summary>Asks for the locked months again, after what is under way by now. Right before the commit.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.BusinessRuleException">409: a month of the change is locked by now.</exception>
    /// <exception cref="Errors.ConcurrencyConflictException">409: an approval has not ended in time.</exception>
    public async Task EnsureUnlockedAsync(CancellationToken ct)
    {
        await WaitForApprovalsAsync(WaitAtCommit, ct).ConfigureAwait(false);
        foreach (var (registryDefId, ranges) in _edits)
        {
            var locked = await store.ListLockedPeriodsAsync([registryDefId], ct).ConfigureAwait(false);
            foreach (var range in ranges)
            {
                GasCompositionRules.RequireUnlocked(range, locked);
            }
        }
    }
}

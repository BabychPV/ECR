// src/Ecr.Application/Registries/FlaringEditsAtCommit.cs
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;

namespace Ecr.Application.Registries;

/// <summary>
/// H06: what this request changes in the lists of the flares, asked about once more at the very end of its transaction. The first answer of
/// <see cref="FlaringRegistryLock"/> is given before anything is written; a month approved or closed after it would keep a number of an
/// entry that is no longer there. The unit of work asks, so no writer of a list can forget to.
/// </summary>
/// <remarks>Costs nothing for a registry without such a role. The locks of the sheets are held only from here to the commit.</remarks>
public sealed class FlaringEditsAtCommit(IGasCompositionStore store)
{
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

    /// <summary>Waits for the approvals under way and asks for the locked months again. Inside the transaction of the change.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.BusinessRuleException">409: a month of the change is locked by now.</exception>
    /// <exception cref="Errors.ConcurrencyConflictException">409: an approval has not ended in time.</exception>
    public async Task EnsureUnlockedAsync(CancellationToken ct)
    {
        foreach (var (registryDefId, ranges) in _edits)
        {
            DateOnly? to = ranges.Any(r => r.To is null) ? null : ranges.Max(r => r.To);
            await store.WaitForApprovalsAsync([registryDefId], ranges.Min(r => r.From), to, ct).ConfigureAwait(false);
            var locked = await store.ListLockedPeriodsAsync([registryDefId], ct).ConfigureAwait(false);
            foreach (var range in ranges)
            {
                GasCompositionRules.RequireUnlocked(range, locked);
            }
        }
    }
}

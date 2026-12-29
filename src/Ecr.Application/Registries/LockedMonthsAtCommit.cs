// src/Ecr.Application/Registries/LockedMonthsAtCommit.cs
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;

namespace Ecr.Application.Registries;

/// <summary>
/// H06: what this request changes in the lists of the flares and in the gas composition, asked about once more at the very end of its
/// transaction. The first answer (<see cref="FlaringRegistryLock"/>, <see cref="GasCompositionService"/>) is given before anything is
/// written; a month approved or closed after it would keep a number of an entry that is no longer there. The unit of work asks, so no writer
/// of a list can forget to.
/// </summary>
/// <remarks>
/// Costs nothing for a registry without such a role. Approvals under way are waited for BEFORE the transaction, which holds nothing then: a save
/// that waits with the row of its registry in hand would keep every other save of that list waiting too. The sheets and months are let go after
/// that wait and taken again at the end, so a long import does not keep anybody from approving; a month approved meanwhile refuses the import.
/// </remarks>
public sealed class LockedMonthsAtCommit(IGasCompositionStore store)
{
    /// <summary>
    /// How long the end of the transaction waits: only for an approval that began during the change, or for a change that is asked about
    /// with its registry already locked (the save of a definition). After it, the refusal says to try again in a moment.
    /// </summary>
    public static readonly TimeSpan WaitAtCommit = TimeSpan.FromSeconds(2);

    private readonly List<(IReadOnlyCollection<int> RegistryDefIds, HashSet<GasDateRange> Ranges)> _edits = [];

    /// <summary>Whether there is anything to ask about.</summary>
    public bool HasEdits => _edits.Count > 0;

    /// <summary>Remembers a change that was found allowed.</summary>
    /// <param name="registryDefIds">Lists that are asked about together.</param>
    /// <param name="ranges">Dates the change touches.</param>
    public void Add(IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<GasDateRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Count == 0)
        {
            return;
        }

        foreach (var (known, dates) in _edits)
        {
            if (known.SequenceEqual(registryDefIds))
            {
                dates.UnionWith(ranges);
                return;
            }
        }

        _edits.Add((registryDefIds, [.. ranges]));
    }

    /// <summary>Waits for the approvals and closings under way that a remembered change touches. In a transaction of its own, before that of the change.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">409: an approval has not ended in time.</exception>
    public Task WaitForApprovalsAsync(CancellationToken ct) => WaitForApprovalsAsync(atMost: null, ct);

    private async Task WaitForApprovalsAsync(TimeSpan? atMost, CancellationToken ct)
    {
        foreach (var (registryDefIds, ranges) in _edits)
        {
            DateOnly? to = ranges.Any(r => r.To is null) ? null : ranges.Max(r => r.To);
            await store.WaitForApprovalsAsync(registryDefIds, ranges.Min(r => r.From), to, ct, atMost).ConfigureAwait(false);
        }
    }

    /// <summary>Asks for the locked months again, after what is under way by now. Right before the commit.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.BusinessRuleException">409: a month of the change is locked by now.</exception>
    /// <exception cref="Errors.ConcurrencyConflictException">409: an approval has not ended in time.</exception>
    public async Task EnsureUnlockedAsync(CancellationToken ct)
    {
        await WaitForApprovalsAsync(WaitAtCommit, ct).ConfigureAwait(false);
        foreach (var (registryDefIds, ranges) in _edits)
        {
            var locked = await store.ListLockedPeriodsAsync(registryDefIds, ct).ConfigureAwait(false);
            foreach (var range in ranges)
            {
                GasCompositionRules.RequireUnlocked(range, locked);
            }
        }
    }
}

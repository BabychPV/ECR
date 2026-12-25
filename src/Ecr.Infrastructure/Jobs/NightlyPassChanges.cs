using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <summary>F27: what changed for all documents of a night.</summary>
internal static class NightlyPassChanges
{
    /// <summary>The first change of every document after its own moment, in the order of the probes; <c>null</c> - none.</summary>
    /// <param name="db">Context.</param>
    /// <param name="probes">Documents, each with its moment.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<NightlyReason?>> FirstChangesAsync(
        EcrDbContext db, IReadOnlyList<NightlyInputProbe> probes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(probes);

        var memory = new NightlyDependenceMemory();
        var reasons = new List<NightlyReason?>(probes.Count);
        foreach (var probe in probes)
        {
            reasons.Add(await NightlyInputChangeQuery.FirstChangeAsync(db, probe, ct, memory).ConfigureAwait(false));
        }

        return reasons;
    }
}

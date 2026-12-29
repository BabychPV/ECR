using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// Which methodology versions count: those in force on any day of a period. A document is calculated with the version of the last day, a
/// calculation without a document with the version of the day of each row; on a day it is the highest published or deprecated one that
/// has started (<see cref="MethodologyVersionKey.Currency"/>). The periods are those not approved yet. The newest published version counts in
/// any case.
/// </summary>
public static class CurrentMethodologyVersions
{
    /// <summary>Versions that count, each with the periods it is in force in (none for a version that only is the newest).</summary>
    /// <param name="versions">Published and deprecated versions.</param>
    /// <param name="periods">First and last days of the periods that are not approved.</param>
    public static IReadOnlyList<(MethodologyReaderVersion Version, IReadOnlyList<(DateOnly Start, DateOnly End)> Periods)> Of(
        IReadOnlyList<MethodologyReaderVersion> versions, IReadOnlyCollection<(DateOnly Start, DateOnly End)> periods)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(periods);

        var result = new List<(MethodologyReaderVersion, IReadOnlyList<(DateOnly Start, DateOnly End)>)>();
        var ordered = periods.Distinct().Order().ToList();
        foreach (var methodology in versions.Where(v => v.EffectiveFrom is not null).GroupBy(v => v.MethodologyId))
        {
            var highestFirst = methodology
                .OrderByDescending(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency)
                .ToList();
            var newest = highestFirst.Find(v => v.IsPublished);
            DateOnly? next = null;
            foreach (var version in highestFirst)
            {
                // Of several that start on one day only the highest is ever in force.
                var from = version.EffectiveFrom!.Value;
                List<(DateOnly Start, DateOnly End)> taken = next is null || from < next
                    ? [.. ordered.Where(p => from <= p.End && (next is null || p.Start < next))]
                    : [];
                next = from;
                if (version == newest || taken.Count > 0)
                {
                    result.Add((version, taken));
                }
            }
        }

        return result;
    }
}

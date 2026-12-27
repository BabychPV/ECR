using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// Which methodology versions count: by the rule of the run a month takes the highest published or deprecated version that
/// starts no later than its last day (<see cref="MethodologyVersionKey.Currency"/>); the months are those not approved yet. The newest
/// published version counts in any case.
/// </summary>
public static class CurrentMethodologyVersions
{
    /// <summary>Versions that count, each with the last days of the periods that take it (none for a version that only is the newest).</summary>
    /// <param name="versions">Published and deprecated versions.</param>
    /// <param name="months">Last days of the periods that are not approved: the run takes the version of that day.</param>
    public static IReadOnlyList<(MethodologyReaderVersion Version, IReadOnlyList<DateOnly> Months)> Of(
        IReadOnlyList<MethodologyReaderVersion> versions, IReadOnlyCollection<DateOnly> months)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(months);

        var result = new List<(MethodologyReaderVersion, IReadOnlyList<DateOnly>)>();
        var ordered = months.Distinct().Order().ToList();
        foreach (var methodology in versions.Where(v => v.EffectiveFrom is not null).GroupBy(v => v.MethodologyId))
        {
            var highestFirst = methodology
                .OrderByDescending(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency)
                .ToList();
            var taken = ordered
                .Select(month => (Month: month, Version: highestFirst.Find(v => v.EffectiveFrom <= month)))
                .Where(m => m.Version is not null)
                .ToLookup(m => m.Version!.Id, m => m.Month);
            var newest = highestFirst.Find(v => v.IsPublished);
            result.AddRange(highestFirst
                .Where(v => v == newest || taken.Contains(v.Id))
                .Select(v => (v, (IReadOnlyList<DateOnly>)[.. taken[v.Id]])));
        }

        return result;
    }
}

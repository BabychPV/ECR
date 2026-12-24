using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// Which published methodology versions can still be used for a month that is not closed, by the rule of the run: a month takes
/// the highest version that starts no later than it (<see cref="MethodologyVersionKey.Currency"/>).
/// </summary>
public static class CurrentMethodologyVersions
{
    /// <summary>Versions that can be selected for some day from <paramref name="earliestOpen"/> on; always the newest one.</summary>
    /// <param name="versions">Published versions.</param>
    /// <param name="earliestOpen">Start of the earliest open month; <c>null</c> - no month is open.</param>
    public static IReadOnlyList<MethodologyReaderVersion> Of(
        IReadOnlyList<MethodologyReaderVersion> versions, DateOnly? earliestOpen)
    {
        ArgumentNullException.ThrowIfNull(versions);

        var result = new List<MethodologyReaderVersion>();
        foreach (var methodology in versions.Where(v => v.EffectiveFrom is not null).GroupBy(v => v.MethodologyId))
        {
            // From the highest version down: it can be selected from its own start until a higher one starts.
            DateOnly? higherFrom = null;
            foreach (var version in methodology.OrderByDescending(
                         v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency))
            {
                var first = version.EffectiveFrom!.Value;
                var from = earliestOpen is { } open && open > first ? open : first;
                if (higherFrom is null || (earliestOpen is not null && from < higherFrom))
                {
                    result.Add(version);
                }

                higherFrom = higherFrom is null || first < higherFrom ? first : higherFrom;
            }
        }

        return result;
    }
}

// src/Ecr.Infrastructure/Jobs/SeenSourceStates.cs
namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-recalc-source-skew: source watermarks for the year-press detector. The state key is
/// <c>{t template}:{document}:{owner period}</c>, the value is the fingerprint of the source period's rows and <c>F_</c> results
/// (<see cref="Persistence.DocumentSourceIssues"/>). DATA is compared: recalculating a source with the same numbers does not
/// change the fingerprint, and the Api and worker clocks (the 60-minute margin of D-562) play no part.
/// </summary>
/// <param name="recorded">The state seen by the current run of each consumer month; <c>null</c> - unknown.</param>
/// <param name="now">The source state now (v2 fingerprint).</param>
/// <param name="nowLegacy">
/// ✎ Review L #1353: the source state now in v1 format - for v1 records (a partial run, such as a sheet press, carries
/// the recorded state over, so v1 lives until a full run); <c>null</c> - there are no v1 records.
/// </param>
internal sealed class SeenSourceStates(
    IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>?> recorded, IReadOnlyDictionary<string, string> now,
    IReadOnlyDictionary<string, string>? nowLegacy = null)
{
    /// <summary>Parses <c>SourceStateJson</c>; <c>null</c> - the state is unknown (<c>NULL</c> before the migration, "?", corrupted).</summary>
    /// <param name="json">The recorded state.</param>
    /// <returns>A state dictionary or <c>null</c>.</returns>
    public static IReadOnlyDictionary<string, string>? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json) || string.Equals(json, Persistence.DocumentSourceIssues.UnknownState, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether source <paramref name="prefix"/> (<c>{t template}:{document}:</c>) has changed for consumer month <paramref name="month"/>
    /// since the month's current run saw it.
    /// </summary>
    /// <param name="month">The consumer month.</param>
    /// <param name="prefix">Source and document.</param>
    /// <param name="covering">The covering period of the source; <c>null</c> - year data (all periods of the source document).</param>
    /// <returns>
    /// <c>true</c>/<c>false</c> - a data-based decision; <c>null</c> - there is no recorded state for this source (a run before the migration,
    /// unknown state, the source was not there yet, an "approved only" link does not write state) or the year data changed - the decision is left to
    /// the journals, as before.
    /// </returns>
    public bool? Changed(int month, string prefix, int? covering)
    {
        if (recorded.GetValueOrDefault(month) is not { } seen)
        {
            return null;
        }

        if (covering is { } period)
        {
            var key = prefix + period.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!seen.TryGetValue(key, out var was))
            {
                return null;
            }

            // ✎ Review L #1353: "now" in the record's format; if there is none - the decision is left to the journals.
            return NowFor(was) is not { } current
                ? null
                : !current.TryGetValue(key, out var state) || !Persistence.DocumentSourceIssues.SameState(was, state);
        }

        var before = seen.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (before.Count == 0)
        {
            return null;
        }

        // Year data: the period fingerprint does not tell WHAT changed (a row, a monthly or a non-monthly column), so "same" is
        // the decision (nothing), while "different" refines the query via the journals, as before; after recalculation the month records the new state.
        if (before.Exists(p => NowFor(p.Value) is null))
        {
            return null;
        }

        var after = now.Count(p => p.Key.StartsWith(prefix, StringComparison.Ordinal));
        var same = after == before.Count
                   && before.TrueForAll(p => NowFor(p.Value)!.TryGetValue(p.Key, out var current)
                                             && Persistence.DocumentSourceIssues.SameState(p.Value, current));
        return same ? false : null;
    }

    /// <summary>Whether the current run of the month recorded a state of this source.</summary>
    /// <param name="month">The consumer month.</param>
    /// <param name="prefix">Source and document.</param>
    public bool Knows(int month, string prefix)
        => recorded.GetValueOrDefault(month) is { } seen && seen.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>Whether the recorded states contain v1 fingerprints (then <c>nowLegacy</c> is needed too).</summary>
    /// <param name="recorded">The recorded month states.</param>
    public static bool HasLegacy(IEnumerable<IReadOnlyDictionary<string, string>?> recorded)
        => recorded.Any(r => r is not null && r.Values.Any(v => !Persistence.DocumentSourceIssues.IsV2(v)));

    private IReadOnlyDictionary<string, string>? NowFor(string was)
        => Persistence.DocumentSourceIssues.IsV2(was) ? now : nowLegacy;
}

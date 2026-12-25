using System.Globalization;
using System.Text.RegularExpressions;

namespace Ecr.Application.Calculations;

/// <summary>What the key of a stored recalculation (<see cref="RecalcIntents"/>) tells to a reader of a message.</summary>
public static partial class RecalcIntentKeys
{
    /// <summary>The documents named by the key: <c>doc{id}:...</c>, or <c>project{id}:{document}={periods};...</c>. A shortened key names none.</summary>
    /// <param name="key">Key of the intent.</param>
    /// <returns>Numbers; one that is no id of a document is 0, which nobody may open.</returns>
    public static IReadOnlyList<long> DocumentsOf(string key)
        => [.. Documents().Matches(key).Select(
            m => long.TryParse(m.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)];

    [GeneratedRegex(@"^doc(?<id>\d+):|(?:^project\d+:|;)(?<id>\d+)=", RegexOptions.CultureInvariant)]
    private static partial Regex Documents();
}

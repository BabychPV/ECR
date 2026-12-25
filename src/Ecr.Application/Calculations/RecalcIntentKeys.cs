using System.Globalization;
using System.Text.Json;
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

    /// <summary>The documents and months a stored recalculation still has to do, from its payload; a payload without documents has none.</summary>
    /// <param name="payload">Payload of the intent.</param>
    public static IReadOnlyList<(long DocumentId, IReadOnlyList<int> PeriodKeys)> WorkOf(string? payload)
    {
        try
        {
            using var json = JsonDocument.Parse(payload ?? "null");
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            return root.TryGetProperty("documents", out var documents) && documents.ValueKind == JsonValueKind.Array
                ? [.. documents.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object).SelectMany(One)]
                : [.. One(root)];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<(long DocumentId, IReadOnlyList<int> PeriodKeys)> One(JsonElement item)
    {
        if (item.TryGetProperty("documentId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var document))
        {
            var settled = Numbers(item, "settledPeriodKeys");
            yield return (document, [.. Numbers(item, "periodKeys").Concat(Numbers(item, "periodKey")).Except(settled).Order()]);
        }
    }

    private static int[] Numbers(JsonElement item, string name)
        => !item.TryGetProperty(name, out var value) ? []
            : value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(IsNumber).Select(n => n.GetInt32())]
            : IsNumber(value) ? [value.GetInt32()] : [];

    private static bool IsNumber(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _);

    [GeneratedRegex(@"^doc(?<id>\d+):|(?:^project\d+:|;)(?<id>\d+)=", RegexOptions.CultureInvariant)]
    private static partial Regex Documents();
}

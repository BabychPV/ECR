using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Units;

/// <summary>
/// A unit in a text for a person: its symbol. A unit nobody gave a symbol repeats its code there (<c>kg_per_m3</c>); then the code is written as a
/// person writes it (<c>kg/m³</c>), by the rule the pages use (<c>humanizeUnitCode</c> of <c>unitFormat.ts</c>).
/// </summary>
/// <remarks>⛔ For texts only: the code stays the key of formulas, packages and answers.</remarks>
public static partial class UnitSymbolText
{
    /// <summary>The symbol in each language of the catalogue.</summary>
    /// <param name="unit">Unit.</param>
    public static LocalizedText Of(UnitRef unit)
    {
        ArgumentNullException.ThrowIfNull(unit);

        var written = Written(unit.Code);
        var symbols = (unit.SymbolL10n ?? new Dictionary<string, string>())
            .Where(s => !string.IsNullOrWhiteSpace(s.Value))
            .ToDictionary(
                s => s.Key, s => string.Equals(s.Value, unit.Code, StringComparison.Ordinal) ? written : s.Value, StringComparer.OrdinalIgnoreCase);
        return new LocalizedText(symbols.Count > 0 ? symbols : new Dictionary<string, string> { ["en"] = written });
    }

    /// <summary>The code as a person writes it: <c>pct_vol</c> - <c>% vol</c>, <c>MJ_per_Sm3</c> - <c>MJ/Sm³</c>.</summary>
    /// <param name="code">Code.</param>
    public static string Written(string code)
    {
        ArgumentNullException.ThrowIfNull(code);

        return string.Join('/', code.Split("_per_").Select(WrittenPart));
    }

    private static string WrittenPart(string part)
    {
        if (part == "pct")
        {
            return "%";
        }

        return part.StartsWith("pct_", StringComparison.Ordinal)
            ? $"% {part[4..]}"
            : Power().Replace(part, m => m.Groups[1].Value + (m.Groups[2].Value == "2" ? "²" : "³"));
    }

    [GeneratedRegex("^([A-Za-z]+)([23])\\z")]
    private static partial Regex Power();
}

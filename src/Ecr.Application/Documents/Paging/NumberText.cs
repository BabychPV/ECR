using System.Globalization;
using System.Text.RegularExpressions;

namespace Ecr.Application.Documents.Paging;

/// <summary>
/// A number kept as text, read as the grid reads it (<c>readNumber</c>, numberReading.ts): spaces only group thousands; with a dot
/// and a comma the last one is the decimal point; a separator met several times groups; a single one that cannot group is the point.
/// </summary>
/// <remarks>
/// ⚠ The grid reads <c>1,234</c> by the language of the person: a thousand and more in one, a little over one in another. The totals are
/// one answer for all languages, so such a text is no addend here: a number left out can be seen in the count, a wrong one cannot.
/// </remarks>
internal static partial class NumberText
{
    /// <summary>The number of the text; <c>null</c> - it is no number, or its value depends on the language.</summary>
    /// <param name="text">Value of a cell.</param>
    /// <returns>The number or <c>null</c>.</returns>
    public static decimal? Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.Trim();
        if (trimmed.Any(char.IsWhiteSpace) && !SpacedText().IsMatch(trimmed))
        {
            return null;
        }

        var match = NumberParts().Match(string.Concat(trimmed.Where(c => !char.IsWhiteSpace(c))));
        if (!match.Success || Plain(match.Groups[2].Value) is not { } mantissa)
        {
            return null;
        }

        return decimal.TryParse(
            match.Groups[1].Value + mantissa + match.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    /// <summary>Digits with a dot as the decimal point and no grouping.</summary>
    private static string? Plain(string mantissa)
    {
        if (!char.IsAsciiDigit(mantissa[^1]) || mantissa[0] == ',')
        {
            return null;
        }

        var (commas, dots) = (mantissa.Count(c => c == ','), mantissa.Count(c => c == '.'));
        if (mantissa[0] == '.' || (commas == 0 && dots <= 1))
        {
            return commas == 0 && dots <= 1 ? mantissa : null;
        }

        if (commas > 0 && dots > 0)
        {
            var last = Math.Max(mantissa.LastIndexOf(','), mantissa.LastIndexOf('.'));
            var group = mantissa[last] == ',' ? '.' : ',';
            var whole = mantissa[..last];
            return (group == ',' ? dots : commas) == 1 && IsGrouped(whole, group)
                ? whole.Replace(group.ToString(), string.Empty, StringComparison.Ordinal) + "." + mantissa[(last + 1)..]
                : null;
        }

        var separator = commas > 0 ? ',' : '.';
        var grouped = IsGrouped(mantissa, separator);
        if (commas + dots > 1)
        {
            return grouped ? mantissa.Replace(separator.ToString(), string.Empty, StringComparison.Ordinal) : null;
        }

        // One comma: a decimal point, unless it may group thousands as well ("0,125" may not).
        return grouped && mantissa[0] != '0' ? null : mantissa.Replace(',', '.');
    }

    private static bool IsGrouped(string text, char separator)
    {
        var parts = text.Split(separator);
        return parts.Length > 1 && parts[0].Length is >= 1 and <= 3 && parts.Skip(1).All(p => p.Length == 3);
    }

    [GeneratedRegex("^[+-]?[0-9]{1,3}(?:\\s[0-9]{3})+(?:[.,][0-9]+)?(?:[eE][+-]?[0-9]+)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedText();

    [GeneratedRegex("^([+-]?)([0-9.,]+)([eE][+-]?[0-9]+)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberParts();
}

// src/Ecr.Domain/Services/UnitCodeCase.cs
using System.Text.RegularExpressions;

namespace Ecr.Domain.Services;

/// <summary>
/// Whether two unit codes that differ in case alone are different units by the rules of SI (<c>Mg</c> is a megagram, <c>mg</c> a milligram).
/// </summary>
/// <remarks>
/// The twin of <c>differsInPrefix</c> in <c>features/grid/pastedIdentifier.ts</c>; both are tested on
/// <c>tests/Ecr.TestKit/Fixtures/unit-code-case.json</c>. The database compares codes without case, so it finds the one for the other.
/// </remarks>
public static partial class UnitCodeCase
{
    /// <summary>
    /// The case of a prefix that exists in both, milli and mega, pico and peta. A prefix starts a symbol, also in a compound (<c>kg/MJ</c>), and
    /// stands before the symbol of a unit, so <c>M3</c> is still <c>m3</c>.
    /// </summary>
    /// <param name="written">Text of the person.</param>
    /// <param name="listed">Code of the catalog, the same text without regard to case.</param>
    public static bool DiffersInPrefix(string written, string listed)
    {
        ArgumentNullException.ThrowIfNull(written);
        ArgumentNullException.ThrowIfNull(listed);
        return Prefix().Matches(written).Any(p => p.Index < listed.Length && written[p.Index] != listed[p.Index]);
    }

    [GeneratedRegex(
        @"(?<!\p{L})[mp](?=(?:g|t|m|l|s|n|w|wh|j|v|va|var|a|ah|pa|bar|hz|k|mol|cal|eq|bq|gy|sv|cd|c|f|h)(?!\p{L}))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Prefix();
}

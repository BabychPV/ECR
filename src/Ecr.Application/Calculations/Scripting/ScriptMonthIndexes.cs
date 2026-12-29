// src/Ecr.Application/Calculations/Scripting/ScriptMonthIndexes.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>For which months a script reads a month column (<c>row.X[m]</c>, <c>table.X[m]</c>).</summary>
/// <param name="Months">Months named by their number: <c>row.X[12]</c>.</param>
/// <param name="Offsets">Months counted from the month of the calculation: <c>row.X[period.Month - 1]</c>; 0 is the month itself.</param>
/// <param name="Unknown">An index that is only known when the script runs: a variable, a loop.</param>
public sealed record MonthIndexes(IReadOnlySet<int> Months, IReadOnlySet<int> Offsets, bool Unknown)
{
    /// <summary>Whether the calculation of one month may read the column for another. An index that is not known may be any month.</summary>
    /// <param name="read">Month of the value.</param>
    /// <param name="calculated">Month of the calculation.</param>
    public bool MayRead(int read, int calculated) => Unknown || Months.Contains(read) || Offsets.Contains(read - calculated);
}

/// <summary>
/// fx-approved-month-later-input: the months a script reads, from its compiled tree. <c>calc.MethodologyReadField</c> only says "another month",
/// and a script that reads the month before must not make every approved month look out of date as soon as the next month is typed in.
/// </summary>
public static partial class ScriptMonthIndexes
{
    /// <summary>The month columns a script reads, by name. A mistake is possible on the side of "reads it" only.</summary>
    /// <param name="script">Compiled script.</param>
    /// <returns><c>null</c> - the tree could not be read to its end: any column for any month.</returns>
    public static IReadOnlyDictionary<string, MonthIndexes>? Of(CompiledScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        var (text, complete) = ScriptReadFields.Print(script);
        return complete ? OfPrinted(text) : null;
    }

    /// <summary>The same from the printed tree.</summary>
    /// <param name="text">Printed expressions of the script.</param>
    /// <param name="aliases">Only reads of the tables with these names in the script; <c>null</c> - every read.</param>
    internal static Dictionary<string, MonthIndexes> OfPrinted(string text, IReadOnlySet<string>? aliases = null)
    {
        var found = new Dictionary<string, (HashSet<int> Months, HashSet<int> Offsets, bool Unknown)>(StringComparer.OrdinalIgnoreCase);
        foreach (Match call in Call().Matches(text))
        {
            if (aliases?.Contains(call.Groups["table"].Value) == false)
            {
                continue;
            }

            var column = call.Groups["column"].Value;
            var (months, offsets, unknown) = found.TryGetValue(column, out var before) ? before : ([], [], false);
            var at = call.Index + call.Length;
            var index = text.Substring(at, Math.Min(64, text.Length - at));
            if (Own().Match(index) is { Success: true })
            {
                offsets.Add(0);
            }
            else if (Number().Match(index) is { Success: true } number)
            {
                months.Add(int.Parse(number.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture));
            }
            else if (Shifted().Match(index) is { Success: true } shifted)
            {
                var by = int.Parse(shifted.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
                offsets.Add(shifted.Groups["sign"].Value == "-" ? -by : by);
            }
            else
            {
                unknown = true;
            }

            found[column] = (months, offsets, unknown);
        }

        return found.ToDictionary(f => f.Key, f => new MonthIndexes(f.Value.Months, f.Value.Offsets, f.Value.Unknown), StringComparer.OrdinalIgnoreCase);
    }

    // The tree prints row.X[m] as $month('X', m, …) and table.X[m] as $cellMonth('table', 'X', m).
    [GeneratedRegex(@"\$(?:month\(|cellMonth\('(?<table>[^']*)', )'(?<column>[^']*)', ")]
    private static partial Regex Call();

    [GeneratedRegex(@"^\[Period\]\.Sequence[,)]")]
    private static partial Regex Own();

    [GeneratedRegex(@"^(?<n>\d{1,2})[,)]")]
    private static partial Regex Number();

    [GeneratedRegex(@"^\(\[Period\]\.Sequence (?<sign>[+-]) (?<n>\d{1,2})\)[,)]")]
    private static partial Regex Shifted();
}

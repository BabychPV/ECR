using System.Globalization;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Domain.Services;

/// <summary>
/// Whether a table PROVES that it holds the twelve months of a year in its rows: exactly twelve rows on the top level, the same number of rows
/// under each, and every top row names one month, all of them different.
/// </summary>
/// <remarks>
/// Used once, for versions made before rows could have a month. ⛔ The month decides what an approval protects, so there is no guess: whatever
/// is missing, the answer is "no" with the reason, and a person sets the months in a new version. Keys of rows are never looked at.
/// </remarks>
public static class RowMonthProof
{
    private const int Months = 12;

    /// <summary>Words by which a month is recognised, in the languages of the system.</summary>
    private static readonly Dictionary<string, HashSet<byte>> Names = Read("en-US", "ru-RU", "kk-KZ");

    /// <summary>The month of each top row by its id, or why the table proves nothing.</summary>
    /// <param name="rows">Rows of one table, as stored.</param>
    public static (IReadOnlyDictionary<int, byte>? Months, string? Reason) Prove(IEnumerable<RowDef> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var live = rows.Where(r => !r.IsDeleted).ToList();
        var top = live.Where(r => r.ParentRowDefId is null).ToList();
        if (top.Count != Months)
        {
            return (null, $"{top.Count.ToString(CultureInfo.InvariantCulture)} rows on the top level instead of 12");
        }

        var below = live.Where(r => r.ParentRowDefId is not null).ToLookup(r => r.ParentRowDefId!.Value);
        var sizes = top.Select(r => Below(r.Id, below, live.Count)).Distinct().ToList();
        if (sizes.Count != 1)
        {
            return (null, "the top rows do not have the same number of rows below them");
        }

        var months = new Dictionary<int, byte>();
        foreach (var row in top)
        {
            var named = Named(row);
            if (named.Count != 1)
            {
                return (null, $"the label of row {row.RowKeyValue} names {(named.Count == 0 ? "no month" : "several months")}");
            }

            months[row.Id] = named[0];
        }

        return months.Values.Distinct().Count() == Months ? (months, null) : (null, "two top rows name the same month");
    }

    /// <summary>How many different months the rows name, each row counting only when it names one: a table that proves nothing may still hold them.</summary>
    /// <param name="top">Rows of the top level.</param>
    public static int Recognised(IEnumerable<RowDef> top)
    {
        ArgumentNullException.ThrowIfNull(top);

        return top.Select(Named).Where(n => n.Count == 1).Select(n => n[0]).Distinct().Count();
    }

    private static List<byte> Named(RowDef row)
        => [.. row.LabelL10n.Values.Values.SelectMany(Words)
            .SelectMany(w => Names.TryGetValue(w, out var found) ? found : Enumerable.Empty<byte>())
            .Distinct()];

    private static int Below(int id, ILookup<int, RowDef> below, int limit)
    {
        var count = 0;
        var open = new Queue<int>([id]);
        while (open.TryDequeue(out var next) && count <= limit)
        {
            foreach (var row in below[next])
            {
                count++;
                open.Enqueue(row.Id);
            }
        }

        return count;
    }

    private static IEnumerable<string> Words(string text)
        => new string([.. text.Select(c => char.IsLetter(c) ? char.ToLowerInvariant(c) : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static Dictionary<string, HashSet<byte>> Read(params string[] cultures)
    {
        var names = new Dictionary<string, HashSet<byte>>(StringComparer.Ordinal);
        foreach (var format in cultures.Select(c => CultureInfo.GetCultureInfo(c).DateTimeFormat))
        {
            for (byte month = 1; month <= Months; month++)
            {
                foreach (var word in Words(format.MonthNames[month - 1]).Concat(Words(format.MonthGenitiveNames[month - 1])))
                {
                    (names.TryGetValue(word, out var found) ? found : names[word] = []).Add(month);
                }
            }
        }

        return names;
    }
}

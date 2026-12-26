// tests/Ecr.Infrastructure.Tests/Persistence/LineageByMovesTests.cs
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F183: which columns of the other versions are the one asked for. Written as in <see cref="ColumnLineageMoveOrderTests"/>; a <c>*</c> after a rename
/// marks an obsolete global one.
/// </summary>
public sealed class LineageByMovesTests
{
    /// <param name="versions">The codes of the columns, version by version.</param>
    /// <param name="renames">The kept renames.</param>
    /// <param name="asked">The column.</param>
    /// <param name="linked">Its ids.</param>
    /// <param name="doubtful">Those by which nobody may decide that a number of a person can go.</param>
    [Theory]
    [InlineData("A|A|B", "1A>3B", "3B", "1A,2A,3B", "")]
    [InlineData("AB|B", "1A>2B", "2B", "1A,2B", "")]
    [InlineData("A|BA", "2B>1A", "1A", "1A,2B", "")]
    [InlineData("AB|AB", "1A>2B,1B>2A", "2B", "1A,2B", "")]
    [InlineData("AB|AB", "1A>2B,1B>2A,2B>1A,2A>1B", "1A", "1A,2B", "")]
    [InlineData("A|B|A", "1A>2B,2B>3A", "3A", "1A,2B,3A", "")]
    [InlineData("A|B|AB", "1A>2B,2B>3A", "3A", "1A,2B,3A", "")]
    [InlineData("A|B|AB", "1A>2B,2B>3A", "3B", "3B", "")]

    // Newer than all renames: the code they ended with. The other one is only possible, for the project may have stood there before them.
    [InlineData("A|B|BA", "1A>2B", "1A", "1A,2B,3B", "3A")]
    // The new column of the third version: no rename says that it is not the one of the first, so a number typed there holds it.
    [InlineData("A|B|BA", "1A>2B", "3A", "3A", "1A,2B")]

    // The versions the moves went to are older than the renamed one: only the other end of the rename has the code of the column asked for.
    [InlineData("C|C|B", "3B>2C", "1C", "1C,2C,3B", "")]

    // Between the two versions of a rename with both codes: nothing says which one, both are kept.
    [InlineData("A|AB|B", "1A>3B", "3B", "1A,2A,2B,3B", "2A,2B")]

    // A circle of renames has no end: where a version has both codes, both are kept.
    [InlineData("AB|AB|AB", "1A>2B,1B>2A,2B>1A,2A>1B", "1A", "1A,2B,3A,3B", "3A,3B")]

    // An obsolete global rename names no project: where the same code is there too, both are possible.
    [InlineData("AB|B", "1A>2B*", "2B", "1A,1B,2B", "1A,1B")]
    [InlineData("A|B", "1A>2B*", "2B", "1A,2B", "")]

    // Two renames into one column.
    [InlineData("AB|C", "1A>2C,1B>2C", "2C", "1A,1B,2C", "1A,1B")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F183")]
    public void The_moves_say_which_columns_are_one(string versions, string renames, string asked, string linked, string doubtful)
    {
        var moves = Moves(versions, renames);

        var lineage = moves.Of(Id(asked));

        Assert.Equal((linked, doubtful), (Text(lineage.Linked), Text(lineage.Doubtful)));
    }

    /// <summary>
    /// Random histories: up to five versions, renames, swaps, dropped columns, codes used again, moves in any order and in circles. Every column a number
    /// has stood in is linked with the column of today or doubtful. Never is it among the others, where the source may overwrite what a person typed.
    /// </summary>
    /// <remarks>
    /// Left out are the histories the renames cannot tell: the project came back to a version, and the number stands there in another column than
    /// before, or its column holds another number (1A becomes 2B, and the move back takes 2B to 1B). The pairs name no such return.
    /// Mutations: hang a group on one end only; count a column as another one without a pair that proves it; leave out the columns paired with a doubtful one.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F183")]
    public void A_column_the_number_has_stood_in_is_never_taken_for_another_one()
    {
        var random = new Random(183);
        var (columns, lost) = (0, new List<string>());
        for (var i = 0; i < 40_000; i++)
        {
            var history = History(random);
            if (history.Renames.Count == 0 || !history.IsTold)
            {
                continue;
            }

            var moves = Moves(history.Versions, string.Join(",", history.Renames));
            foreach (var (today, stood) in history.Numbers)
            {
                columns++;
                var lineage = moves.Of(Id(today));
                var missing = stood.Select(Id).Except(lineage.Linked).Except(lineage.Doubtful).ToList();
                if (missing.Count > 0)
                {
                    lost.Add($"{history.Versions} {string.Join(",", history.Path)} {today}: {Text(missing)}");
                }
            }
        }

        Assert.True(columns > 5_000, $"{columns}");
        Assert.True(lost.Count == 0, $"{lost.Count} of {columns}: {string.Join("; ", lost.OrderBy(l => l.Length).Take(5))}");
    }

    /// <summary>
    /// The same answers as a second, separate writing of the rules gave for random histories, returns and obsolete global renames among them. A line is:
    /// the versions, the renames, the column asked for, the linked ones, the doubtful ones.
    /// </summary>
    /// <remarks>A changed rule changes the lines: take them over only with the reason for each kind of difference.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F183")]
    public void The_rules_say_the_same_as_their_reference_model()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Persistence", "LineageByMovesModel.txt"));
        var differ = new List<string>();
        foreach (var line in lines)
        {
            var parts = line.Split(' ');
            var lineage = Moves(parts[0], parts[1]).Of(Id(parts[2]));
            var said = $"{Text(lineage.Linked)} {(lineage.Doubtful.Count == 0 ? "-" : Text(lineage.Doubtful))}";
            if (said != $"{parts[3]} {parts[4]}")
            {
                differ.Add($"{line} - but {said}");
            }
        }

        Assert.True(lines.Length >= 400, $"{lines.Length}");
        Assert.True(differ.Count == 0, $"{differ.Count} of {lines.Length}: {string.Join("; ", differ.OrderBy(d => d.Length).Take(5))}");
    }

    /// <summary>The moves of one project, and the columns each number of today has stood in.</summary>
    private static (string Versions, HashSet<string> Renames, List<string> Path, Dictionary<string, HashSet<string>> Numbers, bool IsTold) History(Random random)
    {
        var versions = Enumerable.Range(0, random.Next(2, 6)).Select(_ => Shuffled("ABC")[..random.Next(1, 4)]).ToArray();
        var at = random.Next(versions.Length);
        var renames = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        var stood = new List<HashSet<string>>();
        var now = versions[at].ToDictionary(code => code, New);
        for (var move = random.Next(1, 7); move > 0; move--)
        {
            var to = (at + random.Next(1, versions.Length)) % versions.Length;
            var free = Shuffled(versions[to]).ToList();
            var renamed = new Dictionary<char, char>();
            foreach (var code in random.Next(10) < 6 ? Shuffled(versions[at]) : "")
            {
                if (random.Next(2) == 0 && free.Find(f => f != code) is var other and not '\0')
                {
                    renamed[code] = other;
                    free.Remove(other);
                    renames.Add($"{at + 1}{code}>{to + 1}{other}");
                }
            }

            path.Add($"{at + 1}-{to + 1}{string.Concat(renamed.Select(r => $" {r.Key}>{r.Value}"))}");
            var numbers = new Dictionary<char, int>();
            foreach (var (code, number) in now)
            {
                if (renamed.GetValueOrDefault(code, free.Contains(code) ? code : '\0') is var taken and not '\0')
                {
                    numbers[taken] = number;
                }
            }

            at = to;
            foreach (var code in versions[at])
            {
                if (numbers.TryGetValue(code, out var number))
                {
                    stood[number].Add($"{at + 1}{code}");
                }
                else
                {
                    numbers[code] = New(code);
                }
            }

            now = numbers;
        }

        var all = stood.SelectMany(s => s).ToList();
        var told = all.Count == all.Distinct().Count() && stood.All(s => s.Select(c => c[0]).Distinct().Count() == s.Count);
        return (string.Join('|', versions), renames, path, now.ToDictionary(n => $"{at + 1}{n.Key}", n => stood[n.Value]), told);

        int New(char code)
        {
            stood.Add([$"{at + 1}{code}"]);
            return stood.Count - 1;
        }

        string Shuffled(string codes)
        {
            var result = codes.ToCharArray();
            random.Shuffle(result);
            return new string(result);
        }
    }

    /// <summary>For the recalculation: one counterpart in another version, or none, and then the code decides.</summary>
    /// <param name="versions">The codes of the columns, version by version.</param>
    /// <param name="renames">The kept renames.</param>
    /// <param name="chains">What is one column, chain by chain; a version no rename touched may stand before the last one.</param>
    [Theory]
    [InlineData("A|B|BA", "1A>2B", "1A>3B>2B")]
    [InlineData("AB|AB", "1A>2B,1B>2A", "1A>2B,1B>2A")]
    [InlineData("A|A|B", "2A>1A,1A>3B", "2A>1A>3B")]
    [InlineData("A|BA", "1A>2B*", "")]
    [InlineData("A|B", "1A>2B*", "1A>2B")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F183")]
    public void A_column_has_one_counterpart_in_a_version_at_most(string versions, string renames, string chains)
    {
        var (forward, backward) = Moves(versions, renames).Chains();

        Assert.Equal(forward.OrderBy(p => p.Key), backward.Select(p => KeyValuePair.Create(p.Value, p.Key)).OrderBy(p => p.Key));
        var starts = forward.Keys.Except(forward.Values).Order();
        Assert.Equal(chains, string.Join(",", starts.Select(Chain)));

        string Chain(int id)
        {
            var text = Text([id]);
            while (forward.TryGetValue(id, out var next))
            {
                text += ">" + Text([next]);
                id = next;
            }

            return text;
        }
    }

    private static LineageByMoves Moves(string versions, string renames)
        => new(
            versions.Split('|').SelectMany((codes, i) => codes.Select(code => new LineageNode(((i + 1) * 1000) + code, i + 1, 1, $"S/T/{code}"))),
            renames.Split(',').Select(r => r.TrimEnd('*').Split('>') is var pair ? (Id(pair[0]), Id(pair[1]), r.EndsWith('*')) : default));

    private static int Id(string column) => ((column[0] - '0') * 1000) + column[1];

    private static string Text(IEnumerable<int> ids)
        => string.Join(",", ids.Select(id => (id / 1000).ToString(CultureInfo.InvariantCulture) + (char)(id % 1000)));
}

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
    [InlineData("A|B|BA", "1A>2B", "3A", "3A", "")]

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

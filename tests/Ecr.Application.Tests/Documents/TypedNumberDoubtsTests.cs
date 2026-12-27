// tests/Ecr.Application.Tests/Documents/TypedNumberDoubtsTests.cs
using Ecr.Application.Documents.VersionMigration;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// F183: which typed numbers the preview of a move has to name. The versions are written as <c>A|B|AB</c>: version 1 has the column A, version 2 has B,
/// version 3 both. A column is <c>3A</c>, a rename <c>1A&gt;2B</c>.
/// </summary>
/// <remarks>
/// Mutations: let <c>KeepsTheCode</c> always say yes, and the plain rename back is named; leave <c>single</c> out of the condition, and the number
/// typed on version 3 is lost without a word.
/// </remarks>
public sealed class TypedNumberDoubtsTests
{
    [Theory]

    // Typed on 3, back to 1, a rename to 2, then to 3, where both codes exist: the entry names 3A, the number goes to 3B.
    [InlineData("A|B|AB", "1A>2B", "", 2, 3, "3A", "2B")]

    // The code of the entry came back to a column that another one had been renamed to.
    [InlineData("A|A|CB", "1A>3C,3B>2A", "", 2, 1, "2A", "2A")]

    // Two columns of the source version may hold the number.
    [InlineData("ABC|AB|BC", "3C>2A", "", 2, 1, "1C", "2A")]

    // No other entry is in doubt in the first case.
    [InlineData("A|B|AB", "1A>2B", "", 2, 3, "2B", "")]
    [InlineData("A|B|AB", "1A>2B", "", 2, 3, "1A", "")]

    // A rename, and the way back with it.
    [InlineData("A|B", "", "1A>2B", 1, 2, "1A", "")]
    [InlineData("A|B", "1A>2B", "2B>1A", 2, 1, "2B", "")]
    [InlineData("A|B", "1A>2B", "2B>1A", 2, 1, "1A", "")]

    // Typed two versions ago, renamed now; and no rename at all.
    [InlineData("A|A|B", "", "2A>3B", 2, 3, "1A", "")]
    [InlineData("A|A", "", "", 2, 1, "2A", "")]
    [Trait("Task", "F183")]
    public void Names_the_columns_whose_entry_cannot_be_told_after_the_move(
        string versions, string kept, string move, int from, int to, string entry, string named)
    {
        var found = Find(versions, kept, move, from, to);

        List<int> expected = named.Length == 0 ? [] : [Id(named)];
        Assert.Equal(
            expected,
            found.Where(e => e.EntryColumnId == Id(entry) && e.InDoubt).Select(e => e.SourceColumnId).Order().ToList());
    }

    [Fact]
    [Trait("Task", "F183")]
    public void A_column_in_doubt_brings_its_certain_entries_too()
    {
        var found = Find("A|B|AB", "1A>2B", string.Empty, 2, 3);

        // A newer certain entry says that the number is not the typed one any more: the store compares them.
        Assert.All(found, e => Assert.Equal((Id("2B"), (int?)Id("3B")), (e.SourceColumnId, e.TargetColumnId)));
        Assert.Contains(found, e => e.EntryColumnId == Id("2B") && !e.InDoubt);
    }

    [Fact]
    [Trait("Task", "F183")]
    public void Without_the_rule_of_the_load_every_renamed_column_is_named()
    {
        Assert.Empty(Find("A|B", string.Empty, "1A>2B", 1, 2));

        var entry = Assert.Single(Find("A|B", string.Empty, "1A>2B", 1, 2, followed: false), e => e.InDoubt);
        Assert.Equal((Id("1A"), Id("1A")), (entry.EntryColumnId, entry.SourceColumnId));
        Assert.Empty(Find("A|A", string.Empty, string.Empty, 1, 2, followed: false));
    }

    [Fact]
    [Trait("Task", "F183")]
    public void A_column_whose_months_go_to_columns_of_their_own_is_known_by_the_map_of_the_move()
    {
        Assert.Empty(Find("A|C", string.Empty, string.Empty, 1, 2, byMonth: "1A"));

        var entry = Assert.Single(Find("A|C", string.Empty, string.Empty, 1, 2, followed: false, byMonth: "1A"));
        Assert.Equal(new TypedNumberEntry(Id("1A"), Id("1A"), null, InDoubt: true), entry);
    }

    [Fact]
    [Trait("Task", "F183")]
    public void A_project_without_renames_has_nothing_in_doubt()
        => Assert.Empty(TypedNumberDoubts.Find(
            new ColumnHistory([], []), [], new Dictionary<int, int> { [Id("1A")] = Id("2A") }, new HashSet<int>(), 1, 2, followed: true));

    private static IReadOnlyList<TypedNumberEntry> Find(
        string versions, string kept, string move, int from, int to, bool followed = true, string byMonth = "")
    {
        var columns = versions.Split('|')
            .SelectMany((codes, i) => codes.Select(code => new ColumnOfVersion(Id($"{i + 1}{code}"), i + 1, $"S.T.{code}", code.ToString())))
            .ToList();
        var renames = Pairs(move);

        // The way of the planner: a rename of this move first, then the same code.
        var moved = columns.Where(c => c.VersionId == from)
            .Select(c => (c.Id, Target: renames.Where(r => r.From == c.Id).Select(r => (int?)r.To).FirstOrDefault()
                                        ?? columns.Find(t => t.VersionId == to && t.Code == c.Code)?.Id))
            .Where(c => c.Target is not null)
            .ToDictionary(c => c.Id, c => c.Target!.Value);
        return TypedNumberDoubts.Find(
            new ColumnHistory(columns, [.. Pairs(kept).Select(p => new KeptRename(p.From, p.To, IsGlobal: false))]),
            renames, moved, byMonth.Length == 0 ? new HashSet<int>() : new HashSet<int> { Id(byMonth) }, from, to, followed);
    }

    private static List<(int From, int To)> Pairs(string text)
        => [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('>')).Select(p => (Id(p[0]), Id(p[1])))];

    private static int Id(string column) => ((column[0] - '0') * 100) + column[1];
}

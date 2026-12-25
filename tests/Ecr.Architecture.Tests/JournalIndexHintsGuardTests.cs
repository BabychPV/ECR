// tests/Ecr.Architecture.Tests/JournalIndexHintsGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A command that names an index of the journal fails without it (Msg 308), and the card of every document asks such commands. So each
/// named index is made by the script of the journal, on the table it is named for, and nothing drops it.
/// </summary>
/// <remarks>Mutation: rename an index in <c>11-audit-tables.sql</c>, or in one hint: red with the file that names it.</remarks>
public sealed partial class JournalIndexHintsGuardTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "perf-doc-card")]
    public void Every_index_of_the_journal_named_in_a_command_is_made_and_never_dropped()
    {
        var root = Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure");
        var made = Spaces().Replace(
            File.ReadAllText(Path.Combine(root, "Persistence", "Sql", "11-audit-tables.sql")).Replace("' + N'", string.Empty, StringComparison.Ordinal), " ");
        made = made.Replace("' + N'", string.Empty, StringComparison.Ordinal);
        var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".sql", StringComparison.Ordinal))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(f => (Name: Path.GetRelativePath(root, f), Text: File.ReadAllText(f)))
            .ToList();
        var named = files.SelectMany(f => Hint().Matches(f.Text).Select(m => (f.Name, Index: m.Groups["index"].Value))).ToList();

        Assert.True(named.Count >= 10, $"found only {named.Count} hints: the search no longer sees them");
        Assert.Contains(named, n => n.Index == "IX_CellChange_LateEdit");
        Assert.All(named, n => Assert.True(
            Regex.IsMatch(made, $@"(CREATE (UNIQUE )?INDEX|CONSTRAINT) {n.Index}\b[^;]*"), $"{n.Name} names {n.Index}, which 11-audit-tables.sql doesn't make"));
        Assert.All(files, f => Assert.False(
            named.Exists(n => Regex.IsMatch(f.Text, $@"(DROP\s+INDEX|DropIndex\(\s*name:)[^;]*\b{n.Index}\b")), $"{f.Name} drops an index that commands name"));
    }

    [GeneratedRegex(@"(INDEX|FORCESEEK)\s*\(\s*(?<index>(IX|PK)_(CellChange|RowChange)\w*)")]
    private static partial Regex Hint();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

// tests/Ecr.Architecture.Tests/ReaderMonthMarkWritersGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-common-column-freshness: whoever writes a common column of a year marks the months that read it. The journal of the cells does it for
/// every writer (PATCH, paste, import, collection, undo, manual value, permit rows, move to another version), so the guard holds the way there:
/// values of cells are written by one class, whoever calls it writes the journal too, and the journal is written by one class, which marks.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Architecture)]
[Trait("Requirement", "fx-common-column-freshness")]
public sealed partial class ReaderMonthMarkWritersGuardTests
{
    private const string Archive = "src/Ecr.Infrastructure/Persistence/Sql/03-archive-proc.sql"; // Brings a year back as it was: no new value.

    [Fact]
    public void Values_of_cells_are_written_by_one_class()
        => Assert.Equal(["src/Ecr.Infrastructure/Persistence/NormalizedCellStore.cs", Archive], Files(ValueWrite()));

    [Fact]
    public void The_journal_of_the_cells_is_written_by_one_class_which_marks()
    {
        const string writer = "src/Ecr.Infrastructure/Persistence/AuditWriter.cs";
        Assert.Equal([writer], Files(JournalWrite()));

        var code = Code(Path.Combine(Root(), writer));
        Assert.Matches(@"readerMonths\s*\.OnInputsWrittenAsync\(", code);
        Assert.Matches(@"AddScoped<Jobs\.ReaderMonthMarks>\(\)", Code(Path.Combine(Root(), "src/Ecr.Infrastructure/DependencyInjection.cs")));
    }

    [Fact]
    public void Whoever_writes_values_of_cells_writes_their_journal()
    {
        // Parts of one class count together: PatchCellsHandler.cs and PatchCellsHandler.Workbook.cs.
        var classes = Sources()
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal))
            .GroupBy(f => f[..f.IndexOf('.', f.LastIndexOf('/'))], f => Code(Path.Combine(Root(), f)))
            .Select(g => (Name: g.Key, Code: string.Join('\n', g)))
            .Where(c => WritesValues(c.Code))
            .ToList();

        Assert.True(classes.Count >= 3, "The search finds no writers.");
        var silent = classes.Where(c => !c.Code.Contains(".WriteCellChangesAsync(", StringComparison.Ordinal)).Select(c => c.Name).ToList();
        Assert.True(silent.Count == 0, "Values of cells are written without a journal, so no month is marked: " + string.Join(", ", silent));
    }

    [Theory]
    [InlineData("class A(ICellStore cells) { Task B() => cells.ApplyAsync(set, ct); }", true)]
    [InlineData("class A(ICellStore store) { Task B() => store\n  .ApplyBatchAsync(sets, ct); }", true)]
    [InlineData("class A(ICellStore cells) { Task B() => cells.ReadSliceAsync(1, ct); }", false)]
    [InlineData("class A(IFormulaOverrideStore marks) { Task B() => marks.ApplyAsync([], [], ct); }", false)]
    public void The_search_sees_a_writer(string code, bool writes) => Assert.Equal(writes, WritesValues(code));

    /// <summary>The class has an <c>ICellStore</c> under some name and calls a write on that name.</summary>
    private static bool WritesValues(string code)
        => StoreName().Matches(code).Select(m => m.Groups[1].Value).Distinct()
            .Any(name => Regex.IsMatch(code, $@"\b{name}\s*\.Apply(Batch)?Async\("));

    private static List<string> Files(Regex pattern)
        => [.. Sources().Where(f => pattern.IsMatch(Code(Path.Combine(Root(), f))))];

    private static IEnumerable<string> Sources()
        => Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root(), f).Replace('\\', '/'))
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".sql", StringComparison.Ordinal))
                        && !f.Split('/').Any(p => p is "Migrations" or "seed" or "bin" or "obj" or "node_modules"))
            .Order(StringComparer.Ordinal);

    private static string Code(string path)
        => string.Join('\n', File.ReadLines(path).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)
                                                             && !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln not found.");
    }

    [GeneratedRegex(@"\b(MERGE|INSERT(\s+INTO)?|UPDATE|DELETE(\s+FROM)?)\s+doc\.CellValue\b", RegexOptions.IgnoreCase)]
    private static partial Regex ValueWrite();

    [GeneratedRegex(@"\bINSERT(\s+INTO)?\s+aud\.CellChange\b", RegexOptions.IgnoreCase)]
    private static partial Regex JournalWrite();

    [GeneratedRegex(@"\bICellStore\??\s+(\w+)")]
    private static partial Regex StoreName();
}

// tests/Ecr.Architecture.Tests/ReaderMonthMarkWritersGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-common-column-freshness: whoever writes a common column of a year marks the months that read it. The journal of the cells does it for
/// every writer of <c>ICellStore</c> (PATCH, paste, import, collection, undo, manual value, permit rows), so whoever calls the store writes the
/// journal too, and the journal is written by one class, which marks. A class that writes the table past the store marks itself, or is
/// listed with the reason why no other month reads another value after it.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Architecture)]
[Trait("Requirement", "fx-common-column-freshness")]
public sealed partial class ReaderMonthMarkWritersGuardTests
{
    private const string Infrastructure = "src/Ecr.Infrastructure/";

    private static readonly Dictionary<string, string> NoOtherMonthReadsAnotherValue = new(StringComparer.Ordinal)
    {
        [Infrastructure + "Persistence/Sql/03-archive-proc.sql"] = "Moves a year out and back as it was.",
        [Infrastructure + "Persistence/DocumentDeletionStore.cs"] = "Removes the whole document with its results.",
        [Infrastructure + "Persistence/DocumentSheetCopyStore.cs"] = "Removes a copy of a sheet; a copy keeps its months apart, nothing is shared.",
        [Infrastructure + "Persistence/FormulaOverrideStore.cs"] = "Only says again that a value is calculated; the caller journals the value.",
        [Infrastructure + "Persistence/BulkCellLoader.cs"] = "First load of cells; no writer of the product calls it.",
        [Infrastructure + "Persistence/DocumentVersionMigrationStore.WithoutFormula.cs"] = "The caller counts it as a changed formula: all months of the project are marked and calculated.",
        [Infrastructure + "Persistence/DocumentVersionMigrationStore.cs"] = "The open calculated months are marked when the move is to a year (it gives the first month values of others, see the test below) "
            + "or changes a formula or a binding; another move keeps the values of common columns.",
    };

    [Fact]
    public void Whoever_writes_the_table_of_values_past_the_store_marks_the_months()
    {
        var past = Sources().Where(f => WritesTable(Code(Path.Combine(Root(), f)))).ToList();
        Assert.Contains(Infrastructure + "Persistence/NormalizedCellStore.cs", past);
        Assert.Contains(Infrastructure + "Jobs/SourceEventSyncJob.cs", past);

        var silent = past
            .Where(f => !NoOtherMonthReadsAnotherValue.ContainsKey(f))
            .Where(f => Code(Path.Combine(Root(), f)) is var code && !IsStore().IsMatch(code) && !Marks().IsMatch(code))
            .ToList();
        Assert.True(silent.Count == 0, "Writes doc.CellValue, and the months that read a common column are not marked: " + string.Join(", ", silent));
        Assert.Empty(NoOtherMonthReadsAnotherValue.Keys.Except(past));
    }

    /// <summary>The move from pages per month to a year gives the first month values of others: every open calculated month is marked, whatever else changed.</summary>
    [Fact]
    public void A_move_to_a_year_marks_every_month()
    {
        var code = Code(Path.Combine(Root(), "src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs"));
        Assert.Matches(@"if \(planned\.YearTransition\)\s*\{\s*formulaTables = Math\.Max\(formulaTables, 1\);", code);
        Assert.Matches(@"MarkMigratedAsync\(projectId, formulaTables > 0 \? null : rowChanges", code);
    }

    [Fact]
    public void The_journal_of_the_cells_is_written_by_one_class_which_marks()
    {
        const string writer = "src/Ecr.Infrastructure/Persistence/AuditWriter.cs";
        Assert.Equal([writer], Files(JournalWrite()));

        var code = Code(Path.Combine(Root(), writer));
        Assert.Matches(Marks(), code);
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
            .Where(c => !IsStore().IsMatch(c.Code) && WritesValues(c.Code))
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

    private static bool WritesTable(string code) => Direct().IsMatch(code) || ByAlias().IsMatch(code) || ByModel().IsMatch(code);

    [Theory]
    [InlineData("MERGE doc.CellValue WITH (HOLDLOCK) AS t", true)]
    [InlineData("DELETE TOP (@most) x FROM #rows o JOIN doc.CellValue x WITH (ROWLOCK) ON x.TableRowId = o.Id", true)]
    [InlineData("DELETE TOP (@most) FROM doc.CellValue WHERE 1 = 1", true)]
    [InlineData("DELETE TOP (@most) x FROM doc.CellValue o JOIN doc.CellStyle x ON x.TableRowId = o.Id", false)]
    [InlineData("DELETE c\n FROM doc.CellValue AS c WHERE 1 = 1", true)]
    [InlineData("UPDATE v SET v.IsEmpty = 1 FROM @x AS x JOIN doc.CellValue AS v ON v.Id = x.Id", true)]
    [InlineData("db.CellValues.Where(c => c.X == 1).ExecuteDeleteAsync(ct);", true)]
    [InlineData("DestinationTableName = \"doc.CellValue\"", true)]
    [InlineData("SELECT v.Id FROM doc.CellValue AS v", false)]
    [InlineData("DELETE r FROM doc.TableRow AS r JOIN doc.CellValue AS v ON v.Id = r.Id", false)]
    [InlineData("db.CellValues.Where(c => c.X == 1).ToListAsync(ct);", false)]
    public void The_search_sees_a_write_of_the_table(string code, bool writes) => Assert.Equal(writes, WritesTable(code));

    [GeneratedRegex(@"\breaderMonths\s*\.OnInputsWrittenAsync\(")]
    private static partial Regex Marks();

    [GeneratedRegex(@"\bclass\s+\w+[^{;]*?:\s*(\w+,\s*)*ICellStore\b")]
    private static partial Regex IsStore();

    [GeneratedRegex(@"\b(MERGE|INSERT(\s+INTO)?|UPDATE|DELETE(\s+FROM)?|TRUNCATE\s+TABLE)\s+(?:(?:TOP\s*\([^)]*\)|FROM)\s+)*doc\.CellValue\b", RegexOptions.IgnoreCase)]
    private static partial Regex Direct();

    [GeneratedRegex(@"\b(UPDATE|DELETE)\s+(?:TOP\s*\([^)]*\)\s+)?(\w+)\b[^;]{0,1500}?\bdoc\.CellValue\s+(AS\s+)?\2\b", RegexOptions.IgnoreCase)]
    private static partial Regex ByAlias();

    [GeneratedRegex(@"\bCellValues\s*\.\s*(Add|Update|Remove|Attach)|\bCellValues\b[^;]{0,1500}?\.Execute(Update|Delete)|DestinationTableName\s*=\s*""doc\.CellValue""")]
    private static partial Regex ByModel();

    [GeneratedRegex(@"\bINSERT(\s+INTO)?\s+aud\.CellChange\b", RegexOptions.IgnoreCase)]
    private static partial Regex JournalWrite();

    [GeneratedRegex(@"\bICellStore\??\s+(\w+)")]
    private static partial Regex StoreName();
}

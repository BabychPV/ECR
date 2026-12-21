using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// integ-recalc-atomic-visibility (DESIGN 1, 9 "main risk"): until the period switch, recalculated formula values live
/// only in the <c>FormulaOverlay</c> layer applied by the cell port. Pass code (formulas, methodologies, the
/// recalculation job) reading the cell table around the port would see old formulas and compute methodologies from them.
/// </summary>
[Trait("Category", "LaneGuard")]
public sealed class FormulaOverlayPortGuardTests
{
    /// <summary>Pass code where cells are read only through the port.</summary>
    private static readonly string[] RunPrefixes =
    [
        "src/Ecr.Calculations/",
        "src/Ecr.Application/Recalculation/",
        "src/Ecr.Infrastructure/Jobs/RecalculationJob",
    ];

    /// <summary>
    /// Explicit exceptions (none). Add one only with the reason the reader cannot miss unwritten formulas (for example, it
    /// reads inside the switch transaction after they are written).
    /// </summary>
    private static readonly HashSet<string> Exceptions = new(StringComparer.Ordinal);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Pass_code_reads_cells_only_through_the_port()
    {
        var files = SourceTree.Production()
            .Where(f => RunPrefixes.Any(p => f.Path.StartsWith(p, StringComparison.Ordinal)) && !Exceptions.Contains(f.Path))
            .ToList();

        // An empty file list would be green without checking anything.
        Assert.True(files.Count > 50, $"The guard sees only {files.Count} pass files - did the paths change?");

        var failures = files.SelectMany(Violations).ToList();
        Assert.True(
            failures.Count == 0,
            "Pass code reads the cell table around ICellStore - it will not see unwritten formulas (FormulaOverlay):"
            + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Guard_sees_EF_and_raw_SQL()
    {
        var bad = new SourceFile(
            "src/Ecr.Calculations/X.cs",
            """
            class X
            {
                // db.CellValues in a comment is not a read
                var a = db.CellValues.Where(c => c.PeriodKey == 1);
                var b = "SELECT * FROM doc.CellValue";
            }
            """);
        Assert.Equal(2, Violations(bad).Count());

        var good = new SourceFile("src/Ecr.Calculations/Y.cs", "class Y { var a = cells.ReadSliceAsync(1, p, ct); }");
        Assert.Empty(Violations(good));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_port_slice_read_applies_the_formula_layer()
    {
        // NormalizedCellStore is the inner store (MonthRoutedCellStore calls it first): five slice reads
        // (ReadSliceAsync x2, ReadSliceOfRowsAsync, ReadSlicesAsync x2) - five layer applications.
        var store = SourceTree.Production("Ecr.Infrastructure")
            .Single(f => f.Path.EndsWith("/Persistence/NormalizedCellStore.cs", StringComparison.Ordinal));
        var code = store.CodeLines().Select(l => l.Text).ToList();

        Assert.Equal(5, code.Count(l => l.Contains("FormulaOverlay.Apply(", StringComparison.Ordinal)));
        Assert.Equal(
            5,
            code.Count(l => l.StartsWith("public async Task<IReadOnlyList<CellRecord>> ReadSlice", StringComparison.Ordinal)
                            || l.StartsWith("public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlices", StringComparison.Ordinal)));
    }

    private static IEnumerable<string> Violations(SourceFile file)
    {
        foreach (var (line, text) in file.CodeLines())
        {
            if (text.Contains(".CellValues", StringComparison.Ordinal))
            {
                yield return $"{file.Path}:{line}: EF db.CellValues";
            }
        }

        // CodeLines strips string literals, so raw SQL is searched in the text, skipping comment lines.
        var lines = file.Text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith("//", StringComparison.Ordinal)
                && !trimmed.StartsWith('*')
                && trimmed.Contains("doc.CellValue", StringComparison.OrdinalIgnoreCase)
                && !trimmed.Contains("<c>doc.CellValue", StringComparison.Ordinal))
            {
                yield return $"{file.Path}:{i + 1}: SQL doc.CellValue";
            }
        }
    }
}

using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// integ-recalc-atomic-visibility (DESIGN 1, 9 "main risk"): until the period switch, recalculated formula values live
/// only in the <c>FormulaOverlay</c> layer applied by the cell port. Pass code (formulas, methodologies, the
/// recalculation job) reading the cell table around the port would see old formulas and compute methodologies from them.
/// </summary>
[Trait("Category", "LaneGuard")]
public sealed partial class FormulaOverlayPortGuardTests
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

    /// <summary>
    /// Review MED-4: methodology inputs are also read by Infrastructure implementations of the ports the pass code uses
    /// (owner cells of a year view, HSE400 composition, permits...). Each of them that reads the cell table around the port
    /// is listed here with the reason it cannot hand a methodology an old formula value instead of the step's unwritten one.
    /// </summary>
    private static readonly Dictionary<string, string> AllowedReaders = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Persistence/MonthRoutedCellStore.cs"] =
            "input owner cells (IsCalculated = 0: entered values, never formulas) by OwnerCellsQuery; computed owner cells go "
            + "through OverlayComputedAsync, which applies the formula layer (asserted below)",
        ["src/Ecr.Infrastructure/Persistence/ArchiveAwareCellReader.cs"] =
            "the archive half of NormalizedCellStore slice reads - its result passes FormulaOverlay.Apply there; archived "
            + "periods are not recalculated (B69), so they have no unwritten formulas",
        ["src/Ecr.Infrastructure/Persistence/SourceDocumentCompositionReader.cs"] =
            "reads the SOURCE document (HSE400) of a consumer (Land) - another document; the layer holds only the "
            + "recalculated document's own formulas, and the source's formulas are written by its own jobs",
        ["src/Ecr.Infrastructure/Persistence/SourceEmptyMonths.cs"] =
            "empty months of the HSE400 source document - another document, the same reason as SourceDocumentCompositionReader",
        ["src/Ecr.Infrastructure/Persistence/FormulaOverrideStore.cs"] =
            "manual overrides (values a user typed instead of a formula) for version migration (ReadProjectAsync) and "
            + "their release (UPDATE IsCalculated) - user actions under the document locks, not methodology inputs",
        ["src/Ecr.Infrastructure/Persistence/DocumentSheetCopyStore.cs"] =
            "DeleteCopyAsync deletes a sheet copy's cells - a user action under the document locks, not a read",
        ["src/Ecr.Infrastructure/Persistence/RegistryStore.cs"] =
            "registry administration: counts and lists of cells referencing a registry entry (delete and where-used "
            + "checks) - API reads of the stored state, not methodology inputs",
        ["src/Ecr.Infrastructure/Persistence/PermitStore.cs"] =
            "permit usage pages and counts (FindUsagesAsync, CountUsedInDocumentsAsync, CountTypeUsedInDocumentsAsync) - "
            + "API reads of the stored state, not methodology inputs",
        ["src/Ecr.Infrastructure/Persistence/StaleFormulaRegistries.cs"] =
            "fx-registry-change-month-without-run: freshness of a month without a run asks only whether a row holds a STORED "
            + "calculated value (IsCalculated = 1) - the stored state the out-of-date mark is about, not a methodology input",
        ["src/Ecr.Infrastructure/Persistence/PermitDataMonthsReader.cs"] =
            "months with data for permit coverage validation of a document header - API validation of the stored state, "
            + "not a methodology input",
    };

    /// <summary>Pass code whose port usage defines the methodology-input readers.</summary>
    private static readonly string[] PortUserPrefixes =
    [
        "src/Ecr.Calculations/",
        "src/Ecr.Application/Recalculation/",
    ];

    /// <summary>Raw cell readers the review named outside that port graph - checked (and listed) all the same.</summary>
    private static readonly string[] AlsoChecked =
    [
        "src/Ecr.Infrastructure/Persistence/PermitStore.cs",
        "src/Ecr.Infrastructure/Persistence/PermitDataMonthsReader.cs",
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Methodology_input_readers_apply_the_layer_or_are_listed_with_a_reason()
    {
        var production = SourceTree.Production();
        var ports = production
            .Where(f => f.Path.StartsWith("src/Ecr.Application/", StringComparison.Ordinal)
                        || f.Path.StartsWith("src/Ecr.Calculations/", StringComparison.Ordinal))
            .SelectMany(f => InterfaceRegex().Matches(f.Text).Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);
        var used = production
            .Where(f => PortUserPrefixes.Any(p => f.Path.StartsWith(p, StringComparison.Ordinal)))
            .SelectMany(f => f.CodeLines().SelectMany(l => WordRegex().Matches(l.Text).Select(m => m.Value)))
            .Where(ports.Contains)
            .ToHashSet(StringComparer.Ordinal);

        // Direct implementations of those ports, then (transitively) the concrete readers and caches they use - a port often
        // delegates to one (ISourceDocumentValues -> SourceDocumentCompositionCache -> SourceDocumentCompositionReader).
        // The port itself (its five slice reads apply the layer - see below) and the job (the main guard) are not readers.
        var infrastructure = production
            .Where(f => f.Path.StartsWith("src/Ecr.Infrastructure/", StringComparison.Ordinal)
                        && !f.Path.EndsWith("/Persistence/NormalizedCellStore.cs", StringComparison.Ordinal)
                        && !f.Path.EndsWith("/Persistence/EcrDbContext.cs", StringComparison.Ordinal)
                        && !f.Path.StartsWith("src/Ecr.Infrastructure/Jobs/RecalculationJob", StringComparison.Ordinal))
            .ToList();
        var fileOfClass = infrastructure
            .SelectMany(f => ClassRegex().Matches(f.Text).Select(m => (Name: m.Groups[1].Value, File: f)))
            .GroupBy(c => c.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(c => c.File).Distinct().ToList(), StringComparer.Ordinal);
        var queue = new Queue<SourceFile>(infrastructure.Where(f => AlsoChecked.Contains(f.Path) || ImplementsRegex().Matches(f.Text)
            .SelectMany(m => m.Groups[1].Value.Split(','))
            .Select(t => t.Trim().Split('.')[^1].Split('<')[0])
            .Any(used.Contains)));
        var readerSet = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
        while (queue.TryDequeue(out var next))
        {
            if (!readerSet.TryAdd(next.Path, next))
            {
                continue;
            }

            foreach (var name in next.CodeLines()
                         .SelectMany(l => TypeWordRegex().Matches(l.Text).Select(m => m.Value))
                         .Where(n => n.EndsWith("Reader", StringComparison.Ordinal) || n.EndsWith("Cache", StringComparison.Ordinal))
                         .Distinct())
            {
                foreach (var file in fileOfClass.GetValueOrDefault(name) ?? [])
                {
                    queue.Enqueue(file);
                }
            }
        }

        var readers = readerSet.Values.ToList();
        Assert.True(used.Count > 10 && readers.Count > 5, $"The guard sees {used.Count} ports and {readers.Count} readers.");

        var unlisted = readers
            .Where(f => !AllowedReaders.ContainsKey(f.Path))
            .SelectMany(Violations)
            .ToList();
        Assert.True(
            unlisted.Count == 0,
            "A methodology-input reader reads the cell table around the port - it would give methodologies old formulas "
            + "inside a recalculation step. Read through ICellStore or list it in AllowedReaders with the reason:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));

        // A listed reader that no longer reads the table, or is no longer a reader, is a stale entry.
        foreach (var (path, reason) in AllowedReaders)
        {
            var file = readers.SingleOrDefault(f => f.Path == path);
            Assert.True(file is not null && Violations(file).Any(), $"Stale AllowedReaders entry: {path}");
            Assert.False(string.IsNullOrWhiteSpace(reason));
        }

        var routed = readers.Single(f => f.Path.EndsWith("/Persistence/MonthRoutedCellStore.cs", StringComparison.Ordinal));
        Assert.Contains(
            routed.CodeLines(),
            l => l.Text.Contains("FormulaOverlay.PendingIn(", StringComparison.Ordinal));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\binterface\s+(I[A-Z]\w*)")]
    private static partial System.Text.RegularExpressions.Regex InterfaceRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\bI[A-Z]\w*")]
    private static partial System.Text.RegularExpressions.Regex WordRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:class|record)\s+([A-Z]\w*)")]
    private static partial System.Text.RegularExpressions.Regex ClassRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b[A-Z]\w*")]
    private static partial System.Text.RegularExpressions.Regex TypeWordRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:class|record)\s+\w+(?:<[^>]*>)?(?:\([^)]*\))?\s*:\s*([^{]+)\{")]
    private static partial System.Text.RegularExpressions.Regex ImplementsRegex();

    private static IEnumerable<string> Violations(SourceFile file)
    {
        foreach (var (line, text) in file.CodeLines())
        {
            if (text.Contains(".CellValues", StringComparison.Ordinal))
            {
                yield return $"{file.Path}:{line}: EF db.CellValues";
            }
        }

        // CodeLines strips string literals, so raw SQL is searched in the text, skipping comment lines; bracketed names too
        // (the HSE400 composition read went to raw SQL on [doc].[CellValue] in #1441).
        var lines = file.Text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith("//", StringComparison.Ordinal)
                && !trimmed.StartsWith('*')
                && (trimmed.Contains("doc.CellValue", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("[doc].[CellValue]", StringComparison.OrdinalIgnoreCase))
                && !trimmed.Contains("<c>doc.CellValue", StringComparison.Ordinal))
            {
                yield return $"{file.Path}:{i + 1}: SQL doc.CellValue";
            }
        }
    }
}

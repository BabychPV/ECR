// tests/Ecr.Architecture.Tests/CalcSubjectResultReadersGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// ✎ sync-months-outside-project (AC-D): every reader that hands out calculated numbers of a calc subject carries the reason why
/// they are out of date (<c>OutdatedReason</c>, from <c>rpt.fn_CalcSubjectMonthState</c>). A reader was missed twice in review, so
/// the readers are DERIVED from the sources: the SQL objects of <c>Persistence/Sql</c> (transitively: an object that reads a
/// reader is a reader), the C# code and the client. A new one without the mark is red until it carries it or gets an exception
/// below WITH A REASON; an exception that no longer matches anything is red too.
/// </summary>
/// <remarks>
/// Mutations: drop <c>OutdatedReason</c> from <c>rpt.v_FlaringResults</c>, from the text of <c>rpt.usp_GenerateCalcSubjectViews</c> or from
/// the headers of the export — red; add a view over <c>calc.CalculationResult</c> without the column — red
/// (<see cref="Scanner_sees_a_new_view_and_a_view_over_it"/>).
/// </remarks>
public sealed partial class CalcSubjectResultReadersGuardTests
{
    private const string Mark = "OutdatedReason";

    /// <summary>Tables and views that hold results of calc subjects next to those of documents, and the prefix of the generated stream views.</summary>
    private static readonly string[] Roots = [@"\b(?:calc|arc)\.CalculationResult\b", @"\barc\.v_CalcResultEff\b", "N'cs_"];

    /// <summary>
    /// SQL readers that need no mark. <c>Passes</c> — the object returns the rows (or the name) of a source on, so whoever reads it is
    /// checked as well; otherwise it gives no numbers of a calc subject and the chain ends here.
    /// </summary>
    private static readonly Dictionary<string, (bool Passes, string Reason)> SqlExceptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["arc.v_CalcResultEff"] = (true, "The union of hot and archived results, without decoding; its readers are checked."),
        ["arc.ArchiveRowHash"] = (false, "Row hashes for the check of the archive, no numbers."),
        ["arc.usp_ArchiveYear"] = (false, "Moves document results to the archive; nothing is shown."),
        ["arc.usp_RestoreYear"] = (false, "Moves document results back; nothing is shown."),
        ["arc.usp_PurgeArchivedCalcResults"] = (false, "Deletes archived copies; nothing is shown."),
        ["rpt.v_CalculationResult"] = (false, "Inner join of doc.Document and the project of the run: rows of calc subjects never get in."),
        ["rpt.fn_ViewBranchSources"] = (false, "Source names for the generated views of template tables: results are joined by DocumentId."),
        ["rpt.fn_DatasetCalcSubjectView"] = (true, "Gives only the NAME of a stream view; who reads that view is checked."),
        ["rpt.usp_DescribeDatasetSource"] = (false, "Column list of a stream view for the dataset editor, no rows."),
        ["rpt.usp_DatasetOutOfRangeRows"] = (false, "Counts rows outside the month limits of a dataset, no numbers."),
        ["rpt.fn_DatasetYearValueMonths"] = (false, "Gives only document and month; joins results by TableInstanceId, which a calc subject's result does not have."),
    };

    /// <summary>C# files that read the results not bound to a document: how many such places there are and why they need no mark.</summary>
    private static readonly Dictionary<string, (int Places, string Reason)> CodeExceptions = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Calculations/Subjects/CalcSubjectViewRefresh.cs"] = (1, "Log text about the generated views."),
        ["src/Ecr.Infrastructure/Jobs/CalculationConsistencyChecks.cs"] = (3,
            "Entity name of a finding; «a current run without results» — existence only; which rows of a document have a result: only rows with a "
            + "table instance, which a calc subject's result does not have, and no number is read."),
        ["src/Ecr.Infrastructure/Jobs/ConsistencyCheckJob.cs"] = (1, "Counts leftovers of superseded runs."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.VanishedResults.cs"] = (1,
            "ReplacedCellsAsync: which cells of a submitted month the new run fills, by run, month and table instance; a calc subject's result has no "
            + "table instance, and no number is shown."),
        ["src/Ecr.Infrastructure/Persistence/CalcSubjectStore.cs"] = (3,
            "ReadResultsAsync: rows of one month for the calc-subject panel, which shows the reason of the month above them (…/periods, checked "
            + "below); the search for superseded versions: periods only; ReadExportAsync: reads OutdatedReason of the view."),
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.Bulk.cs"] = (1, "Writes results."),
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.Unchanged.cs"] = (2,
            "Copies the results of one document from its present run to the new one; no number is shown."),
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.Year.cs"] = (1, "Name of the source of a query bound to one document."),
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.cs"] = (3, "Next Id, writing, carry-over of document results."),
        ["src/Ecr.Infrastructure/Persistence/Deletion/SourceDeleteImpactProviders.cs"] = (4, "Counts of what a deletion would remove."),
        ["src/Ecr.Infrastructure/Persistence/MethodologyStore.cs"] = (2, "Is the methodology version used: existence only."),
        ["src/Ecr.Infrastructure/Persistence/MethodologyVersionDeletionStore.cs"] = (2, "Is the methodology version used: existence only."),
        ["src/Ecr.Infrastructure/Persistence/ProjectPurgeStore.cs"] = (3, "Counts and deletes the data of a purged project."),
        ["src/Ecr.Infrastructure/Persistence/SupersededResultsPurger.cs"] = (2, "Deletes results of superseded runs."),
        ["src/Ecr.Infrastructure/Persistence/UnitStore.cs"] = (3, "Is the unit used: existence only."),
        ["src/Ecr.Infrastructure/Reporting/CalcSubjectViewGenerator.cs"] = (1, "Does the stream view exist: its name only."),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "sync-months-outside-project")]
    public void Every_sql_reader_of_calc_subject_results_carries_the_mark()
    {
        var objects = SqlObjects();
        var readers = Readers(objects, SqlExceptions);

        // The scanner sees the known ones, otherwise a broken search would be green.
        Assert.Superset(
            new HashSet<string>(["rpt.v_FlaringResults", "rpt.usp_GenerateCalcSubjectViews", "rpt.usp_BuildDatasetSelect"], StringComparer.OrdinalIgnoreCase),
            readers);

        var unmarked = readers.Where(r => !SqlExceptions.ContainsKey(r) && !objects[r].Contains(Mark, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.True(
            unmarked.Count == 0,
            "These SQL objects hand out results of calc subjects without OutdatedReason (append it as the LAST column from "
            + "rpt.fn_CalcSubjectMonthState, or add an exception with a reason): " + string.Join(", ", unmarked));

        var stale = SqlExceptions.Keys.Where(k => !readers.Contains(k)).Order(StringComparer.Ordinal).ToList();
        Assert.True(stale.Count == 0, "Exceptions for objects that no longer read results — remove them: " + string.Join(", ", stale));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "sync-months-outside-project")]
    public void Every_code_reader_of_calc_subject_results_is_known()
    {
        var root = SolutionRoot();
        var found = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)
                || rel.Contains("/Migrations/", StringComparison.Ordinal))
            {
                continue;
            }

            if (CodePlaces(File.ReadAllText(file)) is > 0 and var places)
            {
                found[rel] = places;
            }
        }

        var expected = CodeExceptions.ToDictionary(x => x.Key, x => x.Value.Places, StringComparer.Ordinal);
        var changed = found.Keys.Union(expected.Keys, StringComparer.Ordinal)
            .Where(f => found.GetValueOrDefault(f) != expected.GetValueOrDefault(f))
            .Order(StringComparer.Ordinal)
            .Select(f => $"{f}: {found.GetValueOrDefault(f)} places, {expected.GetValueOrDefault(f)} known")
            .ToList();
        Assert.True(
            changed.Count == 0,
            "The places that read calculation results without a document changed. A new one that shows numbers of a calc subject must also give "
            + "OutdatedReason; then update the count and the reason here:\n" + string.Join('\n', changed));
    }

    /// <summary>The export and the panel are the two places where people see the numbers outside of reports.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "sync-months-outside-project")]
    public void Everyone_who_gets_the_numbers_from_the_store_or_the_api_shows_the_mark()
    {
        var root = SolutionRoot();
        var server = Directory.EnumerateFiles(Path.Combine(root, "src", "Ecr.Application"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Select(f => (File: f, Text: StripCode(File.ReadAllText(f))))
            .Where(x => x.Text.Contains(".ReadExportAsync(", StringComparison.Ordinal) || x.Text.Contains(".ReadResultsAsync(", StringComparison.Ordinal))
            .ToList();
        var client = Directory.EnumerateFiles(Path.Combine(root, "src", "Ecr.Web", "src"), "*.ts*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("__tests__", StringComparison.Ordinal) && !f.EndsWith("api.ts", StringComparison.Ordinal))
            .Select(f => (File: f, Text: StripCode(File.ReadAllText(f))))
            .Where(x => x.Text.Contains("getCalcSubjectResults(", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(server);
        Assert.NotEmpty(client);
        Assert.Empty(server.Concat(client).Where(x => !x.Text.Contains(Mark, StringComparison.OrdinalIgnoreCase)).Select(x => Path.GetRelativePath(root, x.File)));
    }

    /// <summary>A view over the results without the mark is found, and so is a view that reads only that view.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "sync-months-outside-project")]
    public void Scanner_sees_a_new_view_and_a_view_over_it()
    {
        var objects = Split("""
            CREATE OR ALTER VIEW rpt.v_New AS SELECT cr.Value FROM calc.CalculationResult AS cr;
            GO
            CREATE OR ALTER VIEW rpt.v_OverNew AS SELECT n.Value FROM rpt.v_New AS n; -- not calc.CalculationResult
            GO
            CREATE OR ALTER VIEW rpt.v_Other AS SELECT 1 AS x; -- calc.CalculationResult only in a comment
            GO
            """);

        Assert.Equal(["rpt.v_New", "rpt.v_OverNew"], Readers(objects, []).Order(StringComparer.Ordinal));
        Assert.Equal(1, CodePlaces("var x = db.CalculationResults.Where(r => r.CalcSubjectId == id);\n// db.CalculationResults"));
        Assert.Equal(0, CodePlaces("var x = db.CalculationResults.Where(r => r.DocumentId == id);"));
    }

    private static HashSet<string> Readers(Dictionary<string, string> objects, Dictionary<string, (bool Passes, string Reason)> exceptions)
    {
        var sources = Roots.Select(Search).ToList();
        var readers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var (name, text) in objects)
            {
                var body = text[(text.IndexOf(name, StringComparison.Ordinal) + name.Length)..];
                if (readers.Contains(name) || !sources.Any(s => s.IsMatch(body)))
                {
                    continue;
                }

                grown = readers.Add(name);

                // A procedure is not a source of rows for another object; a view or a function is.
                var passes = !exceptions.TryGetValue(name, out var exception) || exception.Passes;
                if (passes && !text.Contains("PROCEDURE", StringComparison.OrdinalIgnoreCase))
                {
                    sources.Add(Search(@"\b" + Regex.Escape(name) + @"\b"));
                }
            }
        }

        return readers;
    }

    private static Regex Search(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static Dictionary<string, string> SqlObjects()
    {
        var folder = Path.Combine(SolutionRoot(), "src", "Ecr.Infrastructure", "Persistence", "Sql");
        var objects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*.sql", SearchOption.AllDirectories))
        {
            if (!file.Contains(Path.DirectorySeparatorChar + "seed" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                foreach (var (name, text) in Split(File.ReadAllText(file)))
                {
                    objects[name] = text;
                }
            }
        }

        return objects;
    }

    /// <summary>Objects of a script by name; comments removed; an object ends at <c>GO</c>.</summary>
    private static Dictionary<string, string> Split(string script)
    {
        var text = SqlLineComment().Replace(SqlBlockComment().Replace(script.Replace("\r\n", "\n", StringComparison.Ordinal), string.Empty), string.Empty);
        var objects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in SqlObject().Matches(text))
        {
            var end = text.IndexOf("\nGO", match.Index, StringComparison.Ordinal);
            objects[match.Groups[1].Value] = text[match.Index..(end < 0 ? text.Length : end)];
        }

        return objects;
    }

    /// <summary>Places that name the results or the report views and are not bound to a document in the lines around.</summary>
    private static int CodePlaces(string code)
    {
        var lines = StripCode(code).Split('\n');
        var places = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!CodeRead.IsMatch(lines[i]))
            {
                continue;
            }

            var around = string.Join('\n', lines[Math.Max(0, i - 3)..Math.Min(lines.Length, i + 16)]);
            var ofDocument = around.Contains("DocumentId", StringComparison.Ordinal) && !around.Contains("CalcSubjectId", StringComparison.Ordinal);
            places += ofDocument ? 0 : 1;
        }

        return places;
    }

    private static string StripCode(string code)
        => string.Join('\n', code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(l => IsComment(l.TrimStart()) ? string.Empty : CodeTail.Replace(l, string.Empty)));

    private static bool IsComment(string line)
        => line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('*');

    private static string SolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln not found.");
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex SqlBlockComment();

    [GeneratedRegex(@"(?:^|(?<=\s))--.*$", RegexOptions.Multiline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex SqlLineComment();

    [GeneratedRegex(@"^\s*CREATE\s+(?:OR\s+ALTER\s+)?(?:VIEW|FUNCTION|PROCEDURE)\s+([\w.\[\]]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex SqlObject();

    // No match limit: it is wall-clock time, so a paused thread fails the guard. NonBacktracking is linear without one.
    private static readonly Regex CodeRead = new(
        @"\.CalculationResults(?:[^\w,]|$)|\b(?:calc|arc)\.CalculationResult(?:[^\w.]|$)|rpt\.(?:v_FlaringResults|v_CalcSubjectIssue|cs_)|N'cs_",
        RegexOptions.NonBacktracking);

    private static readonly Regex CodeTail = new(
        @"\s//.*$",
        RegexOptions.NonBacktracking);
}

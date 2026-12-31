using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-reopen-after-version-migration: since when a run vouches for the whole month of its document is decided only by
/// <c>FullCalculation</c> (<c>Ecr.Infrastructure.Persistence</c>). A second place would drift from it: the opened months, the
/// staleness marks and the registries would disagree about a run of one sheet.
/// </summary>
/// <remarks>
/// <para>
/// Every line of code that names the scope of a run (<c>inputsScope</c>, <c>ReadInputsScope</c>, <c>DocumentInputsScope</c>) or the
/// later column <c>FullAsOfUtc</c> must be in <see cref="Reviewed"/>, with the number of such lines: one more line in a reviewed file
/// is a finding too, so a large file does not hide a second decider. Comments do not count.
/// </para>
/// <para>
/// The scanned code is C# and SQL of <c>src</c> (views, seeds and migrations included), <c>installer</c> and <c>tools</c>. Generated
/// migration models (<c>*.Designer.cs</c>, the model snapshot) are skipped: they only repeat the names of columns.
/// </para>
/// </remarks>
public sealed class FullCalculationSingleSourceGuardTests
{
    private const string NamedPlace = "src/Ecr.Infrastructure/Persistence/FullCalculation.cs";

    /// <summary>File → how many lines of its code name the scope, and why that is not a second decision.</summary>
    private static readonly Dictionary<string, (int Lines, string Reason)> Reviewed = new(StringComparer.Ordinal)
    {
        [NamedPlace] = (8, "the named place: the only decision, in its strict and its lenient reading, for a month and for a sheet; "
                + "and ShortProfile, which copies the scope unread, so that a run held as a source is judged here too"),
        ["src/Ecr.Domain/Entities/Calculations/CalculationRun.cs"] = (1, "the column FullAsOfUtc"),
        ["src/Ecr.Infrastructure/Persistence/Configurations/CalculationsConfiguration.cs"] = (1, "the type of the column"),
        ["src/Ecr.Infrastructure/Persistence/PartialRunInheritance.cs"] =
            (2, "the writer of the column: a partial run takes the answer of FullCalculation for the previous run, or its older inputs"),
        ["src/Ecr.Infrastructure/Persistence/KeptYearNumbers.cs"] =
            (1, "another writer of the column (F419): a run that kept a number for an approved later month vouches since that approval; never to a later moment"),
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.Unchanged.cs"] =
            (1, "a present run that stays in place of a new one takes the column over as it is; decides nothing"),
        ["src/Ecr.Application/Calculations/CalculationPlan.cs"] =
            (10, "ModuleProfile: definition of the key, its record in the profile and its parsing; decides nothing"),
        ["src/Ecr.Infrastructure/Persistence/StaleFormulaRegistries.cs"] =
            (1, "carries the column, as it is, in a source that holds the run once for a month; the expressions of FullCalculation "
                + "read it from there by its name, so it has to be written out. Decides nothing itself"),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.cs"] = (5, "the writer: the run records what it calculated; "
                + "and it hands the column of the run before it to FullCalculation.ByItself"),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.ChangedReads.cs"] =
            (1, "reads the column of a month's current run and hands it to FullCalculation.ByItself; decides nothing itself"),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.Selective.cs"] =
            (9, "KeepQuartersAsync reads the column and hands it to FullCalculation.ByItself and HoldsOpenSheets, and decides nothing itself. "
                + "PlanningInputsAsync: does this run cover what the same request would calculate again (one sheet included) - "
                + "a question about the request, not about the whole month; after a run of another sheet it hands the column "
                + "to FullCalculation.HeldSince. The plan asks by the column only whether the profile has to be read"),
    };

    private static readonly string[] ScannedDirectories = ["src", "installer", "tools"];

    private static readonly Regex Scope = new(
        "InputsScope|FullAsOfUtc", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public void Only_the_named_place_decides_since_when_a_month_is_calculated_in_full()
    {
        var files = ProductionFiles().ToList();

        Assert.Contains(files, f => f.Path == NamedPlace);
        Assert.Contains(files, f => f.Path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));

        var findings = Findings(files, Reviewed);
        Assert.True(
            findings.Count == 0,
            $"The scope of a run is read outside {NamedPlace}. Use FullCalculation; if the line is not a decision about the whole "
            + "month, add it to the reviewed list with a reason:\n" + string.Join("\n", findings));
    }

    /// <summary>The guard bites: a second decider in a new file, C# or SQL, by the key of the profile or by the later column.</summary>
    /// <param name="path">File of the second decider.</param>
    /// <param name="text">Its text.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    [InlineData("src/X/Second.cs", "var sql = \"JSON_VALUE(r.ModulesProfileJson, '$.inputsScope') = N'doc'\";")]
    [InlineData("src/X/Second.cs", "if (ModuleProfile.ReadInputsScope(run.ModulesProfileJson) == \"doc\")")]
    [InlineData("src/X/Second.cs", "var full = profile.InputsScope == ModuleProfile.DocumentInputsScope;")]
    [InlineData("src/X/Second.cs", "var since = run.FullAsOfUtc ?? run.StartedAt;")]
    [InlineData("src/X/Sql/view.sql", "SELECT COALESCE(r.FullAsOfUtc, r.StartedAt) FROM calc.CalculationRun AS r")]
    [InlineData("src/Ecr.Infrastructure/Persistence/Migrations/1_X.cs", "migrationBuilder.Sql(\"UPDATE r SET FullAsOfUtc = StartedAt\");")]
    [InlineData("src/X/Sql/view.sql", "WHERE JSON_VALUE(r.ModulesProfileJson, '$.inputsScope') = N'doc'")]
    public void Second_decider_is_found(string path, string text)
    {
        var finding = Assert.Single(Findings([new SourceFile(path, "-- first line\n" + text)], []));

        Assert.StartsWith($"{path}:2:", finding, StringComparison.Ordinal);
    }

    /// <summary>One more line in a reviewed file is a finding, and so is a reviewed line that is gone.</summary>
    /// <param name="lines">Lines of the file that name the scope.</param>
    /// <param name="findings">Expected number of findings.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(2, 2)]
    public void Reviewed_file_holds_exactly_its_reviewed_lines(int lines, int findings)
    {
        const string path = "src/X/Reviewed.cs";
        var text = string.Join("\n", Enumerable.Repeat("var scope = ModuleProfile.ReadInputsScope(json);", lines));

        var found = Findings(
            [new SourceFile(path, text)],
            new Dictionary<string, (int Lines, string Reason)> { [path] = (1, "reviewed") });

        Assert.Equal(findings, found.Count);
    }

    /// <summary>Comments and other names are not findings.</summary>
    /// <param name="path">File.</param>
    /// <param name="line">Its line.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    [InlineData("src/X/Other.cs", "/// The key <c>inputsScope</c> of the profile.")]
    [InlineData("src/X/Other.sql", "-- FullAsOfUtc is written by the run")]
    [InlineData("src/Ecr.Infrastructure/Persistence/Migrations/1_X.cs", "name: \"FullAsOfUtc\",")]
    [InlineData("src/X/Other.cs", "MAX({{FullCalculation.Since(\"r\")}}) AS CalculatedAt")]
    [InlineData("src/X/Other.cs", "COALESCE(r.InputsAsOfUtc, r.StartedAt) AS InputsAsOf")]
    public void Comments_and_users_of_the_named_place_are_not_findings(string path, string line)
        => Assert.Empty(Findings([new SourceFile(path, line)], []));

    /// <summary>Lines outside the reviewed list, and reviewed files whose number of lines changed.</summary>
    private static List<string> Findings(
        IEnumerable<SourceFile> files, Dictionary<string, (int Lines, string Reason)> reviewed)
    {
        var findings = new List<string>();
        var missing = new HashSet<string>(reviewed.Keys, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var hits = file.Text.Split('\n')
                .Select((text, index) => (Line: index + 1, Text: text.Trim()))
                .Where(l => !IsComment(l.Text) && !IsColumnOfMigration(file.Path, l.Text) && Scope.IsMatch(l.Text))
                .Select(l => $"{file.Path}:{l.Line}: {l.Text}")
                .ToList();
            var expected = reviewed.TryGetValue(file.Path, out var entry) ? entry.Lines : 0;
            missing.Remove(file.Path);
            if (hits.Count > expected)
            {
                findings.AddRange(hits);
            }
            else if (hits.Count < expected)
            {
                findings.Add($"{file.Path}: {expected} reviewed lines, found {hits.Count} - update the reviewed list");
            }
        }

        findings.AddRange(missing.Select(path => $"{path}: reviewed, but there is no such file"));
        return findings;
    }

    private static IEnumerable<SourceFile> ProductionFiles()
        => ScannedDirectories
            .Select(d => Path.Combine(SourceTree.Root, d))
            .Where(Directory.Exists)
            .SelectMany(SourceTree.Walk)
            .Where(f => f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                        || (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                            && !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
                            && !f.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase)))
            .Select(f => new SourceFile(Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    /// <summary>A migration that adds or removes the column names it and decides nothing; SQL of a migration is still read.</summary>
    private static bool IsColumnOfMigration(string path, string line)
        => path.StartsWith("src/Ecr.Infrastructure/Persistence/Migrations/", StringComparison.Ordinal)
           && string.Equals(line, "name: \"FullAsOfUtc\",", StringComparison.Ordinal);

    private static bool IsComment(string line)
        => line.StartsWith("//", StringComparison.Ordinal)
            || line.StartsWith("--", StringComparison.Ordinal)
            || line.StartsWith("/*", StringComparison.Ordinal)
            || line.StartsWith('*');
}

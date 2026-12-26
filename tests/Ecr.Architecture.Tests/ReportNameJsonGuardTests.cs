using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// F248: a text that is no JSON stops the whole statement that reads it (13609), so one broken name would take a report away from everybody. A name
/// is asked first whether it is JSON: <c>JSON_VALUE(CASE WHEN ISJSON(x) = 1 THEN x END, ...)</c>. This is a check of the text, not of the server's plan.
/// </summary>
/// <remarks>Mutation: take the question out of any name in <c>05-rpt-views.sql</c> or <c>17-rpt-datasets.sql</c> - both tests are red.</remarks>
public sealed partial class ReportNameJsonGuardTests
{
    /// <summary>Texts a view reads without the question beside them, each with its reason.</summary>
    private static readonly Dictionary<string, string> Exceptions = new(StringComparer.Ordinal)
    {
        ["rpt.v_DocumentCells gsn.NameOverride"] = "the subquery gsn gives only a text that is JSON",
        ["rpt.v_CalcSubjectIssue run.ModulesProfileJson"] = "the CASE around it asks for JSON",
        ["rpt.v_CalcSubjectRow r.ValuesJson"] = "the values of a row, no name",
    };

    /// <summary>In every script, the texts of the generators too: whoever writes a name into a view asks there.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F248")]
    public void No_script_reads_a_name_without_asking_whether_it_is_json()
    {
        var scripts = Scripts();
        Assert.True(scripts.Sum(s => GuardedRead().Count(s.Text)) > 5, "No name that is asked was found: the search is broken.");

        Assert.Empty(scripts.SelectMany(s => NameRead().Matches(s.Text).Select(m => $"{s.File}: {m.Value}")).Distinct());
    }

    /// <summary>In a view every JSON text is asked, whatever its name is.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F248")]
    public void A_report_view_asks_every_text_whether_it_is_json()
    {
        var views = Scripts().SelectMany(s => Batch().Split(s.Text)).Select(b => (Name: View().Match(b), Text: b)).Where(b => b.Name.Success).ToList();
        Assert.True(views.Count > 20, $"Only {views.Count} views were found: the search is broken.");

        var found = views
            .SelectMany(v => Read().Matches(GuardedRead().Replace(v.Text, string.Empty)).Select(m => $"{v.Name.Groups[1].Value} {m.Groups[1].Value.Trim()}"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(found.Except(Exceptions.Keys));
        Assert.Empty(Exceptions.Keys.Except(found));
    }

    private static List<(string File, string Text)> Scripts()
        => [.. Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Sql"), "*.sql")
            .Order(StringComparer.Ordinal)
            .Select(f => (Path.GetFileName(f), Comment().Replace(File.ReadAllText(f).Replace("\r\n", "\n", StringComparison.Ordinal), string.Empty)))];

    /// <summary>The question and the read are of the same text.</summary>
    [GeneratedRegex(@"\b(?:JSON_VALUE|JSON_QUERY|OPENJSON)\(\s*CASE WHEN ISJSON\(([\w.]+)\) = 1 THEN \1 (?:ELSE N'\{\}' )?END")]
    private static partial Regex GuardedRead();

    [GeneratedRegex(@"\b(?:JSON_VALUE|JSON_QUERY|OPENJSON)\(\s*[\w.]+L10n\b")]
    private static partial Regex NameRead();

    [GeneratedRegex(@"\b(?:JSON_VALUE|JSON_QUERY|OPENJSON)\(\s*([^,()]*)")]
    private static partial Regex Read();

    [GeneratedRegex(@"^\s*CREATE (?:OR ALTER )?VIEW\s+([\w.]+)", RegexOptions.Multiline)]
    private static partial Regex View();

    [GeneratedRegex(@"^GO[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex Batch();

    [GeneratedRegex(@"--[^\n]*")]
    private static partial Regex Comment();
}

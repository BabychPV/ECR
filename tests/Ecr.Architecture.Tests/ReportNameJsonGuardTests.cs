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
        ["rpt.v_CalcSubjectRow r.ValuesJson"] = "only the sync writes the values of a row, with a JSON writer: The_values_of_a_stream_row_have_one_writer",
    };

    /// <summary>In every script, the texts of the generators too, and in every query of the code: whoever reads a name asks there.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F248")]
    public void No_script_reads_a_name_without_asking_whether_it_is_json()
    {
        var scripts = Scripts();
        Assert.True(scripts.Sum(s => GuardedRead().Count(s.Text)) > 5, "No name that is asked was found: the search is broken.");

        var texts = scripts.Concat(SourceTree.Production().Select(f => (File: f.Path, f.Text))).ToList();
        Assert.Empty(texts.SelectMany(s => NameRead().Matches(s.Text).Select(m => $"{s.File}: {m.Value}")).Distinct());
        Assert.Empty(texts.SelectMany(s => OtherTextRead().Matches(s.Text).Select(m => $"{s.File}: {m.Value}")).Distinct());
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

    /// <summary>Every way to read a name without a question that the guard knows. A text put together from variables cannot be seen by a pattern.</summary>
    /// <param name="read">A read of a name.</param>
    /// <param name="caught">Whether the guard must name it.</param>
    [Theory]
    [InlineData("JSON_VALUE(x.NameL10n, N'$.en')", true)]
    [InlineData("JSON_VALUE(CAST(x.NameL10n AS nvarchar(max)), N'$.en')", true)]
    [InlineData("JSON_VALUE(COALESCE(x.NameL10n, N'{}'), N'$.en')", true)]
    [InlineData("JSON_VALUE(COALESCE(CAST(x.NameL10n AS nvarchar(max)), N'{}'), N'$.en')", true)]
    [InlineData("JSON_VALUE(x.[NameL10n], N'$.en')", true)]
    [InlineData("JSON_VALUE([x].[NameL10n], N'$.en')", true)]
    [InlineData("json_value(x.NameL10n, N'$.en')", true)]
    [InlineData("OPENJSON (x.NameL10n)", true)]
    [InlineData("JSON_VALUE(CASE WHEN ISJSON(x.NameL10n) = 1 THEN y.NameL10n END, N'$.en')", true)]
    [InlineData("JSON_VALUE(CASE WHEN ISJSON(x.Code) = 1 THEN x.NameL10n END, N'$.en')", true)]
    [InlineData("JSON_VALUE(CASE WHEN ISJSON(x.NameL10n) = 1 THEN x.NameL10n END, N'$.en')", false)]
    [InlineData("OPENJSON(CASE WHEN ISJSON(x.NameL10n) = 1 THEN x.NameL10n ELSE N'{}' END)", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F248")]
    public void The_guard_sees_every_form_of_a_name_read_without_the_question(string read, bool caught)
        => Assert.Equal(caught, NameRead().IsMatch(read) || OtherTextRead().IsMatch(read));

    /// <param name="head">The head of a batch.</param>
    [Theory]
    [InlineData("CREATE OR ALTER VIEW rpt.v_X")]
    [InlineData("CREATE VIEW [rpt].[v_X]")]
    [InlineData("create  view rpt.v_X")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F248")]
    public void The_guard_knows_a_view_however_it_is_written(string head) => Assert.Matches(View(), "\n" + head + "\nAS SELECT 1 AS X");

    /// <summary>
    /// The views and the calculation open the values of a stream row without a question, because one place writes them, with a JSON writer. A second
    /// writer has to do the same, or the views have to ask.
    /// </summary>
    /// <remarks>Mutation: a second <c>new CalcSubjectRowWrite(</c>, or a script that updates <c>calc.CalcSubjectSourceRow</c> - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F248")]
    public void The_values_of_a_stream_row_have_one_writer()
    {
        var separator = Path.DirectorySeparatorChar;
        var writers = Directory.EnumerateDirectories(Path.Combine(SourceTree.Root, "src"))
            .Where(d => Path.GetFileName(d) != "Ecr.Web")
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".sql", StringComparison.Ordinal) || (f.EndsWith(".cs", StringComparison.Ordinal) && !f.EndsWith(".Designer.cs", StringComparison.Ordinal)))
            .Where(f => !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
            .SelectMany(f => RowWriter().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value}"))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["CalcSubjectSyncHandler.cs: new CalcSubjectRowWrite(", "CalcSubjectSyncStore.cs: new CalcSubjectSourceRow("], writers);
    }

    private static List<(string File, string Text)> Scripts()
        => [.. Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Sql"), "*.sql")
            .Order(StringComparer.Ordinal)
            .Select(f => (Path.GetFileName(f), Comment().Replace(File.ReadAllText(f).Replace("\r\n", "\n", StringComparison.Ordinal), string.Empty)))];

    /// <summary>The question and the read are of the same text.</summary>
    [GeneratedRegex(@"\b(?:JSON_VALUE|JSON_QUERY|OPENJSON)\(\s*CASE WHEN ISJSON\(([\w.]+)\) = 1 THEN \1 (?:ELSE N'\{\}' )?END")]
    private static partial Regex GuardedRead();

    /// <summary>A name read as it is, also in brackets, in lower case or inside a function (<c>CAST</c>, <c>COALESCE</c>).</summary>
    [GeneratedRegex(@"\b(?:JSON_VALUE|JSON_QUERY|OPENJSON)\s*\(\s*(?:\w+\s*\(\s*)*[\w.\[\]]*L10n\b", RegexOptions.IgnoreCase)]
    private static partial Regex NameRead();

    /// <summary>One text is asked and another one is read.</summary>
    [GeneratedRegex(@"\b(?:JSON_VALUE|JSON_QUERY|OPENJSON)\s*\(\s*CASE\s+WHEN\s+ISJSON\s*\(([^()]+)\)\s*=\s*1\s+THEN(?>\s+)(?!(?:JSON_QUERY\()?\1[\s,)])", RegexOptions.IgnoreCase)]
    private static partial Regex OtherTextRead();

    [GeneratedRegex(@"\b(?:JSON_VALUE|JSON_QUERY|OPENJSON)\s*\(\s*([^,()]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Read();

    [GeneratedRegex(@"^\s*CREATE\s+(?:OR\s+ALTER\s+)?VIEW\s+([\w.\[\]]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex View();

    [GeneratedRegex(@"\bnew CalcSubject(?:RowWrite|SourceRow)\(|\b(?:INSERT(?:\s+INTO)?|UPDATE|MERGE(?:\s+INTO)?)\s+\[?calc\]?\.\[?CalcSubjectSourceRow\b", RegexOptions.IgnoreCase)]
    private static partial Regex RowWriter();

    [GeneratedRegex(@"^GO[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex Batch();

    [GeneratedRegex(@"--[^\n]*")]
    private static partial Regex Comment();
}

using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A read that feeds a calculation, a check, a publication or an export is complete, or it refuses with the name and
/// the number; a list on a screen says that it shows a part. A constant limit that nobody hears about is a silent cut.
/// </summary>
/// <remarks>
/// Found: <c>Take</c> and <c>TOP</c> with a constant or a number above two, a row number compared with a constant, and a
/// loop that stops at a constant although there is more to read (depth, hops, scanned rows). Accepted without a row in the
/// list: <c>limit + 1</c>, the form that lets the reader see the cut.
/// Not found: a limit passed as a parameter or kept in a local variable, and a depth checked with <c>if</c>.
/// The list only shrinks: a new limit is red, a removed one is printed.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class SilentReadLimitTests(ITestOutputHelper output)
{
    private const string BaselineRelative = "tests/Ecr.Architecture.Tests/Baselines/silent-read-limits.txt";

    private static readonly string[] Groups =
        ["calculation", "publication", "rights", "export", "check", "screen", "told", "bounded", "batch"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_constant_read_limit_is_in_the_reviewed_list()
    {
        var reviewed = Reviewed().ToDictionary(r => (r.File, r.Limit), r => r.Count);
        var current = Sources()
            .SelectMany(s => Scan(s.Text, s.IsSql).Select(l => (s.Path, l.Limit, l.Line)))
            .GroupBy(l => (File: l.Path, l.Limit))
            .ToDictionary(g => g.Key, g => g.Select(l => l.Line).ToList());

        var grown = current
            .Where(c => c.Value.Count > reviewed.GetValueOrDefault(c.Key))
            .OrderBy(c => c.Key.File, StringComparer.Ordinal)
            .Select(c => $"  {c.Key.File}: {c.Key.Limit} at lines {string.Join(", ", c.Value)}"
                         + $" ({c.Value.Count}, reviewed {reviewed.GetValueOrDefault(c.Key)})")
            .ToList();

        var shrunk = reviewed
            .Where(r => (current.TryGetValue(r.Key, out var lines) ? lines.Count : 0) < r.Value)
            .Select(r => $"  {r.Key.File}|{r.Key.Limit}: {(current.TryGetValue(r.Key, out var lines) ? lines.Count : 0)}")
            .ToList();
        if (shrunk.Count > 0)
        {
            output.WriteLine($"The list can shrink ({BaselineRelative}):\n{string.Join("\n", shrunk)}");
        }

        Assert.NotEmpty(current);
        Assert.True(
            grown.Count == 0,
            "A new constant read limit. Read everything, or read \"limit + 1\" and refuse with the name and the number"
            + " (a list on a screen: say that it shows a part). Only a limit that cannot be reached or a batch that goes on"
            + $" belongs in {BaselineRelative}, with its reason:\n{string.Join("\n", grown)}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_row_of_the_list_has_a_group_and_a_reason()
    {
        var rows = Reviewed();

        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Contains(r.Group, Groups));
        Assert.All(rows, r => Assert.True(r.Reason.Length > 10, $"{r.File}|{r.Limit}: no reason"));
        Assert.All(rows, r => Assert.True(r.Count > 0, $"{r.File}|{r.Limit}: count {r.Count}"));
        Assert.Empty(rows.GroupBy(r => (r.File, r.Limit)).Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("rows.Take(MaxRows).ToListAsync(ct);", "Take(MaxRows)")]
    [InlineData("rows.Take(Store.MaxRows * 10).ToListAsync(ct);", "Take(Store.MaxRows * 10)")]
    [InlineData("rows.Take(20_000).ToListAsync(ct);", "Take(20_000)")]
    [InlineData("rows\n    .Take(\n        MaxRows)\n    .ToListAsync(ct);", "Take(MaxRows)")]
    [InlineData("rows.Take(MaxRows * Math.Max(1, ids.Count)).ToList();", "Take(MaxRows * Math.Max(1, ids.Count))")]
    [InlineData("SELECT TOP ({MaxRows}) Id FROM t", "TOP(MaxRows)")]
    [InlineData("SELECT TOP ({{MaxRows}}) Id FROM t", "TOP(MaxRows)")]
    [InlineData("SELECT TOP (500) Id FROM t", "TOP(500)")]
    [InlineData("WHERE Rn <= {MaxCells}", "Rn<=MaxCells")]
    [InlineData("for (var hop = 0; hop < MaxHops && next.Count > 0; hop++)\n{", "loop<MaxHops")]
    [InlineData("while (rows.Count < MaxRows && await reader.ReadAsync(ct).ConfigureAwait(false))\n{", "loop<MaxRows")]
    public void The_scan_finds_a_constant_limit(string code, string expected)
        => Assert.Equal(expected, Assert.Single(Scan(code, isSql: false)).Limit);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("rows.Take(MaxRows + 1).ToListAsync(ct);")]
    [InlineData("SELECT TOP ({MaxRows + 1}) Id FROM t")]
    [InlineData("rows.Take(1).ToListAsync(ct);")]
    [InlineData("rows.Take(2).ToListAsync(ct);")]
    [InlineData("rows.Take(page.Limit).ToList();")]
    [InlineData("rows.Take(ids.Count).ToList();")]
    [InlineData("SELECT TOP (@take) Id FROM t")]
    [InlineData("SELECT TOP (1) Id FROM t")]
    [InlineData("// rows.Take(MaxRows)")]
    [InlineData("/// <c>SELECT TOP (500)</c>")]
    [InlineData("var x = 1; // was .Take(MaxRows)")]
    [InlineData("for (var i = 0; i < 12; i++)\n{")]
    public void The_scan_leaves_other_code_alone(string code)
        => Assert.Empty(Scan(code, isSql: false));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_scan_reads_sql_files_and_names_the_line()
    {
        var found = Assert.Single(Scan("-- TOP (900)\nSELECT 1;\nSELECT TOP (700) Id FROM t; -- TOP (800)", isSql: true));

        Assert.Equal(("TOP(700)", 3), found);
    }

    private static List<ReviewedLimit> Reviewed()
        => [.. File.ReadAllLines(Path.Combine(SourceTree.Root, BaselineRelative.Replace('/', Path.DirectorySeparatorChar)))
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split('|'))
            .Select(p => new ReviewedLimit(p[0], p[1], p[2], int.Parse(p[3], CultureInfo.InvariantCulture), p[4]))];

    private static IEnumerable<(string Path, string Text, bool IsSql)> Sources()
    {
        foreach (var file in SourceTree.Production())
        {
            yield return (file.Path, file.Text, false);
        }

        foreach (var path in SourceTree.Walk(Path.Combine(SourceTree.Root, "src")))
        {
            if (path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                yield return (Path.GetRelativePath(SourceTree.Root, path).Replace('\\', '/'), File.ReadAllText(path), true);
            }
        }
    }

    private static List<(string Limit, int Line)> Scan(string source, bool isSql)
    {
        var found = new List<(string Limit, int Line)>();
        var text = WithoutComments(source.Replace("\r\n", "\n", StringComparison.Ordinal), isSql);

        if (isSql)
        {
            found.AddRange(SqlTop().Matches(text)
                .Where(m => IsConstant(m.Groups[1].Value))
                .Select(m => ($"TOP({m.Groups[1].Value})", LineOf(text, m.Index))));
            return found;
        }

        foreach (Match take in TakeCall().Matches(text))
        {
            var limit = Argument(text, take.Index + take.Length - 1);
            if (!limit.EndsWith("+ 1", StringComparison.Ordinal) && IsConstant(limit))
            {
                found.Add(($"Take({limit})", LineOf(text, take.Index)));
            }
        }

        found.AddRange(TextTop().Matches(text)
            .Where(m => !m.Groups[2].Success && IsConstant(m.Groups[1].Value))
            .Select(m => ($"TOP({m.Groups[1].Value})", LineOf(text, m.Index))));
        found.AddRange(RowNumber().Matches(text).Select(m => ($"Rn<={m.Groups[1].Value}", LineOf(text, m.Index))));

        foreach (Match loop in Loop().Matches(text))
        {
            var condition = loop.Groups[1].Value;
            if (condition.Contains("&&", StringComparison.Ordinal))
            {
                found.AddRange(LoopBound().Matches(condition)
                    .Where(b => IsConstant(b.Groups[1].Value))
                    .Select(b => ($"loop<{b.Groups[1].Value}", LineOf(text, loop.Index))));
            }
        }

        return found;
    }

    /// <summary>Comments become empty text; the line numbers stay.</summary>
    private static string WithoutComments(string text, bool isSql)
        => string.Join('\n', text.Split('\n').Select(line =>
        {
            var start = line.TrimStart();
            if (isSql)
            {
                var dash = line.IndexOf("--", StringComparison.Ordinal);
                return dash < 0 ? line : line[..dash];
            }

            if (start.StartsWith("//", StringComparison.Ordinal) || start.StartsWith('*')
                || start.StartsWith("/*", StringComparison.Ordinal))
            {
                return string.Empty;
            }

            // Two slashes inside a string (an address) are not a comment: an odd number of quotes stands before them.
            var comment = TrailingComment().Match(line);
            return comment.Success && line[..comment.Index].Count(c => c == '"') % 2 == 0 ? line[..comment.Index] : line;
        }));

    /// <summary>The text between the bracket at <paramref name="open"/> and its pair, on one line.</summary>
    private static string Argument(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            depth += text[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth == 0)
            {
                return Whitespace().Replace(text[(open + 1)..i].Trim(), " ");
            }
        }

        return string.Empty;
    }

    /// <summary>A constant by its name (every part starts with a capital, no call) or a number above two.</summary>
    private static bool IsConstant(string expression)
        => ConstantName().IsMatch(expression)
           || Number().Matches(expression).Any(m => long.Parse(
               m.Value.Replace("_", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture) > 2);

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    [GeneratedRegex(@"\.Take\(")]
    private static partial Regex TakeCall();

    [GeneratedRegex(@"\bTOP\s*\(\s*(\d+)\s*\)")]
    private static partial Regex SqlTop();

    [GeneratedRegex(@"\bTOP\s*\(\s*(?:\{+)?\s*([A-Za-z_]\w*(?:\.\w+)*|\d+)\s*(\+ 1)?")]
    private static partial Regex TextTop();

    [GeneratedRegex(@"\bRn\s*<=\s*\{+(\w+)\}+")]
    private static partial Regex RowNumber();

    [GeneratedRegex(@"\b(?:for|while) \(([^\n]*)\)[ \t]*(?:\n|\{|$)")]
    private static partial Regex Loop();

    [GeneratedRegex(@"<=?\s*((?:[A-Z]\w*\.)*[A-Z]\w*|\d+)(?![\w.(])")]
    private static partial Regex LoopBound();

    [GeneratedRegex(@"(?<![\w.])(?:[A-Z]\w*\.)*[A-Z]\w*(?![\w.(<])")]
    private static partial Regex ConstantName();

    [GeneratedRegex(@"(?<![\w.])\d[\d_]*(?![\w.])")]
    private static partial Regex Number();

    [GeneratedRegex(@"(?<![:""/\w])//(?!/).*$")]
    private static partial Regex TrailingComment();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private sealed record ReviewedLimit(string Group, string File, string Limit, int Count, string Reason);
}

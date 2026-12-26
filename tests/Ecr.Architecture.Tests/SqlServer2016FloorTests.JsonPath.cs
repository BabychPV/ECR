using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>The path of a JSON function is a string literal: an expression or a variable is allowed from SQL Server 2017 on (error 13610).</summary>
public sealed partial class SqlServer2016FloorTests
{
    /// <summary>
    /// Places that still give a variable: batch 22; SQL Server 2016 by the documentation, not run there. The count is exact: a new place is
    /// red, and so is a repaired one that is still listed.
    /// </summary>
    private static readonly Dictionary<string, int> KnownVariablePaths = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Jobs/DbJobQueue.cs: JSON_QUERY path @mergePath"] = 2,
        ["src/Ecr.Infrastructure/Jobs/DbJobQueue.cs: JSON_MODIFY path @mergePath"] = 1,
        ["src/Ecr.Infrastructure/Jobs/DbJobQueue.cs: JSON_VALUE path @sincePath"] = 2,
        ["src/Ecr.Infrastructure/Jobs/DbJobQueue.cs: JSON_MODIFY path @sincePath"] = 5,
        ["src/Ecr.Infrastructure/Jobs/DbJobQueue.cs: JSON_VALUE path @requeuedPath"] = 1,
        ["src/Ecr.Infrastructure/Jobs/DbJobQueue.cs: JSON_MODIFY path @requeuedPath"] = 1,
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "D-101")]
    public void The_path_of_a_JSON_function_is_a_literal()
    {
        var calls = 0;
        var found = new List<(string Key, int Line)>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src"), "*.*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(SourceTree.Root, path).Replace('\\', '/');
            var isSql = path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);
            if ((!isSql && !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                || relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal)
                || relative.Contains("/node_modules/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var (function, argument, line) in JsonPaths(File.ReadAllLines(path), isSql))
            {
                calls++;
                if (!IsLiteralPath(argument))
                {
                    found.Add(($"{relative}: {function} path {SpaceRegex().Replace(argument, " ")}", line));
                }
            }
        }

        Assert.True(calls >= 100, $"Only {calls} JSON paths found under src: does the search still read the scripts?");
        var wrong = found.GroupBy(f => f.Key, StringComparer.Ordinal)
            .Where(g => g.Count() > KnownVariablePaths.GetValueOrDefault(g.Key))
            .Select(g => $"{g.Key} (lines {string.Join(", ", g.Select(f => f.Line))})")
            .Concat(KnownVariablePaths
                .Where(k => found.Count(f => f.Key == k.Key) < k.Value)
                .Select(k => $"{k.Key}: listed {k.Value} times, found {found.Count(f => f.Key == k.Key)}: take the repaired place off the list"));
        Assert.Empty(wrong.Order(StringComparer.Ordinal));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("SELECT JSON_VALUE(@j, N'$.a')", true)]
    [InlineData("SELECT JSON_VALUE(COALESCE(@j, N'{}'), 'strict $.\"a b\"')", true)]
    [InlineData("SET @j = JSON_MODIFY(@j, N'append $.a', @v)", true)]
    [InlineData("SELECT 1 FROM OPENJSON(@j, N'$.a') AS k", true)]
    [InlineData("SET @sql = N'SELECT JSON_VALUE(c.J, N''$.a'')'", true)]
    [InlineData("SET @sql = N'SELECT JSON_VALUE(c.J, N''$.\"' + @lang + N'\"'')'", true)] // the generated text has a finished literal
    [InlineData("SELECT JSON_VALUE(@j, @path)", false)]
    [InlineData("SELECT JSON_VALUE(@j, CONCAT(N'$[', @n, N'].a'))", false)]
    [InlineData("SELECT JSON_QUERY(@j, N'$.' + @name)", false)]
    [InlineData("SELECT 1 FROM openjson (@j, @path) AS k", false)]
    [InlineData("SET @j = JSON_MODIFY(@j, @path, NULL)", false)]
    [InlineData("SET @sql = N'SELECT JSON_VALUE(c.J, N''$.'' + @p)'", false)]
    public void The_guard_tells_a_literal_path_from_an_expression(string line, bool literal)
        => Assert.Equal(literal, IsLiteralPath(Assert.Single(JsonPaths([line], isSql: true)).Argument));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_guard_reads_calls_over_lines_and_joined_strings_and_no_comments()
    {
        Assert.False(IsLiteralPath(Assert.Single(JsonPaths(["SELECT JSON_VALUE(", "  @j, -- what it's from", "  @path)"], isSql: true)).Argument));
        Assert.Empty(JsonPaths(["-- JSON_VALUE(@j, @path)", "SELECT 1 FROM OPENJSON(@j) AS k"], isSql: true));
        Assert.True(IsLiteralPath(Assert.Single(JsonPaths(["var a = \"JSON_VALUE(J, \"", "    + $\"'$.{Name}')\";"], isSql: false)).Argument));
        Assert.Empty(JsonPaths(["// JSON_VALUE(J, @path)"], isSql: false));
    }

    /// <summary>The path argument of every call that has one, and the line of the call.</summary>
    private static IEnumerable<(string Function, string Argument, int Line)> JsonPaths(string[] lines, bool isSql)
    {
        var text = string.Join('\n', lines.Select(l => StripSqlComment(isSql ? l : StripCsComment(l))));
        foreach (Match call in JsonCallRegex().Matches(text))
        {
            var arguments = Arguments(text[(call.Index + call.Length)..Math.Min(text.Length, call.Index + 4000)], isSql);
            if (arguments.Count > 1)
            {
                yield return (call.Groups[1].Value.ToUpperInvariant(), arguments[1].Trim(), text.AsSpan(0, call.Index).Count('\n') + 1);
            }
        }
    }

    /// <summary>The arguments up to the closing bracket. In C# the pieces of a string joined with + are one text.</summary>
    private static List<string> Arguments(string text, bool isSql)
    {
        if (!isSql)
        {
            text = JoinedStringsRegex().Replace(text, string.Empty);
        }

        List<string> arguments = [];
        var (start, depth, quoted) = (0, 0, false);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                quoted = !quoted;
            }
            else if (quoted)
            {
                continue;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth-- == 0)
            {
                arguments.Add(text[start..i]);
                break;
            }
            else if (c == ',' && depth == 0)
            {
                arguments.Add(text[start..i]);
                start = i + 1;
            }
        }

        return arguments;
    }

    /// <summary>One literal; or, in a script that writes SQL (doubled quotes), a text that opens a literal and closes it at the end.</summary>
    private static bool IsLiteralPath(string argument)
        => LiteralRegex().IsMatch(argument) || (WrittenLiteralRegex().IsMatch(argument) && !WrittenExpressionRegex().IsMatch(argument));

    [GeneratedRegex(@"\b(JSON_VALUE|JSON_QUERY|JSON_MODIFY|OPENJSON)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonCallRegex();

    [GeneratedRegex("\"\\s*\\+\\s*[$@]*\"")]
    private static partial Regex JoinedStringsRegex();

    [GeneratedRegex(@"^N?'[^']*'$", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralRegex();

    [GeneratedRegex(@"^N?''[^'].*[^']''$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex WrittenLiteralRegex();

    [GeneratedRegex(@"''\s*\+")]
    private static partial Regex WrittenExpressionRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();
}

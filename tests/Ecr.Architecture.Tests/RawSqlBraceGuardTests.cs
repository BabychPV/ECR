using System.Reflection;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// EF reads raw SQL (<c>ExecuteSqlRaw</c>, <c>SqlQueryRaw</c>, <c>FromSqlRaw</c>) as a format string: a brace that is not a numbered
/// parameter (<c>{0}</c>) or doubled fails the command with a FormatException, whatever its data. On 23.12 such a brace (JSON written
/// in SQL) failed every version migration, and only the database tests saw it.
/// </summary>
/// <remarks>
/// Looks at every SQL text of a file that calls one of the three. A constant that is only used in another file is not seen; such
/// texts are named in <see cref="Shared"/>. In SQL a brace can be written as <c>NCHAR(123)</c> and <c>NCHAR(125)</c>.
/// Mutation: put <c>N'{'</c> into <c>ApprovedBindingSetSql.Translate</c> or into any raw text - red.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class RawSqlBraceGuardTests
{
    /// <summary>Files that hold raw SQL for others, without a raw call of their own.</summary>
    private static readonly string[] Shared = ["src/Ecr.Infrastructure/Persistence/ApprovedBindingSetSql.cs"];

    /// <summary>Texts with a brace that EF never sees.</summary>
    private static readonly Dictionary<string, string> Exceptions = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.cs"] = "Names in braces are replaced before the text goes to EF.",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Raw_sql_has_no_brace_but_numbered_parameters()
    {
        var root = SourceTree.Root;
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var scanned = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (path.Split('/').Any(p => p is "bin" or "obj" or "Migrations" or "node_modules"))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (!RawCall().IsMatch(text) && !Shared.Contains(path, StringComparer.Ordinal))
            {
                continue;
            }

            scanned++;
            if (Braces(text) is { Count: > 0 } lines)
            {
                found[path] = string.Join(", ", lines);
            }
        }

        Assert.True(scanned > 40, $"Only {scanned} files with raw SQL were found: the search is broken.");
        Assert.True(
            found.Keys.All(Exceptions.ContainsKey),
            "EF reads a brace in raw SQL as a parameter. Write NCHAR(123) / NCHAR(125), or double it. Lines:\n"
            + string.Join('\n', found.Where(f => !Exceptions.ContainsKey(f.Key)).Select(f => $"{f.Key}: {f.Value}")));
        Assert.Empty(Exceptions.Keys.Except(found.Keys));
    }

    /// <summary>
    /// The same for the texts as they are ASSEMBLED: a constant put together from pieces of other files (the stages of the version
    /// migration are) carries the braces of every piece.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Assembled_constants_have_no_brace_either()
    {
        var root = SourceTree.Root;
        var callers = Directory.EnumerateFiles(Path.Combine(root, "src", "Ecr.Infrastructure"), "*.cs", SearchOption.AllDirectories)
            .Where(f => RawCall().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetFileName(f).Split('.')[0])
            .ToHashSet(StringComparer.Ordinal);
        callers.Add(nameof(Ecr.Infrastructure.Persistence.ApprovedBindingSetSql));
        callers.ExceptWith(Exceptions.Keys.Select(k => Path.GetFileName(k).Split('.')[0]));

        var constants = typeof(Ecr.Infrastructure.Persistence.EcrDbContext).Assembly.GetTypes()
            .Where(t => callers.Contains(t.Name))
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (Name: $"{f.DeclaringType!.Name}.{f.Name}", Text: (string)f.GetRawConstantValue()!))
            .Where(c => Sql().IsMatch(c.Text))
            .ToList();

        // The step of the version migration that failed is one of them, with the statement of the approved bindings inside.
        Assert.Contains(constants, c => c.Name.EndsWith(".WorkflowSql", StringComparison.Ordinal) && c.Text.Contains("@frzItem", StringComparison.Ordinal));
        Assert.Empty(constants
            .Where(c => Allowed().Replace(c.Text, string.Empty) is var rest && (rest.Contains('{') || rest.Contains('}')))
            .Select(c => c.Name));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData("var q = \"\"\"\n    SELECT N'{' + x FROM t\n    \"\"\";", 1)]
    [InlineData("var q = \"DELETE FROM t WHERE a = N'{}'\";", 1)]
    [InlineData("var q = \"SELECT {0} FROM t\";", 0)]
    [InlineData("var q = \"SELECT N'{{}}' FROM t\";", 0)]
    [InlineData("var q = $\"SELECT 1 FROM {table}\";", 0)]
    [InlineData("var q = $\"SELECT N'{{' FROM {table}\";", 1)]
    [InlineData("var name = \"{notSql}\";", 0)]
    public void The_search_sees_what_ef_would_refuse(string code, int texts) => Assert.Equal(texts, Braces(code).Count);

    /// <summary>Lines of the SQL texts EF could not format.</summary>
    private static List<int> Braces(string code)
    {
        var lines = new List<int>();
        foreach (Match literal in Literal().Matches(code))
        {
            var sql = literal.Groups["raw"].Success ? literal.Groups["raw"].Value : literal.Groups["plain"].Value;
            if (!Sql().IsMatch(sql))
            {
                continue;
            }

            // In an interpolated text a doubled brace becomes ONE brace of the SQL; the rest are holes of C#.
            var bad = literal.Groups["dollar"].Value.Length switch
            {
                0 => Allowed().Replace(sql, string.Empty) is var rest && (rest.Contains('{') || rest.Contains('}')),
                1 => sql.Contains("{{", StringComparison.Ordinal) || sql.Contains("}}", StringComparison.Ordinal),
                _ => false,
            };
            if (bad)
            {
                lines.Add(code.AsSpan(0, literal.Index).Count('\n') + 1);
            }
        }

        return lines;
    }

    [GeneratedRegex(@"\.(?:ExecuteSqlRaw(?:Async)?|SqlQueryRaw(?:<[^>]*>)?|FromSqlRaw)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex RawCall();

    [GeneratedRegex(
        @"(?<dollar>\$*)(?<quotes>""{3,})(?<raw>.*?)\k<quotes>|(?<dollar>\$?)""(?<plain>(?:[^""\\\n]|\\.)*)""",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex Literal();

    [GeneratedRegex(@"\b(?:SELECT|INSERT|UPDATE|DELETE|DECLARE|MERGE|EXEC|FROM|JOIN|WHERE)\b", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex Sql();

    [GeneratedRegex(@"\{\{|\}\}|\{\d+\}", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex Allowed();
}

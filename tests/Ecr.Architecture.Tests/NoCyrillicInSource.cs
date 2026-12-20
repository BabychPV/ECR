using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Ratchet guard: Cyrillic text in source code never grows (human rule 19.12, permanent).
/// User-visible text lives only in UiString keys (en/ru/kz) seeded from
/// Sql/seed/features/*.sql; logs, exception messages and comments are English.
/// </summary>
/// <remarks>
/// Scope: src/**/*.cs and src/Ecr.Web/src/**/*.{ts,tsx}. Not scanned (explicit list):
/// generated files (schema.d.ts, *.Designer.cs, *.snapshot.json, *.g.cs), bin/obj/node_modules,
/// and client test files (*.test.ts(x), src/test/**) that carry test data strings.
/// The seed SQL files are outside the scan scope by construction.
/// Baseline: Baselines/no-cyrillic-baseline.json, "path|kind" -> number of lines with Cyrillic.
/// Kinds: comment, log, exception, literal (other string literal), text (Cyrillic in code/JSX text).
/// Regenerate: ECR_NO_CYRILLIC_WRITE=1 dotnet test --filter NoCyrillicInSource.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed class NoCyrillicInSource(ITestOutputHelper output)
{
    private const string BaselineRelative = "tests/Ecr.Architecture.Tests/Baselines/no-cyrillic-baseline.json";

    private static readonly Regex LogContext = new(
        @"LoggerMessage|\bLog(Trace|Debug|Information|Warning|Error|Critical)\b|\.Log\(|console\.(log|warn|error|info|debug)",
        RegexOptions.Compiled);

    private static readonly Regex ExceptionContext = new(
        @"Exception\(|\bthrow\b|new Error\(|\bError\(",
        RegexOptions.Compiled);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Cyrillic_in_source_does_not_grow_beyond_the_baseline()
    {
        var root = SolutionRoot();
        var current = Scan(root);
        var baselinePath = Path.Combine(root, BaselineRelative.Replace('/', Path.DirectorySeparatorChar));

        if (Environment.GetEnvironmentVariable("ECR_NO_CYRILLIC_WRITE") == "1")
        {
            File.WriteAllText(baselinePath, Serialize(current), new UTF8Encoding(false));
            return;
        }

        var baseline = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(baselinePath)) ?? [];

        var grown = current
            .Where(kv => kv.Value > baseline.GetValueOrDefault(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"  \"{kv.Key}\": {kv.Value},   (baseline {baseline.GetValueOrDefault(kv.Key)}) - translate to English or move to a UiString key")
            .ToList();

        var shrunk = baseline
            .Where(kv => current.GetValueOrDefault(kv.Key) < kv.Value)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => current.TryGetValue(kv.Key, out var now)
                ? $"  \"{kv.Key}\": {now},"
                : $"  remove \"{kv.Key}\"")
            .ToList();

        if (shrunk.Count > 0)
        {
            output.WriteLine("Baseline can shrink - update these lines in " + BaselineRelative
                + " (or run with ECR_NO_CYRILLIC_WRITE=1):\n" + string.Join("\n", shrunk));
        }

        Assert.True(
            grown.Count == 0,
            "Cyrillic grew in source (path|kind -> lines). User text goes through UiString keys; logs, exceptions, comments are English.\n"
            + string.Join("\n", grown));
    }

    private static SortedDictionary<string, int> Scan(string root)
    {
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var src = Path.Combine(root, "src");

        foreach (var file in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            var cs = ext == ".cs";
            var ts = ext is ".ts" or ".tsx";

            if (!cs && !ts)
            {
                continue;
            }

            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');

            if (Skip(rel, cs))
            {
                continue;
            }

            var text = File.ReadAllText(file);

            if (!text.Any(IsCyr))
            {
                continue;
            }

            foreach (var (kind, lines) in Classify(text, ts))
            {
                result[$"{rel}|{kind}"] = lines;
            }
        }

        return result;
    }

    private static bool Skip(string rel, bool cs)
    {
        if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal) || rel.Contains("/node_modules/", StringComparison.Ordinal))
        {
            return true;
        }

        if (cs)
        {
            return rel.EndsWith(".Designer.cs", StringComparison.Ordinal) || rel.EndsWith(".g.cs", StringComparison.Ordinal) || rel.EndsWith(".generated.cs", StringComparison.Ordinal);
        }

        return rel.StartsWith("src/Ecr.Web/dist/", StringComparison.Ordinal)
            || !rel.StartsWith("src/Ecr.Web/src/", StringComparison.Ordinal)
            || rel.EndsWith(".d.ts", StringComparison.Ordinal)
            || rel.EndsWith(".test.ts", StringComparison.Ordinal) || rel.EndsWith(".test.tsx", StringComparison.Ordinal)
            || rel.StartsWith("src/Ecr.Web/src/test/", StringComparison.Ordinal);
    }

    private static bool IsCyr(char c) => c is >= 'Ѐ' and <= 'ԯ';

    /// <summary>Single pass lexer: counts lines with Cyrillic per kind.</summary>
    private static Dictionary<string, int> Classify(string t, bool ts)
    {
        var sets = new Dictionary<string, HashSet<int>>();
        var lineStarts = new List<int> { 0 };

        for (var k = 0; k < t.Length; k++)
        {
            if (t[k] == '\n')
            {
                lineStarts.Add(k + 1);
            }
        }

        int LineOf(int pos)
        {
            var idx = lineStarts.BinarySearch(pos);
            return idx >= 0 ? idx : ~idx - 1;
        }

        string Context(int pos)
        {
            var l = LineOf(pos);
            var from = lineStarts[Math.Max(0, l - 1)];
            return t[from..Math.Min(t.Length, pos)];
        }

        void Mark(string kind, int from, int to)
        {
            for (var p = from; p < to; p++)
            {
                if (IsCyr(t[p]))
                {
                    if (!sets.TryGetValue(kind, out var s))
                    {
                        sets[kind] = s = [];
                    }

                    s.Add(LineOf(p));
                }
            }
        }

        string StringKind(int start)
        {
            var ctx = Context(start);
            return LogContext.IsMatch(ctx) ? "log" : ExceptionContext.IsMatch(ctx) ? "exception" : "literal";
        }

        var i = 0;

        while (i < t.Length)
        {
            var c = t[i];

            if (c == '/' && i + 1 < t.Length && t[i + 1] == '/')
            {
                var e = t.IndexOf('\n', i);
                e = e < 0 ? t.Length : e;
                Mark("comment", i, e);
                i = e;
            }
            else if (c == '/' && i + 1 < t.Length && t[i + 1] == '*')
            {
                var e = t.IndexOf("*/", i + 2, StringComparison.Ordinal);
                e = e < 0 ? t.Length : e + 2;
                Mark("comment", i, e);
                i = e;
            }
            else if (!ts && c == '"' && i + 2 < t.Length && t[i + 1] == '"' && t[i + 2] == '"')
            {
                var q = 3;

                while (i + q < t.Length && t[i + q] == '"')
                {
                    q++;
                }

                var e = t.IndexOf(new string('"', q), i + q, StringComparison.Ordinal);
                e = e < 0 ? t.Length : e + q;
                Mark(StringKind(i), i, e);
                i = e;
            }
            else if (c == '"' || c == '\'' || (ts && c == '`'))
            {
                var verbatim = !ts && c == '"' && i > 0 && (t[i - 1] == '@' || (i > 1 && t[i - 1] == '$' && t[i - 2] == '@'));

                if (!ts && c == '\'')
                {
                    // char literal: skip, never carries user text worth counting as string
                    var e2 = i + 1;

                    while (e2 < t.Length && t[e2] != '\'' && t[e2] != '\n')
                    {
                        e2 += t[e2] == '\\' ? 2 : 1;
                    }

                    Mark("literal", i, Math.Min(e2 + 1, t.Length));
                    i = Math.Min(e2 + 1, t.Length);
                    continue;
                }

                var j = i + 1;

                while (j < t.Length)
                {
                    if (verbatim && t[j] == '"')
                    {
                        if (j + 1 < t.Length && t[j + 1] == '"') { j += 2; continue; }

                        break;
                    }

                    if (!verbatim && t[j] == '\\') { j += 2; continue; }

                    if (t[j] == c) { break; }

                    if (!verbatim && c != '`' && t[j] == '\n') { break; }

                    j++;
                }

                j = Math.Min(j + 1, t.Length);
                Mark(StringKind(i), i, j);
                i = j;
            }
            else
            {
                if (IsCyr(c))
                {
                    Mark("text", i, i + 1);
                }

                i++;
            }
        }

        return sets.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
    }

    private static string Serialize(SortedDictionary<string, int> map)
    {
        var sb = new StringBuilder("{\n");
        var n = 0;

        foreach (var (k, v) in map)
        {
            sb.Append("  ").Append(JsonSerializer.Serialize(k)).Append(": ").Append(v)
              .Append(++n < map.Count ? ",\n" : "\n");
        }

        return sb.Append("}\n").ToString();
    }

    private static string SolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln not found.");
    }
}

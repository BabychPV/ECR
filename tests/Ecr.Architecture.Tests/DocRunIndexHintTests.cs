using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A hint that names the columns of <c>IX_CalculationResult_DocRun</c> names them in the order of its key. In another order the server refuses the statement
/// when it runs, not when it is built or deployed, so a changed key and a hint left behind meet only at the customer.
/// </summary>
public sealed class DocRunIndexHintTests
{
    private const string Index = "IX_CalculationResult_DocRun";

    private static readonly string[] Folders = ["src", "tests"];

    private static readonly Regex Hint = new($@"FORCESEEK\s*\(\s*{Index}\s*\(([^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Built = new(
        $@"CREATE\s+NONCLUSTERED\s+INDEX\s+{Index}\s+ON\s+calc\.CalculationResult\s*\(([^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_hint_names_the_columns_in_the_order_of_the_key()
    {
        var script = File.ReadAllText(Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Sql", "07-partition-tables.sql"));
        var keys = Built.Matches(script).Select(m => Columns(m.Groups[1].Value)).ToList();
        Assert.Equal(2, keys.Count);   // made when missing, rebuilt when its key is another
        Assert.Equal(keys[0], keys[1]);

        var hints = 0;
        var wrong = new List<string>();
        foreach (var path in Folders.SelectMany(d => Directory.EnumerateFiles(Path.Combine(SourceTree.Root, d), "*.*", SearchOption.AllDirectories))
                     .Where(p => Path.GetExtension(p) is ".cs" or ".sql"))
        {
            var relative = Path.GetRelativePath(SourceTree.Root, path).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)
                || relative.Contains("/node_modules/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match hint in Hint.Matches(File.ReadAllText(path)))
            {
                hints++;
                var named = Columns(hint.Groups[1].Value);
                if (!named.SequenceEqual(keys[0].Take(named.Count), StringComparer.Ordinal))
                {
                    wrong.Add($"{relative}: {string.Join(", ", named)}");
                }
            }
        }

        Assert.True(hints > 0, "no hint was found: the search itself is out of date");
        Assert.True(wrong.Count == 0, $"the key is {string.Join(", ", keys[0])}:{Environment.NewLine}{string.Join(Environment.NewLine, wrong)}");
    }

    /// <summary>
    /// The script of the version before looks only at the last two columns of the key and would leave the new index as it is, so the way back takes it away first.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_way_back_takes_the_index_away_before_the_old_script_runs()
    {
        var runbook = File.ReadAllText(Path.Combine(SourceTree.Root, "docs", "admin", "operations-runbook.md"));
        var section = runbook[runbook.IndexOf("### 9.1.", StringComparison.Ordinal)..runbook.IndexOf("## 10.", StringComparison.Ordinal)];
        var drop = section.IndexOf($"DROP INDEX IF EXISTS {Index} ON calc.CalculationResult;", StringComparison.Ordinal);
        var deploy = section.IndexOf("4. Видаліть поточну версію", StringComparison.Ordinal);

        Assert.True(drop >= 0 && deploy > drop, $"drop at {drop}, the deployment of the version before at {deploy}");
    }

    private static List<string> Columns(string list) => [.. list.Split(',').Select(c => c.Trim(' ', '\r', '\n', '\t', '[', ']'))];
}

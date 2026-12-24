// tests/Ecr.Architecture.Tests/MonthCodePatternGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The code pattern of month columns is a setting read by <c>MonthColumnCodes</c>. A literal of the default ending (<c>_M01</c>, a regular
/// expression over it) anywhere else is a second, hard-coded answer to "which month and which name does this column hold".
/// </summary>
public sealed partial class MonthCodePatternGuardTests
{
    private static readonly string[] Masks = ["*.cs", "*.ts", "*.tsx"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void No_month_ending_literal_outside_MonthColumnCodes()
    {
        var source = Path.Combine(FindRoot(), "src");

        // The web client is read from its own src: node_modules next to it is large and not ours.
        var files = Directory.EnumerateDirectories(source)
            .Select(project => project.EndsWith("Ecr.Web", StringComparison.Ordinal) ? Path.Combine(project, "src") : project)
            .SelectMany(root => Masks.SelectMany(mask => Directory.EnumerateFiles(root, mask, SearchOption.AllDirectories)))
            .Where(path => !IsSkipped(path.Replace('\\', '/')))
            .ToList();

        var found = files
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line: line.TrimStart(), number: index + 1)))
            .Where(x => !IsComment(x.line) && MonthEnding().IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(source, x.path)}:{x.number} {x.line}")
            .ToList();

        Assert.Contains(files, path => path.EndsWith("scriptCompletion.ts", StringComparison.Ordinal));
        Assert.True(found.Count == 0, "Ask MonthColumnNames instead:\n" + string.Join('\n', found));
    }

    private static bool IsSkipped(string path)
        => path.Contains("/bin/", StringComparison.Ordinal)
           || path.Contains("/obj/", StringComparison.Ordinal)
           || path.Contains("/Migrations/", StringComparison.Ordinal)
           || path.Contains("/__tests__/", StringComparison.Ordinal)
           || path.Contains("/e2e/", StringComparison.Ordinal)
           || path.Contains(".test.", StringComparison.Ordinal)
           || path.EndsWith("/MonthColumnCodes.cs", StringComparison.Ordinal);

    private static bool IsComment(string line)
        => line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('*') || line.StartsWith("/*", StringComparison.Ordinal);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found.");
    }

    // _M01 .. _M12, _M(0[1-9]|1[0-2]), _M[0-9], _M\d
    [GeneratedRegex(@"_M(0[1-9]|1[0-2]|\(0|\[0-9|\\\\?d)")]
    private static partial Regex MonthEnding();
}

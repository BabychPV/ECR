using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// F198: a shadow stream is known by its mark (<c>calc.CalcSubject.ShadowOfId</c>) alone. The ending of a code said it before, in four places
/// that could disagree, and a stream with another name was counted twice in the reports. Nothing in <c>src</c> reads the ending again.
/// </summary>
public sealed partial class ShadowStreamMarkTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public void Nothing_in_src_reads_a_shadow_from_the_ending_of_a_code()
    {
        var src = Path.Combine(SourceTree.Root, "src");
        var files = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".cs" or ".sql" or ".ts" or ".tsx")
            .Where(f => !Path.GetRelativePath(src, f).Split(Path.DirectorySeparatorChar)
                .Any(d => d is "node_modules" or "bin" or "obj" or "dist" or "Migrations" or "__tests__"))
            .ToList();
        Assert.True(files.Count > 1000, $"only {files.Count} files were read");

        // The migration that fills the mark reads the ending once, and it is left out with the other migrations.
        var found = files.Where(f => Ending().IsMatch(File.ReadAllText(f))).Select(f => Path.GetRelativePath(src, f)).Order(StringComparer.Ordinal).ToList();
        Assert.True(found.Count == 0, "Ask CalcSubject.ShadowOfId instead of the ending of the code: " + string.Join(", ", found));
    }

    [GeneratedRegex("""ShadowSuffix|['"`]_PI['"`]""")]
    private static partial Regex Ending();
}

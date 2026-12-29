using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// <c>ReuseSliceContexts(rowsStayAsTheyAre: true)</c> reads the rows of a table once and answers from them until it is disposed. Who
/// creates or removes rows meanwhile would decide on old ones. Therefore every caller that passes the argument is listed here; a new one
/// is red until somebody has made sure that it only reads.
/// </summary>
/// <remarks>Mutation: pass <c>true</c> in <c>IntegrationCellPatcher</c>, which writes - red.</remarks>
public sealed class RowsKeptForOneReadingGuardTests
{
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Documents/GetTableSliceHandler.cs"] = "Opens a table: reads only.",
        ["src/Ecr.Infrastructure/Security/SimulationAwareAccessDecisionService.cs"] = "Hands the argument of its caller on.",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Only_reviewed_readers_keep_the_rows()
    {
        var root = Root();
        var found = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(f => !f.Path.Split('/').Any(p => p is "bin" or "obj" or "node_modules" or "Migrations"))
            .Where(f => Passes.IsMatch(File.ReadAllText(f.File)))
            .Select(f => f.Path)
            .Order(StringComparer.Ordinal);

        Assert.Equal(Reviewed.Keys.Order(StringComparer.Ordinal), found);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("using var x = access.ReuseSliceContexts(rowsStayAsTheyAre: true);", true)]
    [InlineData("using (access?.ReuseSliceContexts(\n    true))", true)]
    [InlineData("using (access?.ReuseSliceContexts())", false)]
    [InlineData("public IDisposable ReuseSliceContexts(bool rowsStayAsTheyAre = false)", false)]
    public void The_search_sees_the_argument(string code, bool passes) => Assert.Equal(passes, Passes.IsMatch(code));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found.");
    }

    // No match limit: it is wall-clock time, so a paused thread fails the guard. NonBacktracking is linear without one.
    private static readonly Regex Passes = new(
        @"\.ReuseSliceContexts\(\s*[^\s)]",
        RegexOptions.NonBacktracking);
}

// tests/Ecr.Architecture.Tests/PublicationOrderGuardTests.cs
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// publish-both-at-once: a template publication takes the row of its version and then the common lock; a methodology publication takes only
/// the common lock. If it also took the row of a template version, the two could wait for each other.
/// </summary>
/// <remarks>Goes by the text of the files named here: a lock taken deeper, in a store, is not seen. That is what the two-session tests are for.</remarks>
public sealed class PublicationOrderGuardTests
{
    private const string Template = "Templates/PublishTemplateVersionHandler.cs";
    private const string Methodology = "Calculations/PublishMethodologyHandler.cs";

    [Fact]
    public void A_methodology_publication_never_takes_a_template_version_row()
    {
        var files = Directory.EnumerateFiles(Path.Combine(Application(), "Calculations", "Scripting"), "*.cs", SearchOption.AllDirectories)
            .Append(Path.Combine(Application(), Methodology))
            .Append(Path.Combine(Application(), "Calculations/PublicationApprovedBindings.cs"))
            .ToList();
        Assert.Contains(files, f => f.EndsWith("ScriptPublishChecks.cs", StringComparison.Ordinal));

        Assert.DoesNotContain(
            files,
            f => Code(f) is var code
                && (code.Contains("LockVersionForUpdateAsync(", StringComparison.Ordinal) || code.Contains("DraftVersionLock", StringComparison.Ordinal)));
    }

    [Fact]
    public void Each_publication_takes_the_common_lock_right_before_the_read_it_protects()
    {
        var template = Code(Path.Combine(Application(), Template));
        AssertOrder(template, ".LockVersionForUpdateAsync(", ".EnterTemplateAsync(", "connector.PlanAsync(");

        // The golden set runs before the lock: it may take long, and nobody has to wait for it.
        var methodology = Code(Path.Combine(Application(), Methodology));
        AssertOrder(
            methodology, "await JudgeAsync(", ".EnterMethodologyAsync(", ".FollowNewTablesAsync(", ".GuardAsync(added");
        var locked = methodology[methodology.IndexOf(".EnterMethodologyAsync(", StringComparison.Ordinal)..];
        Assert.DoesNotContain("await JudgeAsync(", locked, StringComparison.Ordinal);
        Assert.DoesNotContain("await BuildDiffAsync(", locked, StringComparison.Ordinal);

        // The formula path saves in its own transaction and takes the same turns.
        AssertOrder(
            methodology, " SaveFormulaPublicationAsync(\n", ".EnterMethodologyAsync(", "EnterRetirementTurnAsync(",
            ".WritePublicationEventAsync(");

        // Nobody else takes it: a third holder needs its own look at the order.
        Assert.Equal(
            [Path.GetFileName(Methodology), Path.GetFileName(Template)],
            Directory.EnumerateFiles(Path.Combine(Application(), ".."), "*.cs", SearchOption.AllDirectories)
                .Where(f => Code(f) is var code
                    && (code.Contains(".EnterTemplateAsync(", StringComparison.Ordinal) || code.Contains(".EnterMethodologyAsync(", StringComparison.Ordinal)))
                .Select(Path.GetFileName)
                .Order(StringComparer.Ordinal));
    }

    private static void AssertOrder(string code, params string[] calls)
    {
        var from = 0;
        foreach (var call in calls)
        {
            var at = code.IndexOf(call, from, StringComparison.Ordinal);
            Assert.True(at >= 0, $"'{call}' is not where it is expected: {string.Join(" -> ", calls)}");
            from = at;
        }
    }

    private static string Code(string file)
        => string.Join('\n', File.ReadAllLines(file).Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    private static string Application()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("No Ecr.sln."), "src", "Ecr.Application");
    }
}

using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The tests see both collations: the reference one, and the one of databases created without COLLATE, where the same statement may
/// have another plan or none (8622). One part of CI and the stands of the smoke and browser tests run on the second.
/// </summary>
public sealed partial class LiveCollationCoverageTests
{
    private const string LiveCollation = "SQL_Latin1_General_CP1_CI_AS";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_part_of_ci_with_the_job_queue_runs_on_the_collation_of_the_stand()
    {
        var ci = Read(".github", "workflows", "ci.yml");

        var part = Assert.Single(Parts().Matches(ci), m => m.Groups["body"].Value.Contains($"collation: {LiveCollation}\n", StringComparison.Ordinal));
        Assert.Equal("core-jobs-1", part.Groups["name"].Value);
        Assert.Contains($"{SqlServerFixture.CollationVariable}: ${{{{ matrix.collation }}}}\n", ci, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_stand_is_created_with_a_chosen_collation()
    {
        var script = Read("tools", "setup-dev-db.ps1");

        Assert.Contains($"[string] $Collation = '{LiveCollation}'", script, StringComparison.Ordinal);
        Assert.True(
            script.IndexOf("COLLATE $Collation;", StringComparison.Ordinal) > script.IndexOf("CREATE DATABASE [$Database]", StringComparison.Ordinal),
            "CREATE DATABASE has no COLLATE $Collation");
    }

    private static string Read(params string[] path)
        => File.ReadAllText(Path.Combine([SourceTree.Root, .. path])).ReplaceLineEndings("\n");

    [GeneratedRegex(@"^ {10}- part: (?<name>\S+)\n(?<body>(?: {12}\S.*\n)+)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Parts();
}

using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The adapters of external sources read rows through <c>SourceRows.ReadRowAsync</c>: a plain <c>reader.ReadAsync</c> takes the end of
/// the rows of a cancelled read for the end of the table.
/// </summary>
[Trait("Category", "LaneGuard")]
public sealed partial class SourceRowsGuardTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_adapters_read_rows_through_the_check_of_the_cancellation()
    {
        // Every project of adapters, also one that comes later. The name of the variable does not matter: a row is read by a call with
        // the cancellation alone (or none), a body or a collection by one with more. The wrapper of a reader passes the call on.
        var files = SourceTree.Production().Where(f => f.Path.StartsWith("src/Ecr.Adapters.", StringComparison.Ordinal)).ToList();

        Assert.True(files.Sum(f => Checked().Count(f.Text)) >= 15, "the adapters read no rows: the names have changed");
        Assert.Empty(files
            .SelectMany(f => f.CodeLines().Where(l => Plain().IsMatch(l.Text) && !l.Text.StartsWith("public override", StringComparison.Ordinal)).Select(l => $"{f.Path}:{l.Line}  {l.Text}")));
    }

    [GeneratedRegex(@"\.ReadRowAsync\(")]
    private static partial Regex Checked();

    [GeneratedRegex(@"\b\w+\.(?:ReadAsync\(\s*\w*\s*\)|Read\(\))")]
    private static partial Regex Plain();
}

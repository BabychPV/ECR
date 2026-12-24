// tests/Ecr.Architecture.Tests/OutOfDateMarkOriginsGuardTests.cs
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The marks "out of date" have ONE list of origins (<c>OutOfDateMarks.Origins</c>): the writer accepts it, and the job that decides whether
/// another sheet of the month is marked (<c>RecalculationJob.OtherSheetIsMarkedAsync</c>) reads it. A list written out in the job again
/// would be forgotten by the next origin.
/// Mutation: write <c>CellChangeOrigins.SheetReturned</c> into the query of the job again - red.
/// </summary>
public sealed class OutOfDateMarkOriginsGuardTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_job_reads_the_origins_of_the_writer_and_names_none_itself()
    {
        var job = SourceTree.Production("Ecr.Infrastructure")
            .Single(f => f.Path.EndsWith("/Jobs/RecalculationJob.cs", StringComparison.Ordinal));
        var code = string.Join('\n', job.CodeLines().Select(l => l.Text));

        Assert.Contains("OutOfDateMarks.Origins", code, StringComparison.Ordinal);
        Assert.DoesNotContain("CellChangeOrigins.SheetReturned", code, StringComparison.Ordinal);
        Assert.DoesNotContain("CellChangeOrigins.MethodologyPublished", code, StringComparison.Ordinal);
    }
}

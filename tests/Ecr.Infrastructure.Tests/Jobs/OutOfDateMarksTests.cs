// tests/Ecr.Infrastructure.Tests/Jobs/OutOfDateMarksTests.cs
using Ecr.Application.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The one list of origins of the marks "out of date" (<see cref="OutOfDateMarks.Origins"/>): the writer accepts only what the job reads.
/// Mutation: drop an origin from the list - the first test is red; write a new origin without listing it - the second is red.
/// </summary>
public sealed class OutOfDateMarksTests
{
    private static readonly string[] Written = [CellChangeOrigins.SheetReturned, CellChangeOrigins.MethodologyPublished, CellChangeOrigins.CalculationSettings, CellChangeOrigins.ReadByOtherMonth, CellChangeOrigins.FormulasNotWorkedOut, CellChangeOrigins.HeaderChanged, CellChangeOrigins.SheetNameChanged];

    /// <summary>The two origins that <c>UnlockedMonthRecalculation</c> writes and the one of the migration are all in the list.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Static)]
    public void The_list_holds_every_origin_that_is_written_and_the_one_of_the_migration()
    {
        Assert.Equal(9, OutOfDateMarks.Origins.Count); // The ninth: a renamed sheet (SheetNameChanged).
        Assert.Contains(CellChangeOrigins.RegistryChanged, OutOfDateMarks.Origins);
        Assert.Contains(CellChangeOrigins.VersionMigration, OutOfDateMarks.Origins);
        foreach (var origin in Written)
        {
            Assert.Contains(origin, OutOfDateMarks.Origins);
            OutOfDateMarks.RequireListed(origin);
        }
    }

    /// <summary>An origin that is not listed cannot be written: the job that reads the marks would not see it.</summary>
    [Theory]
    [InlineData(CellChangeOrigins.UserEdit)]
    [InlineData("SomethingNew")]
    [InlineData("")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Static)]
    public void An_origin_outside_the_list_is_refused(string origin)
        => Assert.Throws<ArgumentException>(() => OutOfDateMarks.RequireListed(origin));
}

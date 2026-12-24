using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The query of the recalculations that are still owed runs in every collection, for every document whose cells were already right.
/// It seeks the runs by project and month and the journal by document and month: left to itself it read 1,400 pages per document.
/// </summary>
public sealed class OwedRecalculationQueryShapeTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("calc.CalculationRun AS r WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey)))")]
    [InlineData("aud.CellChange AS a WITH (FORCESEEK, INDEX(IX_CellChange_DocPeriodChanged))")]
    public void The_query_seeks_by_document_and_month(string source)
    {
        var file = Assert.Single(SourceTree.Production("Ecr.Infrastructure"), f => f.Path.EndsWith("/MaterializeCollectedDataJob.CellBindings.cs", StringComparison.Ordinal));
        var start = file.Text.IndexOf("Task RequestOwedAsync(", StringComparison.Ordinal);

        Assert.True(start > 0, "RequestOwedAsync is gone");
        Assert.Contains(source, file.Text[start..], StringComparison.Ordinal);
    }
}

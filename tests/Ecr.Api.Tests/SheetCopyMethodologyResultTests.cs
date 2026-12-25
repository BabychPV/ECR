using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Sweep A-2, "a deleted sheet copy keeps its results in <c>rpt.v_CalculationResult</c>": does not happen. The methodologies of a run belong
/// to the tables of the original (<c>RecalculationJob</c>, "RS"), so a copy has no result that could stay behind.
/// </summary>
[Collection("SqlServer")]
public sealed class SheetCopyMethodologyResultTests(SqlServerFixture sql)
{
    /// <summary>A copy with a number of its own is calculated with the month and then deleted: the report view has the original only, always.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-2")]
    public Task Sheet_copy_leaves_no_methodology_results_behind() => new MethodologyScriptEndToEndTests(sql).SheetCopyResultsAsync();
}

using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Sweep A-2: a copy of a sheet is calculated and then deleted. Its numbers must not stay in <c>rpt.v_CalculationResult</c> as present ones:
/// a report that sums the view would count a sheet that the document no longer has. No report view, data set or export of the product reads
/// this view; it is there for reports made outside.
/// </summary>
[Collection("SqlServer")]
public sealed class DeletedSheetCopyResultTests(SqlServerFixture sql)
{
    /// <remarks>
    /// <c>true</c> is the control: a recalculation after the deletion clears the numbers of the copy. <c>false</c> is expected to be red with
    /// "The copy is deleted, the report view gives 14, 20; the results panel: OUT_A 14, Stale = False; OUT_A 20, Stale = False".
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-2")]
    public Task Deleted_sheet_copy_leaves_no_numbers_that_look_present(bool recalculated)
        => new MethodologyScriptEndToEndTests(sql).DeletedSheetCopyAsync(recalculated);
}

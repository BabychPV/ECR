using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Sweep B-1: a sheet reads another document and is approved, then that document changes. The Issues panel names it when every sheet of the
/// month is approved; it must name it as well while another sheet of the month is still open.
/// </summary>
[Collection("SqlServer")]
public sealed class PartlyApprovedSourceChangeTests(SqlServerFixture sql)
{
    /// <remarks>
    /// <c>true</c> is the control. <c>false</c> is expected to be red with "The approved sheet keeps 0.81, the source holds 0.95, and the panel
    /// does not name it: []".
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B-1")]
    public async Task Changed_source_of_an_approved_sheet_is_named(bool otherSheetApproved)
    {
        var (before, after, sheet, named) = await new SourceDocumentDependentsAcceptanceTests(sql).SourceChangesAfterApprovalAsync(otherSheetApproved);

        Assert.True(
            after.Contains(ISourceIssueReader.SourceChangedAfterApproval),
            $"The approved sheet keeps 0.81, the source holds 0.95, and the panel does not name it: [{string.Join(", ", after)}]"
            + $" (before the change: [{string.Join(", ", before)}])");

        // With another sheet open the month is not approved, so the row names the sheet to reopen.
        Assert.Equal(otherSheetApproved ? [] : [sheet], named);
    }
}

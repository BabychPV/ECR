using System.Net;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Sweep A-3: a new version of a methodology is published, its recalculation of a calculated month fails for good or is cancelled: the month
/// must not be submitted with the number of the old version as if it were the present one.
/// </summary>
[Collection("SqlServer")]
public sealed class PublishedVersionWithoutResultTests(SqlServerFixture sql)
{
    /// <remarks>
    /// <c>Succeeds</c> is the control: the same way with a job that calculates. The others were red before the fix with
    /// "The recalculation of the month ended with ..., the month keeps the old number: submitted with 204 ; OUT_A 20, Stale = False".
    /// </remarks>
    [Theory]
    [InlineData(JobEnd.Succeeds)]
    [InlineData(JobEnd.FailsForGood)]
    [InlineData(JobEnd.IsCancelled)]
    [InlineData(JobEnd.IsLost)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-3")]
    public async Task Published_version_whose_recalculation_ends_without_a_result_leaves_no_old_number_that_looks_present(JobEnd end)
    {
        var (ended, calculated) = await new MethodologyScriptEndToEndTests(sql).PublishedVersionAsync(end);

        if (end != JobEnd.Succeeds)
        {
            Assert.True(ended.IsRefusedAsOld, $"The recalculation of the month ended with {end}, the month keeps the old number: {ended}");
        }

        Assert.True(
            calculated.Submitted == HttpStatusCode.NoContent && calculated.Shown is ["OUT_A 30, Stale = False"],
            $"After a calculation that succeeded, expected the number of the new version, 30: {calculated}");
    }
}

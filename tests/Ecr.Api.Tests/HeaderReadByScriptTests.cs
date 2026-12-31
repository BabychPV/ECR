using System.Net;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F400, portion 7: a script reads the header of its document; an edit of the header leaves no old number that looks present.</summary>
[Collection("SqlServer")]
public sealed class HeaderReadByScriptTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData(JobEnd.Succeeds)]
    [InlineData(JobEnd.FailsForGood)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F400-7")]
    public async Task An_edit_of_the_header_marks_and_recalculates_the_month_of_the_script_that_reads_it(JobEnd end)
    {
        var (ended, calculated) = await new MethodologyScriptEndToEndTests(sql).HeaderChangeAsync(end, directly: true);

        if (end != JobEnd.Succeeds)
        {
            Assert.True(ended.IsRefusedAsOld, $"The recalculation ended with {end}, the month keeps the old number: {ended}");
        }

        Assert.True(
            calculated.Submitted == HttpStatusCode.NoContent && calculated.Shown is ["OUT_A 14, Stale = False"],
            $"Expected the number of the new header, 14: {calculated}");
    }
}

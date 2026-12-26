using System.Net;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// B1: the publication of a template version connects a new result column, and the recalculation it asks for ends without a result. In a class of
/// its own, so that it can be run without the other scenarios of <see cref="MethodologyScriptEndToEndTests"/>.
/// </summary>
[Collection("SqlServer")]
public sealed class TemplateConnectionWithoutResultTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData(JobEnd.Succeeds)]
    [InlineData(JobEnd.FailsForGood)]
    [InlineData(JobEnd.IsCancelled)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    public async Task Connected_column_whose_recalculation_ends_without_a_result_does_not_look_calculated(JobEnd end)
    {
        var (ended, calculated) = await new MethodologyScriptEndToEndTests(sql).TemplateConnectionAsync(end);

        if (end != JobEnd.Succeeds)
        {
            Assert.Equal(0, ended.Stored);
            Assert.Null(ended.Cell);
            Assert.True(ended.Month.IsRefusedAsOld, $"The recalculation after the connection ended with {end}, OUT_B is empty: {ended.Month}");
            Assert.Equal(1, ended.Marks);
        }

        Assert.Contains("OUT_B 30, Stale = False", calculated.Month.Shown);
        IsNewAndSubmitted(calculated);
    }

    /// <summary>
    /// The methodology already gave the result when it had no column. The new column shows that number, which is the one of the month, and the
    /// month still waits for its calculation: nobody has compared the number with today's data.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    public async Task Connected_column_shows_the_result_the_month_already_has_and_the_month_is_marked()
    {
        var (ended, calculated) = await new MethodologyScriptEndToEndTests(sql).TemplateConnectionToStoredResultAsync();

        Assert.Equal(1, ended.Stored);
        Assert.Equal(30m, ended.Cell);
        Assert.True(ended.Month.IsRefusedAsOld, $"The month is not calculated since OUT_B is connected: {ended.Month}");
        Assert.Equal(1, ended.Marks);
        IsNewAndSubmitted(calculated);
    }

    /// <summary>After a calculation that succeeded nothing is marked, the new column has its number and the month is submitted.</summary>
    private static void IsNewAndSubmitted(MethodologyScriptEndToEndTests.ColumnSeen seen)
    {
        Assert.True(
            seen.Month.Shown.TrueForAll(r => r.EndsWith("Stale = False", StringComparison.Ordinal)), $"The mark stayed: {seen.Month}");
        Assert.Equal(30m, seen.Cell);
        Assert.True(seen.Month.Submitted == HttpStatusCode.NoContent, $"After a calculation that succeeded: {seen.Month}");
    }
}

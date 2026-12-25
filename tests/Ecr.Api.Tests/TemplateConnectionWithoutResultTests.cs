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
    public Task Connected_column_whose_recalculation_ends_without_a_result_does_not_look_calculated(JobEnd end)
        => new MethodologyScriptEndToEndTests(sql).TemplateConnectionAsync(end);
}

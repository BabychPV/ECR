using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F46, second reading: a version is published while the window of the project is being opened. The publication sees the month closed, and the
/// opening has compared it with the publications before this one.
/// </summary>
[Collection("SqlServer")]
public sealed class PublicationBesideWindowChangeTests(SqlServerFixture sql)
{
    /// <summary>Red before the repair: the opened month shows the number of the old version as a present one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-3")]
    public Task Month_opened_while_a_version_was_published_gets_a_mark_or_a_job()
        => new MethodologyScriptEndToEndTests(sql).PublishedBesideTheOpeningOfTheWindowAsync();
}

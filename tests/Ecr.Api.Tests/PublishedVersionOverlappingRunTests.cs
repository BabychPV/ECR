using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F46, second reading: a calculation starts while a version is being published, waits for the commit (the lock of the journal of its document)
/// and reads the new version. The number is right, so the month must not be marked again after the publication.
/// </summary>
[Collection("SqlServer")]
public sealed class PublishedVersionOverlappingRunTests(SqlServerFixture sql)
{
    /// <summary>Red before the repair: the month has the number of the new version and is out of date all the same.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-A-3")]
    public Task Run_that_waited_for_the_publication_and_read_the_new_version_gets_no_mark_after_it()
        => new MethodologyScriptEndToEndTests(sql).RunThatReadThePublishedVersionAsync();
}

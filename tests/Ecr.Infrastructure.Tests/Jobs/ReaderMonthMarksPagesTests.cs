// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksPagesTests.cs
using Ecr.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// C-3: an edit of a common column asks which months of ITS document have a current run. The price must not depend on the other documents of
/// the project. A database of its own: a thousand documents must not stay in the shared one.
/// </summary>
[Collection("SqlServer")]
public sealed class ReaderMonthMarksPagesTests(ITestOutputHelper output)
{
    /// <summary>The scenario and the edit are those of <see cref="ReaderMonthMarksTests"/>.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-C-3")]
    public async Task An_edit_does_not_cost_more_with_other_documents_in_the_project()
    {
        var database = SqlServerFixture.WithOwnDatabase("_readermarks");
        await database.InitializeAsync();
        try
        {
            await new ReaderMonthMarksTests(database, output).PagesWithOtherDocumentsAsync();
        }
        finally
        {
            await database.DisposeAsync();
        }
    }
}

// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListStatementTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The page of the document list is one long statement put together from texts of several readers, each with aliases of its own. The server
/// checks the names of all of it before it runs any of it, so one document without any data is enough to see that the parts fit together.
/// </summary>
/// <remarks>Mutation: take <c>SheetCopyId</c> out of <c>@approved</c> in <c>DocumentIssueCounts</c> - "Invalid column name", for every document.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class DocumentListStatementTests(SqlServerFixture sql)
{
    private const int Month = 209306;

    /// <param name="month">The list of one month.</param>
    /// <param name="year">The list of a whole year. With neither the number of issues is not asked for.</param>
    [Theory]
    [InlineData(Month, null)]
    [InlineData(null, Month / 100)]
    [InlineData(null, null)]
    public async Task The_parts_of_the_statement_of_the_list_fit_together(int? month, int? year)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        await using var db = sql.CreateContext();

        var page = await new DocumentStore(db).ListAsync(
            document.ProjectId, new PeriodKeyFilter(month), new DocumentListFilter(null, null, Year: year), new CursorRequest(10), null, CancellationToken.None);

        Assert.Equal(document.DocumentId, Assert.Single(page.Items).Id);
    }
}

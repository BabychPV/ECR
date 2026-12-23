using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// What it costs to learn whose month a column belongs to: the document in one period, in all periods of a year, and the months of
/// the year. None of them may depend on the rows or the cells of the document.
/// </summary>
public sealed partial class TableFillMonthRoutedReadsTests
{
    /// <summary>Pages one statement may read: the document, its project and the versions of its periods, each by a key.</summary>
    private const int PagesOfOnePeriod = 40;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "Q-17")]
    public async Task The_owner_month_of_a_document_is_read_by_key_whatever_its_size()
    {
        var table = await ArrangeAsync();
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var router = new MonthColumnRouter(db, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build());
        var documentId = table.Doc.DocumentId;

        var document = await router.GetDocumentAsync(documentId, table.Doc.PeriodKey, CancellationToken.None);
        Assert.NotNull(document);
        var months = await router.YearPeriodKeysAsync(document.ProjectId, Year, CancellationToken.None);
        await router.PrimeDocumentsAsync(
            documentId, [.. months.Where(m => m != table.Doc.PeriodKey.Value)], CancellationToken.None);

        // Asked again: everything is known, no further statement.
        _ = await router.GetDocumentAsync(documentId, new PeriodKey(months[0]), CancellationToken.None);
        Assert.Equal(3, recorder.Commands.Count);

        var pages = new List<long>();
        foreach (var command in recorder.Commands)
        {
            var io = await LogicalReadsAsync(command);
            Assert.Equal(0, io.CellScans);
            pages.Add(io.Reads);
        }

        output.WriteLine($"Pages: document in a period {pages[0]}, months of the year {pages[1]}, document in {months.Count - 1} periods {pages[2]}");
        Assert.True(
            pages[0] <= PagesOfOnePeriod && pages[1] <= PagesOfOnePeriod && pages[2] <= PagesOfOnePeriod * months.Count,
            $"Pages: {string.Join(", ", pages)}.");
    }
}

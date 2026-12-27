// tests/Ecr.Infrastructure.Tests/Persistence/BindingMonthStoreCostTests.LastFailure.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F196: the calculation state of a document is asked for again and again while it is open. Whether a month was calculated after its failure
/// is a question about this document, so the other documents of the project must not make it dearer.
/// </summary>
public sealed partial class BindingMonthStoreCostTests
{
    /// <summary>A failure that names its month looks into that month; one without a month looks into every month of the year.</summary>
    [Theory]
    [Trait("Requirement", "sweep-A-4")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_last_failure_of_a_year_does_not_get_dearer_with_the_documents_of_the_project(bool ofOneMonth)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var firstMonth = (chain.PeriodKey.Value / 100 * 100) + 1;
        for (var month = 0; month < MonthsOfYear; month++)
        {
            await builder.AddPeriodAsync(chain, new PeriodKey(firstMonth + month));
        }

        var job = $"lf-{chain.DocumentId}";
        try
        {
            await FailAsync(job, chain.DocumentId, ofOneMonth ? $$"""{"periodKey":{{firstMonth + 2}}}""" : "{}");
            await OtherYearsPortionAsync(chain, 1);
            var one = await LastFailurePagesAsync(chain, job);
            await OtherYearsPortionAsync(chain, 999);
            var thousand = await LastFailurePagesAsync(chain, job);

            output.WriteLine($"last failure of the year, {(ofOneMonth ? "of one month" : "without a month")}: 1 other document {one} pages, 1,000 {thousand}");
            Assert.True(one > 0, "the pages were not seen");

            // The run of the document and that of the project in each month, with an index one level deeper.
            Assert.True(
                thousand <= one + (2 * MonthsOfYear),
                $"1 other document: {one} pages, 1,000: {thousand} pages; {2 * MonthsOfYear} more allowed");
        }
        finally
        {
            await using (var db = sql.CreateContext())
            {
                await db.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId = {job}");
            }

            await RemoveYearsAsync(chain);
        }
    }

    /// <summary>Later than every run of <see cref="OtherYearsPortionAsync"/>: nothing takes the failure away, so every place is looked at.</summary>
    private async Task FailAsync(string job, long documentId, string payload)
    {
        var at = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, State, [Percent], DocumentId, Payload, StartedAt, UpdatedAt)
            VALUES ({job}, {JobListKinds.RecalculationJobCode}, N'Failed', 0, {documentId}, {payload}, {at}, {at})
            """);
    }

    /// <summary>Pages of the third reading: the first ones make the plan and the statistics, and that reads pages too.</summary>
    private async Task<long> LastFailurePagesAsync(TestDocument chain, string job)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(sql.ConnectionString, o => o.CommandTimeout(SetUpSeconds)).Options);
        await db.Database.OpenConnectionAsync();
        var pages = 0L;
        for (var pass = 0; pass < 3; pass++)
        {
            var before = await SessionPagesAsync(db);
            var failures = await new DocumentCalcStatusStore(db).LastFailuresOfYearAsync(
                chain.DocumentId, chain.ProjectId, chain.PeriodKey.Value / 100, DateTime.UnixEpoch, CancellationToken.None);
            pages = await SessionPagesAsync(db) - before;
            Assert.Equal(job, Assert.Single(failures).JobId);
        }

        return pages;
    }
}

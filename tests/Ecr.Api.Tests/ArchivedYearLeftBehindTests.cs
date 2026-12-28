using Ecr.Domain.Entities.Integration;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

[assembly: LeaveNoYearArchived]

namespace Ecr.Api.Tests;

/// <summary>The guard of <see cref="LeaveNoYearArchivedAttribute"/> on a planted run: a year left in the archive is seen, one brought back is not.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ArchivedYearLeftBehindTests(SqlServerFixture sql)
{
    // Nobody else's year.
    private const int January = 206301;
    private const int December = 206312;

    [Fact]
    public async Task A_year_left_in_the_archive_is_found_until_it_is_brought_back()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync().ConfigureAwait(true);
        await using var db = builder.CreateContext();
        try
        {
            await AddAsync(ArchiveRun.ToArchive, "Failed").ConfigureAwait(true);
            Assert.DoesNotContain(LeaveNoYearArchivedAttribute.FindLeft(sql.ConnectionString), r => r.From == January);

            var archived = await AddAsync(ArchiveRun.ToArchive, "Completed").ConfigureAwait(true);
            Assert.Contains((archived, January, December), LeaveNoYearArchivedAttribute.FindLeft(sql.ConnectionString));

            // The attribute itself names the test, once.
            var guard = new LeaveNoYearArchivedAttribute();
            var method = GetType().GetMethod(nameof(A_year_left_in_the_archive_is_found_until_it_is_brought_back))!;
            var fault = Assert.Throws<InvalidOperationException>(() => guard.After(method));
            Assert.Contains(method.Name, fault.Message, StringComparison.Ordinal);
            Assert.Contains("206301-206312", fault.Message, StringComparison.Ordinal);
            guard.After(method);

            // Half a year back is not the year back; the other half may come by a run of its own.
            await AddAsync(ArchiveRun.FromArchive, "Completed", to: January + 5).ConfigureAwait(true);
            Assert.Contains((archived, January, December), LeaveNoYearArchivedAttribute.FindLeft(sql.ConnectionString));
            await AddAsync(ArchiveRun.FromArchive, "Completed", from: January + 6).ConfigureAwait(true);
            Assert.DoesNotContain(LeaveNoYearArchivedAttribute.FindLeft(sql.ConnectionString), r => r.From == January);
        }
        finally
        {
            await db.ArchiveRuns.Where(r => r.FromPeriodKey >= January && r.ToPeriodKey <= December).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        async Task<long> AddAsync(string direction, string status, int from = January, int to = December)
        {
            var run = new ArchiveRun(doc.ProjectId, direction, from, to, null, DateTime.UtcNow);
            run.Complete(status, DateTime.UtcNow, null);
            db.ArchiveRuns.Add(run);
            await db.SaveChangesAsync().ConfigureAwait(true);
            return run.Id;
        }
    }
}

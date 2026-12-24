// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.OtherMonthPrice.cs
using Ecr.Application.Documents;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-out-of-date-marks: the price of the marks of the sheets that have no table in their month.</summary>
public sealed partial class UnlockedMonthQueryTests
{
    private const int ForeignDocuments = 5000;

    /// <summary>
    /// The sheets without a table in their month are marked by a table of another month of the year. Beside 5,000 foreign tables a month, and
    /// with statistics that call the table of the instances empty (the server may then prefer a scan), each sheet costs a few seeks: the
    /// statements do not read the table of the instances as a whole and do not spool it per sheet. Mutation: <c>PeriodKey / 100</c> back in
    /// place of the twelve forced seeks - thousands of rows per sheet.
    /// </summary>
    /// <param name="sheets">Sheets that are marked, each of its own document.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-out-of-date-marks")]
    public async Task Marking_sheets_without_a_table_in_their_month_does_not_read_the_whole_table_of_instances(int sheets)
    {
        var chain = await BuildAsync();
        List<OutOfDateMarks.SheetMonth> marks;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await AddMonthsAsync(db, chain);
            var foreign = await AddDocumentsAsync(db, chain, ForeignDocuments);
            await AddInstancesAsync(db, foreign.Select(id => (id, chain.TableDefId, false)));

            // Each of these documents has a table only in January and a run in February.
            var own = await AddDocumentsAsync(db, chain, sheets);
            var seq = await new BulkCellLoader(sql.ConnectionString, 1000)
                .ReserveIdsAsync("doc.TableInstanceSeq", own.Count, CancellationToken.None);
            foreach (var id in own)
            {
                db.TableInstances.Add(new TableInstance(new PeriodKey(Months[0]), seq++, id, chain.TableDefId, Created));
                AddRun(db, chain.ProjectId, Months[1], id, Older, "doc", current: true);
            }

            await db.SaveChangesAsync();
            marks = [.. own.Select(id => new OutOfDateMarks.SheetMonth(id, Months[1], chain.SheetDefId))];
        }

        var capture = new Capture();
        int entries;
        Cost cost;
        try
        {
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 1, PAGECOUNT = 1;");
            }

            await using var marking = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);
            var clock = Substitute.For<IClock>();
            _ = clock.UtcNow.Returns(Newer);
            entries = await OutOfDateMarks.MarkAsync(marking, clock, chain.ProjectId, marks, CellChangeOrigins.SheetReturned, CancellationToken.None);
            var inserts = capture.Commands.Where(c => c.Text.Contains("INSERT aud.RowChange", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, inserts.Count);
            cost = await CostAsync(inserts, hint: null);
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.Database.ExecuteSqlRawAsync("DBCC UPDATEUSAGE (0, 'doc.TableInstance') WITH COUNT_ROWS, NO_INFOMSGS;");
        }

        Console.WriteLine($"MARKS {sheets} sheets, 5,000 foreign tables a month: {cost}");
        Assert.Equal(sheets, entries);
        Assert.True(cost.InstanceRows <= 60 * sheets, cost.ToString());
        Assert.True(cost.Most <= 60 * sheets, cost.ToString());
    }
}

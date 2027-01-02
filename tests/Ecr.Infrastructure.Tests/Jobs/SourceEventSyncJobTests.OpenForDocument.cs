using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F425: the events of a closed month come into the document it is open for, and leave it when the source has lost them.</summary>
public sealed partial class SourceEventSyncJobTests
{
    /// <param name="open">The closed month is open for the document.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F425")]
    public async Task The_events_of_a_closed_month_follow_the_source_in_the_document_it_is_open_for(bool open)
    {
        await using var stand = await ArrangeAsync();
        var source = new FakeEventSource(Ev("E1", Start, End), Ev("E2", Start.AddHours(3), End.AddHours(3)));
        await RunAsync(stand, source);
        Assert.Equal(2, (await RowsAsync(stand)).Count);

        await using (var db = sql.CreateContext())
        {
            var period = await db.Periods.SingleAsync(p => p.ProjectId == stand.ProjectId && p.PeriodKeyValue == 202601);
            period.AdvanceTo(PeriodState.Closed, Now);
            if (open)
            {
                db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
                    stand.DocumentId, 202601, Now.AddYears(100), "A number has to be corrected", stand.HumanId, Now.AddDays(-1)));
            }

            await db.SaveChangesAsync();
        }

        source.Result = new SourceEventResult([Ev("E1", Start, End), Ev("E3", Start.AddHours(6), End.AddHours(6))], false, null);
        await RunAsync(stand, source);

        // A new event and one that is gone.
        Assert.Equal(open ? ["EF-E1", "EF-E3"] : ["EF-E1", "EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey).Order());
        Assert.Equal(
            open ? SourceEventLinkStatus.Synced : SourceEventLinkStatus.PeriodClosed, (await LinksAsync(stand)).Single(l => l.SourceEventId == "E3").Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F425")]
    public async Task A_month_opened_for_a_document_asks_for_the_events_of_that_document_only()
    {
        await using var stand = await ArrangeAsync();
        await using var other = await ArrangeAsync();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = sql.CreateContext();

        await new MaterializationScheduler(db, jobs).EnqueueAfterDocumentOpenedAsync(stand.DocumentId, 202601, CancellationToken.None);

        var queued = jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<SourceEventSyncRequest>().Select(r => r.SourceEntityId);
        Assert.Equal([stand.EntityId], queued);
    }
}

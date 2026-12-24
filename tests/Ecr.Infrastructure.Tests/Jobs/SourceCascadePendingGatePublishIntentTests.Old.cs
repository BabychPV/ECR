using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A publish holds the documents until it is dispatched, however long that takes: the limit of the other intents is not its own.</summary>
/// <remarks>Mutation: let the statement take only publish intents of the last five minutes - red.</remarks>
public sealed partial class SourceCascadePendingGatePublishIntentTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Publish_holds_without_a_time_limit(int hours)
    {
        var bound = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        await AddRunAsync(bound);
        var part = NextDocument();
        var ids = new[]
        {
            await InsertAsync(Part(part, Year, March), Intent.Waiting),
            await InsertAsync(await PublishedAsync(new DateOnly(Year, 1, 1), bound), Intent.Waiting),
        };
        await using (var db = Context(sql.ConnectionString))
        {
            foreach (var id in ids)
            {
                Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                    $"UPDATE itg.RecalcOutbox SET CreatedAt = DATEADD(HOUR, {-hours}, CreatedAt), AvailableAt = '2099-01-01', Attempts = 9 WHERE Id = {id}"));
            }
        }

        foreach (var state in new[] { Intent.Waiting, Intent.Claimed })
        {
            foreach (var (id, document) in new[] { (ids[0], part), (ids[1], bound.DocumentId) })
            {
                await SetAsync(id, state);
                var clock = Substitute.For<IClock>();
                clock.UtcNow.Returns(DateTime.UtcNow);
                await using var db = Context(sql.ConnectionString);
                var gate = new SourceCascadePendingGate(db, clock: clock);
                var reason = await gate.GetPendingReasonAsync(document, March, CancellationToken.None);
                Assert.True(
                    reason is not (CascadePendingReason.None or CascadePendingReason.NotQueuedOverdue), $"{state}, document {document}: {reason}");
                Assert.True(await gate.IsPendingAsync(document, March, CancellationToken.None));
            }
        }
    }
}

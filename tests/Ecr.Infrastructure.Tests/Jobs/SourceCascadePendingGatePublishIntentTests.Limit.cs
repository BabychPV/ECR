using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The installation decides how long a stored recalculation that cannot be read holds the documents of its project.</summary>
/// <remarks>Mutation: ignore the configured value - red.</remarks>
public sealed partial class SourceCascadePendingGatePublishIntentTests
{
    [Theory]
    [InlineData("2", 2)]
    [InlineData("60", 60)]
    [InlineData("0", SourceCascadePendingGate.DefaultHoldMinutes)]
    [InlineData("soon", SourceCascadePendingGate.DefaultHoldMinutes)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Limit_of_an_unreadable_intent_comes_from_the_configuration(string configured, int minutes)
    {
        var w = await ArrangeConsumerAsync();
        var id = await InsertAsync(
            ProjectIntent("rows", w.Source.ProjectId, w.Source.DocumentId, March) with { PayloadJson = "not json" }, Intent.Waiting);
        await ExecuteAsync(
            sql.ConnectionString, string.Create(CultureInfo.InvariantCulture, $"UPDATE itg.RecalcOutbox SET CreatedAt = '2099-03-01T10:00:00' WHERE Id = {id};"));
        var end = new DateTime(2099, 3, 1, 10, 0, 0, DateTimeKind.Utc).AddMinutes(minutes);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SourceCascadePendingGate.HoldMinutesKey] = configured }).Build();

        Assert.Equal(CascadePendingReason.NotQueued, await AskAsync(end.AddSeconds(-1)));
        Assert.Equal(CascadePendingReason.NotQueuedOverdue, await AskAsync(end));

        async Task<CascadePendingReason> AskAsync(DateTime now)
        {
            await using var db = Context(sql.ConnectionString);
            return await new SourceCascadePendingGate(db, clock: new TestClock(now), configuration: configuration)
                .GetPendingReasonAsync(w.Source.DocumentId, March, CancellationToken.None);
        }
    }
}

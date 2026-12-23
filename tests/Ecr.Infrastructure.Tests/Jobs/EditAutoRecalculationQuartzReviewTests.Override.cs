using System.Text.Json.Nodes;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal, Quartz: approved months are confirmed again while the job waits. The later confirmation holds with its
/// author and reason, as in the queue in the database; otherwise a month approved in between is left out and the person has to
/// confirm a third time.
/// </summary>
public sealed partial class EditAutoRecalculationQuartzReviewTests
{
    private const string First =
        """{"documentId":1,"includeApproved":true,"overrideUserId":9,"overrideReason":"Act 12","overrideConfirmedAt":"2026-12-23T09:00:00Z"}""";

    private const string Later =
        """{"documentId":1,"includeApproved":true,"overrideUserId":7,"overrideReason":"Act 13","overrideConfirmedAt":"2026-12-23T10:00:00Z"}""";

    private const string Ordinary = """{"documentId":1,"includeApproved":false}""";

    [Theory]
    [InlineData(First, Later, 7, "Act 13", "2026-12-23T10:00:00Z")]
    [InlineData(Later, First, 7, "Act 13", "2026-12-23T10:00:00Z")]
    [InlineData(First, Ordinary, 9, "Act 12", "2026-12-23T09:00:00Z")]
    [InlineData(Ordinary, Later, null, null, null)]
    [Trait("Card", "integ-recalc-self-heal")]
    public void Later_confirmation_holds_in_the_waiting_payload(string waiting, string added, int? user, string? reason, string? at)
    {
        var merged = JsonNode.Parse(QuartzRecalculationMerge.Merge(waiting, added))!.AsObject();

        AssertOverride(merged, user, reason, at);
    }

    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public Task Document_job_confirmed_again_while_it_waits_takes_the_later_confirmation()
        => ConfirmedAgainAsync<IRecalculationJob>();

    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public Task Source_job_confirmed_again_while_it_waits_takes_the_later_confirmation()
        => ConfirmedAgainAsync<IRegistryImpactRecalculationJob>();

    private async Task ConfirmedAgainAsync<TJob>()
        where TJob : IBackgroundJob
    {
        var jobs = await StandbyAsync();
        var target = $"confirmed-again-{Guid.NewGuid():N}";

        var id = await jobs.EnqueueCoalescedAsync<TJob>(target, JsonNode.Parse(First), CancellationToken.None);
        Assert.Equal(id, await jobs.EnqueueCoalescedAsync<TJob>(target, JsonNode.Parse(Later), CancellationToken.None));

        var payload = QuartzPayloadMerges.Take(id, out _);
        QuartzPayloadMerges.Forget(id);
        Assert.NotNull(payload);
        var merged = JsonNode.Parse(payload)!.AsObject();
        AssertOverride(merged, 7, "Act 13", "2026-12-23T10:00:00Z");
        Assert.Equal(1, merged["documentId"]!.GetValue<int>());
    }

    private static void AssertOverride(JsonObject payload, int? user, string? reason, string? at)
    {
        Assert.Equal(user, payload["overrideUserId"]?.GetValue<int>());
        Assert.Equal(reason, payload["overrideReason"]?.GetValue<string>());
        Assert.Equal(at, payload["overrideConfirmedAt"]?.GetValue<string>());
    }
}

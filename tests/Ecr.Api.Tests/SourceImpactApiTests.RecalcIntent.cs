using System.Net;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-self-heal (A4): the confirmation «approved dependents too» holds only for what was confirmed. The enqueue fails after
/// the commit, something changes before the retry, and the retry must not rewrite approved months nobody confirmed.
/// </summary>
public sealed partial class SourceImpactApiTests
{
    /// <summary>What happens between the confirmation and the retry.</summary>
    /// <param name="between">The case.</param>
    /// <param name="confirmed">Whether the retry still recalculates the approved months.</param>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("another month approved", false)]
    [InlineData("source approved again", false)]
    [InlineData("a week", false)]
    [InlineData("the same month approved again", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Late_retry_recalculates_approved_months_only_as_confirmed(string between, bool confirmed)
    {
        var s = await ArrangeAsync(DocumentSourcePolicy.Warn, sourceApproved: true, landApproved: true, recalculateApprovedPermission: true)
            .ConfigureAwait(true);
        var second = await AddLandSheetAsync(s, visible: true, deleted: false, included: true).ConfigureAwait(true);
        await ClearIntentsAsync().ConfigureAwait(true);

        var plan = new FailFirstEnqueue.Plan(typeof(IRegistryImpactRecalculationJob));
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox: true) };
        using var client = await SignedInAsync(app, s.User).ConfigureAwait(true);
        var hash = (await ImpactAsync(app, client, s, "reopen").ConfigureAwait(true)).GetProperty("impactHash").GetString();
        using var reopened = await PostAsync(client, s, "reopen", new
        {
            sheetDefId = s.World.Source.SheetDefId, periodKey = March, reason = "correction",
            confirmedImpact = new { hash, reason = "Act 12", recalculateApproved = true },
        }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, reopened.StatusCode);
        Assert.Equal(1, plan.Failures);

        // The first retry comes no earlier than five seconds after the failure, so the change below is always before it.
        switch (between)
        {
            case "another month approved":
                await ImpactWorld.AddStateAsync(sql, s.World.Land.DocumentId, second, March, T1, T1).ConfigureAwait(true);
                break;
            case "the same month approved again":
                // Reopened, corrected and approved again: the same months are approved, but not with the numbers that were confirmed.
                await using (var db = sql.CreateContext())
                {
                    Assert.NotEqual(0, await db.ApprovalStates
                        .Where(x => x.DocumentId == s.World.Land.DocumentId && x.PeriodKey == March && x.Status == DocumentStatus.Approved)
                        .ExecuteUpdateAsync(x => x.SetProperty(y => y.ApprovedAt, DateTime.UtcNow)).ConfigureAwait(true));
                }

                break;
            case "source approved again":
                await using (var db = sql.CreateContext())
                {
                    Assert.Equal(1, await db.ApprovalStates
                        .Where(x => x.DocumentId == s.World.Source.DocumentId && x.SheetDefId == s.World.Source.SheetDefId && x.PeriodKey == March)
                        .ExecuteUpdateAsync(x => x.SetProperty(y => y.Status, DocumentStatus.Approved)).ConfigureAwait(true));
                }

                break;
            case "a week":
                await using (var db = sql.CreateContext())
                {
                    // The moment of the act is in the payload: the same row, written a week ago.
                    var text = await db.Database.SqlQuery<string>(
                        $"SELECT PayloadJson AS Value FROM itg.RecalcOutbox WHERE DispatchedAt IS NULL").SingleAsync().ConfigureAwait(true);
                    var payload = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
                    payload["at"] = DateTime.UtcNow.AddDays(-7);
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE itg.RecalcOutbox SET PayloadJson = {payload.ToJsonString()} WHERE DispatchedAt IS NULL").ConfigureAwait(true);
                }

                break;
        }

        await FailFirstEnqueue.AssertHealedAsync(plan, outbox: true).ConfigureAwait(true);
        await AssertDispatchedAsync(s.World.Source.DocumentId).ConfigureAwait(true);
        var target = Assert.Single(plan.Enqueued);
        Assert.Equal(confirmed, target.EndsWith("-appr", StringComparison.Ordinal));

        // The person is told: the job says it, and the security journal keeps it next to the confirmation.
        Assert.Equal(!confirmed, target.EndsWith("-noappr", StringComparison.Ordinal));
        await using var read = sql.CreateContext();
        var needle = $"\"sourceDocumentId\":{s.World.Source.DocumentId},";
        var events = (await read.Database.SqlQuery<string>(
                $"SELECT DetailsJson AS Value FROM aud.SecurityEvent WHERE EventType = 'SourceImpactOverrideDropped'")
            .ToListAsync().ConfigureAwait(true)).Where(e => e.Contains(needle, StringComparison.Ordinal)).ToList();
        Assert.Equal(confirmed ? 0 : 1, events.Count);
        if (!confirmed)
        {
            Assert.Equal("Act 12", JsonDocument.Parse(events[0]).RootElement.GetProperty("reason").GetString());
        }
    }

    /// <summary>
    /// Waits until the intent of the source document is dispatched: the handler writes the security event after the enqueue, and the mark
    /// comes after both.
    /// </summary>
    private async Task AssertDispatchedAsync(long sourceDocumentId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        while (true)
        {
            await using var db = sql.CreateContext();
            var intents = await db.RecalcOutbox.AsNoTracking()
                .Where(i => i.Kind == RecalcIntents.SourceApproval)
                .ToListAsync().ConfigureAwait(false);
            var own = intents
                .Where(i => RecalcIntents.Read<RecalcIntents.SourceApprovalPayload>(i.PayloadJson).DocumentId == sourceDocumentId)
                .ToList();
            if (own.Count > 0 && own.TrueForAll(i => i.DispatchedAt is not null))
            {
                return;
            }

            Assert.True(
                DateTime.UtcNow < deadline,
                $"The intent of source document {sourceDocumentId} was enqueued, but not marked as dispatched within a minute: "
                + (own.Count == 0 ? "there is no such intent" : string.Join("; ", own.Select(i => $"attempts {i.Attempts}, error: {i.LastError ?? "none"}"))));
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    private async Task ClearIntentsAsync()
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox").ConfigureAwait(false);
    }
}

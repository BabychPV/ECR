using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: a stored recalculation that cannot be read and names no project.</summary>
public sealed partial class SourceCascadePendingGateUpstreamTests
{
    /// <summary>
    /// The gate reads the intents of every project that are being dispatched: one with an unreadable payload must not stop submit
    /// everywhere.
    /// </summary>
    /// <param name="claimed">A dispatcher holds it.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Unreadable_intent_of_a_project_does_not_stop_the_others(bool claimed)
    {
        var w = await ArrangeAsync();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        DateTime? claimedUntil = claimed ? DateTime.UtcNow.AddMinutes(5) : null;
        var key = "sha:" + Guid.NewGuid().ToString("N");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, ClaimedUntil)
            VALUES ({RecalcIntents.DocumentPeriods}, {key}, N'not json', SYSUTCDATETIME(), '2099-01-01', 1, {claimedUntil})
            """);
        try
        {
            Assert.Equal(CascadePendingReason.None, await ReasonAsync(w, w.Source));
            Assert.Equal(CascadePendingReason.None, await ReasonAsync(w, w.Consumer));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox WHERE DedupKey = {key}");
        }
    }
}

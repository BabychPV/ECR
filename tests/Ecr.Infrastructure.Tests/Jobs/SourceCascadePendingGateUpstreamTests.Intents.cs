using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: a methodology publish and the approval of a source sheet that are stored and not queued yet
/// (<c>itg.RecalcOutbox</c>). No other mark shows that the numbers are old meanwhile, so the gate must hold the document itself and the
/// documents that read it.
/// </summary>
public sealed partial class SourceCascadePendingGateUpstreamTests
{
    /// <summary>
    /// A part of a publish that waits for its turn holds however long that takes (<see cref="SourceCascadePendingGatePublishIntentTests"/>).
    /// One that could not be queued holds like every other stored recalculation: up to the limit, then "Validate" warns.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Limit_of_a_publish_counts_only_after_a_failure()
    {
        var w = await ArrangeAsync();
        var part = RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(w.Source.DocumentId, w.Year, [(w.Year * 100) + 1]));
        var hourAgo = DateTime.UtcNow.AddHours(-1);

        Assert.Equal(
            (CascadePendingReason.SourceCascade, CascadePendingReason.SourceCascade, CascadePendingReason.None),
            await WithIntentAsync(w, part, hourAgo, failed: false));
        Assert.Equal(
            (CascadePendingReason.NotQueued, CascadePendingReason.NotQueued, CascadePendingReason.None),
            await WithIntentAsync(w, part, DateTime.UtcNow));
        Assert.Equal(
            (CascadePendingReason.NotQueuedOverdue, CascadePendingReason.NotQueuedOverdue, CascadePendingReason.None),
            await WithIntentAsync(w, part, hourAgo));
    }

    /// <summary>The approval of a source sheet holds the consumers that read the source only when approved; a source is of their project.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Waiting_approval_of_a_source_holds_the_consumers_of_approved_months()
    {
        var w = await ArrangeAsync();
        var intent = RecalcIntents.ForSourceApproval(
            w.Consumer.DocumentId, w.Source.SheetDefId, w.Source.PeriodKey.Value, SourceApprovalChange.Approved, 1, null, DateTime.UtcNow);

        Assert.Equal(CascadePendingReason.NotQueued, (await WithIntentAsync(w, intent, DateTime.UtcNow, autoBindings: [])).Consumer);

        // The edge follows the cells of the source: an approval changes nothing there.
        Assert.Equal(CascadePendingReason.None, (await WithIntentAsync(w, intent, DateTime.UtcNow)).Consumer);
        Assert.Equal(
            CascadePendingReason.None,
            (await WithIntentAsync(
                w,
                RecalcIntents.ForSourceApproval(
                    w.Consumer.DocumentId, w.Source.SheetDefId, w.Source.PeriodKey.Value + 100, SourceApprovalChange.Approved, 1, null,
                    DateTime.UtcNow),
                DateTime.UtcNow, autoBindings: [])).Consumer);
    }

    /// <summary>An intent older than the limit holds nothing; a new change that merged into it holds again.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Hold_counts_from_the_last_change()
    {
        var w = await ArrangeAsync();
        var intent = RecalcIntents.ForMigration(w.Source.ProjectId, 1, DateTime.UtcNow);
        Assert.Equal(CascadePendingReason.NotQueuedOverdue, (await WithIntentAsync(w, intent, DateTime.UtcNow.AddHours(-1))).Source);

        var changedAgain = intent with
        {
            PayloadJson = intent.PayloadJson.Replace(
                "{", "{\"changedAt\":\"" + DateTime.UtcNow.ToString("s", System.Globalization.CultureInfo.InvariantCulture) + "\",", StringComparison.Ordinal),
        };
        Assert.Equal(CascadePendingReason.NotQueued, (await WithIntentAsync(w, changedAgain, DateTime.UtcNow.AddHours(-1))).Source);
    }

    /// <summary>
    /// The person followed the advice of the warning: the month was calculated after the change, so its numbers are not old although
    /// the intent still waits. A run that read the data before the change proves nothing, and neither does a run of this document for an
    /// intent of its source: the consumer keeps the warning until the source is calculated.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Overdue_warning_ends_when_the_month_was_calculated_after_the_change()
    {
        var w = await ArrangeAsync();
        var changed = DateTime.UtcNow.AddHours(-1);
        var intent = RecalcIntents.ForMethodologyDocument(
            new PublishRecalculationPart(w.Source.DocumentId, w.Year, [w.Source.PeriodKey.Value]));

        await RunAsync(w.Source, changed.AddMinutes(-1));
        await RunAsync(w.Consumer, changed.AddMinutes(10));
        Assert.Equal(
            (CascadePendingReason.NotQueuedOverdue, CascadePendingReason.NotQueuedOverdue, CascadePendingReason.None),
            await WithIntentAsync(w, intent, changed));

        await RunAsync(w.Source, changed.AddMinutes(10));
        Assert.Equal(CascadePendingReason.None, (await WithIntentAsync(w, intent, changed)).Source);

        // The approval of a source sheet: the consumer reads it directly, so its own run is enough.
        var approval = RecalcIntents.ForSourceApproval(
            w.Consumer.DocumentId, w.Source.SheetDefId, w.Source.PeriodKey.Value, SourceApprovalChange.Approved, 1, null, changed);
        Assert.Equal(CascadePendingReason.None, (await WithIntentAsync(w, approval, changed, autoBindings: [])).Consumer);
        await RunAsync(w.Consumer, changed.AddMinutes(-1));
        Assert.Equal(CascadePendingReason.NotQueuedOverdue, (await WithIntentAsync(w, approval, changed, autoBindings: [])).Consumer);

        async Task RunAsync(TestDocument document, DateTime startedAt)
        {
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
            await db.CalculationRuns
                .Where(r => r.ProjectId == document.ProjectId && r.Status == CalculationRun.CurrentStatus)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
            var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, startedAt, document.DocumentId);
            run.Complete("Succeeded", startedAt.AddSeconds(1), "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
        }
    }

    /// <summary>The answers for the three documents while the intent waits; due far in the future, so no dispatcher takes it.</summary>
    /// <param name="w">The documents.</param>
    /// <param name="intent">The intent.</param>
    /// <param name="createdAt">When its change was made.</param>
    /// <param name="autoBindings">Edges that follow the cells of the source; <c>null</c> - all.</param>
    /// <param name="failed">The queue has refused it once.</param>
    private async Task<(CascadePendingReason Source, CascadePendingReason Consumer, CascadePendingReason Other)> WithIntentAsync(
        World w, RecalcIntent intent, DateTime createdAt, IReadOnlyCollection<int>? autoBindings = null, bool failed = true)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        string? error = failed ? "The queue does not answer." : null;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, LastError)
            VALUES ({intent.Kind}, {intent.DedupKey}, {intent.PayloadJson}, {createdAt}, '2099-01-01', 1, {error})
            """);
        try
        {
            return (await ReasonAsync(w, w.Source, autoBindings), await ReasonAsync(w, w.Consumer, autoBindings),
                await ReasonAsync(w, w.Other, autoBindings));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync(
                $"DELETE FROM itg.RecalcOutbox WHERE Kind = {intent.Kind} AND DedupKey = {intent.DedupKey} AND DispatchedAt IS NULL");
        }
    }
}

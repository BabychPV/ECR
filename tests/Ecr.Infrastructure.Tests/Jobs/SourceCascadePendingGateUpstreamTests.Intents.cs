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

    /// <summary>
    /// An approved sheet is not recalculated later, so a migration and changed rows hold however long they wait: the document itself and
    /// the documents that read it. The way out is a run of the whole document after the change; a run of one sheet is none.
    /// </summary>
    /// <param name="kind">What was stored.</param>
    [Theory]
    [InlineData("migration")]
    [InlineData("rows")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Migration_and_changed_rows_hold_without_a_limit_until_the_whole_document_is_calculated(string kind)
    {
        var w = await ArrangeAsync();
        var changed = DateTime.UtcNow.AddDays(-1);
        var intent = kind == "migration"
            ? RecalcIntents.ForMigration(w.Source.ProjectId, 1, changed)
            : RecalcIntents.ForDocumentPeriods(w.Source.ProjectId, [new(w.Source.DocumentId, w.Source.PeriodKey)])!;
        Assert.Equal((CascadePendingReason.NotQueued, CascadePendingReason.NotQueued), await HeldAsync());

        await RunAsync(w.Source, changed.AddMinutes(-1));
        Assert.Equal((CascadePendingReason.NotQueued, CascadePendingReason.NotQueued), await HeldAsync());
        await RunAsync(w.Source, changed.AddMinutes(10), $"sheet:{w.Source.SheetDefId}");
        Assert.Equal((CascadePendingReason.NotQueued, CascadePendingReason.NotQueued), await HeldAsync());

        // The document itself is right now. The one that reads it still waits: the jobs of the intent wake it.
        await RunAsync(w.Source, changed.AddMinutes(10));
        Assert.Equal((CascadePendingReason.None, CascadePendingReason.NotQueued), await HeldAsync());

        async Task<(CascadePendingReason Source, CascadePendingReason Consumer)> HeldAsync()
        {
            var (source, consumer, _) = await WithIntentAsync(w, intent, changed);
            return (source, consumer);
        }
    }

    /// <summary>An intent older than the limit holds nothing; a new change that merged into it holds again.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Hold_counts_from_the_last_change()
    {
        var w = await ArrangeAsync();
        var intent = RecalcIntents.ForOpenedPeriods(w.Source.ProjectId, [w.Source.PeriodKey.Value])!;
        Assert.Equal(CascadePendingReason.NotQueuedOverdue, (await WithIntentAsync(w, intent, DateTime.UtcNow.AddHours(-1))).Source);

        var changedAgain = intent with
        {
            PayloadJson = intent.PayloadJson.Replace(
                "{", "{\"changedAt\":\"" + DateTime.UtcNow.ToString("s", System.Globalization.CultureInfo.InvariantCulture) + "\",", StringComparison.Ordinal),
        };
        Assert.Equal(CascadePendingReason.NotQueued, (await WithIntentAsync(w, changedAgain, DateTime.UtcNow.AddHours(-1))).Source);
    }

    /// <summary>
    /// The gate reads the intents of every project that are being dispatched and the long lists of all: one with an unreadable payload
    /// must not stop submit everywhere.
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

    /// <summary>
    /// The person followed the advice of the warning: the month was calculated after the change, so its numbers are not old although
    /// the intent still waits. A run that read the data before the change proves nothing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Overdue_warning_ends_when_the_month_was_calculated_after_the_change()
    {
        var w = await ArrangeAsync();
        var changed = DateTime.UtcNow.AddHours(-1);
        var intent = RecalcIntents.ForOpenedPeriods(w.Source.ProjectId, [w.Source.PeriodKey.Value])!;

        await RunAsync(w.Source, changed.AddMinutes(-1));
        await RunAsync(w.Consumer, changed.AddMinutes(10));
        Assert.Equal(CascadePendingReason.NotQueuedOverdue, (await WithIntentAsync(w, intent, changed)).Source);

        await RunAsync(w.Source, changed.AddMinutes(10));
        Assert.Equal(CascadePendingReason.None, (await WithIntentAsync(w, intent, changed)).Source);

        // The approval of a source sheet: the consumer reads it directly, so its own run is enough.
        var approval = RecalcIntents.ForSourceApproval(
            w.Consumer.DocumentId, w.Source.SheetDefId, w.Source.PeriodKey.Value, SourceApprovalChange.Approved, 1, null, changed);
        Assert.Equal(CascadePendingReason.None, (await WithIntentAsync(w, approval, changed, autoBindings: [])).Consumer);
        await RunAsync(w.Consumer, changed.AddMinutes(-1));
        Assert.Equal(CascadePendingReason.NotQueuedOverdue, (await WithIntentAsync(w, approval, changed, autoBindings: [])).Consumer);

    }

    /// <summary>The current run of the month, with the scope it recorded.</summary>
    private async Task RunAsync(TestDocument document, DateTime startedAt, string scope = ModuleProfile.DocumentInputsScope)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await db.CalculationRuns
            .Where(r => r.ProjectId == document.ProjectId && r.Status == CalculationRun.CurrentStatus)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, startedAt, document.DocumentId);
        run.Complete("Succeeded", startedAt.AddSeconds(1), $$"""{"inputsScope":"{{scope}}"}""", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
    }

    /// <summary>The answers for the three documents while the intent waits; due far in the future, so no dispatcher takes it.</summary>
    /// <param name="w">The documents.</param>
    /// <param name="intent">The intent.</param>
    /// <param name="createdAt">When its change was made.</param>
    /// <param name="autoBindings">Edges that follow the cells of the source; <c>null</c> - all.</param>
    private async Task<(CascadePendingReason Source, CascadePendingReason Consumer, CascadePendingReason Other)> WithIntentAsync(
        World w, RecalcIntent intent, DateTime createdAt, IReadOnlyCollection<int>? autoBindings = null)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        const string error = "The queue does not answer.";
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

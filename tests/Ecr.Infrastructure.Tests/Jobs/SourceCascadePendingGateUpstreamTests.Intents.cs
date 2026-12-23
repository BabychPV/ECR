using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Waiting_part_of_a_publish_holds_its_document_and_the_consumers_in_its_year()
    {
        var w = await ArrangeAsync();

        Assert.Equal(
            (CascadePendingReason.NotQueued, CascadePendingReason.NotQueued, CascadePendingReason.None),
            await WithIntentAsync(w, Part(w.Source.DocumentId, w.Year), DateTime.UtcNow));
        Assert.Equal(
            (CascadePendingReason.None, CascadePendingReason.None, CascadePendingReason.None),
            await WithIntentAsync(w, Part(w.Source.DocumentId, w.Year + 1), DateTime.UtcNow));

        // The number of this document is the start of the other number.
        Assert.Equal(
            (CascadePendingReason.None, CascadePendingReason.None, CascadePendingReason.None),
            await WithIntentAsync(w, Part((w.Source.DocumentId * 10) + 2, w.Year), DateTime.UtcNow));

        static RecalcIntent Part(long document, int year)
            => RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(document, year, [(year * 100) + 1]));
    }

    /// <summary>The publish has not been split into documents: found by the binding, also of a methodology that imports the published one.</summary>
    /// <param name="imported">The published methodology is a library of the bound one.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Waiting_publish_holds_the_documents_bound_to_it_and_their_consumers(bool imported)
    {
        var w = await ArrangeAsync();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var published = await VersionAsync(db, new DateOnly(w.Year, 1, 1));
        var bound = published;
        if (imported)
        {
            bound = await VersionAsync(db, new DateOnly(w.Year, 1, 1));
            db.MethodologyImports.Add(new MethodologyImport(bound.Id, published.MethodologyId, bound.MethodologyId));
        }

        var binding = new CalculationBinding(w.Source.TableDefId, w.Source.ColumnDefIds[0], bound.MethodologyId, "E", "{}");
        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync();
        try
        {
            Assert.Equal(
                (CascadePendingReason.NotQueued, CascadePendingReason.NotQueued, CascadePendingReason.None),
                await WithIntentAsync(w, RecalcIntents.ForMethodologyPublish(published.MethodologyId, published.Id), DateTime.UtcNow));

            // In force only from the next year.
            var later = await VersionAsync(db, new DateOnly(w.Year + 1, 1, 1), published.MethodologyId);
            Assert.Equal(
                (CascadePendingReason.None, CascadePendingReason.None, CascadePendingReason.None),
                await WithIntentAsync(w, RecalcIntents.ForMethodologyPublish(later.MethodologyId, later.Id), DateTime.UtcNow));
        }
        finally
        {
            await db.CalculationBindings.Where(b => b.Id == binding.Id).ExecuteDeleteAsync();
        }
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

    private static async Task<MethodologyVersion> VersionAsync(EcrDbContext db, DateOnly from, int? methodologyId = null)
    {
        if (methodologyId is null)
        {
            var methodology = new Methodology(
                EcrCode.Create($"WP_{Guid.NewGuid():N}"[..11].ToUpperInvariant()),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "waiting publish" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        var version = new MethodologyVersion(
            methodologyId.Value, from.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture), CalculationLevel.Configuration,
            createdByUserId: 1, DateTime.UtcNow);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.MethodologyVersion SET Status = {(byte)TemplateVersionStatus.Published}, EffectiveFrom = {from}, PublishedAt = SYSUTCDATETIME(), ChangeReason = N'test' WHERE Id = {version.Id}");
        return version;
    }

    /// <summary>The answers for the three documents while the intent waits; due far in the future, so no dispatcher takes it.</summary>
    private async Task<(CascadePendingReason Source, CascadePendingReason Consumer, CascadePendingReason Other)> WithIntentAsync(
        World w, RecalcIntent intent, DateTime createdAt, IReadOnlyCollection<int>? autoBindings = null)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            VALUES ({intent.Kind}, {intent.DedupKey}, {intent.PayloadJson}, {createdAt}, '2099-01-01', 1)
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

using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-binding-change-marks-months: a change of a calculation binding makes the calculated months of its table out of date until the next
/// calculation - in the list, the card, the map and the results panels. Approved sheets, months saved with the archive and records older
/// than the rule are left alone.
/// </summary>
/// <remarks>Mutation proof: drop <c>StaleBindingChanges.Branch</c> from the staleness queries - the tests that expect a mark are red.</remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const string OutputWithResults = "E_CO2";
    private const string OutputWithoutResults = "E_NEW";

    /// <summary>Open and closed month, both layouts, an output with results and one that has none yet; the next run lifts the mark.</summary>
    [Theory]
    [InlineData(TemplateLayout.PerMonthCopies, OutputWithResults, false)]
    [InlineData(TemplateLayout.PerMonthCopies, OutputWithoutResults, false)]
    [InlineData(TemplateLayout.PerMonthCopies, OutputWithoutResults, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, OutputWithResults, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, OutputWithoutResults, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Binding_change_marks_the_calculated_month_until_the_next_run(TemplateLayout layout, string output, bool closed)
    {
        var (db, chain) = await YearChainAsync(layout);
        await using var _ = db;
        try
        {
            var view = layout == TemplateLayout.YearWithMonthColumns ? YearAnchor : YearMonth;
            var version = await BoundVersionAsync(db, chain, output);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            if (closed)
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {YearMonth}");
            }

            Assert.False((await CardAsync(db, chain, view)).ResultsStale);

            var changedAt = Now.AddHours(1);
            await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, changedAt);

            var card = await CardAsync(db, chain, view);
            Assert.True(card.ResultsStale);
            Assert.True(Math.Abs((card.ResultsStaleSince!.Value - changedAt).TotalSeconds) < 1, $"{card.ResultsStaleSince:O}");
            await AssertEveryReaderAsync(db, chain, stale: true);

            await ReleaseMonthRunsAsync(db, chain);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now.AddHours(2));

            Assert.False((await CardAsync(db, chain, view)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>Control: a record made before the rule (its operation name) and a change that alters no number do not mark.</summary>
    [Theory]
    [InlineData(CalculationBindingChange.Create)]
    [InlineData(CalculationBindingChange.Update)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Old_binding_record_does_not_mark(string operation)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await BindingRecordAsync(db, chain, version.BindingId, operation, Now.AddHours(1));

            Assert.False((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// The owner's rule: a change after the approval does not mark the approved sheet; when the sheet returns to work, the mark is there.
    /// A change just before the approval marks even the approved sheet: the approval did not see it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Approved_sheet_is_marked_only_after_it_returns_to_work()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            var state = await ApprovedAsync(db, chain, Now.AddHours(1));

            await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(2));
            Assert.False((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: false);

            state.Reopen(Me, "back to work", Now.AddHours(3));
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.True((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: true);

            // Approved again without a calculation: the change is older than the signature, so the mark stays.
            state.Submit(Me, Now.AddHours(4));
            state.Approve(Me, Now.AddHours(5));
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.True((await CardAsync(db, chain, YearMonth)).ResultsStale);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>A run that started while the sheet was approved did not calculate it: after the reopening the mark is still there.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Run_over_an_approved_sheet_does_not_lift_the_mark()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            var state = await ApprovedAsync(db, chain, Now.AddHours(1));
            await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(2));
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now.AddHours(3));
            Assert.False((await CardAsync(db, chain, YearMonth)).ResultsStale);

            state.Reopen(Me, "back to work", Now.AddHours(4));
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.True((await CardAsync(db, chain, YearMonth)).ResultsStale);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>A month whose calculated values were saved with the archive shows the saved bindings: no mark, not listed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Month_saved_with_the_archive_is_not_marked()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(1));
            Assert.True((await CardAsync(db, chain, YearMonth)).ResultsStale);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt) VALUES ({YearMonth}, 1, {Now});");
            Assert.False((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {YearMonth};");
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    private static async Task AssertEveryReaderAsync(EcrDbContext db, TestDocument chain, bool stale)
    {
        Assert.Equal(stale, (await StaleResultsQuery.Documents(db, YearMonth).Select(r => r.DocumentId).ToListAsync()).Contains(chain.DocumentId));
        Assert.Equal(
            stale,
            (await StaleResultsByIdsQuery.PeriodDocuments(db, YearMonth).Select(r => r.DocumentId).ToListAsync()).Contains(chain.DocumentId));

        var methodologies = new MethodologyStore(db);
        Assert.Equal(
            stale, (await methodologies.GetCalculationFreshnessAsync(chain.DocumentId, YearMonth, null, CancellationToken.None)).IsStale);
        Assert.Equal(
            stale,
            (await methodologies.GetCalculationFreshnessManyAsync(chain.DocumentId, [YearMonth], null, CancellationToken.None))[YearMonth].IsStale);
    }

    /// <summary>A published methodology whose output is bound to a column of the table.</summary>
    private static async Task<(int VersionId, int MethodologyId, int BindingId)> BoundVersionAsync(
        EcrDbContext db, TestDocument chain, string output)
    {
        var versionId = await VersionAsync(db);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE calc.MethodologyVersion
               SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1, EffectiveFrom = '20260101', ChangeReason = N'test'
             WHERE Id = {versionId};
            """);
        var methodologyId = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Id == versionId).Select(v => v.MethodologyId).SingleAsync(CancellationToken.None);
        var binding = new CalculationBinding(chain.TableDefId, chain.ColumnDefIds[1], methodologyId, output, "{}");
        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync(CancellationToken.None);
        return (versionId, methodologyId, binding.Id);
    }

    private static Task<int> BindingRecordAsync(EcrDbContext db, TestDocument chain, int bindingId, string operation, DateTime at)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO aud.StructureChange
                (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, ChangedByUserId)
            VALUES ({at}, {chain.TemplateVersionId}, {CalculationBindingChange.BindingEntityType}, {bindingId}, 1, {operation}, {Me});
            """);

    private static async Task<ApprovalState> ApprovedAsync(EcrDbContext db, TestDocument chain, DateTime at)
    {
        var state = new ApprovalState(chain.DocumentId, chain.SheetDefId, YearMonth);
        state.Submit(Me, at.AddMinutes(-1));
        state.Approve(Me, at);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync(CancellationToken.None);
        return state;
    }
}

using Ecr.Application.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-row-filter-change-marks-months: a change of the row activity filter of a methodology marks the calculated months of its bound tables
/// by the same text as a change of a binding.
/// </summary>
/// <remarks>Mutation proof: drop the second source of <c>StaleBindingChanges.Branch</c> - the first and the third test are red.</remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    /// <summary>Marked until the next run, also when the month has no result of the methodology (the filter had left every row out).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Row_filter_change_marks_the_calculated_month_until_the_next_run()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var filtered = await BoundVersionAsync(db, chain, OutputWithoutResults);
            await MonthRunAsync(db, chain, await VersionAsync(db), YearMonth, Now);
            Assert.False((await CardAsync(db, chain, YearMonth)).ResultsStale);

            await FilterRecordAsync(db, chain, filtered.MethodologyId, Now.AddHours(1));
            Assert.True((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: true);

            await ReleaseMonthRunsAsync(db, chain);
            await MonthRunAsync(db, chain, filtered.VersionId, YearMonth, Now.AddHours(2));
            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>Controls: a script in force, a binding that is switched off - the filter reaches no number of the month.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Row_filter_that_reaches_no_number_does_not_mark(bool script)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            if (script)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE calc.MethodologyVersion SET Engine = 1 WHERE Id = {version.VersionId}");
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE Id = {version.BindingId}");
            }

            await FilterRecordAsync(db, chain, version.MethodologyId, Now.AddHours(1));

            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>An approved sheet is not marked by a later change of the filter; after it returns to work it is.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Row_filter_change_marks_an_approved_sheet_only_after_it_returns_to_work()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            var state = await ApprovedAsync(db, chain, Now.AddHours(1));
            await FilterRecordAsync(db, chain, version.MethodologyId, Now.AddHours(2));
            await AssertEveryReaderAsync(db, chain, stale: false);

            state.Reopen(Me, "back to work", Now.AddHours(3));
            await db.SaveChangesAsync(CancellationToken.None);
            await AssertEveryReaderAsync(db, chain, stale: true);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>A change of the filter that reached no calculated month (its operation name) starts no work and marks nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    public async Task Row_filter_record_without_reached_months_does_not_mark()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await FilterRecordAsync(db, chain, version.MethodologyId, Now.AddHours(1), CalculationBindingChange.Update);

            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>Under the version of the test document, not 0: a global record would wake the nightly tests of the shared database.</summary>
    private static Task<int> FilterRecordAsync(
        EcrDbContext db, TestDocument chain, int methodologyId, DateTime at, string operation = CalculationBindingChange.UpdatePublished)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO aud.StructureChange
                (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, ChangedByUserId)
            VALUES ({at}, {chain.TemplateVersionId}, N'calc.MethodologyRowFilter', {methodologyId}, 1, {operation}, {Me});
            """);
}

using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>fx-binding-change-marks-months: the store that says which months a change of a binding reaches and where numbers are approved.</summary>
public sealed partial class DocumentStaleResultsStoreTests
{
    /// <summary>The calculated month is listed (not the month without a run), with the state of the original sheet.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Calculated_months_of_the_table_carry_the_approval()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.YearWithMonthColumns);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            var store = new BindingMonthStore(db);

            var month = Assert.Single(await store.ListCalculatedAsync(chain.TableDefId, CancellationToken.None));
            Assert.Equal((chain.DocumentId, YearMonth, false), (month.DocumentId, month.PeriodKey, month.Approved));

            await ApprovedAsync(db, chain, Now.AddHours(1));
            Assert.True(Assert.Single(await store.ListCalculatedAsync(chain.TableDefId, CancellationToken.None)).Approved);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>An approved sheet counts when the current run holds results of the output; an output without results alters nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Approved_sheet_counts_only_with_results_of_the_output()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            var store = new BindingMonthStore(db);
            BindingNumbersQuestion Ask(string output, bool on)
                => new(chain.TableDefId, chain.ColumnDefIds[1], version.MethodologyId, output, on);

            Assert.Empty(await store.ListSignedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));

            await ApprovedAsync(db, chain, Now.AddHours(1));
            var signed = Assert.Single(await store.ListSignedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));
            Assert.Equal(new SignedSheetMonth(chain.DocumentId, YearMonth, chain.SheetDefId, null, Approved: true, chain.TemplateVersionId), signed);

            Assert.Empty(await store.ListSignedWithNumbersAsync(Ask(OutputWithoutResults, false), CancellationToken.None));

            // Results without a table instance: the next run would calculate the approved sheet, so a binding switched on counts.
            Assert.Single(await store.ListSignedWithNumbersAsync(Ask(OutputWithoutResults, true), CancellationToken.None));
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// A run that started at the moment of the change or later counts, current or still running; an older one only when it is still running
    /// and the caller asks for it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Run_that_overlaps_the_change_is_found()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            var store = new BindingMonthStore(db);
            Task<bool> AskAsync(DateTime since, bool alsoRunning)
                => store.RunOverlapsAsync(chain.TableDefId, since, alsoRunning, CancellationToken.None);

            Assert.False(await AskAsync(Now, alsoRunning: true));

            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            Assert.True(await AskAsync(Now, alsoRunning: false));
            Assert.False(await AskAsync(Now.AddSeconds(1), alsoRunning: true));

            var running = new CalculationRun(chain.ProjectId, YearMonth, triggeredByUserId: null, Now, chain.DocumentId);
            db.CalculationRuns.Add(running);
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.True(await AskAsync(Now.AddSeconds(1), alsoRunning: true));
            Assert.False(await AskAsync(Now.AddSeconds(1), alsoRunning: false));
            running.Supersede();
            await db.SaveChangesAsync(CancellationToken.None);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>The question of the publication log: column, output, number of approved months and examples.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Approved_months_of_added_bindings_are_counted_with_examples()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await ApprovedAsync(db, chain, Now.AddHours(1));

            var line = Assert.Single(
                await new BindingMonthStore(db).ListApprovedOfAddedAsync(version.MethodologyId, 1, 10, CancellationToken.None));

            Assert.Equal((OutputWithResults, 1, 1), (line.OutputCode, line.ApprovedMonths, line.WithNumbers));
            Assert.Equal($"document {chain.DocumentId} month {YearMonth}", line.Examples);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }
}

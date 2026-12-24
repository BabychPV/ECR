using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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

            var month = Assert.Single(await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None));
            Assert.Equal((chain.DocumentId, YearMonth, false), (month.DocumentId, month.PeriodKey, month.Approved));

            await ApprovedAsync(db, chain, Now.AddHours(1));
            Assert.True(Assert.Single(await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None)).Approved);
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

            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));

            var state = await ApprovedAsync(db, chain, Now.AddHours(1));
            var signed = Assert.Single(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));
            Assert.Equal(new ApprovedSheetNumbers(chain.DocumentId, YearMonth, chain.SheetDefId, null), signed);

            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithoutResults, false), CancellationToken.None));

            // Results without a table instance: the next run would calculate the approved sheet, so a binding switched on counts.
            Assert.Single(await store.ListApprovedWithNumbersAsync(Ask(OutputWithoutResults, true), CancellationToken.None));

            // An approval that holds its bindings keeps its number: no change of a binding counts, so the open months are not blocked by it.
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var held = await new ApprovedContentStore(db).CaptureAsync(chain.SheetDefId, CancellationToken.None);
                state.HoldApprovedContent(held.BindingSetId, held.RowMark);
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));
            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, true), CancellationToken.None));
            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithoutResults, true), CancellationToken.None));
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// A column of the whole year shows the number of the first month in every month: an approval of September that does not know its
    /// bindings counts, although September itself has no result. A month column does not ask the first month.
    /// </summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-result-held-binding")]
    public async Task Approved_month_counts_with_the_number_of_the_year(bool monthColumn, int expected)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.YearWithMonthColumns);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cfg.ColumnDef SET IsMonthColumn = {monthColumn}, MonthNumber = {(monthColumn ? 9 : (int?)null)}
                 WHERE Id = {chain.ColumnDefIds[1]};
                UPDATE cfg.TableDef SET LayoutKind = {(int)TableLayoutKind.MonthsInColumns} WHERE Id = {chain.TableDefId};
                """);
            await MonthRunAsync(db, chain, version.VersionId, YearAnchor, Now);
            await ApprovedAsync(db, chain, Now.AddHours(1));

            var signed = await new BindingMonthStore(db).ListApprovedWithNumbersAsync(
                new BindingNumbersQuestion(chain.TableDefId, chain.ColumnDefIds[1], version.MethodologyId, OutputWithResults, false),
                CancellationToken.None);

            Assert.Equal(expected, signed.Count);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {chain.ProjectId} AND Status = N'Current';");
        }
    }

    /// <summary>
    /// A run that started at the moment of the change or later counts, current or still running; an older one only when it is still running
    /// and the caller asks for it. A run of a whole year counts only when it is of a project that has the table.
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
                => store.RunOverlapsAsync([chain.TableDefId], since, alsoRunning, CancellationToken.None);

            // A run of a whole year that nobody finished, of a project without the table: it cannot have calculated its months.
            var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
            var foreign = new CalculationRun(other.ProjectId, periodKey: null, triggeredByUserId: null, Now);
            db.CalculationRuns.Add(foreign);
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.False(await AskAsync(Now, alsoRunning: true));
            foreign.Supersede();

            var year = new CalculationRun(chain.ProjectId, periodKey: null, triggeredByUserId: null, Now);
            db.CalculationRuns.Add(year);
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.True(await AskAsync(Now, alsoRunning: false));
            year.Supersede();
            await db.SaveChangesAsync(CancellationToken.None);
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
}

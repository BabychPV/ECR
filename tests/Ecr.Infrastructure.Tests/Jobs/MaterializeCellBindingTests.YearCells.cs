// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.YearCells.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>pi-binding-year: cells a year table keeps in its first month: of the month of their row, or of the whole year.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// The row of March lies in a table kept in January. January is closed and that is nothing to it; March approved holds the number back,
    /// and March returned lets it in.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_of_a_row_of_March_asks_March_and_not_the_month_that_keeps_the_table()
    {
        var stand = await RowOfMarchAsync();
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 90 * 24, _ => 1m);
        await stand.SetStateAsync(202601, PeriodState.Closed);
        await using var provider = await YearProviderAsync();

        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        var audit = await stand.AuditCountAsync();
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal(audit, await stand.AuditCountAsync());

        var march = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, 202603);
        march.Submit(userId: 1, AfterAll);
        march.Approve(userId: 1, AfterAll);
        stand.Db.ApprovalStates.Add(march);
        await stand.Db.SaveChangesAsync();
        await stand.PointsAsync(Local2026.AddDays(65).AddMinutes(30), 10, _ => 1m);
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
        var waits = Assert.Single(await WaitingAsync(stand));
        Assert.Equal(("754", WaitingValueReason.ApprovedMonth, column), (waits.Value, waits.Reason, waits.ColumnDefId));
        Assert.Contains("202603", waits.BlockersJson, StringComparison.Ordinal);

        await stand.Db.ApprovalStates.Where(a => a.DocumentId == stand.Chain.DocumentId).ExecuteDeleteAsync();
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 754m)], await NumbersAsync(stand));
        Assert.Empty(await WaitingAsync(stand));
    }

    /// <summary>The mark of a person lies where the table keeps the cell, not in the month of the row.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_typed_over_in_a_row_of_March_stays()
    {
        var stand = await RowOfMarchAsync();
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 90 * 24, _ => 1m);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.Db.CellValues.Where(c => c.PeriodKeyValue == 202601 && c.TableRowId == stand.Chain.RowIds[0] && c.ColumnDefId == column)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ValueNumeric, 5m));
        stand.Db.CellFormulaOverrides.Add(CellFormulaOverride.ReplacingPi(
            new CellAddress(stand.Chain.PeriodKey, stand.Chain.RowIds[0], column), stand.Chain.TableInstanceId, binding.Id,
            "manual instead of PI (test)", await CellSourceBindingTestKit.AnyUserIdAsync(stand.Db), AfterAll));
        await stand.Db.SaveChangesAsync();
        await stand.PointsAsync(Local2026.AddDays(65).AddMinutes(30), 10, _ => 1m);
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
        Assert.Equal(754m, (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].Value);
    }

    /// <summary>One cell for the whole year: the newest month with data decides, whatever order the jobs of the months come in.</summary>
    [Theory]
    [InlineData("1,2,3")]
    [InlineData("3,2,1")]
    [InlineData("2,1,3")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_of_the_whole_year_is_that_of_the_newest_month_with_data(string order)
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var february = Local2026.AddMonths(1);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await stand.PointsAsync(february, 28 * 24, _ => 2m);
        await using var provider = await YearProviderAsync();

        foreach (var month in order.Split(',').Select(m => int.Parse(m, System.Globalization.CultureInfo.InvariantCulture)))
        {
            await RunMonthAsync(provider, stand, month);
        }

        Assert.Equal([(202601, column, 1344m)], await NumbersAsync(stand));

        // The source has taken the points of February back: January is the newest month with data now.
        _ = await new CollectionStore(stand.Db, new TestClock(AfterAll)).DeleteMissingRawPointsAsync(
            stand.EntityId, stand.Field, february, february.AddDays(28), [], CancellationToken.None);
        await RunMonthAsync(provider, stand, 2);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
    }

    /// <summary>
    /// A number shared by all months is written under the locks of the year: the writer takes them per document (the structure, the sheets,
    /// their states). Nothing else grows with documents.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_of_the_whole_year_costs_only_the_locks_of_the_year_for_more_documents()
    {
        const int locksOfDocument = 3;
        var ordinary = (Few: await CommandsAsync(yearLayout: false, documents: 2), Many: await CommandsAsync(yearLayout: false, documents: 6));
        var year = (Few: await CommandsAsync(yearLayout: true, documents: 2, ofYear: true), Many: await CommandsAsync(yearLayout: true, documents: 6, ofYear: true));

        var (ordinaryGrowth, yearGrowth) = (ordinary.Many.Total - ordinary.Few.Total, year.Many.Total - year.Few.Total);
        Assert.True(
            yearGrowth <= ordinaryGrowth + (4 * locksOfDocument),
            $"Four documents more cost {yearGrowth} commands for a number of the year and {ordinaryGrowth} in an ordinary table.\n{year.Many.Format()}");
    }

    /// <summary>A year table with its months in rows; the only row belongs to March.</summary>
    private async Task<Stand> RowOfMarchAsync(int documents = 1)
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents, months: 3, TableLayoutKind.PerPeriodInstance);
        var row = stand.Chain.RowDefIds[0];
        await stand.Db.RowDefs.Where(r => r.Id == row).ExecuteUpdateAsync(s => s.SetProperty(r => r.MonthNumber, (byte?)3));
        return stand;
    }

    private async Task<ServiceProvider> YearProviderAsync(Action<IServiceCollection>? change = null)
    {
        var provider = BuildProvider(change);
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        return provider;
    }

    /// <summary>The job of one month over its own points.</summary>
    private static async Task RunMonthAsync(ServiceProvider provider, Stand stand, int month)
    {
        var (documentId, tableDefId, period) = (stand.Chain.DocumentId, stand.Chain.TableDefId, 202600 + month);
        var instance = await stand.Db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == documentId && i.TableDefId == tableDefId && i.PeriodKeyValue == period)
            .Select(i => i.Id)
            .SingleAsync();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, documentId, instance, period, Local2026.AddMonths(month - 1), Local2026.AddMonths(month)),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }
}

// tests/Ecr.Infrastructure.Tests/Jobs/MaterializeCellBindingTests.YearLayout.cs
using System.Runtime.CompilerServices;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>pi-binding-year: cells of a template whose sheets show the whole year, bound to PI, through the real job and the real writer.</summary>
public sealed partial class MaterializeCellBindingTests
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>
    /// The writer read the description of the table for every document, then the document, then its whole table: with a thousand documents
    /// a thousand times. A cell of its own month needs none of it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_document_of_a_year_layout_costs_no_more_commands_than_an_ordinary_one()
    {
        var ordinary = (Few: await CommandsAsync(yearLayout: false, documents: 2), Many: await CommandsAsync(yearLayout: false, documents: 6));
        var year = (Few: await CommandsAsync(yearLayout: true, documents: 2), Many: await CommandsAsync(yearLayout: true, documents: 6));

        var (ordinaryGrowth, yearGrowth) = (ordinary.Many.Total - ordinary.Few.Total, year.Many.Total - year.Few.Total);
        Assert.True(
            yearGrowth <= ordinaryGrowth,
            $"Four documents more cost {yearGrowth} commands in a year layout and {ordinaryGrowth} in an ordinary one.\n{year.Many.Format()}");
    }

    /// <summary>Twelve windows of one tag: each number goes to its own month and nowhere else; an approved month keeps its number.</summary>
    /// <remarks>A guard: the job was already right here before the writer was changed.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task Each_month_of_a_year_layout_gets_its_own_number_and_an_approved_one_keeps_it()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 12);
        await using var cleanup = stand;
        for (var month = 1; month <= 12; month++)
        {
            await stand.BindAsync(month, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        }

        await stand.PointsAsync(Local2026, 365 * 24, _ => 1m);
        await using var provider = BuildProvider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await RunYearAsync(provider, stand);

        Assert.Equal(
            [.. Enumerable.Range(1, 12).Select(m => (202600 + m, stand.Month(m), (decimal?)(DateTime.DaysInMonth(2026, m) * 24)))],
            await NumbersAsync(stand));

        var march = new ApprovalState(stand.Chain.DocumentId, stand.Chain.SheetDefId, 202603);
        march.Submit(userId: 1, AfterAll);
        march.Approve(userId: 1, AfterAll);
        stand.Db.ApprovalStates.Add(march);
        await stand.Db.SaveChangesAsync();
        await stand.PointsAsync(Local2026.AddDays(65).AddMinutes(30), 10, _ => 1m);
        await RunYearAsync(provider, stand);

        Assert.Equal(744m, Assert.Single(await NumbersAsync(stand), n => n.Period == 202603).Value);
        var waits = Assert.Single(await WaitingAsync(stand));
        Assert.Equal(("754", 202603, stand.Month(3)), (waits.Value, waits.PeriodKey, waits.ColumnDefId));
    }

    private async Task<CommandTallySnapshot> CommandsAsync(bool yearLayout, int documents, bool ofYear = false)
    {
        var stand = await YearLayoutStandAsync(yearLayout, documents, months: 1);
        await using var cleanup = stand;
        var column = ofYear ? stand.Chain.ColumnDefIds[1] : stand.Month(1);
        await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await using var provider = BuildProvider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);

        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await RunInScopeAsync(provider, stand);
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        Assert.Equal(documents, await stand.Db.CellValues.CountAsync(c => c.PeriodKeyValue == 202601 && c.ColumnDefId == column && c.ValueNumeric == 744m));
        return counter.Tally.Snapshot();
    }

    /// <summary>The job of January over the points of the whole year: it folds every month a window of which the points touch.</summary>
    private static async Task RunYearAsync(ServiceProvider provider, Stand stand)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(365)),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    /// <summary>Every number of the document: the month it is kept in, its column and the number.</summary>
    private static async Task<List<(int Period, int Column, decimal? Value)>> NumbersAsync(Stand stand)
    {
        var rows = await (
                from i in stand.Db.TableInstances.AsNoTracking()
                where i.DocumentId == stand.Chain.DocumentId
                join r in stand.Db.TableRows.AsNoTracking() on new { i.PeriodKeyValue, i.Id } equals new { r.PeriodKeyValue, Id = r.TableInstanceId }
                join c in stand.Db.CellValues.AsNoTracking() on new { r.PeriodKeyValue, r.Id } equals new { c.PeriodKeyValue, Id = c.TableRowId }
                orderby c.PeriodKeyValue
                select new { c.PeriodKeyValue, c.ColumnDefId, c.ValueNumeric })
            .ToListAsync();
        return [.. rows.Select(r => (r.PeriodKeyValue, r.ColumnDefId, r.ValueNumeric))];
    }

    /// <summary>A project by months with the columns M1..M12, a table instance per month and one row.</summary>
    private async Task<Stand> YearLayoutStandAsync(
        bool yearLayout, int documents, int months, TableLayoutKind layout = TableLayoutKind.MonthsInColumns,
        int columns = 2, TableRowMode rowMode = TableRowMode.Fixed)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(
            202601, columnCount: columns, rowCount: 1, rowMode, layoutKind: layout, monthColumns: 12);
        for (var month = 2; month <= months; month++)
        {
            await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202600 + month));
        }

        var db = builder.CreateContext();
        if (yearLayout)
        {
            await db.TemplateVersions.Where(v => v.Id == chain.TemplateVersionId)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        }

        var stand = await StandAsync(builder, chain, db, PeriodState.Open);
        for (var month = 2; month <= months; month++)
        {
            await stand.SetStateAsync(202600 + month, PeriodState.Open);
        }

        for (var i = 1; i < documents; i++)
        {
            await stand.AddDocumentAsync(months);
        }

        return stand;
    }
}

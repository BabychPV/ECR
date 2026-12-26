// tests/Ecr.Infrastructure.Tests/Jobs/SourceImpactCascadeParityTests.Approval.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F217: the page of January of a source read when approved holds a number of March as well. Its approval shows March to the readers, its
/// reopening takes March away; both the dialog and the calculations have to name the two months.
/// </summary>
public sealed partial class SourceImpactCascadeParityTests
{
    private static readonly int[] JanuaryAndMarch = [1, 3];

    /// <remarks>
    /// MUTATIONS: the month of the page alone in <c>SourceImpactAssessor.CascadeMonthsAsync</c> - red (the dialog); in
    /// <c>SourceApprovalChangeTrigger.ApplyApprovalChangeAsync</c> - red (the calculations).
    /// </remarks>
    [Theory]
    [InlineData(SourceApprovalChange.Approved)]
    [InlineData(SourceApprovalChange.Reopened)]
    [Trait("Finding", "F217")]
    public async Task Approval_of_the_page_of_January_reaches_every_month_it_holds(SourceApprovalChange change)
    {
        var (source, consumer, sheetDefId, bindingId) = await JanuaryPageWithMarchAsync(DocumentSourceState.ApprovedOnly);

        var impact = await AssessAsync(source, sheetDefId, change, null, withPlan: true);
        await using (var host = NewHost())
        {
            await new SourceApprovalChangeTrigger(host.Db, Scheduler(host))
                .OnSourceSheetApprovalChangedAsync(source.DocumentId, sheetDefId, YearKey, change, 42, CancellationToken.None);
        }

        var executed = await CascadedAsync(consumer, bindingId);

        Assert.Equal([SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(3)], executed);
        Assert.Equal(executed, Recalculated(impact, consumer));
        Assert.Equal(JanuaryAndMarch, impact.CascadeMonths);
    }

    /// <summary>"Recalculate the approved ones too" of the same page: with the months a person confirmed, or without them, both months.</summary>
    /// <remarks>MUTATION: the month of the page alone in <c>RequestApprovedDependentsRecalculationAsync</c> - red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "F217")]
    public async Task Approved_readers_of_every_month_the_page_holds_are_asked_for(bool monthsGiven)
    {
        var (source, _, sheetDefId, bindingId) = await JanuaryPageWithMarchAsync(DocumentSourceState.Any);
        await using (var host = NewHost())
        {
            Assert.Equal(
                2,
                await new SourceApprovalChangeTrigger(host.Db, Scheduler(host)).RequestApprovedDependentsRecalculationAsync(
                    source.DocumentId, sheetDefId, YearKey, monthsGiven ? JanuaryAndMarch : null, new ApprovedRecalculationOverride(9, "act"),
                    CancellationToken.None));
        }

        var months = (await RowsAsync($"{nameof(IRegistryImpactRecalculationJob)}~src-t{bindingId}-"))
            .Select(r => JsonDocument.Parse(r.Payload!).RootElement.GetProperty("month").GetInt32())
            .Order()
            .ToList();
        Assert.Equal(JanuaryAndMarch, months);
    }

    private async Task<(TestDocument Source, TestDocument Consumer, int SheetDefId, int BindingId)> JanuaryPageWithMarchAsync(DocumentSourceState state)
    {
        var world = await ArrangeAsync(spreadSource: false, crossMonth: false, approveFebruary: false, state);
        await using var db = Sql.CreateContext();
        await db.Projects.Where(p => p.Id == world.Source.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PeriodKind, PeriodKind.Monthly));
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({YearKey}, {world.Source.RowIds[0]}, {world.Source.MonthColumnDefIds[2]}, {world.Source.TableDefId}, 1, 0, 0)
            """);
        return world;
    }
}

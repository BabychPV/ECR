// tests/Ecr.Infrastructure.Tests/Jobs/SourceImpactCascadeParityTests.Approval.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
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

    /// <summary>
    /// The number of February was cleared on the page of January, so the page does not hold it any more. The approved February of the reader keeps
    /// the old number, and a person asks to recalculate the approved ones too: February has to be asked for.
    /// </summary>
    /// <remarks>MUTATION: <c>cascadeMonths: null</c> in <c>RecalculateApprovedDependentsHandler</c> - red, January and March only.</remarks>
    [Fact]
    [Trait("Finding", "F217")]
    public async Task The_approved_reader_of_a_month_cleared_on_the_page_of_January_is_asked_for()
    {
        const int UserId = 9;
        int[] cleared = [2];
        var (source, _, sheetDefId, bindingId) = await JanuaryPageWithMarchAsync(DocumentSourceState.Any, approveFebruary: true);
        var impact = await AssessAsync(source, sheetDefId, cleared);
        Assert.Contains(impact.Consumers, c => c.PeriodKey == SourceDependencyWorld.Period(2) && c.HasApprovedSheets);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission(SourceImpactCheck.RecalculateApprovedPermission).Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), source.DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        await using (var host = NewHost())
        {
            var assessor = new SourceImpactAssessor(
                host.Db, SourceDependencyWorld.Graph(host.Db), NewJob(host.Db), Trigger(host.Db, Scheduler(host)),
                periodStore: new PeriodStore(host.Db, new TestClock(Now)));
            await new RecalculateApprovedDependentsHandler(
                    access, user, Substitute.For<IDocumentStore>(), assessor, new SourceApprovalChangeTrigger(host.Db, Scheduler(host)),
                    Substitute.For<IAuditWriter>(), new TestClock(Now))
                .HandleAsync(source.DocumentId, sheetDefId, YearKey, impact.Hash, "act", CancellationToken.None, cleared);
        }

        var months = (await RowsAsync($"{nameof(IRegistryImpactRecalculationJob)}~src-t{bindingId}-"))
            .Select(r => JsonDocument.Parse(r.Payload!).RootElement.GetProperty("month").GetInt32())
            .Order()
            .ToList();
        Assert.Equal(FirstQuarter, months);
    }

    private async Task<(TestDocument Source, TestDocument Consumer, int SheetDefId, int BindingId)> JanuaryPageWithMarchAsync(
        DocumentSourceState state, bool approveFebruary = false)
    {
        var world = await ArrangeAsync(spreadSource: false, crossMonth: false, approveFebruary, state);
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

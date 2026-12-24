// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.ClosedProject.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-returned-month-old-inputs, question 2, case (c): while the project of the consumer was closed (archived), an APPROVED source
/// document was returned to work, changed and approved again. After the project is opened again
/// (<see cref="UnlockedMonthRecalculation.MarkAsync"/>), the draft month calculated from the older source data must be marked.
/// </summary>
/// <remarks>RED test (no repair in this lane): asserts the correct behaviour.</remarks>
public sealed partial class DocumentSourceIssuesAnyTests
{
    [Fact]
    [Trait("Requirement", "fx-returned-month-old-inputs")]
    public async Task Approved_source_changed_while_the_project_was_closed_marks_the_month_after_it_opens()
    {
        var w = await ArrangeAsync();
        var source = await SourceIssueWorld.AddStateAsync(
            sql, w.World.Source.DocumentId, w.World.Source.SheetDefId, March, Approved.AddHours(-4), Approved.AddHours(-3));
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        Assert.Empty(await OutdatedAsync(w));

        var project = w.World.Land.ProjectId;
        await SetProjectStatusAsync(project, ProjectStatus.Archived);

        await SourceIssueWorld.ReopenAsync(sql, source, Approved.AddHours(1));
        await ChangeSourceRowAsync(w);
        await using (var db = sql.CreateContext())
        {
            var state = await db.ApprovalStates.SingleAsync(s => s.Id == source);
            state.Submit(userId: 5, Approved.AddHours(2));
            state.Approve(userId: 6, Approved.AddHours(3));
            await db.SaveChangesAsync();
        }

        await SetProjectStatusAsync(project, ProjectStatus.Active);
        var queued = await OpenProjectAsync(project);

        var issues = await OutdatedAsync(w);
        Assert.True(
            issues.Count == 1 && issues[0].Kind == DraftKind && issues[0].SourceDocumentId == w.World.Source.DocumentId,
            $"expected: month {March} marked {DraftKind} by source {w.World.Source.DocumentId}; "
            + $"shown: [{string.Join(", ", issues.Select(i => $"{i.Kind}/{i.PeriodKey}/{i.SourceDocumentId}"))}], "
            + $"the opening queued {queued} month(s)");
    }

    private async Task SetProjectStatusAsync(int projectId, ProjectStatus status)
    {
        await using var db = sql.CreateContext();
        _ = await db.Projects.Where(p => p.Id == projectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status));
    }

    /// <summary>The opening of the project: the marks and the months to recalculate, as the window change and the activation ask.</summary>
    private async Task<int> OpenProjectAsync(int projectId)
    {
        await using var db = sql.CreateContext();
        var trigger = Substitute.For<ICalculationTrigger>();
        _ = trigger.FilterRecalculableAsync(Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<CalculationTarget>>().ToList());
        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(Approved.AddHours(4));
        var service = new UnlockedMonthRecalculation(db, trigger, Substitute.For<IBackgroundJobScheduler>(), clock);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var targets = await service.MarkAsync(new UnlockedMonths(projectId), CancellationToken.None);
        await transaction.CommitAsync();
        return targets.Count;
    }
}

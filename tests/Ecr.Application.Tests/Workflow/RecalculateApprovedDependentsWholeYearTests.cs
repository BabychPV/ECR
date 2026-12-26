// tests/Ecr.Application.Tests/Workflow/RecalculateApprovedDependentsWholeYearTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// "Recalculate the approved ones too" passes on the months the person has seen in the dialog: a month cleared on a page of another month is on no
/// page any more, so nothing else names it (F217). D-581, the whole year for a yearly or quarterly source, is the rule of the trigger
/// (<c>SourceImpactCascadeParityTests</c>).
/// </summary>
/// <remarks>MUTATION: the handler passes <c>null</c> - red.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Decision", "D-581")]
public sealed class RecalculateApprovedDependentsWholeYearTests
{
    private const long DocumentId = 98;
    private const int SheetDefId = 4;
    private const int PeriodKey = 202601;

    [Fact]
    public async Task The_months_of_the_dialog_reach_the_trigger()
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(SourceImpactCheck.RecalculateApprovedPermission).Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        var assessor = Substitute.For<ISourceImpactAssessor>();
        IReadOnlyCollection<int>? assessedMonths = null;
        assessor.AssessAsync(
                DocumentId, SheetDefId, PeriodKey, SourceApprovalChange.Edited,
                Arg.Do<IReadOnlyCollection<int>?>(m => assessedMonths = m), Arg.Any<CancellationToken>())
            .Returns(new SourceImpact(
                SourceApprovalChange.Edited, DocumentId, SheetDefId, PeriodKey, DocumentSourcePolicy.Warn, [202601],
                [new SourceImpactConsumer(1, "B", "LAND", 5, "LAND-26", "DOC-LAND", 202602, Approved: true, Sheets: [])], "h-jan")
            {
                CascadeMonths = [1],
            });
        var trigger = Substitute.For<ISourceApprovalChangeTrigger>();
        trigger.RequestApprovedDependentsRecalculationAsync(
                Arg.Any<long>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<IReadOnlyList<int>?>(),
                Arg.Any<ApprovedRecalculationOverride>(), Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await new RecalculateApprovedDependentsHandler(
                access, user, Substitute.For<IDocumentStore>(), assessor, trigger, Substitute.For<IAuditWriter>(), new TestClock(DateTime.UtcNow))
            .HandleAsync(DocumentId, SheetDefId, PeriodKey, "h-jan", "акт", CancellationToken.None, [1]);

        Assert.Equal(1, result.Queued);
        Assert.Equal([1], assessedMonths);
        await trigger.Received(1).RequestApprovedDependentsRecalculationAsync(
            DocumentId, SheetDefId, PeriodKey, Arg.Is<IReadOnlyList<int>?>(m => m != null && m.Count == 1 && m[0] == 1),
            Arg.Is<ApprovedRecalculationOverride>(o => o.UserId == 9 && o.Reason == "акт"),
            Arg.Any<CancellationToken>());
    }
}

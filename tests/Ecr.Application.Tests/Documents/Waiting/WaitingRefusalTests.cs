// tests/Ecr.Application.Tests/Documents/Waiting/WaitingRefusalTests.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents.Waiting;

/// <summary>fx-held-back-values-in-issues: a month approved between the plan and the write must not lose the number.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage1)]
[Trait("Requirement", "fx-held-back-values-in-issues")]
public sealed class WaitingRefusalTests
{
    [Fact]
    public void Only_a_refusal_by_a_month_that_keeps_its_values_is_planned_again()
    {
        var expected = new HashSet<EditDenyReason> { EditDenyReason.DocumentApproved, EditDenyReason.DependentMonthsLocked };
        if (SourceMonthRule.Keeps(DocumentStatus.Submitted))
        {
            expected.Add(EditDenyReason.DocumentSubmitted);
        }

        Assert.All(
            Enum.GetValues<EditDenyReason>(),
            reason => Assert.Equal(expected.Contains(reason), WaitingRefusal.NeedsNewPlan(Denied(reason.ToString()))));
    }

    [Fact]
    public void A_refusal_of_the_shared_rule_is_recognised_and_others_are_not()
    {
        Assert.True(WaitingRefusal.NeedsNewPlan(
            DependentMonthsRule.Denied(1, [202601], [new DependentMonthsBlock(3, "B", [202601])])));
        Assert.False(WaitingRefusal.NeedsNewPlan(new AccessDeniedException("ECR-ACCS-0403", "synthetic")));
        Assert.False(WaitingRefusal.NeedsNewPlan(new BusinessRuleException(
            "ECR-CELL-0422", "synthetic", new Dictionary<string, object?> { ["reason"] = nameof(EditDenyReason.DocumentApproved) })));
        Assert.False(WaitingRefusal.NeedsNewPlan(new InvalidOperationException("synthetic")));
    }

    private static AccessDeniedException Denied(string reason)
        => new("ECR-ACCS-0403", "synthetic", new Dictionary<string, object?> { ["reason"] = reason });
}

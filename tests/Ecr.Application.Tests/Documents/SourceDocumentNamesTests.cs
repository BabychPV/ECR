// tests/Ecr.Application.Tests/Documents/SourceDocumentNamesTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>source-month-names: every text about a source document takes one decision, <see cref="SourceDocumentNames"/>.</summary>
public sealed class SourceDocumentNamesTests
{
    private const long Document = 501;
    private const long First = 61;
    private const long Second = 62;
    private const int Anchor = 209801;

    /// <summary>
    /// One document with two sources, each open to another reader: the source month, the waiting publish and Issues agree about each of
    /// them, in one month and in the whole year.
    /// </summary>
    /// <remarks>MUTATION: another decision in one of the checks (<c>maySeeSource</c> always true, or <c>OfAsync</c> gives all) - red.</remarks>
    [Theory]
    [InlineData(First, false)]
    [InlineData(First, true)]
    [InlineData(Second, false)]
    [InlineData(Second, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "source-month-names")]
    public async Task Every_text_about_a_source_takes_one_decision(long open, bool year)
    {
        var profile = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build();
        var access = Access(profile, open);
        var maySee = SourceDocumentNames.For(access, profile);

        var issues = (await Issues(access).HandleAsync(Document, Anchor, null, CancellationToken.None, year)).SourceIssues!;

        Assert.Equal(year ? 4 : 2, issues.Count);
        foreach (var source in new[] { First, Second })
        {
            var named = source == open;
            var month = await SourceMonthApprovalCheck.FindAsync(MonthGate(source), Document, Anchor, "Submit", CancellationToken.None, maySee);
            var publish = await SourceCascadePendingCheck.FindAsync(PublishGate(source), Document, Anchor, "Submit", CancellationToken.None, null, maySee);

            Assert.Equal(named ? SourceMonthApprovalCheck.MessageKey : SourceMonthApprovalCheck.HiddenMessageKey, month!.Details!["messageKey"]);
            Assert.Equal(
                named ? SourceCascadePendingCheck.PublishSourceFailingMessageKey : SourceCascadePendingCheck.PublishSourceFailingHiddenMessageKey,
                publish!.Details!["messageKey"]);
            Assert.Equal(named, Tells(month.Details.Values) || month.Message.Contains(Key(source), StringComparison.Ordinal));
            Assert.Equal(named, Tells(publish.Details.Values) || publish.Message.Contains(Key(source), StringComparison.Ordinal));
            Assert.Equal(year ? 2 : 1, issues.Count(i => named ? i.SourceDocumentKey == Key(source) : i.SourceDocumentKey is null));

            bool Tells(IEnumerable<object?> values) => values.OfType<string>().Any(v => v.Contains(Key(source), StringComparison.Ordinal));
        }
    }

    private static string Key(long source) => $"SOURCE-{source}";

    private static IAccessDecisionService Access(AccessProfile profile, long open)
    {
        EditDecision Of(long id) => id == Document || id == open ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(call => Of(call.ArgAt<long>(1)));
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Of(call.ArgAt<long>(1)));
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(1).ToDictionary(id => id, Of));
        return access;
    }

    private static GetCalculationIssuesHandler Issues(IAccessDecisionService access)
    {
        var rows = Substitute.For<ICalculationIssueStore>();
        rows.ListAsync(Document, Arg.Any<int>(), null, Arg.Any<CancellationToken>()).Returns([]);
        var reader = Substitute.For<ISourceIssueReader>();
        reader.ListSourceIssuesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SourceIssueRow>)
            [
                .. call.ArgAt<IReadOnlyCollection<int>>(1).SelectMany(period => new[] { First, Second }.Select(source => new SourceIssueRow(
                    ISourceIssueReader.SourceChangedAfterApproval, period, period % 100, period, source, "PRJ", Key(source),
                    new DateTime(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc), null))),
            ]);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, 9));
        router.RoutesComputedVersion(9).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2098, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<int>)[Anchor, Anchor + 1]);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        return new GetCalculationIssuesHandler(rows, access, user, monthRouter: router, sourceIssues: reader);
    }

    private static ISourceMonthApprovalGate MonthGate(long source)
    {
        var gate = Substitute.For<ISourceMonthApprovalGate>();
        gate.FindUnapprovedSourceMonthAsync(Document, Anchor, Arg.Any<CancellationToken>())
            .Returns(new UnapprovedSourceMonth(source, Anchor, "PRJ", Key(source)));
        return gate;
    }

    private static ISourceCascadePendingGate PublishGate(long source)
    {
        var gate = Substitute.For<ISourceCascadePendingGate>();
        gate.GetPendingReasonAsync(Document, Anchor, Arg.Any<CancellationToken>()).Returns(CascadePendingReason.PublishedMethodology);
        gate.GetPublishHoldAsync(Document, Anchor, Arg.Any<CancellationToken>()).Returns(new PublishHold(
            7, "Method", 2, new DateTime(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc), 1, [Anchor], Key(source), source));
        return gate;
    }
}

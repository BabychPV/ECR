using Ecr.Application.Common;
using Ecr.Application.Consistency;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Consistency;

/// <summary>
/// fx-health-findings-reader: a finding of the nightly check is stored once for everybody; when it is given out, the numbers of the documents
/// the reader may not open are taken out of its text, with ONE question for the whole page.
/// </summary>
public sealed class FindingDocumentNamesTests
{
    private const long Consumer = 501;
    private const long Source = 61;
    private const string Rule = "STALE_APPROVED_DEPENDENT";

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task The_numbers_of_documents_the_reader_may_not_open_are_not_given_out(bool mayOpenConsumer, bool mayOpenSource)
    {
        var profile = new AccessBuilder { UserId = 9 }.Permission(GetConsistencyIssuesHandler.Permission).Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(1).ToDictionary(
                id => id,
                id => (id == Consumer ? mayOpenConsumer : mayOpenSource) ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant)));

        var stale = Item(1, Rule, "documentId", Consumer, "sourceDocumentId", Source);
        var other = Item(2, Rule, "documentId", Consumer, "sourceDocumentId", Source);
        var unrelated = Item(3, "ORPHANED_CELL", "rowId", 777, "period", 202603);
        var issues = Substitute.For<IConsistencyIssueReader>();
        issues.ReadIssuesAsync(null, false, null, null, Arg.Any<CursorRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ConsistencyIssuePage([stale, other, unrelated], null, 3, new ConsistencySeverityTotals(0, 3, 0)));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        var page = await new GetConsistencyIssuesHandler(issues, access, user, Substitute.For<IMetadataCache>())
            .HandleAsync(null, false, null, null, new CursorRequest(), CancellationToken.None);

        foreach (var item in page.Items.Take(2))
        {
            Assert.Equal(mayOpenConsumer, item.Message.Contains($"\"{Consumer}\"", StringComparison.Ordinal));
            Assert.Equal(mayOpenSource, item.Message.Contains($"\"{Source}\"", StringComparison.Ordinal));
            Assert.Contains("\"periodKey\"", item.Message, StringComparison.Ordinal);
        }

        Assert.Equal(unrelated.Message, page.Items[2].Message);

        // One question for the page, not one per finding.
        await access.Received(1).CanReadDocumentsAsync(
            Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task A_page_without_documents_asks_nothing()
    {
        var profile = new AccessBuilder { UserId = 9 }.Permission(GetConsistencyIssuesHandler.Permission).Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        var issues = Substitute.For<IConsistencyIssueReader>();
        issues.ReadIssuesAsync(null, false, null, null, Arg.Any<CursorRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ConsistencyIssuePage([Item(3, "ORPHANED_CELL", "rowId", 777)], null, 1, new ConsistencySeverityTotals(0, 1, 0)));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        await new GetConsistencyIssuesHandler(issues, access, user, Substitute.For<IMetadataCache>())
            .HandleAsync(null, false, null, null, new CursorRequest(), CancellationToken.None);

        await access.DidNotReceive().CanReadDocumentsAsync(
            Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    private static ConsistencyIssueView Item(long id, string rule, params object[] pairs)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["periodKey"] = "202603" };
        for (var i = 0; i < pairs.Length; i += 2)
        {
            values[(string)pairs[i]] = Convert.ToString(pairs[i + 1], System.Globalization.CultureInfo.InvariantCulture)!;
        }

        return new ConsistencyIssueView(
            id, DateTime.UtcNow, 2, rule, "aud.Entity", id,
            JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope("consistency.finding." + rule, values)), null, null);
    }
}

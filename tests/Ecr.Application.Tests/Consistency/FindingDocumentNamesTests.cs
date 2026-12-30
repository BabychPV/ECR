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
        var profile = new AccessBuilder { UserId = 9 }.Permission(GetConsistencyIssuesHandler.Permission).Permission("Document.View").Build();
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

    /// <summary>Two rules name a document outside of the parameters above: in the key of a stored recalculation and in a plain text.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Keys_and_plain_texts_follow_the_same_rule(bool mayOpenSource)
    {
        var profile = new AccessBuilder { UserId = 9 }.Permission(GetConsistencyIssuesHandler.Permission).Permission("Document.View").Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(1).ToDictionary(
                id => id,
                id => id == Consumer || (id == Source && mayOpenSource) ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant)));

        const string unreadable = "RECALCULATION_UNREADABLE";
        ConsistencyIssueView[] named =
        [
            Item(1, unreadable, "intentId", 7001, "key", $"doc{Source}:202603,202604"),
            Item(2, unreadable, "intentId", 7002, "key", $"project5:{Consumer}=202603;{Source}=202603,202604"),
            Item(3, "PERMIT_HISTORY_STALE_VERSION") with { Message = $"History of document {Source} was left on another version (D-7), section 16.2." },
        ];
        ConsistencyIssueView[] others =
        [
            Item(4, unreadable, "intentId", 7003, "key", $"doc{Consumer}:202603"),
            Item(5, unreadable, "intentId", 7004, "key", $"project{Source}:202603,202604"),
            Item(6, "BROKEN_FK", "key", $"FK_{Source}"),
            Item(7, "ARCHIVE_GAP") with { Message = $"Plain text with {Source}." },
        ];
        var issues = Substitute.For<IConsistencyIssueReader>();
        issues.ReadIssuesAsync(null, false, null, null, Arg.Any<CursorRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ConsistencyIssuePage([.. named, .. others], null, 7, new ConsistencySeverityTotals(0, 7, 0)));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        var page = await new GetConsistencyIssuesHandler(issues, access, user, Substitute.For<IMetadataCache>())
            .HandleAsync(null, false, null, null, new CursorRequest(), CancellationToken.None);

        if (mayOpenSource)
        {
            Assert.Equal(named.Select(i => i.Message), page.Items.Take(3).Select(i => i.Message));
        }
        else
        {
            Assert.All(page.Items.Take(3), i => Assert.DoesNotContain(Source.ToString(System.Globalization.CultureInfo.InvariantCulture), i.Message, StringComparison.Ordinal));
            Assert.Contains("7002", page.Items[1].Message, StringComparison.Ordinal);
            Assert.Contains("(D-7), section 16.2.", page.Items[2].Message, StringComparison.Ordinal);
        }

        Assert.Equal(others.Select(i => i.Message), page.Items.Skip(3).Select(i => i.Message));
        await access.Received(1).CanReadDocumentsAsync(
            Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task A_page_without_documents_asks_nothing()
    {
        var profile = new AccessBuilder { UserId = 9 }.Permission(GetConsistencyIssuesHandler.Permission).Permission("Document.View").Build();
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

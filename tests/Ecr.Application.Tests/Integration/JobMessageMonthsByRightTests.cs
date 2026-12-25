using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Tests.Documents;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// The summary of a recalculation names the months it left out. A person whose role is limited to months may start a recalculation of the
/// whole year (<c>RecalculateDocumentSheetScopeTests</c>), so the summary has to keep to the months this person sees.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "fx-hidden-months")]
public sealed class JobMessageMonthsByRightTests
{
    private const string JobId = "j1";
    private const long Document = 41;

    /// <summary>The reader sees January and February; March is hidden.</summary>
    [Theory]
    [InlineData("jobs.recalcMonthsClosed", "2026-01, 2026-02", true)]
    [InlineData("jobs.recalcMonthsClosed", "2026-01, 2026-03", false)]
    [InlineData("jobs.recalcMonthsApproved", "2026-03", false)]
    [InlineData("jobs.recalcSkippedUnchanged", "2026-03", false)]
    public async Task Summary_names_only_the_months_the_reader_sees(string key, string months, bool named)
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope(
            key, new Dictionary<string, string> { ["document"] = "D", ["count"] = "1", ["months"] = months }));

        await AssertAsync(jobs, access, user, catalog, named ? months : null, hidden: !named);
    }

    /// <summary>A summary inside a summary follows the same rule.</summary>
    [Fact]
    public async Task Summary_inside_another_one_names_only_the_months_the_reader_sees()
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope(
            "jobs.recalcMonthsClosedMore",
            new Dictionary<string, string> { ["document"] = "D", ["months"] = "2026-01" },
            new JobProgressMessageEnvelope(
                "jobs.recalcSkippedUnchanged", new Dictionary<string, string> { ["count"] = "1", ["months"] = "2026-03" })));

        await AssertAsync(jobs, access, user, catalog, "2026-01", hidden: true);
    }

    /// <summary>The months an answer lists as numbers follow the rule as well, not only its text.</summary>
    [Fact]
    public async Task Written_months_are_only_those_the_reader_sees()
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope(
            FormulaRecalcOutcome.DoneKey, new Dictionary<string, string> { ["written"] = "2", ["periods"] = "202601,202603" }));

        var status = await new GetJobStatusHandler(jobs, access, user, catalog).HandleAsync(JobId, CancellationToken.None);

        Assert.Equal([202601], status!.WrittenPeriods);
        Assert.Equal(2, status.WrittenCount);
    }

    /// <summary>A job outlives its document: the job is still readable, and no month of the document is named.</summary>
    [Fact]
    public async Task Job_of_a_deleted_document_is_readable_and_names_no_month()
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope(
            "jobs.recalcMonthsClosed", new Dictionary<string, string> { ["document"] = "D", ["months"] = "2026-01, 2026-03" }));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns<DocumentReadScope>(_ => throw new NotFoundException("ECR-DOC-0404", "gone"));

        var status = await new GetJobStatusHandler(jobs, access, user, catalog).HandleAsync(JobId, CancellationToken.None);

        Assert.Equal("Closed: ….", status!.Message);
    }

    /// <summary>The state of the job and the list "my jobs" say the same.</summary>
    private static async Task AssertAsync(
        IBackgroundJobScheduler jobs, IAccessDecisionService access, ICurrentUser user, IUiStringCatalog catalog, string? shown, bool hidden)
    {
        var status = await new GetJobStatusHandler(jobs, access, user, catalog).HandleAsync(JobId, CancellationToken.None);
        var listed = await new ListJobsHandler(jobs, access, user, catalog)
            .HandleAsync(null, null, mine: true, null, hideRoutine: false, JobListScope.None, CancellationToken.None);

        foreach (var text in new[] { status!.Message, Assert.Single(listed).Message })
        {
            Assert.NotNull(text);
            Assert.DoesNotContain("2026-03", text, StringComparison.Ordinal);
            Assert.Equal(hidden, text.Contains('…', StringComparison.Ordinal));
            if (shown is not null)
            {
                Assert.Contains(shown, text, StringComparison.Ordinal);
            }
        }
    }

    private static (IBackgroundJobScheduler Jobs, IAccessDecisionService Access, ICurrentUser User, IUiStringCatalog Catalog) Arrange(
        JobProgressMessageEnvelope message)
    {
        var encoded = JobProgressMessageCodec.Encode(message);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(JobId, "Succeeded", 100, encoded, null, DocumentId: Document, CreatedByUserId: 9));
        jobs.ListRecentAsync(Arg.Any<JobListFilter>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new JobSummary(
                JobId, "Ecr.Application.Ports.IRecalculationJob", "Succeeded", 100, DateTime.UnixEpoch, DateTime.UnixEpoch,
                Message: encoded, DocumentId: Document, CreatedByUserId: 9)]);

        var template = new TemplateBuilder();
        template.Column(template.Table(template.Sheet("S"), "T"), "C");
        var snapshot = template.Build();
        var reader = NarrowedReader.Of(202601, 202602);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(reader);
        access.DocumentProjectIdAsync(Document, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(reader, AccessBuilder.ProjectId, snapshot));

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        user.Language.Returns("en");

        var catalog = Substitute.For<IUiStringCatalog>();
        catalog.GetScopedAsync("en", UiStringScope.Private, Arg.Any<CancellationToken>())
            .Returns(new UiStringCatalog("en", 1, new Dictionary<string, string>
            {
                ["jobs.recalcMonthsClosed"] = "Closed: {months}.",
                ["jobs.recalcMonthsClosedMore"] = "Closed: {months}. {message}",
                ["jobs.recalcMonthsApproved"] = "Approved: {months}.",
                ["jobs.recalcSkippedUnchanged"] = "Unchanged ({count}): {months}.",
            }));
        return (jobs, access, user, catalog);
    }
}

using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Tests.Documents;
using Ecr.Domain.Enums;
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

    /// <summary>A number of months is that of the months the text names.</summary>
    [Theory]
    [InlineData("jobs.recalcSkippedUnchanged", "2026-01, 2026-02", "2", "Unchanged (2): 2026-01, 2026-02.")]
    [InlineData("jobs.recalcSkippedUnchanged", "2026-01, 2026-03, 2026-04", "3", "Unchanged (1): 2026-01, ….")]
    [InlineData("jobs.recalcSkippedUnchanged", "2026-03, 2026-04", "2", "Unchanged (…): ….")]
    [InlineData("jobs.recalcSkippedUnchangedWithLog", "2026-01, 2026-03", "2", "Unchanged (1): 2026-01, …. ")]
    [Trait("Requirement", "pc2-role-months")]
    public async Task The_number_of_months_counts_those_the_text_names(string key, string months, string count, string shown)
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope(
            key, new Dictionary<string, string> { ["count"] = count, ["months"] = months, ["message"] = string.Empty }));

        var status = await new GetJobStatusHandler(jobs, access, user, catalog).HandleAsync(JobId, CancellationToken.None);

        Assert.Equal(shown.TrimEnd(), status!.Message!.TrimEnd());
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

    /// <summary>A refusal kept as the error of a job names sheets with their months; it follows the same rule.</summary>
    [Theory]
    [InlineData("GAS: 01.2026, 02.2026", "01.2026 02.2026", false)]
    [InlineData("GAS: 01.2026, 03.2026", "01.2026", true)]
    [InlineData("GAS: 03.2026; OIL: 02.2026", "02.2026", true)]
    [InlineData("GAS: 03.2026", "", true)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task Refusal_of_a_job_names_only_the_months_the_reader_sees(string months, string named, bool hidden)
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope("jobs.recalcMonthsClosed"));
        var error = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "err.ECR-DOC-0409.migrateLockedMonths", new Dictionary<string, string> { ["months"] = months, ["sheetMonths"] = months }));
        jobs.GetStatusAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(JobId, "Failed", 100, null, error, DocumentId: Document, CreatedByUserId: 9));

        var status = await new GetJobStatusHandler(jobs, access, user, catalog).HandleAsync(JobId, CancellationToken.None);

        string[] all = ["01.2026", "02.2026", "03.2026"];
        Assert.Equal(named, string.Join(' ', all.Where(month => status!.Error!.Contains(month, StringComparison.Ordinal))));
        Assert.Equal(hidden, status!.Error!.Contains('…', StringComparison.Ordinal));
    }

    /// <summary>F427: a reason stored as a sentence names only the months the reader sees; other numbers stay.</summary>
    [Theory]
    [InlineData("Month 2026-03 is closed.", "Month … is closed.")]
    [InlineData("Month 202602 is closed, 202603 is not.", "Month 202602 is closed, … is not.")]
    [InlineData("Sheet GAS, 03.2026: 1202603 rows, 15.03.2026.", "Sheet GAS, …: 1202603 rows, 15.03.2026.")]
    public async Task Reason_stored_as_a_sentence_names_only_the_months_the_reader_sees(string stored, string shown)
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope("jobs.recalcMonthsClosed"));
        jobs.GetStatusAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(
                new JobStatus(JobId, "Failed", 100, null, stored, DocumentId: Document, CreatedByUserId: 9),
                new JobStatus(
                    JobId, "Queued", 0,
                    JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                        "jobs.retryScheduled", new Dictionary<string, string> { ["error"] = stored })),
                    null, DocumentId: Document, CreatedByUserId: 9));
        var handler = new GetJobStatusHandler(jobs, access, user, catalog);

        Assert.Equal(shown, (await handler.HandleAsync(JobId, CancellationToken.None))!.Error);
        Assert.Equal(shown, (await handler.HandleAsync(JobId, CancellationToken.None))!.Message);
    }

    /// <summary>A sheet is named with a month only to who sees that sheet in that month; what is not understood is not shown.</summary>
    [Theory]
    [InlineData("GAS: 01.2026, 02.2026; OIL: 01.2026, 02.2026", "GAS: 01.2026, 02.2026; OIL: 01.2026, …")]
    [InlineData("OIL: 02.2026", "…")]
    [InlineData("GAS (2): 02.2026", "GAS (2): 02.2026")]
    [InlineData("Unknown: 02.2026", "…")]
    [Trait("Requirement", "pc2-role-months")]
    public async Task Refusal_of_a_job_asks_for_the_sheet_in_the_month(string months, string shown)
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope("jobs.recalcMonthsClosed"), closed: "OIL");
        var error = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "err.ECR-DOC-0409.migrateLockedMonths", new Dictionary<string, string> { ["months"] = months, ["sheetMonths"] = months }));
        jobs.GetStatusAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobStatus(JobId, "Failed", 100, null, error, DocumentId: Document, CreatedByUserId: 9));

        var status = await new GetJobStatusHandler(jobs, access, user, catalog).HandleAsync(JobId, CancellationToken.None);

        Assert.Equal($"Refused: {shown}.", status!.Error);
    }

    /// <summary>The document was made without the sheets of the template that the message is not about: their months are not its months.</summary>
    [Theory]
    [InlineData("GAS", "Closed: 2026-02.")]
    [InlineData("OIL", "Closed: ….")]
    [Trait("Requirement", "pc2-role-months")]
    public async Task Summary_follows_the_sheets_the_document_has(string sheet, string shown)
    {
        var (jobs, access, user, catalog) = Arrange(new JobProgressMessageEnvelope(
            "jobs.recalcMonthsClosed", new Dictionary<string, string> { ["document"] = "D", ["months"] = "2026-02" }), closed: "OIL");
        var profile = await access.BuildProfileAsync(9, CancellationToken.None);
        var scope = await access.ReadScopeAsync(profile, Document, CancellationToken.None);
        var documents = Substitute.For<IDocumentStore>();
        documents.GetIncludedSheetIdsAsync(Document, Arg.Any<CancellationToken>())
            .Returns([scope.Snapshot.Sheets.Single(s => string.Equals(s.Code, sheet, StringComparison.Ordinal)).Id]);

        var status = await new GetJobStatusHandler(jobs, access, user, catalog, documents: documents).HandleAsync(JobId, CancellationToken.None);

        Assert.Equal(shown, status!.Message);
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
        JobProgressMessageEnvelope message, string? closed = null)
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
        foreach (var sheet in new[] { "S", "GAS", "OIL" })
        {
            template.Column(template.Table(template.Sheet(sheet), "T"), "C");
        }

        var snapshot = template.Build();
        var reader = closed is null
            ? NarrowedReader.Of(202601, 202602)
            : NarrowedReader.ClosedIn(
                new AccessBuilder { UserId = 9 }.Permission("Document.View")
                    .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
                202602, $"{ResourceKind.Sheet}:{snapshot.Sheets.Single(s => string.Equals(s.Code, closed, StringComparison.Ordinal)).Id}");
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(reader);
        access.DocumentProjectIdAsync(Document, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(reader, AccessBuilder.ProjectId, snapshot));
        access.ReadScopesAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => new Dictionary<long, DocumentReadScope> { [Document] = DocumentReadScope.For(reader, AccessBuilder.ProjectId, snapshot) }
                .Where(s => call.ArgAt<IReadOnlyCollection<long>>(1).Contains(s.Key)).ToDictionary());

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        user.Language.Returns("en");

        var catalog = Substitute.For<IUiStringCatalog>();
        catalog.GetScopedAsync("en", UiStringScope.Private, Arg.Any<CancellationToken>())
            .Returns(new UiStringCatalog("en", 1, new Dictionary<string, string>
            {
                ["jobs.recalcMonthsClosed"] = "Closed: {months}.",
                ["jobs.retryScheduled"] = "{error}",
                ["jobs.recalcMonthsClosedMore"] = "Closed: {months}. {message}",
                ["err.ECR-DOC-0409.migrateLockedMonths"] = "Refused: {months}.",
                ["jobs.recalcMonthsApproved"] = "Approved: {months}.",
                ["jobs.recalcSkippedUnchanged"] = "Unchanged ({count}): {months}.",
                ["jobs.recalcSkippedUnchangedWithLog"] = "Unchanged ({count}): {months}. {message}",
            }));
        return (jobs, access, user, catalog);
    }
}

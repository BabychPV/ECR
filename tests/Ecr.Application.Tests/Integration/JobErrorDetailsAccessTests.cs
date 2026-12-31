// tests/Ecr.Application.Tests/Integration/JobErrorDetailsAccessTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// H13: the whole reason of a failed job names sheets, also of other documents of the project. It is text, so a single name cannot be taken out:
/// whoever does not see all of them is told that there is a full reason, and does not get it. The rest of the state stays as it was.
/// </summary>
/// <remarks>Mutations: <c>withheld</c> always <c>false</c>; either half of the condition in <c>SeesAllOfAsync</c> taken out, or <c>values: true</c>, or the <c>catch</c>; <c>targetKey ??</c>; the check of the state <c>Failed</c>.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Finding", "H13")]
public sealed class JobErrorDetailsAccessTests
{
    private const long DocumentId = 42;
    private const string Whole = "Air: 01.2026; Water: 02.2026";

    private static readonly TemplateVersionSnapshot Snapshot =
        new(1, 0, [], new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());

    private readonly IJobProgressStore _store = Substitute.For<IJobProgressStore>();

    [Fact]
    public async Task Who_sees_the_whole_document_gets_the_whole_reason()
    {
        var status = await ReadAsync(new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read));

        Assert.Equal((Whole, null), (status.ErrorDetails, status.ErrorDetailsWithheld));
    }

    [Fact]
    public async Task Who_has_a_hidden_sheet_is_told_and_does_not_get_it()
    {
        var status = await ReadAsync(new AccessBuilder()
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Deny(ResourceKind.Sheet, AccessBuilder.SheetId));

        Assert.Equal((null, true), (status.ErrorDetails, status.ErrorDetailsWithheld));
        Assert.Equal("short", status.Error);
    }

    /// <summary>The right to watch the system opens the state of every job, not the sheets of every document.</summary>
    [Fact]
    public async Task Who_watches_the_system_without_the_document_does_not_get_it()
    {
        var status = await ReadAsync(new AccessBuilder().Permission(GetJobStatusHandler.Permission), author: 8, readsDocument: false);

        Assert.Equal((null, true), (status.ErrorDetails, status.ErrorDetailsWithheld));
    }

    /// <summary>
    /// A project where everybody sees documents of their own: the job names the reader's document, but the reason lists sheets and months of all
    /// documents of the project. Whoever sees them all gets it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task In_a_project_of_own_documents_the_owner_of_one_does_not_get_it(bool seesAll)
    {
        var reader = new AccessBuilder { OwnerScopedProjects = new HashSet<int> { AccessBuilder.ProjectId } }
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Write);
        if (seesAll)
        {
            reader.Permission(AccessProfile.ViewAllPermission);
        }

        var status = await ReadAsync(reader);

        Assert.Equal(seesAll ? (Whole, null) : ((string?)null, (bool?)true), (status.ErrorDetails, status.ErrorDetailsWithheld));
        Assert.Equal("short", status.Error);
    }

    /// <summary>The document is gone since: the state of the job is shown as before, the whole reason to an administrator of everything only.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_job_whose_document_was_deleted_still_answers(bool administrator)
    {
        var access = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (administrator)
        {
            access.Permission(AccessProfile.AdministerAllPermission);
        }

        var status = await ReadAsync(access, documentGone: true);

        Assert.Equal(administrator ? (Whole, null) : ((string?)null, (bool?)true), (status.ErrorDetails, status.ErrorDetailsWithheld));
        Assert.Equal("short", status.Error);
    }

    /// <summary>A job that names neither a document nor a project: closed, except to an administrator of everything.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_job_of_unknown_scope_is_open_to_the_administrator_only(bool administrator)
    {
        var access = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (administrator)
        {
            access.Permission(AccessProfile.AdministerAllPermission);
        }

        var status = await ReadAsync(access, documentId: null);

        Assert.Equal(administrator ? (Whole, null) : ((string?)null, (bool?)true), (status.ErrorDetails, status.ErrorDetailsWithheld));
    }

    /// <summary>The queue in the database gives a job an identifier of its own; the project it was put for is in the key of its target.</summary>
    [Theory]
    [InlineData(AccessBuilder.ProjectId, true)]
    [InlineData(AccessBuilder.ProjectId + 1, false)]
    public async Task A_job_of_a_project_is_open_to_whoever_sees_all_documents_of_it(int project, bool sees)
    {
        var status = await ReadAsync(
            new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read),
            documentId: null, target: JobListKinds.ProjectTargetPrefix(project) + "202601");

        Assert.Equal(sees ? (Whole, null) : ((string?)null, (bool?)true), (status.ErrorDetails, status.ErrorDetailsWithheld));
    }

    [Theory]
    [InlineData("Running")]
    [InlineData("Queued")]
    [InlineData("Succeeded")]
    [InlineData("Cancelled")]
    public async Task A_job_that_did_not_fail_is_polled_without_reading_it(string state)
    {
        var status = await ReadAsync(new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read), state: state);

        Assert.Null(status.ErrorDetails);
        await _store.DidNotReceive().GetErrorDetailsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private async Task<JobStatus> ReadAsync(
        AccessBuilder reader, int author = 7, bool readsDocument = true, long? documentId = DocumentId, string state = "Failed",
        bool documentGone = false, string? target = null)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("j1", Arg.Any<CancellationToken>())
            .Returns(new JobStatus("j1", state, 10, null, "short", DocumentId: documentId, CreatedByUserId: author));
        (string? Details, string? TargetKey)? stored = (Whole, target);
        _store.GetErrorDetailsAsync("j1", Arg.Any<CancellationToken>()).Returns(stored);
        _store.GetFanOutAsync("j1", Arg.Any<CancellationToken>()).Returns((FanOutStatus?)null);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(7, Arg.Any<CancellationToken>()).Returns(reader.Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(readsDocument ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, Snapshot, documentOwnerUserId: 7, documentId: 1));
        if (documentGone)
        {
            access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
                .ThrowsAsync(new NotFoundException("ECR-GEN-0404", "gone"));
        }

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(7);
        user.Language.Returns("en");

        var status = await new GetJobStatusHandler(jobs, access, user, Substitute.For<IUiStringCatalog>(), _store)
            .HandleAsync("j1", CancellationToken.None);
        Assert.NotNull(status);
        return status;
    }
}

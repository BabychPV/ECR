using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>What a person is told of their own job whose document or project is closed to them (F390).</summary>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Finding", "F390")]
public sealed class JobContentByRightTests
{
    private const int Project = 7;
    private const long Document = 70;

    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    [Theory]
    [InlineData(null, true)]
    [InlineData("Calculation.Recalculate", false)]
    [InlineData("Project.Manage", false)]
    public void A_job_of_a_project_is_told_to_who_may_act_in_the_project(string? permission, bool hidden)
    {
        var content = new JobContentByRight(_access, ProfileOf(permission));

        Assert.Equal(hidden, content.Hides(null, Project));
        Assert.False(content.Hides(null, null));
    }

    /// <summary>The warning is read from the message, which is taken away: the state has to be read first.</summary>
    [Fact]
    public async Task A_hidden_job_keeps_its_warning_and_loses_its_words()
    {
        _access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(new Dictionary<long, EditDecision> { [Document] = EditDecision.Deny(EditDenyReason.NoGrant) });
        var content = new JobContentByRight(_access, ProfileOf(null));
        await content.ReadAsync([Document], CancellationToken.None);
        var at = DateTime.UtcNow;
        var message = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "jobs.recalcMissingInputs", new Dictionary<string, string> { ["count"] = "3" }));

        var shown = content.Shown(new JobSummary(
            "j", "c", "Succeeded", 100, at, at, Message: message, DocumentId: Document, ProjectCode: "P", DocumentKey: "D"));

        Assert.Equal(JobCompletionWarning.SucceededWithIssues, shown.EffectiveState);
        Assert.Equal((null, null, null), (shown.Message, shown.ProjectCode, shown.DocumentKey));
    }

    private static AccessProfile ProfileOf(string? permission) => new()
    {
        OwnerScopedProjectIds = new HashSet<int> { Project },
        CacheKey = "job-content", UserId = 9, SecurityStamp = "s",
        Permissions = new HashSet<string>(permission is null ? [] : [permission]),
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(),
        RoleIds = new HashSet<int>(),
        Scoped = new Dictionary<int, ScopedProjectAccess>(),
    };
}

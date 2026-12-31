// tests/Ecr.Application.Tests/Documents/StandIns/OwnerStandInReaderTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.StandIns;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents.StandIns;

/// <summary>F384: what a person sees of the entries that concern them, by what they may open now.</summary>
public sealed class OwnerStandInReaderTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Owner = 3;
    private const int Person = 4;
    private const int Entry = 1;
    private static readonly DateTime Now = new(2027, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly IOwnerStandInQuery _query = Substitute.For<IOwnerStandInQuery>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "F384")]
    public async Task An_owner_sees_who_works_in_their_place_while_they_have_a_role_in_the_project(bool hasRole)
    {
        var owner = Someone(Owner);
        var mine = await ReadAsync(hasRole ? owner.Grant(ResourceKind.Project, Project, GrantLevel.Write).Build() : owner.Build(), Row(planned: false));

        int[] entries = hasRole ? [Entry] : [];
        int[] projects = hasRole ? [Project] : [];
        Assert.Equal(entries, mine.ForMe.Select(e => e.Id));
        Assert.Equal(projects, mine.Projects.Select(p => p.ProjectId));
    }

    [Theory]
    [InlineData(false, "", true)]
    [InlineData(false, "closed", false)]
    [InlineData(false, "otherMode", false)]
    [InlineData(false, "ownerGone", false)]
    [InlineData(true, "", true)]
    [InlineData(true, "closed", false)]
    [InlineData(true, "otherMode", false)]
    [InlineData(true, "ownerGone", false)]
    [Trait("Requirement", "F384")]
    public async Task A_person_sees_in_whose_place_they_work_or_will_work_while_that_opens_something(bool planned, string change, bool shown)
    {
        var person = Someone(Person, ownerScoped: change != "otherMode");
        if (change == "closed")
        {
            person = person.Deny(ResourceKind.Project, Project);
        }

        var owner = change == "ownerGone" ? Someone(Owner) : Someone(Owner).Grant(ResourceKind.Project, Project, GrantLevel.Write);
        var today = new StandInRight(
            planned ? Entry + 1 : Entry, "v1", Project, Owner, DocumentIds: null, MayApprove: false, new DateOnly(2027, 3, 12), owner.Build());

        var mine = await ReadAsync(person.Build().WithStandIns([today]), Row(planned));

        int[] entries = shown ? [Entry] : [];
        Assert.Equal(entries, mine.ByMe.Select(e => e.Id));
    }

    /// <summary>How many documents the owner has is for the owner, for who decides for every owner, and for who works in all of them.</summary>
    [Fact]
    [Trait("Requirement", "F384")]
    public void The_number_of_all_documents_is_given_to_who_works_with_all_of_them()
    {
        var person = Someone(Person).Build();
        var owner = Someone(Owner).Grant(ResourceKind.Project, Project, GrantLevel.Write).Build();
        var manager = Someone(5).Permission(AccessProfile.ViewAllPermission).Grant(ResourceKind.Project, Project, GrantLevel.Manage).Build();

        Assert.Null(OwnerStandInRules.ToDto(Row(planned: false, 501), person, Now).OwnerDocumentCount);
        Assert.Single(OwnerStandInRules.ToDto(Row(planned: false, 501), person, Now).Documents);
        Assert.Equal(6, OwnerStandInRules.ToDto(Row(planned: false), person, Now).OwnerDocumentCount);
        Assert.Equal(6, OwnerStandInRules.ToDto(Row(planned: false, 501), owner, Now).OwnerDocumentCount);
        Assert.Equal(6, OwnerStandInRules.ToDto(Row(planned: false, 501), manager, Now).OwnerDocumentCount);
    }

    private static AccessBuilder Someone(int userId, bool ownerScoped = true)
        => new() { UserId = userId, OwnerScopedProjects = ownerScoped ? new HashSet<int> { Project } : new HashSet<int>() };

    private async Task<MyStandInsDto> ReadAsync(AccessProfile reader, OwnerStandInRow row)
    {
        _user.UserId.Returns(reader.UserId);
        _access.BuildProfileAsync(reader.UserId, Arg.Any<CancellationToken>()).Returns(reader);
        _query.ListOwnProjectsAsync(reader.UserId, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<StandInOwnProject>)[new StandInOwnProject(row.Project, 6)]);
        _query.ListAsync(Arg.Any<OwnerStandInFilter>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var filter = call.Arg<OwnerStandInFilter>();
            return (IReadOnlyList<OwnerStandInRow>)((filter.OwnerUserId ?? row.OwnerUserId) == row.OwnerUserId
                && (filter.StandInUserId ?? row.StandInUserId) == row.StandInUserId ? [row] : []);
        });
        var letters = new OwnerStandInNotifier(
            Substitute.For<INotificationDispatchStore>(), Substitute.For<ISheetWorkflowMailStore>(), Substitute.For<IEditAssignmentManagementStore>(),
            Substitute.For<IUiStringCatalog>(), Substitute.For<INotificationOutbox>());
        return await new OwnerStandInReader(
            _query, Substitute.For<IEditAssignmentManagementStore>(), _access, letters, _user, new TestClock(Now)).MineAsync(CancellationToken.None);
    }

    private static OwnerStandInRow Row(bool planned, params long[] documents)
        => new()
        {
            Id = Entry,
            Project = new StandInProject(Project, "NORTH2027", DocumentAccessMode.OwnerScoped, ProjectStatus.Active, false, "UTC"),
            OwnerUserId = Owner,
            OwnerDisplayName = "A. Example",
            OwnerDocumentCount = 6,
            StandInUserId = Person,
            StandInDisplayName = "B. Example",
            StandInIsActive = true,
            FirstDay = new DateOnly(2027, 3, planned ? 20 : 9),
            LastDay = new DateOnly(2027, 3, planned ? 25 : 12),
            AllDocuments = documents.Length == 0,
            Documents = [.. documents.Select(d => new StandInDocumentRow(d, $"NORTH-{d}"))],
            MayApprove = false,
            CreatedByDisplayName = "A. Example",
            EndedAt = null,
            EndedByDisplayName = null,
            RowVersion = [1],
        };
}

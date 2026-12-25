// tests/Ecr.Application.Tests/Documents/EditAssignments/ListEditAssignmentCandidatesTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents.EditAssignments;

/// <summary>
/// F32 (D-3): the search of people for a handover gives twenty. The twenty-first is not there for the person who searches, so the answer
/// says that there are more and a longer name is typed.
/// </summary>
/// <remarks>Read as JSON: that is what the client gets.</remarks>
public sealed class ListEditAssignmentCandidatesTests
{
    private const long Document = 900;
    private const int Caller = 9;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task More_people_than_are_given_are_told()
    {
        var answer = await SearchAsync(people: ListEditAssignmentCandidatesHandler.MaxResults + 1);

        Assert.Equal(ListEditAssignmentCandidatesHandler.MaxResults, answer.GetProperty("Items").GetArrayLength());
        var part = answer.GetProperty("Part");
        Assert.Equal(ListEditAssignmentCandidatesHandler.MaxResults, part.GetProperty("Shown").GetInt32());
        Assert.Equal(JsonValueKind.Null, part.GetProperty("Total").ValueKind);
    }

    [Theory]
    [InlineData(ListEditAssignmentCandidatesHandler.MaxResults)]
    [InlineData(1)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task A_whole_answer_says_nothing_also_when_the_caller_is_among_the_found(int people)
    {
        var answer = await SearchAsync(people, callerToo: true);

        Assert.Equal(people, answer.GetProperty("Items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("Part").ValueKind);
    }

    private static async Task<JsonElement> SearchAsync(int people, bool callerToo = false)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Caller, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = Caller }
                .Permission("Document.View")
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage)
                .Build());

        List<EditAssignmentUserRef> found =
        [
            .. callerToo ? [new EditAssignmentUserRef(Caller, "Person 00", null, true)] : Array.Empty<EditAssignmentUserRef>(),
            .. Enumerable.Range(1, people).Select(
                n => new EditAssignmentUserRef(100 + n, "Person " + n.ToString("00", CultureInfo.InvariantCulture), null, true)),
        ];
        var store = Substitute.For<IEditAssignmentManagementStore>();
        store.FindDocumentAsync(Document, Arg.Any<CancellationToken>())
            .Returns(new EditAssignmentDocumentRef(Document, AccessBuilder.ProjectId, "DOC-900", Caller, ProjectStatus.Active, false));
        store.SearchCandidatesAsync("Per", Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => [.. found.Skip(call.ArgAt<int>(1)).Take(call.ArgAt<int>(2))]);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Caller);

        var result = await new ListEditAssignmentCandidatesHandler(store, access, user).HandleAsync(Document, "Per", CancellationToken.None);
        var answer = JsonSerializer.SerializeToElement(result);
        Assert.True(answer.ValueKind == JsonValueKind.Object, "The answer is a bare list: it cannot say that it is a part.");
        return answer;
    }
}

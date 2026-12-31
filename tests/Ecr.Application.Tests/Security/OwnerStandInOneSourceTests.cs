// tests/Ecr.Application.Tests/Security/OwnerStandInOneSourceTests.cs
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// F384: a person has a role of their own and an entry by which they work in place of the owner. An action needs one of the two that allows it whole;
/// a part from the role and a part from the entry are not enough. Every role with every entry, for every action.
/// </summary>
[Trait("Requirement", "F384")]
public sealed class OwnerStandInOneSourceTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Owner = 99;
    private const long Document = 501;

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project };

    /// <summary>What each role allows alone in the document of another owner.</summary>
    private static readonly Dictionary<string, string[]> OfRole = new(StringComparer.Ordinal)
    {
        ["none"] = [],
        ["write"] = [],
        ["submit"] = ["submit"],
        ["approve"] = ["approve", "accept"],
        ["return"] = [],
        ["approve and return"] = ["approve", "accept", "return", "reopen"],
    };

    /// <summary>What each entry allows alone: "no" - there is none.</summary>
    private static readonly Dictionary<string, string[]> OfEntry = new(StringComparer.Ordinal)
    {
        ["no"] = [],
        ["without approving"] = ["submit", "return"],
        ["with approving"] = ["submit", "approve", "accept", "return", "reopen"],
    };

    private static readonly string[] Actions = ["submit", "approve", "accept", "return", "reopen"];

    public static TheoryData<string, string, string> Table()
    {
        var table = new TheoryData<string, string, string>();
        foreach (var role in OfRole.Keys)
        {
            foreach (var entry in OfEntry.Keys)
            {
                foreach (var action in Actions)
                {
                    table.Add(role, entry, action);
                }
            }
        }

        return table;
    }

    /// <remarks>
    /// <c>accept</c> is the answer to the month of an executor, taken or sent back; <c>return</c> - of a submitted sheet; <c>reopen</c> - of an approved one,
    /// and with it "leave as approved", which asks the same.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Table))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task An_action_needs_one_source_that_allows_it_whole(string role, string entry, string action)
    {
        var person = Person(role);
        if (entry != "no")
        {
            var owner = Rights(Owner).Grant(ResourceKind.Project, Project, GrantLevel.Submit).Build();
            person = person.WithStandIns(
                [new StandInRight(1, "v1", Project, Owner, DocumentIds: null, entry == "with approving", new DateOnly(2027, 1, 15), owner)]);
        }

        Assert.Equal(OfRole[role].Contains(action) || OfEntry[entry].Contains(action), await MayAsync(person, action));

        // The journal asks this to tell whose right it was.
        Assert.Equal(OfRole[role].Contains(action), await MayAsync(person.WithoutStandIns(), action));
    }

    private static AccessBuilder Rights(int userId) => new() { UserId = userId, OwnerScopedProjects = OwnerScoped };

    private static AccessProfile Person(string role)
    {
        var rights = Rights(Me);
        return (role switch
        {
            "none" => rights,
            "write" => rights.Permission(AccessProfile.ViewAllPermission).Grant(ResourceKind.Project, Project, GrantLevel.Write),
            "submit" => rights.Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ActAsDeputyPermission),
            "approve" => rights.Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission),
            "return" => rights.Permission(AccessProfile.ViewAllPermission).Permission(ReopenDocumentHandler.Permission),
            _ => rights.Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission)
                .Permission(ReopenDocumentHandler.Permission),
        }).Build();
    }

    private static async Task<bool> MayAsync(AccessProfile person, string action) => action switch
    {
        "submit" => EditRules.CanSubmit(person, Sheet(DocumentStatus.Draft), hasBlockingErrors: false).IsAllowed,
        "approve" => EditRules.CanApprove(person, Sheet(DocumentStatus.Submitted)).IsAllowed,
        "accept" => EditAssignmentAccess.CanReview(person, Project, Owner, projectReadOnly: false, Document),
        "return" => await MayReopenAsync(person, DocumentStatus.Submitted),
        _ => await MayReopenAsync(person, DocumentStatus.Approved),
    };

    private static async Task<bool> MayReopenAsync(AccessProfile person, DocumentStatus status)
    {
        var period = new PeriodKey(202603);
        var access = Substitute.For<IAccessDecisionService>();
        access.DocumentProjectIdAsync(Document, Arg.Any<CancellationToken>()).Returns(Project);
        access.CanReopenAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => EditRules.CanReopen(call.Arg<AccessProfile>(), Sheet(status)));
        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(Document, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(new DocumentSummary(
            Document, Project, "DOC-1", DateTime.UtcNow, SheetCount: 1, new Dictionary<string, string>(StringComparer.Ordinal)) { OwnerUserId = Owner });
        return await ReopenDocumentHandler.MayReopenAsync(access, documents, person, Document, (1, null), period, CancellationToken.None);
    }

    private static CellAccessContext Sheet(DocumentStatus status) => AccessBuilder.Cell(sheet: status) with
    {
        DocumentOwnerUserId = Owner, DocumentId = Document, SheetCode = "SA", Period = new PeriodKey(202603), TableDefId = 0, ColumnDefId = 0,
    };
}

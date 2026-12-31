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
            person = InPlaceOf(person, owner, entry == "with approving");
        }

        Assert.Equal(OfRole[role].Contains(action) || OfEntry[entry].Contains(action), await MayAsync(person, action));

        // The journal asks this to tell whose right it was.
        Assert.Equal(OfRole[role].Contains(action), await MayAsync(person.WithoutStandIns(), action));
    }

    /// <summary>
    /// The level to fill in and the permission to submit are two halves: they count only from the same side, for submitting and for recalling alike.
    /// </summary>
    [Theory]

    // The person has the permission for documents of their own, and no level here without the entry.
    [InlineData("permission", "Read", false)]
    [InlineData("permission", "Write", false)]
    [InlineData("permission", "Write and permission", true)]
    [InlineData("permission", "Submit", true)]
    [InlineData("reads, permission", "Read", false)]
    [InlineData("reads, permission", "Write", false)]
    [InlineData("reads, permission", "Write and permission", true)]
    [InlineData("reads, permission", "Submit", true)]

    // Both halves are the person's own, by a role or as the executor of the sheet: the entry takes nothing away.
    [InlineData("writes, permission", "Read", true)]
    [InlineData("writes, permission", "Write", true)]
    [InlineData("executor, permission", "Read", true)]
    [InlineData("executor, permission", "Write", true)]

    // One half of their own and no permission on either side.
    [InlineData("executor", "Write", false)]
    [InlineData("executor", "Submit", true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void The_level_and_the_permission_to_submit_come_from_one_side(string own, string ofOwner, bool allowed)
    {
        var rights = Rights(Me);
        if (own.Contains("permission", StringComparison.Ordinal))
        {
            rights = rights.Permission(EditRules.SubmitRightPermission);
        }

        if (own.StartsWith("reads", StringComparison.Ordinal) || own.StartsWith("writes", StringComparison.Ordinal))
        {
            rights = rights.Permission(AccessProfile.ViewAllPermission)
                .Grant(ResourceKind.Project, Project, own.StartsWith("reads", StringComparison.Ordinal) ? GrantLevel.Read : GrantLevel.Write);
        }

        var owner = Rights(Owner).Grant(ResourceKind.Project, Project, Enum.Parse<GrantLevel>(ofOwner.Split(' ')[0]));
        if (ofOwner.EndsWith("permission", StringComparison.Ordinal))
        {
            owner = owner.Permission(EditRules.SubmitRightPermission);
        }

        var person = InPlaceOf(rights.Build(), owner.Build(), mayApprove: true);
        CellAccessContext Of(DocumentStatus status) => own.StartsWith("executor", StringComparison.Ordinal)
            ? Sheet(status) with { ParticipationLevel = GrantLevel.Write, ParticipatesInDocument = true, WorksOnSheetAsParticipant = true }
            : Sheet(status);

        Assert.Equal(allowed, EditRules.CanSubmit(person, Of(DocumentStatus.Draft), hasBlockingErrors: false).IsAllowed);
        Assert.Equal(allowed, EditRules.MeetsSubmit(person, Of(DocumentStatus.Submitted)));   // recall asks this
    }

    /// <summary>A role for one sheet, a ban on either side, and work of one's own as the executor, each with an entry.</summary>
    [Theory]
    [InlineData("approves this sheet", false, "submit approve return")]
    [InlineData("approves this sheet", true, "submit approve return reopen")]
    [InlineData("approves another sheet", false, "submit return")]
    [InlineData("approves another sheet", true, "submit approve return reopen")]
    [InlineData("own ban", false, "")]
    [InlineData("own ban", true, "")]
    [InlineData("ban of the owner", false, "")]
    [InlineData("ban of the owner", true, "")]
    [InlineData("own work", false, "submit return")]
    [InlineData("own work", true, "submit return")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Limits_of_either_side_hold_with_an_entry(string limit, bool mayApprove, string allowed)
    {
        var owner = Rights(Owner).Grant(ResourceKind.Project, Project, GrantLevel.Submit);
        var own = Rights(Me);
        if (limit == "ban of the owner")
        {
            owner = owner.Deny(ResourceKind.Sheet, AccessBuilder.SheetId);
        }
        else if (limit == "own ban")
        {
            own = own.Deny(ResourceKind.Sheet, AccessBuilder.SheetId);
        }
        else if (limit.StartsWith("approves", StringComparison.Ordinal))
        {
            own = Rights(Me, ApproverOf(limit == "approves this sheet" ? "SA" : "SB"));
        }

        var person = InPlaceOf(own.Build(), owner.Build(), mayApprove);

        var may = new List<string>();
        foreach (var action in Actions.Where(a => a != "accept"))
        {
            if (await MayAsync(person, action, ownWork: limit == "own work"))
            {
                may.Add(action);
            }
        }

        Assert.Equal(allowed, string.Join(' ', may));
    }

    /// <summary>
    /// Somebody else has the month for themselves alone. The person has it too, not alone, and an entry: the entry passes only where the owner may fill in.
    /// </summary>
    [Theory]
    [InlineData("Read", false, false)]
    [InlineData("Read", true, false)]
    [InlineData("Write", false, true)]
    [InlineData("Write", true, true)]
    [InlineData("Submit", true, true)]
    [InlineData("Write, but not this column", true, false)]
    [InlineData("no entry", true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void An_exclusive_handover_to_somebody_else_stops_whom_the_owner_would_not_pass(string ofOwner, bool ownAssignment, bool passes)
    {
        var person = Rights(Me).Build();
        if (ofOwner != "no entry")
        {
            var owner = Rights(Owner).Grant(ResourceKind.Project, Project, Enum.Parse<GrantLevel>(ofOwner.Split(',')[0]));
            person = InPlaceOf(
                person, (ofOwner.Contains(',', StringComparison.Ordinal) ? owner.Deny(ResourceKind.Column, AccessBuilder.ColumnId) : owner).Build(),
                mayApprove: true);
        }

        var period = new PeriodKey(202603);
        List<EditAssignmentFact> facts = [Handover(isExclusive: true, mine: null)];
        if (ownAssignment)
        {
            facts.Add(Handover(isExclusive: false, AssigneeProgress.Assigned));
        }

        var found = EditAssignmentGuard.Evaluate(
            Me, Owner, isIntegrationWriter: false, facts, new EditSliceFacts("SA", "T1", period, ColumnIsMonth: true, ColumnMonthNumber: 3),
            new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc),
            person.PassesExclusiveAt(
                new((Project, Document, Owner), AccessBuilder.SheetId, AccessBuilder.TableId, AccessBuilder.ColumnId), "SA", period, 3));

        Assert.Equal(passes, found.Lock == EditDenyReason.None);
    }

    private static EditAssignmentFact Handover(bool isExclusive, AssigneeProgress? mine) => new(
        "SA", TableCode: null, MonthNumber: 3, Period: null, isExclusive, IsValidated: false, DelegatorActive: true, DelegatedByUserId: Owner,
        ExpiresAt: null, mine);

    private static AccessProfile InPlaceOf(AccessProfile person, AccessProfile owner, bool mayApprove)
        => person.WithStandIns([new StandInRight(1, "v1", Project, Owner, DocumentIds: null, mayApprove, new DateOnly(2027, 1, 15), owner)]);

    private static ScopedProjectAccess ApproverOf(string sheet)
    {
        var nothing = new Dictionary<string, GrantLevel>(StringComparer.Ordinal);
        var nobody = new HashSet<string>(StringComparer.Ordinal);
        return new ScopedProjectAccess(nothing, nobody, new HashSet<int>(), nobody)
        {
            Narrowed =
            [
                new NarrowedAccess(
                    new HashSet<string>(StringComparer.Ordinal) { sheet }, PeriodFrom: null, PeriodTo: null, nothing, nobody, new HashSet<int>(),
                    new HashSet<string>(StringComparer.Ordinal) { AccessProfile.ViewAllPermission, AccessProfile.ApproveAnyPermission })
                {
                    ApprovesAny = true,
                },
            ],
        };
    }

    private static AccessBuilder Rights(int userId, ScopedProjectAccess? inProject = null) => new()
    {
        UserId = userId, OwnerScopedProjects = OwnerScoped,
        ScopedAccess = inProject is null ? new Dictionary<int, ScopedProjectAccess>() : new Dictionary<int, ScopedProjectAccess> { [Project] = inProject },
    };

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

    private static async Task<bool> MayAsync(AccessProfile person, string action, bool ownWork = false) => action switch
    {
        "submit" => EditRules.CanSubmit(person, Sheet(DocumentStatus.Draft, ownWork), hasBlockingErrors: false).IsAllowed,
        "approve" => EditRules.CanApprove(person, Sheet(DocumentStatus.Submitted, ownWork)).IsAllowed,
        "accept" => EditAssignmentAccess.CanReview(person, Project, Owner, projectReadOnly: false, Document),
        "return" => await MayReopenAsync(person, DocumentStatus.Submitted, ownWork),
        _ => await MayReopenAsync(person, DocumentStatus.Approved, ownWork),
    };

    private static async Task<bool> MayReopenAsync(AccessProfile person, DocumentStatus status, bool ownWork)
    {
        var period = new PeriodKey(202603);
        var access = Substitute.For<IAccessDecisionService>();
        access.DocumentProjectIdAsync(Document, Arg.Any<CancellationToken>()).Returns(Project);
        access.CanReopenAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => EditRules.CanReopen(call.Arg<AccessProfile>(), Sheet(status, ownWork)));
        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(Document, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>()).Returns(new DocumentSummary(
            Document, Project, "DOC-1", DateTime.UtcNow, SheetCount: 1, new Dictionary<string, string>(StringComparer.Ordinal)) { OwnerUserId = Owner });
        return await ReopenDocumentHandler.MayReopenAsync(access, documents, person, Document, (1, null), period, CancellationToken.None);
    }

    private static CellAccessContext Sheet(DocumentStatus status, bool ownWork = false) => AccessBuilder.Cell(sheet: status) with
    {
        DocumentOwnerUserId = Owner, DocumentId = Document, SheetCode = "SA", Period = new PeriodKey(202603), TableDefId = 0, ColumnDefId = 0,
        ParticipationLevel = ownWork ? GrantLevel.Write : GrantLevel.None, ParticipatesInDocument = ownWork, WorksOnSheetAsParticipant = ownWork,
    };
}

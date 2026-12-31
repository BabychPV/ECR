// tests/Ecr.Application.Tests/Security/OwnerStandInRulesTests.cs
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>F384: a person works in the documents of one owner in their place - the pure rules.</summary>
public sealed class OwnerStandInRulesTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Me = 7;
    private const int Owner = 99;
    private const long Document = 501;
    private const long OtherDocument = 502;
    private const string SheetCode = "SA";

    private static readonly IReadOnlySet<int> OwnerScoped = new HashSet<int> { Project, Project + 1 };

    private static AccessBuilder Person(int userId, bool ownerScoped = true)
        => new() { UserId = userId, OwnerScopedProjects = ownerScoped ? OwnerScoped : new HashSet<int>() };

    private static AccessBuilder OwnerWith(GrantLevel level) => Person(Owner).Grant(ResourceKind.Project, Project, level);

    private static StandInRight Entry(AccessProfile owner, bool mayApprove = false, params long[] documents)
        => new(1, "v1", Project, Owner, documents.Length == 0 ? null : documents.ToHashSet(), mayApprove, new DateOnly(2027, 1, 15), owner);

    /// <summary>A person without any role who works in place of the owner.</summary>
    private static AccessProfile StandIn(AccessProfile? owner = null, bool mayApprove = false, params long[] documents)
        => Person(Me).Build().WithStandIns([Entry(owner ?? OwnerWith(GrantLevel.Submit).Build(), mayApprove, documents)]);

    private static CellAccessContext Cell(DocumentStatus sheet = DocumentStatus.Draft, long? document = Document)
        => AccessBuilder.Cell(sheet: sheet) with
        {
            DocumentOwnerUserId = Owner, DocumentId = document, SheetCode = SheetCode, Period = new PeriodKey(202603),
        };

    private static CellAccessContext Sheet(DocumentStatus status) => Cell(status) with { TableDefId = 0, ColumnDefId = 0 };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Fills_in_submits_and_returns_a_submitted_sheet_without_a_role()
    {
        var person = StandIn();

        Assert.Equal(GrantLevel.Submit, EditRules.Effective(person, Cell()));
        Assert.True(EditRules.CanEdit(person, Cell()).IsAllowed);
        Assert.True(EditRules.CanSubmit(person, Sheet(DocumentStatus.Draft), hasBlockingErrors: false).IsAllowed);
        Assert.True(EditRules.CanReopen(person, Sheet(DocumentStatus.Submitted)).IsAllowed);
        Assert.False(EditRules.CanApprove(person, Sheet(DocumentStatus.Submitted)).IsAllowed);
        Assert.True(person.SeesDocument(Project, Owner, Document));
        Assert.Equal(GrantLevel.Submit, person.FillLevelForDocument(Project, Owner, Document));
        Assert.True(person.HasInAnyProject("Document.View"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void An_approved_sheet_is_returned_only_with_the_right_to_approve()
    {
        var without = EditRules.CanReopen(StandIn(), Sheet(DocumentStatus.Approved));
        var with = EditRules.CanReopen(StandIn(mayApprove: true), Sheet(DocumentStatus.Approved));

        Assert.False(without.IsAllowed);
        Assert.Equal(EditDenyReason.StandInMayNotReopenApproved, without.Reason);
        Assert.True(with.IsAllowed);
    }

    /// <summary>A role that approves but may not return, and an entry that may not either, do not make a right together.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void A_role_that_approves_returns_an_approved_sheet_only_with_its_own_permission(bool roleReturns, bool mayApprove, bool allowed)
    {
        var role = Person(Me).Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ApproveAnyPermission);
        if (roleReturns)
        {
            role = role.Permission("Document.Reopen");
        }

        var person = role.Build().WithStandIns([Entry(OwnerWith(GrantLevel.Submit).Build(), mayApprove)]);

        Assert.Equal(allowed, EditRules.CanReopen(person, Sheet(DocumentStatus.Approved)).IsAllowed);
        Assert.True(EditRules.CanReopen(person, Sheet(DocumentStatus.Submitted)).IsAllowed);
    }

    /// <summary>What a write asks for later: the first answer about each document, whichever right was enough to see it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void The_first_answer_about_a_document_is_kept_also_where_another_right_was_enough()
    {
        var all = Person(Me).Permission(AccessProfile.ViewAllPermission).Build()
            .WithStandIns([Entry(OwnerWith(GrantLevel.Submit).Build(), documents: Document)]);
        Assert.False(all.FirstStandInFor(Document, out _));

        Assert.True(all.SeesDocument(Project, Owner, Document));
        Assert.True(all.SeesDocument(Project, Me, OtherDocument));

        Assert.True(all.FirstStandInFor(Document, out var right));
        Assert.Equal(Owner, right?.OwnerUserId);
        Assert.True(all.FirstStandInFor(OtherDocument, out var none));
        Assert.Null(none);

        // The document has another owner since: the first answer stays, the write compares with it.
        Assert.Null(all.StandInFor(Project, Owner + 1, Document));
        Assert.True(all.FirstStandInFor(Document, out right));
        Assert.Equal(Owner, right?.OwnerUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Without_the_entries_only_the_own_rights_are_left()
    {
        var person = StandIn(mayApprove: true);
        var own = person.WithoutStandIns();

        Assert.False(own.SeesDocument(Project, Owner, Document));
        Assert.NotEqual(person.CacheKey, own.CacheKey);
        Assert.True(person.SeesDocument(Project, Owner, Document));
        Assert.Same(own, own.WithoutStandIns());
    }

    [Theory]
    [InlineData("2027-01-10T18:59:00Z", false)]   // the 10th still, by the days of the project (UTC+5)
    [InlineData("2027-01-10T19:00:00Z", true)]
    [InlineData("2027-01-12T18:59:00Z", true)]
    [InlineData("2027-01-12T19:00:00Z", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void The_time_of_an_entry_goes_by_the_days_of_the_project(string moment, bool holds)
    {
        var utc = DateTime.Parse(moment, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var time = new Ecr.Application.Ports.StandInTime(
            Document, Me, "A", new DateOnly(2027, 1, 11), new DateOnly(2027, 1, 12), new DateTime(2027, 1, 1), EndedAt: null, "Asia/Atyrau");

        Assert.Equal(holds, time.Holds(utc));
        Assert.False((time with { CreatedAt = utc.AddSeconds(1) }).Holds(utc));
        Assert.False((time with { EndedAt = utc }).Holds(utc));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void The_own_reason_of_an_approved_sheet_is_only_for_who_could_submit_it()
    {
        // The owner only reads: the person could not return even a submitted sheet, and the right to approve would not help.
        var reader = StandIn(OwnerWith(GrantLevel.Read).Build());

        Assert.NotEqual(EditDenyReason.StandInMayNotReopenApproved, EditRules.CanReopen(reader, Sheet(DocumentStatus.Approved)).Reason);
        Assert.False(EditRules.CanReopen(reader, Sheet(DocumentStatus.Submitted)).IsAllowed);

        // Somebody who is not in the place of anybody gets the usual answer.
        var stranger = EditRules.CanReopen(Person(Me).Build(), Sheet(DocumentStatus.Approved));
        Assert.False(stranger.IsAllowed);
        Assert.NotEqual(EditDenyReason.StandInMayNotReopenApproved, stranger.Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Approves_with_the_right_but_never_the_month_the_person_is_the_executor_of()
    {
        var person = StandIn(mayApprove: true);

        Assert.True(EditRules.CanApprove(person, Sheet(DocumentStatus.Submitted)).IsAllowed);

        var own = Sheet(DocumentStatus.Submitted) with { WorksOnSheetAsParticipant = true };
        Assert.False(EditRules.CanApprove(person, own).IsAllowed);
        Assert.False(EditRules.CanReopen(person, own with { SheetStatus = DocumentStatus.Approved }).IsAllowed);

        // Nor when a role lets the person fill in for every owner, without approving.
        var deputy = Person(Me).Permission(AccessProfile.ViewAllPermission).Permission(AccessProfile.ActAsDeputyPermission).Build()
            .WithStandIns([Entry(OwnerWith(GrantLevel.Submit).Build(), mayApprove: true)]);
        Assert.True(EditRules.CanApprove(deputy, Sheet(DocumentStatus.Submitted)).IsAllowed);
        Assert.False(EditRules.CanApprove(deputy, own).IsAllowed);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    [InlineData(GrantLevel.Read, GrantLevel.Read)]
    [InlineData(GrantLevel.Write, GrantLevel.Write)]
    [InlineData(GrantLevel.Submit, GrantLevel.Submit)]
    [InlineData(GrantLevel.Approve, GrantLevel.Submit)]
    [InlineData(GrantLevel.Manage, GrantLevel.Submit)]
    public void Has_what_the_owner_has_and_at_most_submit(GrantLevel owners, GrantLevel expected)
    {
        var person = StandIn(OwnerWith(owners).Build());

        Assert.Equal(expected, EditRules.Effective(person, Cell()));
        Assert.Equal(expected, person.FillLevelForDocument(Project, Owner, Document));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void An_owner_who_submits_by_a_permission_passes_that_on()
    {
        var person = StandIn(OwnerWith(GrantLevel.Write).Permission(EditRules.SubmitRightPermission).Build());

        Assert.True(EditRules.CanSubmit(person, Sheet(DocumentStatus.Draft), hasBlockingErrors: false).IsAllowed);
        Assert.False(EditRules.CanSubmit(StandIn(OwnerWith(GrantLevel.Write).Build()), Sheet(DocumentStatus.Draft), hasBlockingErrors: false).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void What_is_closed_to_the_owner_stays_closed()
    {
        var hidden = StandIn(OwnerWith(GrantLevel.Submit).Deny(ResourceKind.Sheet, AccessBuilder.SheetId).Build(), mayApprove: true);
        Assert.Equal(GrantLevel.None, EditRules.Effective(hidden, Cell()));
        Assert.False(EditRules.CanApprove(hidden, Sheet(DocumentStatus.Submitted)).IsAllowed);
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(hidden, Cell() with { SheetDefId = AccessBuilder.SheetId + 1 }));

        // The owner has lost the access to the project: nothing is left to pass on.
        var gone = StandIn(Person(Owner).Build(), mayApprove: true);
        Assert.Null(gone.StandInFor(Project, Owner, Document));
        Assert.False(gone.SeesDocument(Project, Owner, Document));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void A_role_of_the_owner_for_some_months_counts_in_those_months()
    {
        var person = StandIn(OwnerOfMonths(202603, 202604));

        Assert.Equal(GrantLevel.Submit, EditRules.Effective(person, Cell()));
        Assert.Equal(GrantLevel.None, EditRules.Effective(person, Cell() with { Period = new PeriodKey(202605) }));

        Assert.Single(person.NarrowedLayersFor(Project, Owner, Document));
        Assert.Empty(person.NarrowedLayersFor(Project, Owner + 1, Document));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void What_can_be_read_differs_by_month_as_it_does_for_the_owner()
    {
        var snapshot = Snapshot();
        var limits = DocumentReadScope.For(StandIn(OwnerOfMonths(202603, 202604)), Project, snapshot, Owner, Document);

        Assert.True(limits.HasRolesOfPeriods);
        Assert.True(limits.InPeriod(new PeriodKey(202603)).CanReadSheet(AccessBuilder.SheetId));
        Assert.False(limits.InPeriod(new PeriodKey(202605)).CanReadSheet(AccessBuilder.SheetId));
        Assert.Contains(limits.MonthSpans(), s => s.From == 202603 && s.Scope.CanReadSheet(AccessBuilder.SheetId));
        Assert.Contains(limits.MonthSpans(), s => s.From == 202605 && !s.Scope.CanReadSheet(AccessBuilder.SheetId));
        Assert.Equal(2, limits.LimitsOfYear(2026).Count(l => l.CanReadSheet(AccessBuilder.SheetId)));

        // Another document of the same owner, which the entry is not about: closed.
        var chosen = StandIn(OwnerOfMonths(202603, 202604), mayApprove: false, Document);
        Assert.False(
            DocumentReadScope.For(chosen, Project, snapshot, Owner, OtherDocument).InPeriod(new PeriodKey(202603)).CanReadSheet(AccessBuilder.SheetId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void A_ban_of_the_persons_own_role_wins()
    {
        AccessProfile Banned(ResourceKind kind, int id)
            => Person(Me).Deny(kind, id).Build().WithStandIns([Entry(OwnerWith(GrantLevel.Submit).Build(), mayApprove: true)]);

        Assert.Equal(GrantLevel.None, EditRules.Effective(Banned(ResourceKind.Sheet, AccessBuilder.SheetId), Cell()));
        Assert.Equal(GrantLevel.None, EditRules.Effective(Banned(ResourceKind.Column, AccessBuilder.ColumnId), Cell()));
        Assert.False(EditRules.CanApprove(Banned(ResourceKind.Sheet, AccessBuilder.SheetId), Sheet(DocumentStatus.Submitted)).IsAllowed);
        Assert.Null(Banned(ResourceKind.Project, Project).StandInFor(Project, Owner, Document));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Only_the_documents_of_the_entry_are_open()
    {
        var chosen = StandIn(documents: Document);
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(chosen, Cell()));
        Assert.Equal(GrantLevel.None, EditRules.Effective(chosen, Cell(document: OtherDocument)));

        var all = StandIn();
        Assert.Equal(GrantLevel.Submit, EditRules.Effective(all, Cell(document: OtherDocument)));
        Assert.Equal(GrantLevel.None, EditRules.Effective(all, Cell(document: null)));
        Assert.Equal(GrantLevel.None, EditRules.Effective(all, Cell() with { DocumentOwnerUserId = null }));
        Assert.Equal(GrantLevel.None, EditRules.Effective(all, Cell() with { DocumentOwnerUserId = Owner + 1 }));
        Assert.Equal(GrantLevel.None, EditRules.Effective(all, Cell() with { ProjectId = Project + 1 }));

        // Nothing about the project as a whole: its other documents and lists stay as they were.
        Assert.False(all.SeesDocumentsOf(Project));
        Assert.Equal(GrantLevel.None, all.ProjectLevelForDocument(Project, Owner));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Where_the_owner_does_not_decide_an_entry_means_nothing()
    {
        var owner = Person(Owner, ownerScoped: false).Grant(ResourceKind.Project, Project, GrantLevel.Submit).Build();
        var person = Person(Me, ownerScoped: false).Build().WithStandIns([Entry(owner, mayApprove: true)]);

        Assert.Null(person.StandInFor(Project, Owner, Document));
        Assert.Equal(GrantLevel.None, EditRules.Effective(person, Cell()));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void It_is_not_ones_own_right_to_hand_on()
        => Assert.Equal(GrantLevel.None, EditRules.Effective(StandIn(), Cell() with { OwnRightsOnly = true }));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void It_only_adds_to_what_the_person_has()
    {
        // A supervisor who reads every document keeps that and may fill in this one.
        var supervisor = Person(Me).Permission(AccessProfile.ViewAllPermission).Build();
        Assert.Equal(GrantLevel.Read, EditRules.Effective(supervisor, Cell()));
        Assert.Equal(
            GrantLevel.Submit, EditRules.Effective(supervisor.WithStandIns([Entry(OwnerWith(GrantLevel.Submit).Build())]), Cell()));

        // A share of the document that gives more than the owner has stays.
        var shared = StandIn(OwnerWith(GrantLevel.Read).Build());
        Assert.Equal(GrantLevel.Write, EditRules.Effective(shared, Cell() with { ParticipationLevel = GrantLevel.Write, ParticipatesInDocument = true }));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void Seen_through_the_eyes_of_the_person_it_is_read_only()
    {
        var seen = StandIn(mayApprove: true).ForSimulation("sim:1", actorUserId: 3);

        Assert.True(seen.SeesDocument(Project, Owner, Document));
        Assert.Equal(EditDenyReason.SimulationReadOnly, EditRules.CanEdit(seen, Cell()).Reason);
        Assert.Equal(EditDenyReason.SimulationReadOnly, EditRules.CanReopen(seen, Sheet(DocumentStatus.Approved)).Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F384")]
    public void The_limits_by_roles_alone_leave_it_out_and_a_changed_entry_makes_another_profile()
    {
        var plain = Person(Me).Build();
        var person = StandIn();

        Assert.Empty(person.WithoutParticipations().StandIns);
        Assert.Same(plain, plain.WithStandIns([]));
        Assert.NotEqual(plain.CacheKey, person.CacheKey);

        var owner = OwnerWith(GrantLevel.Submit).Build();
        Assert.NotEqual(
            plain.WithStandIns([Entry(owner)]).CacheKey, plain.WithStandIns([Entry(owner) with { Version = "v2" }]).CacheKey);
    }

    private static AccessProfile OwnerOfMonths(int from, int to)
    {
        var layer = new NarrowedAccess(
            null, new PeriodKey(from), new PeriodKey(to),
            new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{Project}"] = GrantLevel.Submit },
            new HashSet<string>(), new HashSet<int> { 3 }, new HashSet<string>());
        return new AccessBuilder
        {
            UserId = Owner,
            OwnerScopedProjects = OwnerScoped,
            ScopedAccess = new Dictionary<int, ScopedProjectAccess>
            {
                [Project] = new(new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed = [layer],
                },
            },
        }.Build();
    }

    private static TemplateVersionSnapshot Snapshot()
    {
        var sheet = new SheetDef(1, EcrCode.Create(SheetCode), Text("A"), 1);
        SetId(sheet, AccessBuilder.SheetId);
        var table = new TableDef(
            AccessBuilder.SheetId, EcrCode.Create("T1"), Text("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, AccessBuilder.TableId);
        var column = new ColumnDef(AccessBuilder.TableId, EcrCode.Create("C1"), Text("C"), 1, CellDataType.Decimal);
        SetId(column, AccessBuilder.ColumnId);
        table.AddColumn(column);
        sheet.AddTable(table);
        return new TemplateVersionSnapshot(
            1, 0, [sheet], new Dictionary<int, ColumnDef> { [AccessBuilder.ColumnId] = column }, new Dictionary<(int, string), RowDef>());
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(e, id);
}

using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// The panel of the archive and the refusals of its actions name the sheets the person sees; the others are counted. The right to archive does not
/// mean seeing every sheet: a deny of a sheet is stronger than <c>Manage</c> of the project.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage3)]
public sealed class ArchiveReadinessNamesTests
{
    private const long Open = 1;
    private const long Closed = 2;

    private static readonly DateTime Now = new(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IArchiveReadinessStore _store = Substitute.For<IArchiveReadinessStore>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IProjectWindowStore _settings = Substitute.For<IProjectWindowStore>();
    private bool _inTransaction;

    public ArchiveReadinessNamesTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                _inTransaction = true;
                try
                {
                    await call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1));
                }
                finally
                {
                    _inTransaction = false;
                }
            });
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        _store.FindTargetAsync(Arg.Any<long>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(call => new SheetWaiverTarget(
                call.ArgAt<long>(0), 10, "DOC-1", true, call.ArgAt<long?>(1) is { } sheet ? (sheet % 10 == 1 ? "F1" : "F2") : null));
        _store.ListActiveWaiversAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        As(new AccessBuilder { UserId = 9 }.Deny(ResourceKind.Sheet, ReadableSheets.F2));
        ReadableSheets.Arrange(_access, 10, Closed);
    }

    [Fact]
    public async Task The_panel_names_what_the_person_sees_and_counts_the_rest()
    {
        var project = Arrange(
            Sheet(Open, "F1", 1), Sheet(Open, "F2", 1), Sheet(Closed, "F1", 1),
            Sheet(Open, "F1", 0, 202602), Sheet(Open, "F2", 3, 202602), Sheet(Closed, "F1", 3, 202602));
        _store.ListActiveWaiversAsync(project.Id, Arg.Any<CancellationToken>())
            .Returns([Waiver(1, Open, null), Waiver(2, Open, "F1"), Waiver(3, Open, "F2"), Waiver(4, Closed, null)]);

        var view = await Panel().GetAsync(project.Id, CancellationToken.None);

        Assert.Equal((Open, "F1"), Assert.Single(view.SubmittedNotApproved.Select(s => (s.DocumentId, s.SheetCode))));
        Assert.Equal((Open, "F1"), Assert.Single(view.Returned.Select(s => (s.DocumentId, s.SheetCode))));
        Assert.Equal((Open, 1, 0), Assert.Single(view.ReturnedDocuments.Select(d => (d.DocumentId, d.Count, d.RejectedCount))));
        Assert.Equal((3, 2, 3, 2), (view.SubmittedNotApprovedTotal, view.SubmittedNotNamed, view.ReturnedTotal, view.ReturnedNotNamed));
        Assert.Equal([1, 2], view.Waivers.Select(w => w.Id));
    }

    /// <summary>Everything that holds the year is out of sight: the lists are empty, the year is still not ready and the number is told.</summary>
    [Theory]
    [InlineData(1, 1, 0, "SubmittedNotApproved")]
    [InlineData(3, 0, 1, "Returned")]
    public async Task A_year_held_only_by_what_is_not_seen_is_not_ready(int status, int submitted, int returned, string blocker)
    {
        var project = Arrange(Sheet(Open, "F2", status));

        var view = await Panel().GetAsync(project.Id, CancellationToken.None);

        Assert.False(view.Ready);
        Assert.Contains(blocker, view.Blockers);
        Assert.Empty(view.SubmittedNotApproved);
        Assert.Empty(view.Returned);
        Assert.Empty(view.ReturnedDocuments);
        Assert.Equal((submitted, returned), (view.SubmittedNotNamed, view.ReturnedNotNamed));
    }

    [Fact]
    public async Task A_person_who_sees_everything_has_all_of_them_named()
    {
        As(new AccessBuilder { UserId = 9 });
        var project = Arrange(Sheet(Open, "F1", 1), Sheet(Open, "F2", 3));

        var view = await Panel().GetAsync(project.Id, CancellationToken.None);

        Assert.Single(view.SubmittedNotApproved);
        Assert.Single(view.ReturnedDocuments);
        Assert.Equal((0, 0), (view.SubmittedNotNamed, view.ReturnedNotNamed));
    }

    [Theory]
    [InlineData(Open, 1)]
    [InlineData(Closed, 0)]
    public async Task The_sheets_of_an_open_group_are_those_the_person_sees(long documentId, int sheets)
    {
        var project = Arrange(Sheet(documentId, "F1", 3), Sheet(documentId, "F2", 3));

        var group = await Panel().GetDocumentSheetsAsync(project.Id, documentId, CancellationToken.None);

        Assert.Equal(sheets, group.Sheets.Count);
        Assert.DoesNotContain(group.Sheets, s => s.SheetCode == "F2");
        Assert.Equal(sheets == 0 ? string.Empty : "DOC-1", group.DocumentName);
    }

    /// <summary>The button: the same sheets, the count of all, and the rights are read when the transaction is over.</summary>
    [Theory]
    [InlineData(true, "DOC-1 / F1 (202601) … (+1)")]
    [InlineData(false, "… (+1)")]
    public async Task The_refusal_to_archive_names_what_the_person_sees(bool withSeen, string named)
    {
        var project = withSeen ? Arrange(Sheet(Open, "F2", 1), Sheet(Open, "F1", 1)) : Arrange(Sheet(Open, "F2", 1));
        var readInside = false;
        _access.When(a => a.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()))
            .Do(_ => readInside |= _inTransaction);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => new ArchiveProjectHandler(_periods, _access, _user, _uow, _clock, readiness: _store, audit: _audit)
                .HandleAsync(project.Id, CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.archiveSubmittedNotApproved", error.Details!["messageKey"]);
        Assert.Equal(withSeen ? "2" : "1", error.Details["count"]);
        Assert.Equal(named, error.Details["sheets"]);
        Assert.DoesNotContain("F2", Assert.IsType<LocalizedText>(error.Details["sheetNames"]).Get("en"), StringComparison.Ordinal);
        Assert.False(readInside);
        Assert.Equal(ProjectStatus.Active, project.Status);
    }

    [Fact]
    public async Task The_refusal_to_waive_a_document_names_what_the_person_sees()
    {
        var project = Arrange();
        _store.DocumentSheetStatesAsync(project.Id, Open, Arg.Any<CancellationToken>()).Returns([Sheet(Open, "F1", 1), Sheet(Open, "F2", 2)]);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Panel().CreateAsync(project.Id, new CreateSheetWaiverRequest(Open, null, null, "Idle"), CancellationToken.None));

        Assert.Equal("F1 (202601) … (+1)", error.Details!["sheets"]);
        Assert.Equal("2", error.Details["count"]);
    }

    /// <summary>A sheet out of sight and a sheet the document does not have get one answer, also when a waiver of it stands or it is approved.</summary>
    [Theory]
    [InlineData(102, 202601)]
    [InlineData(102, null)]
    [InlineData(102, 209901)]
    [InlineData(199, 202601)]
    public async Task A_waiver_of_a_sheet_the_person_does_not_have_is_answered_as_not_in_the_document(long documentSheetId, int? periodKey)
    {
        var project = Arrange();
        _store.DocumentSheetStatesAsync(project.Id, Open, Arg.Any<CancellationToken>()).Returns([Sheet(Open, "F1", 3), Sheet(Open, "F2", 2)]);
        _store.ActiveWaiverExistsAsync(Open, 102, Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(true);
        _store.FindTargetAsync(Open, 199, Arg.Any<CancellationToken>()).Returns(new SheetWaiverTarget(Open, 10, "DOC-1", false));

        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => Panel().CreateAsync(project.Id, new CreateSheetWaiverRequest(Open, documentSheetId, periodKey, "Idle"), CancellationToken.None));

        var id = documentSheetId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"Sheet {id} is not in document 1.", error.Message);
        Assert.Equal(
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0404.sheetNotInDocument", ["documentSheetId"] = id, ["documentId"] = "1" },
            error.Details!.ToDictionary(d => d.Key, d => d.Value));
        _store.DidNotReceive().Add(Arg.Any<SheetPeriodWaiver>());
    }

    [Fact]
    public async Task A_waiver_of_a_sheet_the_person_sees_is_stored()
    {
        var project = Arrange();
        _store.DocumentSheetStatesAsync(project.Id, Open, Arg.Any<CancellationToken>()).Returns([Sheet(Open, "F1", 3), Sheet(Open, "F2", 2)]);

        var waiver = await Panel().CreateAsync(project.Id, new CreateSheetWaiverRequest(Open, 101, 202601, "Idle"), CancellationToken.None);

        Assert.Equal("F1", waiver.SheetCode);
        _store.Received(1).Add(Arg.Any<SheetPeriodWaiver>());
    }

    /// <summary>Taking back a waiver out of sight is answered as for one that is not there, also when it is taken back already or the year is archived.</summary>
    [Theory]
    [InlineData(Open, 102L, false)]
    [InlineData(Open, 102L, true)]
    [InlineData(Closed, null, false)]
    [InlineData(Open, 0L, false)]
    public async Task Taking_back_a_waiver_the_person_does_not_see_is_answered_as_not_found(long documentId, long? documentSheetId, bool over)
    {
        var project = Arrange();
        var waiver = SheetPeriodWaiver.Create(documentId, documentSheetId is 0 ? null : documentSheetId, 202601, "Idle", 9, Now);
        if (over)
        {
            waiver.Revoke(Now, 9);
            project.Archive(Now);
        }

        _store.FindWaiverAsync(5, Arg.Any<CancellationToken>()).Returns(documentSheetId is 0 ? null : waiver);

        var error = await Assert.ThrowsAsync<NotFoundException>(() => Panel().RevokeAsync(project.Id, 5, CancellationToken.None));

        Assert.Equal(("ECR-DOC-0404", "err.ECR-DOC-0404.waiverNotFound"), (error.ErrorCode, error.Details!["messageKey"]));
        Assert.Equal(["messageKey", "waiverId"], error.Details.Keys.Order());
        Assert.Equal(!over, waiver.IsActive);
    }

    /// <summary>A waiver that names a sheet the document has no more is not one of the whole document: it is not listed and not taken back.</summary>
    [Fact]
    public async Task A_waiver_of_a_sheet_that_is_gone_is_not_a_waiver_of_the_document()
    {
        var project = Arrange();
        var waiver = SheetPeriodWaiver.Create(Open, 199, 202601, "Idle", 9, Now);
        _store.FindWaiverAsync(5, Arg.Any<CancellationToken>()).Returns(waiver);
        _store.FindTargetAsync(Open, 199, Arg.Any<CancellationToken>()).Returns(new SheetWaiverTarget(Open, 10, "DOC-1", false));
        _store.ListActiveWaiversAsync(project.Id, Arg.Any<CancellationToken>())
            .Returns([Waiver(5, Open, null) with { DocumentSheetId = 199 }, Waiver(6, Open, null)]);

        var view = await Panel().GetAsync(project.Id, CancellationToken.None);
        var error = await Assert.ThrowsAsync<NotFoundException>(() => Panel().RevokeAsync(project.Id, 5, CancellationToken.None));

        Assert.Equal(6, Assert.Single(view.Waivers).Id);
        Assert.Equal("err.ECR-DOC-0404.waiverNotFound", error.Details!["messageKey"]);
        Assert.True(waiver.IsActive);
    }

    /// <summary>F1 is closed in one month: a waiver for the year is given, listed and taken back, one for that month is none of these.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(202601, true)]
    [InlineData(202602, false)]
    public async Task A_right_limited_to_some_months_has_one_rule_for_all_that_is_done_with_a_waiver(int? periodKey, bool sees)
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(Documents.NarrowedReader.ClosedIn(
            new AccessBuilder { UserId = 9 }.Permission("Project.Manage").Grant(ResourceKind.Project, 10, GrantLevel.Manage).Build(),
            202602, $"Sheet:{ReadableSheets.F1}"));
        var project = Arrange(Sheet(Open, "F1", 3), Sheet(Open, "F1", 3, 202602));
        _store.DocumentSheetStatesAsync(project.Id, Open, Arg.Any<CancellationToken>())
            .Returns([Sheet(Open, "F1", 3), Sheet(Open, "F1", 3, 202602)]);
        _store.ListActiveWaiversAsync(project.Id, Arg.Any<CancellationToken>()).Returns([Waiver(5, Open, "F1") with { PeriodKey = periodKey }]);
        var waiver = SheetPeriodWaiver.Create(Open, 101, periodKey, "Idle", 9, Now);
        _store.FindWaiverAsync(5, Arg.Any<CancellationToken>()).Returns(waiver);

        var view = await Panel().GetAsync(project.Id, CancellationToken.None);
        var give = await Record.ExceptionAsync(
            () => Panel().CreateAsync(project.Id, new CreateSheetWaiverRequest(Open, 101, periodKey, "Idle"), CancellationToken.None));
        var takeBack = await Record.ExceptionAsync(() => Panel().RevokeAsync(project.Id, 5, CancellationToken.None));

        Assert.Equal([202601], view.Returned.Select(s => s.PeriodKey));
        Assert.Equal(1, view.ReturnedNotNamed);
        Assert.Equal((sees ? 1 : 0, sees, sees), (view.Waivers.Count, give is null, takeBack is null));
        Assert.Equal(!sees, waiver.IsActive);
    }

    private ArchiveReadinessHandlers Panel() => new(_periods, _store, _settings, _access, _user, _uow, _audit, _clock);

    private void As(AccessBuilder rights)
        => _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(rights.Permission("Project.Manage").Grant(ResourceKind.Project, 10, GrantLevel.Manage).Build());

    private static SheetPeriodStatus Sheet(long documentId, string code, int status, int periodKey = 202601)
        => new(
            documentId, $"DOC-{documentId}", (documentId * 100) + (code == "F1" ? 1 : 2), code,
            new LocalizedText(new Dictionary<string, string> { ["en"] = code }), 1, periodKey, status, NoWorkflow: false, Waived: false,
            EverSubmitted: true);

    private static SheetPeriodWaiverView Waiver(int id, long documentId, string? sheetCode)
        => new(id, documentId, $"DOC-{documentId}", sheetCode is null ? null : 7, sheetCode, new Dictionary<string, string>(), 1, null, "Idle", null, Now);

    private Project Arrange(params SheetPeriodStatus[] sheets)
    {
        var project = ProjectBuilder.Project(timeZoneId: "UTC");
        ProjectBuilder.Attach(project, Ecr.Domain.Services.PeriodCalendar.Build(project, ProjectBuilder.Policy(), TimeZoneInfo.Utc, []));
        project.Activate(Now);
        foreach (var period in project.Periods)
        {
            period.TransitionTo(PeriodState.Open, Now);
            period.TransitionTo(PeriodState.Grace, Now);
            period.TransitionTo(PeriodState.Closed, Now);
        }

        _periods.FindProjectAsync(project.Id, Arg.Any<CancellationToken>()).Returns(project);
        _periods.GetPeriodStatesAsync(project.Id, null, Arg.Any<CancellationToken>())
            .Returns(project.Periods.Select(p => new PeriodStateRef(p.PeriodKeyValue, p.State)).ToList());
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(new ArchiveReadinessData(sheets, [], 0, 0));
        return project;
    }
}

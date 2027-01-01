// tests/Ecr.Application.Tests/Documents/MonthsOfTheSheetsOfTheDocumentTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// F427: a role sees in May only one sheet of the template. A document that was made without it shows nothing in May, so no list names May
/// for it; a document with the sheet does.
/// </summary>
/// <remarks>Mutation: ask the month of any sheet of the template - the cases without the sheet name May.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage6)]
public sealed class MonthsOfTheSheetsOfTheDocumentTests
{
    private const long DocumentId = 427_001;
    private const int Reader = 9;
    private const int May = 202605;
    private const int June = 202606;

    private static readonly DateTime Now = new(2026, 6, 15, 6, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, "202605, 202606")]
    [InlineData(false, "202606")]
    public async Task Opened_months_of_a_project(bool has, string expected)
    {
        var (documents, access, user) = Arrange(has);
        var store = Substitute.For<IDocumentPeriodReopenStore>();
        store.ListActiveForProjectAsync(AccessBuilder.ProjectId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new List<ProjectDocumentReopenItem>
            {
                new(1, DocumentId, "DOC", May, Now.AddDays(1), "Reason", "Admin"),
                new(2, DocumentId, "DOC", June, Now.AddDays(1), "Reason", "Admin"),
            });

        var listed = await new ListProjectDocumentReopensHandler(store, access, user, new TestClock(Now), documents)
            .HandleAsync(AccessBuilder.ProjectId, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", listed.Items.Select(i => i.PeriodKey)));
    }

    [Theory]
    [InlineData(true, "202605, 202606")]
    [InlineData(false, "202606")]
    public async Task Tasks_of_a_month_without_a_sheet(bool has, string expected)
    {
        var (documents, access, user) = Arrange(has);
        var store = Substitute.For<IEditAssignmentManagementStore>();
        store.FindDocumentAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new EditAssignmentDocumentRef(DocumentId, AccessBuilder.ProjectId, "DOC", Reader, ProjectStatus.Active, false));
        store.GetUsersAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, EditAssignmentUserRef>());
        var assignments = Substitute.For<IEditAssignmentStore>();
        assignments.ListByDocumentAsync(DocumentId, Arg.Any<CancellationToken>()).Returns([Given(May), Given(June)]);

        var listed = await new ListEditAssignmentsHandler(assignments, store, access, user, new TestClock(Now), documents)
            .HandleAsync(DocumentId, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", listed.Assignments.Select(a => a.Slice.PeriodKey)));

        static EditAssignment Given(int month)
        {
            var task = new EditAssignment(
                DocumentId, EditAssignmentSlice.Create(sheetCode: null, tableCode: null, monthNumber: null, periodKey: month), isExclusive: false,
                delegatedByUserId: Reader, handoffId: Guid.NewGuid(), createdByUserId: Reader, utcNow: Now, level: GrantLevel.Write);
            task.AddRecipient(77, Reader, Now);
            return task;
        }
    }

    [Theory]
    [InlineData(true, "202605, 202606")]
    [InlineData(false, "202606")]
    public async Task Calculations_in_progress(bool has, string expected)
    {
        var (documents, access, user) = Arrange(has);
        var store = Substitute.For<IDocumentCalcStatusStore>();
        store.ActiveAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ActiveRecalculations(Now, [Job(May), Job(June)]));
        store.ApprovedReadsChangedAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(Array.Empty<StaleMonthFact>());
        store.LastFailuresAsync(DocumentId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<RecalculationFailureFact>());
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(
                DocumentId, June, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(Now, Now.AddDays(-1)));
        var state = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), Substitute.For<IDocumentStore>(),
            Substitute.For<IDocumentSheetCopyStore>()));

        var status = await new GetDocumentCalcStatusHandler(access, user, store, state, new TestClock(Now), documents: documents)
            .HandleAsync(DocumentId, June, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", status.ActiveJobs.Select(j => j.JobId)));

        static ActiveRecalculationFact Job(int month) => new(
            JobId: $"{month}", State: "Running", Percent: 1, TargetKey: null, CreatedByUserId: 1, CreatedByDisplayName: null, QueuedAt: Now,
            StartedAt: Now, StepDone: null, StepTotal: null, CurrentPeriodKey: month);
    }

    /// <summary>The role sees both sheets, in May without OWN. The document has OWN, and OTHER when <paramref name="has"/>.</summary>
    private static (IDocumentStore Documents, IAccessDecisionService Access, ICurrentUser User) Arrange(bool has)
    {
        var template = new TemplateBuilder();
        var (own, other) = (template.Sheet("OWN"), template.Sheet("OTHER"));
        template.Column(template.Table(own, "T1"), "C1");
        template.Column(template.Table(other, "T2"), "C2");
        var snapshot = template.Build();
        var basis = new AccessBuilder { UserId = Reader }.Permission("Document.View").Permission(GetDocumentCalcStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build();
        var profile = NarrowedReader.ClosedIn(basis, May, $"{ResourceKind.Sheet}:{own.Id}");
        var scope = DocumentReadScope.For(profile, AccessBuilder.ProjectId, snapshot, Reader, DocumentId);

        IReadOnlyList<int> sheets = has ? [own.Id, other.Id] : [own.Id];
        var documents = Substitute.For<IDocumentStore>();
        documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(sheets);
        documents.GetIncludedSheetIdsOfDocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<int>> { [DocumentId] = sheets });

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Reader, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(scope);
        access.ReadScopesAsync(profile, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, DocumentReadScope> { [DocumentId] = scope });
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Reader);
        return (documents, access, user);
    }
}

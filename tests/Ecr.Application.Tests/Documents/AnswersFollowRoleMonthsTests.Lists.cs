using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Errors;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Application.Registries.Rules;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>Answers that list months: what can be submitted, the stored check of a year, retired fields, tasks and opened months.</summary>
public sealed partial class AnswersFollowRoleMonthsTests
{
    private static readonly DateTime Now = new(2026, 6, 15, 6, 0, 0, DateTimeKind.Utc);

    /// <summary>The months of a sheet that can be submitted.</summary>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    public async Task The_months_to_submit_are_those_the_role_sees(bool limited, string expected)
    {
        var (documents, access, user) = Of(Reads(GetSubmissionTargetHandler.Permission, limited));
        documents.HasSheetAsync(DocumentId, _sheet.Id, Arg.Any<CancellationToken>()).Returns(true);
        documents.GetTemplateVersionIdForPeriodAsync(DocumentId, June, Arg.Any<CancellationToken>()).Returns(_snapshot.TemplateVersionId);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(_snapshot.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(_snapshot);
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSubmissionCalendarAsync(DocumentId, _sheet.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns(new SubmissionCalendar(
                ProjectStatus.Active, false, PeriodKind.Monthly,
                [
                    new SubmissionCalendarPeriod(May, PeriodState.Open, DocumentStatus.Draft),
                    new SubmissionCalendarPeriod(June, PeriodState.Open, DocumentStatus.Draft),
                ]));

        var target = await new GetSubmissionTargetHandler(workflow, documents, metadata, access, user, new TestClock(Now))
            .HandleAsync(DocumentId, _sheet.Id, June, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", target.Periods.Select(p => p.PeriodKey)));
    }

    /// <summary>The months whose check is stored, in the answer about the year.</summary>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    public async Task The_checked_months_of_a_year_are_those_the_role_sees(bool limited, string expected)
    {
        var (documents, access, user) = Of(Reads(GetValidationResultHandler.Permission, limited));
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, _snapshot.TemplateVersionId));
        router.RoutesComputedVersion(_snapshot.TemplateVersionId).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2026, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([May, June]));
        var results = Substitute.For<IValidationResultStore>();
        foreach (var month in new[] { May, June })
        {
            results.GetLatestAsync(DocumentId, month, Arg.Any<CancellationToken>())
                .Returns(new ValidationSummary(DocumentId, month, Now, 0, 0, 0, "[]"));
        }

        var year = await new GetValidationResultHandler(
                results, documents, Substitute.For<IMetadataCache>(), access, user, Substitute.For<ITemplateVersionStore>(),
                Substitute.For<IUiStringCatalog>(), monthRouter: router)
            .ReadYearAsync(DocumentId, new PeriodKey(June), CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", year!.ValidatedPeriods));
    }

    /// <summary>The months whose calculations are asked for retired fields.</summary>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    public async Task Retired_fields_are_looked_for_in_the_months_the_role_sees(bool limited, string expected)
    {
        var (_, access, user) = Of(Reads(GetRetiredFieldReadsHandler.Permission, limited));
        var registry = new RegistryDef(EcrCode.Create("REG"), Text("Registry"), isTemporal: false);
        var field = new RegistryFieldDef(0, EcrCode.Create("FIELD"), Text("Field"), CellDataType.String, 1);
        field.Retire(1, Now);
        registry.AddField(field);
        var registries = Substitute.For<IRegistryStore>();
        registries.ListDefinitionsAsync(Arg.Any<CancellationToken>()).Returns([registry]);
        var store = Substitute.For<IRegistryFieldReaderStore>();
        store.ListDocumentMonthsAsync(DocumentId, June, true, Arg.Any<CancellationToken>()).Returns(
        [
            .. new[] { May, June }.Select(m => new DocumentMonth(
                new UnapprovedMonth(
                    AccessBuilder.ProjectId, null, m, new DateOnly(m / 100, m % 100, 1), new DateOnly(m / 100, m % 100, 1).AddMonths(1).AddDays(-1)), Approved: false)),
        ]);
        var asked = new List<int>();
        store.ListCurrentTemplateVersionsAsync(
                Arg.Do<IReadOnlyCollection<UnapprovedMonth>>(months => asked.AddRange(months.Select(m => m.PeriodKey))), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<KindedPeriod>>());
        var drafts = Substitute.For<IMethodologyDraftStore>();
        var readers = new RegistryFieldReaders(
            store, new ScriptSourceCompiler(drafts, Substitute.For<IMethodologyStore>()), Substitute.For<IFormulaEngine>(),
            new RegistryRuleCompiler(new Ecr.Expressions.Parsing.Parser()), new TestClock(Now));

        await new GetRetiredFieldReadsHandler(registries, store, readers, access, user)
            .HandleAsync(DocumentId, June, year: true, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", asked));
    }

    /// <summary>The tasks given for a sheet, one for each month.</summary>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    public async Task Tasks_are_listed_by_the_months_of_the_role(bool limited, string expected)
    {
        var basis = new AccessBuilder { UserId = Reader }
            .Permission("Document.View")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build();
        var (documents, access, user) = Of(limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis);
        documents.GetTemplateVersionIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(_snapshot.TemplateVersionId);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(_snapshot.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(_snapshot);
        var store = Substitute.For<IEditAssignmentManagementStore>();
        store.FindDocumentAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new EditAssignmentDocumentRef(DocumentId, AccessBuilder.ProjectId, "DOC", Reader, ProjectStatus.Active, false));
        store.GetUsersAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, EditAssignmentUserRef>());
        var assignments = Substitute.For<IEditAssignmentStore>();
        assignments.ListByDocumentAsync(DocumentId, Arg.Any<CancellationToken>()).Returns([Given(May), Given(June)]);

        var listed = await new ListEditAssignmentsHandler(assignments, store, access, documents, metadata, user, new TestClock(Now))
            .HandleAsync(DocumentId, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", listed.Assignments.Select(a => a.Slice.PeriodKey)));

        static EditAssignment Given(int month)
        {
            var task = new EditAssignment(
                DocumentId, EditAssignmentSlice.Create("S", tableCode: null, monthNumber: null, periodKey: month), isExclusive: false,
                delegatedByUserId: Reader, handoffId: Guid.NewGuid(), createdByUserId: Reader, utcNow: Now, level: GrantLevel.Write);
            task.AddRecipient(77, Reader, Now);
            return task;
        }
    }

    /// <summary>A task of a month without a year follows the years the limits of the role speak of.</summary>
    [Theory]
    [InlineData("S", false, "5, 6")]
    [InlineData("S", true, "6")]
    [InlineData(null, false, "5, 6")]
    [InlineData(null, true, "6")]
    public async Task Tasks_with_only_the_number_of_a_month_follow_the_months_of_the_role(string? sheet, bool limited, string expected)
    {
        var basis = new AccessBuilder { UserId = Reader }
            .Permission("Document.View")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build();
        var (documents, access, user) = Of(limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis);
        documents.GetTemplateVersionIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(_snapshot.TemplateVersionId);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(_snapshot.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(_snapshot);
        var store = Substitute.For<IEditAssignmentManagementStore>();
        store.FindDocumentAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new EditAssignmentDocumentRef(DocumentId, AccessBuilder.ProjectId, "DOC", Reader, ProjectStatus.Active, false));
        store.GetUsersAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, EditAssignmentUserRef>());
        var assignments = Substitute.For<IEditAssignmentStore>();
        assignments.ListByDocumentAsync(DocumentId, Arg.Any<CancellationToken>()).Returns([Given(5), Given(6)]);

        var listed = await new ListEditAssignmentsHandler(assignments, store, access, documents, metadata, user, new TestClock(Now))
            .HandleAsync(DocumentId, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", listed.Assignments.Select(a => a.Slice.MonthNumber)));

        EditAssignment Given(byte month)
        {
            var task = new EditAssignment(
                DocumentId, EditAssignmentSlice.Create(sheet, tableCode: null, monthNumber: month, periodKey: null), isExclusive: false,
                delegatedByUserId: Reader, handoffId: Guid.NewGuid(), createdByUserId: Reader, utcNow: Now, level: GrantLevel.Write);
            task.AddRecipient(77, Reader, Now);
            return task;
        }
    }

    /// <summary>A month is opened by a role that has the month; for another month the answer is that of a document that is not there.</summary>
    [Theory]
    [InlineData(May, false)]
    [InlineData(June, true)]
    public async Task A_month_is_opened_by_a_role_that_has_it(int month, bool allowed)
    {
        var (access, store, uow, user) = OpenedMonths(month, open: null);
        var handler = new OpenDocumentPeriodReopenHandler(store, access, uow, Substitute.For<IAuditWriter>(), user, new TestClock(Now));

        var refused = await Record.ExceptionAsync(
            () => handler.HandleAsync(DocumentId, month, "Reason", Now.AddHours(5), CancellationToken.None));

        AssertAnswer(refused, allowed);
        store.Received(allowed ? 1 : 0).Add(Arg.Any<DocumentPeriodReopen>());
    }

    /// <summary>The same for closing it before its time.</summary>
    [Theory]
    [InlineData(May, false)]
    [InlineData(June, true)]
    public async Task An_opened_month_is_closed_by_a_role_that_has_it(int month, bool allowed)
    {
        var open = DocumentPeriodReopen.Open(DocumentId, month, Now.AddHours(5), "Reason", Reader, Now.AddHours(-1));
        var (access, store, uow, user) = OpenedMonths(month, open);
        var handler = new CloseDocumentPeriodReopenHandler(store, access, uow, Substitute.For<IAuditWriter>(), user, new TestClock(Now));

        var refused = await Record.ExceptionAsync(() => handler.HandleAsync(DocumentId, month, CancellationToken.None));

        AssertAnswer(refused, allowed);
        Assert.Equal(!allowed, open.IsActiveAt(Now));
    }

    private static void AssertAnswer(Exception? refused, bool allowed)
    {
        if (allowed)
        {
            Assert.Null(refused);
        }
        else
        {
            Assert.IsType<NotFoundException>(refused);
        }
    }

    /// <summary>A closed month of a document, and a role over documents of others that is given for June.</summary>
    private static (IAccessDecisionService Access, IDocumentPeriodReopenStore Store, IUnitOfWork Uow, ICurrentUser User) OpenedMonths(
        int month, DocumentPeriodReopen? open)
    {
        var basis = new AccessBuilder { UserId = Reader }.Permission(OpenDocumentPeriodReopenHandler.Permission).Build();
        var profile = new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int> { AccessBuilder.ProjectId },
            CacheKey = basis.CacheKey,
            UserId = Reader,
            SecurityStamp = basis.SecurityStamp,
            Permissions = basis.Permissions,
            Grants = basis.Grants,
            Denies = basis.Denies,
            RoleIds = new HashSet<int> { 5 },
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [AccessBuilder.ProjectId] = new(
                    new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed =
                    [
                        new NarrowedAccess(
                            null, new PeriodKey(June), new PeriodKey(June), new Dictionary<string, GrantLevel>(), new HashSet<string>(),
                            new HashSet<int> { 5 }, new HashSet<string>())
                        {
                            ApprovesAny = true,
                        },
                    ],
                },
            },
        };
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Reader, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentAsync(profile, DocumentId, June, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentAsync(profile, DocumentId, May, Arg.Any<CancellationToken>()).Returns(EditDecision.Deny(EditDenyReason.NoGrant));
        var store = Substitute.For<IDocumentPeriodReopenStore>();
        store.GetFactsAsync(DocumentId, month, Now, Arg.Any<CancellationToken>())
            .Returns(new DocumentPeriodFacts(AccessBuilder.ProjectId, "PRJ", ProjectStatus.Active, 1, "UTC", "DOC", PeriodState.Closed));
        store.FindOpenAsync(DocumentId, month, Arg.Any<CancellationToken>()).Returns(open);
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(Reader);
        return (access, store, uow, user);
    }

    /// <summary>A reader of the project; limited - another role closes the sheet in May.</summary>
    private AccessProfile Reads(string permission, bool limited)
    {
        var basis = new AccessBuilder { UserId = Reader }
            .Permission(permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();
        return limited ? ClosedInMay(basis, $"{ResourceKind.Sheet}:{_sheet.Id}") : basis;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}

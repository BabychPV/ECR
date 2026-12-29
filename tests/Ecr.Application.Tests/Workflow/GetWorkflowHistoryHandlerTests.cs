// tests/Ecr.Application.Tests/Workflow/GetWorkflowHistoryHandlerTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary><c>BE-11b</c>: читання журналу переходів — доступ і форма відповіді.</summary>
public sealed class GetWorkflowHistoryHandlerTests
{
    private const long DocumentId = 501;
    private const int PeriodKeyValue = 202601;
    private const int UserId = 7;
    private static readonly DateTime At = new(2026, 4, 1, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Чужий_документ_не_віддає_історії_і_відповідає_як_неіснуючий()
    {
        // ⚠ Право `Document.View` Є, гранта на проєкт НЕМАЄ — і в журналі лежить
        // подія. Без перевірки доступу до ЦЬОГО документа вона б і повернулася.
        var workflow = StoreWith(Event(ApprovalAction.Submit, UserId, "Olena Koval"));
        var handler = Handler(workflow, new AccessBuilder { UserId = UserId }.Permission("Document.View"));

        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => handler.HandleAsync(DocumentId, PeriodKeyValue, CancellationToken.None)).ConfigureAwait(true);

        // Той самий код і ключ, що в `GET /documents/{id}` на неіснуючий документ.
        Assert.Equal("ECR-DOC-0404", error.ErrorCode);
        Assert.Equal("err.ECR-DOC-0404.document", error.Details!["messageKey"]);

        await workflow.DidNotReceiveWithAnyArgs()
                      .GetHistoryAsync(default, default, default, default).ConfigureAwait(true);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Події_віддаються_в_порядку_сховища_з_іменем_а_системні_як_system()
    {
        var workflow = StoreWith(
            Event(ApprovalAction.Reject, UserId, "Olena Koval", reason: "total mismatch"),
            Event(ApprovalAction.Reopen, byUserId: null, displayName: null),
            Event(ApprovalAction.Submit, byUserId: 99, displayName: null));

        var handler = Handler(workflow, Reader());

        var history = await handler.HandleAsync(DocumentId, PeriodKeyValue, CancellationToken.None)
                                   .ConfigureAwait(true);

        Assert.Equal(["Reject", "Reopen", "Submit"], history.Select(e => e.Action));

        // Ім'я — відображуване; `null` — система; зниклий користувач — НЕ система.
        Assert.Equal(["Olena Koval", "system", "#99"], history.Select(e => e.ByDisplayName));

        var rejected = history[0];
        Assert.Equal(("S1", "Submitted", "Rejected", "total mismatch", At),
            (rejected.SheetCode, rejected.FromState, rejected.ToState, rejected.Reason, rejected.At));

        await workflow.Received(1).GetHistoryAsync(
            DocumentId, new PeriodKey(PeriodKeyValue), int.MaxValue,
            Arg.Any<CancellationToken>()).ConfigureAwait(true);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_права_Document_View_відмова_403()
    {
        var handler = Handler(StoreWith(), new AccessBuilder { UserId = UserId });

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => handler.HandleAsync(DocumentId, PeriodKeyValue, CancellationToken.None)).ConfigureAwait(true);

        Assert.Equal("ECR-AUTH-0403", error.ErrorCode);

        // Названа в обробнику константа — саме те право, якого справді забракло.
        Assert.Equal(GetWorkflowHistoryHandler.Permission, error.Details!["permission"]);
    }

    /// <summary>A year's answer that was cut says so on its oldest event; a whole one says nothing.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task Обрізана_відповідь_року_каже_про_це_найстаршою_подією(int beyondLimit, bool cut)
    {
        // Two months share the limit: each fits alone, only together they may not.
        const int inFebruary = 5;
        var workflow = Substitute.For<IWorkflowStore>();
        Month(workflow, 202601, GetWorkflowHistoryHandler.MaxEvents - inFebruary + beyondLimit, At);
        Month(workflow, 202602, inFebruary, At.AddDays(30));

        var history = await YearHandler(workflow).HandleAsync(DocumentId, PeriodKeyValue, CancellationToken.None, year: true)
                                                 .ConfigureAwait(true);

        Assert.Equal(GetWorkflowHistoryHandler.MaxEvents, history.Count);
        Assert.Equal(cut ? true : null, history[^1].OlderOmitted);
        Assert.All(history.SkipLast(1), e => Assert.Null(e.OlderOmitted));
    }

    /// <summary>One month alone over the limit: the store itself has more than was read.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Один_місяць_понад_стелю_теж_обрізана_відповідь()
    {
        var workflow = Substitute.For<IWorkflowStore>();
        Month(workflow, 202601, GetWorkflowHistoryHandler.MaxEvents + 50, At);

        var history = await YearHandler(workflow).HandleAsync(DocumentId, PeriodKeyValue, CancellationToken.None, year: true)
                                                 .ConfigureAwait(true);

        Assert.Equal(GetWorkflowHistoryHandler.MaxEvents, history.Count);
        Assert.True(history[^1].OlderOmitted);
    }

    // ────────────────────────────── збірка ────────────────────────────

    private static AccessBuilder Reader()
        => new AccessBuilder { UserId = UserId }
            .Permission("Document.View")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);

    private static ApprovalEventRecord Event(
        ApprovalAction action, int? byUserId, string? displayName, string? reason = null)
        => new("S1", DocumentStatus.Submitted, DocumentStatus.Rejected, action, byUserId, displayName, At, reason, null);

    private static IWorkflowStore StoreWith(params ApprovalEventRecord[] events)
    {
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetHistoryAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(events);
        return workflow;
    }

    /// <summary>The store gives the newest <c>take</c> events of the month, as the real one does.</summary>
    private static void Month(IWorkflowStore workflow, int period, int count, DateTime from)
    {
        var events = Enumerable.Range(0, count)
            .Select(i => new ApprovalEventRecord(
                "S1", DocumentStatus.Draft, DocumentStatus.Submitted, ApprovalAction.Submit, UserId, "Olena Koval", from.AddMinutes(-i), null, null))
            .ToList();
        workflow.GetHistoryAsync(DocumentId, new PeriodKey(period), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call => events.Take(call.ArgAt<int>(2)).ToList());
    }

    private static GetWorkflowHistoryHandler YearHandler(IWorkflowStore workflow)
    {
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, 1));
        router.RoutesComputedVersion(1).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2026, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<int>)[202601, 202602]);

        return Handler(workflow, Reader(), router);
    }

    private static GetWorkflowHistoryHandler Handler(IWorkflowStore workflow, AccessBuilder profile, IMonthColumnRouter? router = null)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile.Build());

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);

        // Знімок з одним аркушем «S1» (без таблиць - видимий, коли видимий проєкт).
        var sheet = new SheetDef(1, EcrCode.Create("S1"), new LocalizedText(new Dictionary<string, string> { ["en"] = "S1" }), 1);
        var snapshot = new TemplateVersionSnapshot(
            1, 0, [sheet], new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
              .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));

        // The decision of the real service about a document of this project that belongs to another person.
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
              .Returns(call => call.Arg<AccessProfile>().SeesDocument(AccessBuilder.ProjectId, ownerUserId: 1)
                  ? EditDecision.Allow()
                  : EditDecision.Deny(EditDenyReason.NoGrant));
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);

        return new GetWorkflowHistoryHandler(
            workflow, access, user,
            new OutOfDateReasons(Substitute.For<IDocumentStore>(), Substitute.For<IProjectVersionTimeline>(), Substitute.For<IColumnPathMapper>()), router);
    }
}

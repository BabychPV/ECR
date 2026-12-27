// tests/Ecr.Application.Tests/Documents/DocumentCalcStatusCacheTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ D-577 (огляд M7): опитування чипа «Стан розрахунку» не б'є застарілість, актуальний прогін і провал щоразу — короткий
/// кеш на документ і період; зміна складу живих задач (старт, завершення) дає новий ключ, тож чип не відстає від задачі.
/// </summary>
/// <remarks>Мутація (локально): не класти факти в кеш (<c>cache.Set</c>) — червоний (2 звернення замість 1).</remarks>
public sealed class DocumentCalcStatusCacheTests
{
    private const long DocumentId = 577_701;
    private const int UserId = 7;
    private const int Period = 202609;

    private static ActiveRecalculations Read(IReadOnlyList<ActiveRecalculationFact> jobs) => new(DateTime.UnixEpoch, jobs);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-577")]
    public async Task Повторне_опитування_з_кешу_а_нова_задача_скидає_кеш()
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = UserId }
            .Permission(GetDocumentCalcStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);

        var store = Substitute.For<IDocumentCalcStatusStore>();
        store.ActiveAsync(DocumentId, Period / 100, Arg.Any<CancellationToken>())
            .Returns(
                Read([]), Read([]),
                Read([new ActiveRecalculationFact("job-1", "Queued", 0, null, null, null, DateTime.UnixEpoch, null, null, null, null)]));
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(DocumentId, Period, null, Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));
        var stale = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), Substitute.For<IDocumentStore>(),
            Substitute.For<IDocumentSheetCopyStore>()));
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc));
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var handler = new GetDocumentCalcStatusHandler(access, user, store, stale, clock, cache: cache);
        await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
        await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
        await methodologies.Received(1).GetCalculationFreshnessAsync(DocumentId, Period, null, Arg.Any<CancellationToken>());
        await store.Received(1).LastFailuresAsync(DocumentId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());

        await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
        await methodologies.Received(2).GetCalculationFreshnessAsync(DocumentId, Period, null, Arg.Any<CancellationToken>());
    }

    /// <summary>F199: what the gate of submission holds the month for is told, although no job can be named; a named job is told without the gate.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-owed-calculation")]
    [InlineData(CascadePendingReason.None, false)]
    [InlineData(CascadePendingReason.OwnRecalculation, true)]
    [InlineData(CascadePendingReason.SourceCascade, true)]
    [InlineData(CascadePendingReason.PublishedMethodology, true)]
    [InlineData(CascadePendingReason.NotQueued, true)]
    [InlineData(CascadePendingReason.NotQueuedOverdue, false)]
    [InlineData(CascadePendingReason.SourceRefresh, false)]
    public async Task Status_says_what_the_gate_of_submission_waits_for(CascadePendingReason reason, bool told)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = UserId }
            .Permission(GetDocumentCalcStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var store = Substitute.For<IDocumentCalcStatusStore>();
        IReadOnlyList<ActiveRecalculationFact> none = [];
        IReadOnlyList<ActiveRecalculationFact> one =
            [new ActiveRecalculationFact("job-1", "Queued", 0, null, null, null, DateTime.UnixEpoch, null, null, null, null)];
        store.ActiveAsync(DocumentId, Period / 100, Arg.Any<CancellationToken>()).Returns(Read(none), Read(one));
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(DocumentId, Period, null, Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));
        var stale = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), Substitute.For<IDocumentStore>(),
            Substitute.For<IDocumentSheetCopyStore>()));
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 11, 27, 9, 0, 0, DateTimeKind.Utc));
        var gate = Substitute.For<ISourceCascadePendingGate>();
        gate.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(reason);

        var handler = new GetDocumentCalcStatusHandler(access, user, store, stale, clock, gate: gate);
        var status = await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
        string[] expected = told ? [CalcJobKinds.Owed] : [];
        Assert.Equal(expected, status.ActiveJobs.Select(j => j.Kind));

        status = await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
        Assert.Equal(["job-1"], status.ActiveJobs.Select(j => j.JobId));
        await gate.Received(1).GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>());
    }
}

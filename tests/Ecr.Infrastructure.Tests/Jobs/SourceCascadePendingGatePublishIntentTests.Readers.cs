using Ecr.Application.Common;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F199: everybody who has the document open asks for its state again and again while a publish waits, perhaps for hours.</summary>
public sealed partial class SourceCascadePendingGatePublishIntentTests
{
    /// <summary>Two readers, five questions each, cost as many commands of the gate as one question. The time of the cache stands still.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Ten_questions_about_a_waiting_publish_cost_the_commands_of_one()
    {
        var bound = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        await AddRunAsync(bound);
        await InsertAsync(await PublishedAsync(new DateOnly(Year, 1, 1), bound), Intent.Waiting);

        var single = new Recorder();
        await using (var db = Context(sql.ConnectionString, single))
        {
            Assert.Equal(
                CascadePendingReason.PublishedMethodology,
                await new SourceCascadePendingGate(db).GetPendingReasonAsync(bound.DocumentId, March, CancellationToken.None));
        }

        var all = new Recorder();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = new StoppedTime() });
        for (var i = 0; i < 5; i++)
        {
            foreach (var reader in new[] { 7, 8 })
            {
                await using var db = Context(sql.ConnectionString, all);
                var status = await StatusHandler(reader, bound, new SourceCascadePendingGate(db), cache)
                    .HandleAsync(bound.DocumentId, March, CancellationToken.None);
                Assert.Equal([CalcJobKinds.Owed], status.ActiveJobs.Select(j => j.Kind));
            }
        }

        var text = $"one question: {single.Commands.Count} commands, ten: {all.Commands.Count}";
        output.WriteLine(text);
        Assert.True(single.Commands.Count > 0 && all.Commands.Count == single.Commands.Count, text);
    }

    private static GetDocumentCalcStatusHandler StatusHandler(
        int userId, TestDocument document, ISourceCascadePendingGate gate, IMemoryCache cache)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = userId }
            .Permission(GetDocumentCalcStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), document.DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(document.DocumentId, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(document.DocumentId, March, null, Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));
        var stale = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), Substitute.For<IDocumentStore>(),
            Substitute.For<IDocumentSheetCopyStore>()));
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(HoldNow);
        var store = Substitute.For<IDocumentCalcStatusStore>();
        store.ActiveAsync(document.DocumentId, March / 100, Arg.Any<CancellationToken>()).Returns(new ActiveRecalculations(HoldNow, []));
        return new GetDocumentCalcStatusHandler(
            access, user, store, stale, clock, cache: cache, gate: gate);
    }

    private sealed class StoppedTime : ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = new(HoldNow);
    }
}

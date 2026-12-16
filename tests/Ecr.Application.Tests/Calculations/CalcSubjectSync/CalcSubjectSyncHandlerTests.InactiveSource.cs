using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// fx-source-entity-active-toggle: сутність джерела, з якої читає потік зовнішнього розрахунку, вимкнено з інтерфейсу —
/// синк (розклад, «Прочитати зараз», постановка проєктом) нічого не читає з джерела і не чіпає стан потоку.
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Вимкнена_сутність_джерела_синк_не_читає_джерело_і_не_пише()
    {
        var (handler, store, source, jobs) = Create();
        store.FindStreamAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => new CalcSubjectStreamConfig(Subject with { Id = ci.ArgAt<int>(0) }, "View_A", Stream, [], [Project2026])
            {
                SourceEntityActive = false,
            });

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Equal(CalcSubjectSyncHandler.SourceEntityInactiveKey, error.Details!["messageKey"]);
        Assert.Empty(source.Calls);
        await store.DidNotReceiveWithAnyArgs().CommitSyncAsync(default!, default);
        await store.DidNotReceiveWithAnyArgs().RecordSyncFailureAsync(default, default!, default, default);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default);
    }
}

// tests/Ecr.Application.Tests/Calculations/RunCalculationRowStatusWriteTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ R3 F2 (AC-8/AC-9): completing a run hands the row × methodology outcomes, the evaluated tables and the superseded runs
/// to the row status store in the switch transaction; a run refused as older (<c>Superseded</c>) writes nothing.
/// </summary>
/// <remarks>
/// Mutation (build OK): drop the <c>rowStatuses.WriteAsync</c> call in <c>RunCalculationHandler.SwitchAsync</c> — the first
/// test is red; drop the <c>!superseded.Any(...)</c> guard — the second is red.
/// </remarks>
public sealed class RunCalculationRowStatusWriteTests
{
    private const long RunId = 77;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "R3-F2-AC8")]
    public async Task Актуальний_прогін_пише_статуси_рядків_і_переносить_неперераховані()
    {
        var (handler, store) = Arrange(supersededSelf: false);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);
        profile.RecordRowStatuses(
        [
            new RowStatusInput(900, 10, "R1", 41, RowCalculationReason.Counted),
            new RowStatusInput(900, 10, "R2", 41, RowCalculationReason.ExcludedInactive),
        ]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await store.Received(1).WriteAsync(
            RunId,
            Arg.Is<IReadOnlyCollection<RowStatusInput>>(r =>
                r.Count == 2 && r.Single(x => x.RowKey == "R2").Reason == RowCalculationReason.ExcludedInactive),
            Arg.Is<IReadOnlyCollection<long>>(t => t.SequenceEqual(new long[] { 10 })),
            Arg.Is<IReadOnlyCollection<long>>(s => s.SequenceEqual(new long[] { 12 })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "R3-F2-AC8")]
    public async Task Відмовлений_як_старіший_прогін_статусів_не_пише()
    {
        var (handler, store) = Arrange(supersededSelf: true);
        var profile = new ModuleProfile();
        profile.RecordEvaluatedTables([10]);
        profile.RecordRowStatuses([new RowStatusInput(900, 10, "R1", 41, RowCalculationReason.Counted)]);

        await handler.CompleteAsync(RunId, profile, CancellationToken.None);

        await store.DidNotReceiveWithAnyArgs().WriteAsync(default, default!, default!, default!, default);
    }

    private static (RunCalculationHandler Handler, ICalculationRowStatusStore Store) Arrange(bool supersededSelf)
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.SwitchCurrentRunAsync(RunId, Arg.Any<string>(), Arg.Any<CancellationToken>())
               .Returns(supersededSelf ? [new SupersededRun(RunId, 202601, 900)] : [new SupersededRun(12, 202601, 900)]);

        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
           .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));

        var store = Substitute.For<ICalculationRowStatusStore>();
        var handler = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), results,
            Substitute.For<IBackgroundJobScheduler>(), uow, Substitute.For<IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(), Substitute.For<IClock>(),
            issues: Substitute.For<ICalculationIssueStore>(), rowStatuses: store);

        return (handler, store);
    }
}

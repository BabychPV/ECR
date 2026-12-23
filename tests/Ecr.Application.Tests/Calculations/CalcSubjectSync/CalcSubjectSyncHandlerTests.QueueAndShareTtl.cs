using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture (огляд AC-3, AC-5): черга джерела з пріоритетом людини — на рівні <see cref="CalcSubjectSyncHandler"/>,
/// а не лише <see cref="CalcSubjectSyncGate"/>; спільне читання вʼюхи — рівно <see cref="CalcSubjectSyncOptions.ProbeShareTtl"/>
/// (5 хв) з обох боків межі за керованим годинником.
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    /// <summary>
    /// Синк розкладу A читає джерело; за ним у черзі того ж джерела — синк розкладу B, потім синк людини C. Після A першим у чергу
    /// входить C (людина), лише потім B. Порядок входу — за першим зверненням синку до стану потоку (<c>FindSyncStateAsync</c>), яке
    /// робиться вже всередині черги.
    /// </summary>
    /// <remarks>
    /// Червоне від зміни рядка src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/CalcSubjectSyncHandler.cs:174
    /// <c>using var turn = await Gate.EnterAsync(subject.DataSourceId, userId is not null, ct)</c> → <c>false</c> замість
    /// <c>userId is not null</c>: черга FIFO, порядок A, B, C.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-2")]
    public async Task Синк_людини_через_handler_входить_у_чергу_перед_розкладом_що_чекає()
    {
        var (handler, store, source, _) = Create();
        var order = new List<int>();
        store.When(s => s.FindSyncStateAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                lock (order)
                {
                    order.Add(ci.ArgAt<int>(0));
                }
            });

        // Перше читання джерела (синк A) тримає чергу, доки тест не відпустить; решта читань — одразу.
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeRead = (_, _, _) => reading.TrySetResult() ? release.Task : Task.CompletedTask;

        var scheduledA = handler.SyncAsync(SubjectId, null, default);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Викликано прямо, не в іншому потоці: FindStreamAsync підробки завершений, тож синк стає в чергу джерела до повернення.
        var scheduledB = handler.SyncAsync(SubjectId + 1, null, default);
        var userC = handler.SyncAsync(SubjectId + 2, 7, default);
        Assert.False(scheduledB.IsCompleted);
        Assert.False(userC.IsCompleted);

        release.TrySetResult();
        await Task.WhenAll(scheduledA, scheduledB, userC).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([SubjectId, SubjectId + 2, SubjectId + 1], order);
    }

    /// <summary>
    /// Потік A читає вʼюху (закриті місяці — зі знятою пробою, отже спільно). Потік B того ж джерела через 4:59 — спільне читання ще
    /// діє: B читає лише відкритий грудень. Потік C через 5:01 — спільне читання минуло: C читає всі 12 місяців (і пробує знову).
    /// </summary>
    /// <remarks>
    /// Червоне від зміни рядка src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncChunks.cs:175
    /// <c>public TimeSpan ProbeShareTtl { get; init; } = TimeSpan.FromMinutes(5);</c> — 4 хв: червоний бік 4:59; 6 хв і більше:
    /// червоний бік 5:01. Так само рядок SyncProbe.cs:131 <c>&amp;&amp; nowUtc - entry.At &lt; ttl</c> (прибрано — червоний бік 5:01).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public async Task Спільне_читання_вʼюхи_живе_рівно_5_хвилин()
    {
        var now = Now;
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = TwoBranchesOneView }, now: () => now);
        source.TableEnabled = true;
        source.ProbeEnabled = true;
        source.Rows = [Row("A", Utc(2026, 3, 5, 0), Utc(2026, 3, 6, 0), 2m), Row("B", Utc(2026, 3, 7, 0), Utc(2026, 3, 8, 0), 1m)];
        _ = Capture(store);
        Assert.Equal(TimeSpan.FromMinutes(5), CalcSubjectSyncOptions.Default.ProbeShareTtl);

        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(12, source.FullCalls.Count); // 12 місяців × одне читання таблиці
        var probes = source.ProbeCalls.Count;
        Assert.Equal(11, probes); // 11 закритих місяців × одна таблиця

        now = Now.AddMinutes(5).AddSeconds(-1); // 4:59
        var beforeB = source.FullCalls.Count;
        await handler.SyncAsync(SubjectId + 1, null, default);

        Assert.Equal([Utc(2026, 12, 1, 0)], MonthsRead(source, beforeB));
        Assert.Equal(1, source.FullCalls.Count - beforeB);
        Assert.Equal(probes, source.ProbeCalls.Count);

        now = Now.AddMinutes(5).AddSeconds(1); // 5:01
        var beforeC = source.FullCalls.Count;
        await handler.SyncAsync(SubjectId + 2, null, default);

        Assert.Equal(12, source.FullCalls.Count - beforeC);
        Assert.Equal(12, MonthsRead(source, beforeC).Count);
        Assert.Equal(probes + 11, source.ProbeCalls.Count);
    }
}

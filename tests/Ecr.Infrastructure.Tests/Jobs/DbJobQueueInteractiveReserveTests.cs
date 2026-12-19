// tests/Ecr.Infrastructure.Tests/Jobs/DbJobQueueInteractiveReserveTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 4, лише конфігурація) у режимі черги в базі: резерв місць глобальної стелі для
/// інтерактивних перерахунків (<c>Jobs:Recalculation:InteractiveReserved</c>). 0 (типово) — як було (D-564c: системна робота
/// разом з автоперерахунком після правки — «стеля − 1», FIFO); N ≥ 1 — масова робота «стеля − N», автоперерахунок після правки
/// (ціль <c>…-auto</c>) — окремим проходом перед масовою чергою в межах усієї стелі. Режим Quartz —
/// <see cref="RecalcInteractiveReserveTests"/>.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): прибрати прохід <c>afterEditOnly</c> у <c>DbJobQueue.ClaimCoreAsync</c> — червоний <c>Резерв_2…</c>;
/// <c>heavySystem</c> без <c>Math.Max(1, interactiveReserved)</c> (тобто «стеля − 0») — червоний <c>Резерв_0…</c>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "CALC-ENGINE-PERF-4")]
public sealed class DbJobQueueInteractiveReserveTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const string RecalcCode = "Ecr.Test.ReserveRecalcJob";

    [Fact]
    public async Task Резерв_0_як_було_системна_робота_й_автоперерахунок_стеля_мінус_1_FIFO()
    {
        var system = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            system.Add(await EnqueueAsync($"doc{i}-p202612"));
        }

        var afterEdit = await EnqueueAsync("doc9-p202612-auto");

        await using var host = ReserveHost(cap: 3, reserved: 0);
        var first = await ClaimAsync(host);
        var second = await ClaimAsync(host);

        // FIFO: дві найстаріші системні; третє місце — лише людині, автоперерахунок після правки його не бере.
        Assert.Equal([system[0], system[1]], [first!.Claim.JobId, second!.Claim.JobId]);
        Assert.Null(await ClaimAsync(host));
        Assert.Equal("Queued", (await RowAsync(afterEdit))!.State);
    }

    [Fact]
    public async Task Резерв_2_автоперерахунок_після_правки_обганяє_масову_чергу_а_масова_робота_стеля_мінус_2()
    {
        var system = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            system.Add(await EnqueueAsync($"doc{i}-p202612"));
        }

        var afterEdit = await EnqueueAsync("doc9-p202612-auto-s2");

        await using var host = ReserveHost(cap: 4, reserved: 2);

        // Автоперерахунок після правки — першим, попри чотири старші системні.
        Assert.Equal(afterEdit, (await ClaimAsync(host))?.Claim.JobId);

        // Масова робота — до «стеля − 2» = 2 Running у лейні (автоперерахунок уже один із них).
        Assert.Equal(system[0], (await ClaimAsync(host))?.Claim.JobId);
        Assert.Null(await ClaimAsync(host));
    }

    private async Task<string> EnqueueAsync(string target)
    {
        await using var host = NewHost();
        return (await host.Queue.EnqueueAsync(
                new JobEnqueueRequest(RecalcCode, JobLanes.Recalc, "{}", $"{RecalcCode}~{target}"), CancellationToken.None))
            .JobId;
    }

    private static Task<ClaimedJob?> ClaimAsync(Host host)
        => host.Queue.ClaimAsync([JobLanes.Recalc], "test/reserve", JobQueueLimits.DefaultLease, CancellationToken.None);

    private Host ReserveHost(int cap, int reserved)
    {
        var db = Sql.CreateContext();
        return new Host(
            db,
            new DbJobQueue(db, new SystemClock(), new QuartzJobTypeLimiter(2, recalcMaxConcurrent: cap) { InteractiveReserved = reserved }));
    }
}

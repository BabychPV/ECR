// tests/Ecr.Infrastructure.Tests/Jobs/QuartzJobQueuePositionTests.cs
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Quartz;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ perf-phase2 (людина 08.12: «Додай»): «N попереду» в режимі Quartz — місце з черги чекаючих глобальної стелі
/// перерахунків: дві задачі, що чекають раніше, — третя має місце 3 (клієнт пише «2 попереду»); голова черги — 1
/// («наступна»); виконувана й невідома — без місця.
/// </summary>
/// <remarks>
/// Мутація: <c>RecalcWaitingPosition</c> повертає <c>null</c> (як доти в Quartz) — червоні обидва тести; лічба з нуля —
/// «місце 3» стає 2, червоний.
/// </remarks>
public sealed class QuartzJobQueuePositionTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "perf-phase2-queue-hint")]
    public async Task Дві_задачі_попереду_місце_три_голова_черги_місце_один()
    {
        var limiter = new QuartzJobTypeLimiter(1, recalcFanOutMaxConcurrency: 4, recalcMaxConcurrent: 1);
        var positions = new QuartzJobQueuePosition(limiter);

        using var running = limiter.TryEnter(typeof(RecalculationJob), "run", recalcFanOutChild: false, manualPress: true);
        Assert.NotNull(running);
        foreach (var waiting in new[] { "a", "b", "mine" })
        {
            Assert.Null(limiter.TryEnter(typeof(RecalculationJob), waiting, recalcFanOutChild: false, manualPress: true));
        }

        Assert.Equal(3, (await positions.GetAsync("mine", CancellationToken.None))?.Position);
        Assert.Equal(1, (await positions.GetAsync("a", CancellationToken.None))?.Position);
        Assert.Null((await positions.GetAsync("mine", CancellationToken.None))?.EstimatedStartAt);
        Assert.Null(await positions.GetAsync("run", CancellationToken.None));
        Assert.Null(await positions.GetAsync("unknown", CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "perf-phase2-queue-hint")]
    public async Task Задача_взяла_місце_і_більше_не_в_черзі_решта_просуваються()
    {
        var limiter = new QuartzJobTypeLimiter(1, recalcFanOutMaxConcurrency: 4, recalcMaxConcurrent: 1);
        var positions = new QuartzJobQueuePosition(limiter);

        var running = limiter.TryEnter(typeof(RecalculationJob), "run", recalcFanOutChild: false, manualPress: true);
        Assert.Null(limiter.TryEnter(typeof(RecalculationJob), "a", recalcFanOutChild: false, manualPress: true));
        Assert.Null(limiter.TryEnter(typeof(RecalculationJob), "mine", recalcFanOutChild: false, manualPress: true));
        Assert.Equal(2, (await positions.GetAsync("mine", CancellationToken.None))?.Position);

        running!.Dispose();
        using var a = limiter.TryEnter(typeof(RecalculationJob), "a", recalcFanOutChild: false, manualPress: true);
        Assert.NotNull(a);

        Assert.Null(await positions.GetAsync("a", CancellationToken.None));
        Assert.Equal(1, (await positions.GetAsync("mine", CancellationToken.None))?.Position);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "perf-phase2-queue-hint")]
    public async Task Без_меж_місця_немає()
        => Assert.Null(await new QuartzJobQueuePosition().GetAsync("any", CancellationToken.None));

    /// <summary>
    /// Задача, що стоїть у FIFO свого документа за двома раніше поставленими перерахунками (стелю ще не пробувала), — місце 3
    /// («2 попереду»); голова FIFO — без місця; знята з індексу — без місця. Мутація: не дивитися FIFO документа → червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "perf-phase2-queue-hint")]
    public async Task За_двома_перерахунками_свого_документа_місце_три()
    {
        var scheduler = $"ecr-position-{Guid.NewGuid():N}";
        var document = Random.Shared.NextInt64(1_000_000, 9_000_000);
        IJobDetail Detail(string id, long sequence) => JobBuilder.Create<QuartzJobAdapter>()
            .WithIdentity(id)
            .UsingJobData(QuartzDocumentFifo.DocumentKey, document)
            .UsingJobData(QuartzDocumentFifo.SequenceKey, sequence)
            .StoreDurably()
            .Build();
        var ids = new[] { $"IRecalculationJob-{document}-1", $"IRecalculationJob-{document}-2", $"IRecalculationJob-{document}-3" };
        for (var i = 0; i < ids.Length; i++)
        {
            QuartzDocumentFifo.Scheduled(scheduler, ids[i], QuartzDocumentFifo.Track(scheduler, Detail(ids[i], i + 1)));
        }

        try
        {
            var positions = new QuartzJobQueuePosition(new QuartzJobTypeLimiter(1, recalcFanOutMaxConcurrency: 4, recalcMaxConcurrent: 5));

            Assert.Equal(3, (await positions.GetAsync(ids[2], CancellationToken.None))?.Position);
            Assert.Null(await positions.GetAsync(ids[0], CancellationToken.None));

            QuartzDocumentFifo.Forget(scheduler, ids[0]);
            Assert.Equal(2, (await positions.GetAsync(ids[2], CancellationToken.None))?.Position);
        }
        finally
        {
            foreach (var id in ids)
            {
                QuartzDocumentFifo.Forget(scheduler, id);
            }
        }
    }
}

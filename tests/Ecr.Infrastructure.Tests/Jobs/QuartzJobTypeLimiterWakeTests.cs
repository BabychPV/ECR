// tests/Ecr.Infrastructure.Tests/Jobs/QuartzJobTypeLimiterWakeTests.cs
using System.Diagnostics;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 1): звільнене місце межі будить голову черги чекаючих (<see cref="QuartzJobTypeLimiter.Park"/>),
/// а не чекає її триґера через паузу повтору.
/// </summary>
/// <remarks>
/// Мутація (локально): прибрати виклик <c>limiter?.Released(owner)</c> у <c>Slot.Dispose</c> — червоніють
/// <see cref="Release_wakes_queue_head_which_enters_well_before_retry_delay"/> і
/// <see cref="Звільнення_будить_лише_стільки_перших_скільки_вільних_місць"/>.
/// </remarks>
public sealed class QuartzJobTypeLimiterWakeTests
{
    // Запасна пауза 10 с: раніше за її половину голову може розбудити ЛИШЕ звільнення місця (не швидкість раннера).
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-1")]
    public async Task Release_wakes_queue_head_which_enters_well_before_retry_delay()
    {
        var limiter = new QuartzJobTypeLimiter(1, recalcMaxConcurrent: 2) { RetryDelay = RetryDelay };
        var job = typeof(RecalculationJob);

        // Стеля 2, системна робота бере «стеля − 1» = 1 місце: a займає його, b чекає.
        var a = limiter.TryEnter(job, "a", recalcFanOutChild: false, manualPress: false);
        Assert.NotNull(a);
        var generation = limiter.ReleaseGeneration;
        Assert.Null(limiter.TryEnter(job, "b", recalcFanOutChild: false, manualPress: false));

        var entered = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        limiter.Park("b", generation, () =>
        {
            var slot = limiter.TryEnter(job, "b", recalcFanOutChild: false, manualPress: false);
            if (slot is not null)
            {
                entered.TrySetResult(slot);
            }

            return Task.FromResult(true);
        });
        Assert.Equal(1, limiter.ParkedCount);

        var watch = Stopwatch.StartNew();
        a!.Dispose();
        using var b = await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        watch.Stop();

        Assert.True(watch.Elapsed < RetryDelay / 2, $"Queue head entered after {watch.ElapsedMilliseconds} ms; retry delay {RetryDelay.TotalMilliseconds:0} ms.");
        Assert.Equal(0, limiter.ParkedCount);
        Assert.Equal(1, limiter.RecalcRunning);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-1")]
    public void Звільнення_будить_лише_стільки_перших_скільки_вільних_місць()
    {
        var limiter = new QuartzJobTypeLimiter(1);
        var job = typeof(ExcelExportJob);
        var woken = new List<string>();

        var a = limiter.TryEnter(job, "a");
        Assert.NotNull(a);
        var generation = limiter.ReleaseGeneration;
        foreach (var id in new[] { "b", "c", "d" })
        {
            Assert.Null(limiter.TryEnter(job, id));
            limiter.Park(id, generation, () =>
            {
                lock (woken)
                {
                    woken.Add(id);
                }

                return Task.FromResult(true);
            });
        }

        a!.Dispose();

        // Одне місце — одна розбуджена, і саме голова (FIFO): c і d лишаються на паркуванні.
        Assert.Equal(["b"], woken);
        Assert.Equal(2, limiter.ParkedCount);
        using var b = limiter.TryEnter(job, "b");
        Assert.NotNull(b);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-1")]
    public void Звільнення_між_відмовою_і_паркуванням_будить_одразу_а_без_нього_ні()
    {
        var limiter = new QuartzJobTypeLimiter(1);
        var job = typeof(ExcelExportJob);
        var woken = 0;

        var a = limiter.TryEnter(job, "a");
        var generation = limiter.ReleaseGeneration;
        Assert.Null(limiter.TryEnter(job, "b"));

        // Звільнення ДО паркування: номер змінився, b — голова → будиться при паркуванні.
        a!.Dispose();
        limiter.Park("b", generation, () =>
        {
            Interlocked.Increment(ref woken);
            return Task.FromResult(true);
        });
        Assert.Equal(1, woken);

        // Без звільнення номер той самий — паркування не будить (немає гарячого циклу «розбудили — відмова — розбудили»).
        using var c = limiter.TryEnter(job, "c");
        var again = limiter.ReleaseGeneration;
        Assert.Null(limiter.TryEnter(job, "d"));
        limiter.Park("d", again, () =>
        {
            Interlocked.Increment(ref woken);
            return Task.FromResult(true);
        });
        Assert.Equal(1, woken);
        Assert.True(limiter.Forget("d"));
        Assert.Equal(0, limiter.ParkedCount);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-1")]
    public void Запасна_пауза_повтору_з_ключа_і_типово_пів_секунди()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(500), QuartzJobTypeLimiter.ReadRetryDelay(Config(null)));
        Assert.Equal(TimeSpan.FromMilliseconds(250), QuartzJobTypeLimiter.ReadRetryDelay(Config("250")));
        Assert.Equal(TimeSpan.FromMilliseconds(500), QuartzJobTypeLimiter.ReadRetryDelay(Config("0")));
        Assert.Equal(TimeSpan.FromMilliseconds(500), new QuartzJobTypeLimiter(1).RetryDelay);
    }

    private static IConfiguration Config(string? value)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [QuartzJobTypeLimiter.RetryDelayMsKey] = value })
            .Build();
}

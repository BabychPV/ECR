// tests/Ecr.Infrastructure.Tests/Jobs/RecalcInteractiveReserveTests.cs
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 4, лише конфігурація): резерв місць глобальної стелі для інтерактивних перерахунків
/// (<c>Jobs:Recalculation:InteractiveReserved</c>). Обидва режими: 0 — як було (D-561/D-564c: масова робота «стеля − 1»,
/// автоперерахунок після правки — у загальному FIFO); N ≥ 1 — масова робота «стеля − N», автоперерахунок після правки бере всю
/// стелю й обганяє масову чергу.
/// </summary>
/// <remarks>
/// МУТАЦІЯ (локально): у <c>QuartzJobTypeLimiter.TryEnter</c> не враховувати <c>afterEdit</c> — червоний
/// <c>Quartz_резерв_2…</c>. Режим черги в базі (<c>DbJobQueue</c>) — окремою лінією (інший агент), тут лише Quartz.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Finding", "CALC-ENGINE-PERF-4")]
public sealed class RecalcInteractiveReserveTests
{
    [Theory]
    [InlineData("doc12-p202612-auto", true)]
    [InlineData("doc12-p202612-auto-s3", true)]
    [InlineData("IRecalculationJob~doc12-p202612-auto~", true)]
    [InlineData("doc12-p202612", false)]
    [InlineData("doc12-p202612-autonomous", false)]
    [InlineData(null, false)]
    public void Ціль_автоперерахунку_після_правки(string? target, bool expected)
        => Assert.Equal(expected, QuartzJobTypeLimiter.IsAfterEditTarget(target));

    [Theory]
    [InlineData(null, 0)]
    [InlineData("2", 2)]
    [InlineData("-1", 0)]
    [InlineData("x", 0)]
    public void Резерв_з_конфігурації_типово_0(string? value, int expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [QuartzJobTypeLimiter.InteractiveReservedKey] = value })
            .Build();
        Assert.Equal(expected, QuartzJobTypeLimiter.ReadInteractiveReserved(configuration));
    }

    /// <summary>Резерв 0 (типово): як було — системна робота й автоперерахунок після правки разом «стеля − 1».</summary>
    [Fact]
    public void Quartz_резерв_0_як_було()
    {
        var limiter = new QuartzJobTypeLimiter(1, recalcMaxConcurrent: 4);

        using var s1 = limiter.TryEnter(typeof(RecalculationJob), "s1", false, false, afterEdit: false);
        using var s2 = limiter.TryEnter(typeof(RecalculationJob), "s2", false, false, afterEdit: false);
        using var s3 = limiter.TryEnter(typeof(RecalculationJob), "s3", false, false, afterEdit: false);
        Assert.NotNull(s3);

        // Автоперерахунок після правки без резерву — системний: останнє місце лише натисканню людини.
        Assert.Null(limiter.TryEnter(typeof(RecalculationJob), "a1", false, false, afterEdit: true));
        using var manual = limiter.TryEnter(typeof(RecalculationJob), "m1", false, manualPress: true, afterEdit: false);
        Assert.NotNull(manual);
    }

    /// <summary>Резерв 2: масова робота — не більше 4 − 2 = 2, автоперерахунок після правки бере решту стелі.</summary>
    [Fact]
    public void Quartz_резерв_2_масовій_роботі_стеля_мінус_два()
    {
        var limiter = new QuartzJobTypeLimiter(1, recalcMaxConcurrent: 4) { InteractiveReserved = 2 };

        using var s1 = limiter.TryEnter(typeof(RecalculationJob), "s1", false, false, afterEdit: false);
        using var s2 = limiter.TryEnter(typeof(RecalculationJob), "s2", false, false, afterEdit: false);
        Assert.NotNull(s2);
        Assert.Null(limiter.TryEnter(typeof(RecalculationJob), "s3", false, false, afterEdit: false));

        using var a1 = limiter.TryEnter(typeof(RecalculationJob), "a1", false, false, afterEdit: true);
        using var m1 = limiter.TryEnter(typeof(RecalculationJob), "m1", false, manualPress: true, afterEdit: false);
        Assert.NotNull(a1);
        Assert.NotNull(m1);
        Assert.Null(limiter.TryEnter(typeof(RecalculationJob), "a2", false, false, afterEdit: true));
        Assert.Equal(4, limiter.RecalcRunning);
    }
}

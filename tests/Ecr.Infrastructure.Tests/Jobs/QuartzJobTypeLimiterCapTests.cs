// tests/Ecr.Infrastructure.Tests/Jobs/QuartzJobTypeLimiterCapTests.cs
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 3, лише конфігурація): стеля важких перерахунків від ядер SQL — необов'язкова; без ключів
/// стеля та сама (5), явна стеля перемагає, ядра не питаються, коли режим вимкнено.
/// </summary>
public sealed class QuartzJobTypeLimiterCapTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-3")]
    public void Без_ключів_стеля_як_була_і_ядра_не_питаються()
    {
        var asked = false;
        var cap = QuartzJobTypeLimiter.ResolveRecalcMaxConcurrent(Config(), () =>
        {
            asked = true;
            return 64;
        });

        Assert.Equal(QuartzJobTypeLimiter.DefaultRecalcMaxConcurrent, cap);
        Assert.Equal(5, cap);
        Assert.False(asked);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-3")]
    [InlineData(20, 4, null, 5)]
    [InlineData(64, 4, null, 16)]
    [InlineData(128, 4, null, 16)]
    [InlineData(128, 4, "24", 24)]
    [InlineData(4, 4, null, 2)]
    [InlineData(12, 2, null, 6)]
    public void Від_ядер_SQL_max_2_ядра_на_дільник_не_вище_межі(int cores, int divisor, string? top, int expected)
    {
        var cap = QuartzJobTypeLimiter.ResolveRecalcMaxConcurrent(
            Config((QuartzJobTypeLimiter.RecalcMaxConcurrentPerSqlCoresKey, divisor.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                   (QuartzJobTypeLimiter.RecalcMaxConcurrentFromCoresCapKey, top)),
            () => cores);

        Assert.Equal(expected, cap);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-3")]
    public void Явна_стеля_перемагає_а_невідомі_ядра_дають_типову()
    {
        Assert.Equal(7, QuartzJobTypeLimiter.ResolveRecalcMaxConcurrent(
            Config((QuartzJobTypeLimiter.RecalcMaxConcurrentKey, "7"), (QuartzJobTypeLimiter.RecalcMaxConcurrentPerSqlCoresKey, "4")),
            () => 64));
        Assert.Equal(5, QuartzJobTypeLimiter.ResolveRecalcMaxConcurrent(
            Config((QuartzJobTypeLimiter.RecalcMaxConcurrentPerSqlCoresKey, "4")), () => null));
        Assert.Equal(5, QuartzJobTypeLimiter.ResolveRecalcMaxConcurrent(
            Config((QuartzJobTypeLimiter.RecalcMaxConcurrentPerSqlCoresKey, "0")), () => 64));
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build();
}

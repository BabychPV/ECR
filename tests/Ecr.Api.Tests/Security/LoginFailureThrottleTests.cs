// tests/Ecr.Api.Tests/Security/LoginFailureThrottleTests.cs
using Ecr.Api.Security;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>
/// WEB-1: межа невдалих входів пари «ім'я + адреса» — лічба, вікно, зняття успіхом, нормалізація імені й межа розміру.
/// </summary>
public sealed class LoginFailureThrottleTests
{
    private const string Address = "203.0.113.7";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.4a")]
    public void Межа_пари_спрацьовує_після_FailuresPerWindow_і_минає_з_вікном()
    {
        var clock = new ManualClock();
        var throttle = new LoginFailureThrottle(clock);

        for (var i = 0; i < LoginFailureThrottle.FailuresPerWindow; i++)
        {
            Assert.True(throttle.TryReserve("petrenko", Address, out _), $"спроба {i + 1}");
        }

        Assert.False(throttle.TryReserve("petrenko", Address, out var retryAfter));
        Assert.Equal(LoginFailureThrottle.Window, retryAfter);

        // Інша адреса й інше ім'я — свої пари.
        Assert.True(throttle.TryReserve("petrenko", "198.51.100.1", out _));
        Assert.True(throttle.TryReserve("ivanenko", Address, out _));

        clock.Advance(LoginFailureThrottle.Window);
        Assert.True(throttle.TryReserve("petrenko", Address, out _));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.4a")]
    public void Успішний_вхід_знімає_лічильник_пари()
    {
        var throttle = new LoginFailureThrottle(new ManualClock());
        for (var i = 0; i < LoginFailureThrottle.FailuresPerWindow - 1; i++)
        {
            throttle.TryReserve("petrenko", Address, out _);
        }

        throttle.Reset("petrenko", Address);

        for (var i = 0; i < LoginFailureThrottle.FailuresPerWindow; i++)
        {
            Assert.True(throttle.TryReserve("petrenko", Address, out _), $"після успіху, спроба {i + 1}");
        }
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.4a")]
    [InlineData("PETRENKO")]
    [InlineData("petrenko  ")]
    [InlineData("ｐｅｔｒｅｎｋｏ")]
    public void Варіанти_імені_які_база_не_розрізняє_ділять_одну_пару(string variant)
    {
        var throttle = new LoginFailureThrottle(new ManualClock());
        for (var i = 0; i < LoginFailureThrottle.FailuresPerWindow; i++)
        {
            throttle.TryReserve("petrenko", Address, out _);
        }

        // ⛔ Мутаційний доказ: ключ без нормалізації — варіант отримує нову повну межу.
        Assert.False(throttle.TryReserve(variant, Address, out _));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Словник_не_росте_понад_межу_і_прострочені_пари_прибираються()
    {
        var clock = new ManualClock();
        var throttle = new LoginFailureThrottle(clock);

        for (var i = 0; i < LoginFailureThrottle.MaxTrackedKeys + 100; i++)
        {
            Assert.True(throttle.TryReserve("user" + i, Address, out _));
        }

        Assert.Equal(LoginFailureThrottle.MaxTrackedKeys, throttle.TrackedKeys);

        clock.Advance(LoginFailureThrottle.Window);
        Assert.True(throttle.TryReserve("fresh", Address, out _));
        Assert.Equal(1, throttle.TrackedKeys);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

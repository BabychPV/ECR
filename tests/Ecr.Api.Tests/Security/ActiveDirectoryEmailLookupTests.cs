// tests/Ecr.Api.Tests/Security/ActiveDirectoryEmailLookupTests.cs
using Ecr.Api.Auth;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>
/// ✎ integ-ad-email (16.12): адаптер «SID → mail» не кидає, не чекає довше за 2 с, кешує результат на користувача й
/// поза доменом (WORKGROUP) пише один рядок Information замість відмови.
/// </summary>
public sealed class ActiveDirectoryEmailLookupTests
{
    private const string Sid = "S-1-5-21-1004336348-1177238915-682003330-1105";

    private readonly RecordingLogger<ActiveDirectoryEmailLookup> _log = new();
    private int _queries;

    /// <summary>Знайдено — <c>Found</c>; другий вхід того самого SID каталог не питає (кеш).</summary>
    /// <remarks>⛔ ДОКАЗ (мутація): прибрати <c>_cache.Set</c> — червоніє лічильник запитів.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Знайдена_адреса_кешується_на_користувача()
    {
        var lookup = Lookup((_, _) => Task.FromResult<string?>(" olena@corp.example "), "corp.example");

        var first = await lookup.FindEmailAsync(Sid, CancellationToken.None);
        var second = await lookup.FindEmailAsync(Sid, CancellationToken.None);

        Assert.Equal(new DirectoryEmailResult(DirectoryEmailOutcome.Found, "olena@corp.example"), first);
        Assert.Equal(first, second);
        Assert.Equal(1, _queries);
    }

    /// <summary>
    /// Машина поза доменом (як ця, WORKGROUP) — <c>Unavailable</c>, запит не робиться, один рядок Information навіть
    /// за двох входів.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Поза_доменом_недоступно_без_запиту_і_з_одним_рядком()
    {
        var lookup = Lookup((_, _) => Task.FromResult<string?>("x@y.z"), domain: null);

        var result = await lookup.FindEmailAsync(Sid, CancellationToken.None);
        await lookup.FindEmailAsync(Sid, CancellationToken.None);

        Assert.Equal(DirectoryEmailOutcome.Unavailable, result.Outcome);
        Assert.Equal(0, _queries);
        var line = Assert.Single(_log.Records);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains(ActiveDirectoryEmailLookup.SyncKey, line.Message, StringComparison.Ordinal);
    }

    /// <summary>Каталог «висить» — через межу 2 с <c>Unavailable</c>, а не очікування входу без кінця.</summary>
    /// <remarks>Тест часу: локально 20/20 перед пушем (CLAUDE.md, «Режим тестів»).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Тайм_аут_каталогу_дає_недоступно_в_межах_ліміту()
    {
        var lookup = Lookup(
            async (_, _) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None).ConfigureAwait(false);
                return null;
            },
            "corp.example");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await lookup.FindEmailAsync(Sid, CancellationToken.None);
        watch.Stop();

        Assert.Equal(DirectoryEmailOutcome.Unavailable, result.Outcome);
        Assert.InRange(watch.Elapsed, ActiveDirectoryEmailLookup.Timeout - TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(10));
        Assert.Contains(_log.Records, r => r.Message.Contains("тайм-аут", StringComparison.Ordinal));
    }

    /// <summary>Збій LDAP і вимкнений перемикач — без винятку назовні; вимкнений — навіть без запиту.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Збій_і_вимкнення_не_кидають(bool disabled)
    {
        var lookup = Lookup(
            (_, _) => throw new InvalidOperationException("ldap down"), "corp.example",
            disabled ? "false" : null);

        var result = await lookup.FindEmailAsync(Sid, CancellationToken.None);

        Assert.Equal(disabled ? DirectoryEmailOutcome.Disabled : DirectoryEmailOutcome.Unavailable, result.Outcome);
        Assert.Equal(disabled ? 0 : 1, _queries);
    }

    /// <summary>Двійковий SID для фільтра LDAP — еталон BUILTIN\Administrators.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public void SID_у_фільтрі_двійковий()
        => Assert.Equal(
            @"\01\02\00\00\00\00\00\05\20\00\00\00\20\02\00\00",
            ActiveDirectoryEmailLookup.EscapedSid("S-1-5-32-544"));

    private ActiveDirectoryEmailLookup Lookup(
        Func<string, CancellationToken, Task<string?>> query, string? domain, string? sync = null)
    {
        var settings = new Dictionary<string, string?>();
        if (sync is not null)
        {
            settings[ActiveDirectoryEmailLookup.SyncKey] = sync;
        }

        return ActiveDirectoryEmailLookup.WithSeams(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            new MemoryCache(new MemoryCacheOptions()),
            _log,
            (sid, ct) =>
            {
                Interlocked.Increment(ref _queries);
                return query(sid, ct);
            },
            () => domain);
    }
}

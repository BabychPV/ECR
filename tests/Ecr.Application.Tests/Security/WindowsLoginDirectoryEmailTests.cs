// tests/Ecr.Application.Tests/Security/WindowsLoginDirectoryEmailTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.TestKit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// ✎ integ-ad-email (рішення людини 16.12 «email з AD при вході»): Windows-вхід заповнює пошту з атрибута <c>mail</c>,
/// не перезаписує ручну адресу адміністратора і ніколи не падає через каталог.
/// </summary>
/// <remarks>
/// Випадок людини: копія live — у <c>sec.User</c> жодної адреси, листи подання/повернення не йшли нікому. Тут те саме
/// правило на синтетичних записах: новий доменний запис, наявний без пошти, наявний з AD-поштою, з ручною поштою.
/// </remarks>
public sealed class WindowsLoginDirectoryEmailTests
{
    private const string Sid = "S-1-5-21-777-1001";
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    private readonly FakeUserStore _users = new();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IDirectoryEmailLookup _directory = Substitute.For<IDirectoryEmailLookup>();
    private readonly RecordingLogger<LoginHandler> _log = new();

    public WindowsLoginDirectoryEmailTests() => _clock.UtcNow.Returns(Now);

    /// <summary>Порожня адреса — заповнюється з AD (і для першого входу, і для наявного запису).</summary>
    /// <remarks>⛔ ДОКАЗ (мутація): прибрати виклик синхронізації з <c>HandleWindowsAsync</c> — обидва рядки червоні.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Порожня_пошта_заповнюється_з_AD(bool firstLogin)
    {
        if (!firstLogin)
        {
            _users.Seed(FakeUserStore.DomainUser("olena", Sid));
        }

        Found("olena@corp.example");

        await Login("olena");

        var user = Assert.Single(_users.Users, u => u.WindowsSid == Sid);
        Assert.Equal("olena@corp.example", user.Email);
        Assert.True(user.EmailFromDirectory == true);
        var line = Assert.Single(_log.Records, r => r.Level == LogLevel.Information && r.Message.Contains("AD", StringComparison.Ordinal));

        // ✎ огляд #1289 (MED, PII): у журналі — Id користувача, без імені й адреси (навіть маскованої).
        Assert.Contains(user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("olena", line.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@", line.Message, StringComparison.Ordinal);
    }

    /// <summary>Адреса з AD змінилася в AD — оновлюється; ручна адреса — ніколи, і каталог навіть не питається.</summary>
    /// <remarks>
    /// ⛔ ДОКАЗ (мутація): у <c>User.ApplyDirectoryEmail</c> прибрати умову <c>EmailFromDirectory</c> — червоніє ручний
    /// випадок (адресу адміністратора перезаписано); прибрати повторне застосування — червоніє зміна в AD.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Змінена_в_AD_адреса_оновлюється_а_ручна_ніколи()
    {
        var fromAd = _users.Seed(FakeUserStore.DomainUser("taras", Sid));
        fromAd.ApplyDirectoryEmail("taras.old@corp.example");
        Found("taras.new@corp.example");

        await Login("taras");
        Assert.Equal("taras.new@corp.example", fromAd.Email);

        const string manualSid = "S-1-5-21-777-1002";
        var manual = _users.Seed(FakeUserStore.DomainUser("iryna", manualSid));
        manual.SetEmail("iryna.admin@corp.example");
        _directory.ClearReceivedCalls();

        await new LoginHandler(_users, Substitute.For<IPasswordHasher>(), _uow, _clock, _log, directory: _directory)
            .HandleWindowsAsync(manualSid, "iryna", "iryna", [], "10.0.0.1", CancellationToken.None);

        Assert.Equal("iryna.admin@corp.example", manual.Email);
        Assert.False(manual.EmailFromDirectory == true);
        await _directory.DidNotReceiveWithAnyArgs().FindEmailAsync(default!, default);
    }

    /// <summary>Каталог недоступний, вимкнений, порожній чи кидає — вхід іде як раніше, адреса не змінюється.</summary>
    [Theory]
    [InlineData("unavailable")]
    [InlineData("disabled")]
    [InlineData("not-found")]
    [InlineData("throws")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Без_каталогу_вхід_іде_без_змін(string mode)
    {
        _users.Seed(FakeUserStore.DomainUser("petro", Sid));
        switch (mode)
        {
            case "unavailable":
                _directory.FindEmailAsync(Sid, Arg.Any<CancellationToken>())
                    .Returns(new DirectoryEmailResult(DirectoryEmailOutcome.Unavailable));
                break;
            case "disabled":
                _directory.FindEmailAsync(Sid, Arg.Any<CancellationToken>())
                    .Returns(new DirectoryEmailResult(DirectoryEmailOutcome.Disabled));
                break;
            case "not-found":
                _directory.FindEmailAsync(Sid, Arg.Any<CancellationToken>())
                    .Returns(new DirectoryEmailResult(DirectoryEmailOutcome.NotFound));
                break;
            default:
                _directory.FindEmailAsync(Sid, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("ldap"));
                break;
        }

        var result = await Login("petro");

        Assert.Equal("petro", result.UserName);
        var user = Assert.Single(_users.Users, u => u.WindowsSid == Sid);
        Assert.Null(user.Email);
        Assert.False(user.EmailFromDirectory == true);

        // ✎ огляд #1289 (MED, PII): рядок збою — без імені користувача й тексту винятку, лише тип.
        Assert.DoesNotContain(_log.Records, r => r.Message.Contains(" AD", StringComparison.Ordinal)
                                                && r.Message.Contains("petro", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_log.Records, r => r.Message.Contains("ldap", StringComparison.Ordinal));
        if (mode == "throws")
        {
            Assert.Contains(_log.Records, r => r.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        }
    }

    /// <summary>Правило сутності: ручна адреса недоторканна, порожній чи некоректний <c>mail</c> нічого не стирає.</summary>
    /// <remarks>⛔ ДОКАЗ (мутація): прибрати <c>EmailFromDirectory &amp;&amp;</c> в <c>ApplyDirectoryEmail</c> — червоніє перший Assert.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public void Сутність_не_перезаписує_ручну_і_не_стирає_порожнім()
    {
        var manual = FakeUserStore.DomainUser("a", "S-1-5-21-9");
        manual.SetEmail("a.admin@corp.example");
        Assert.False(manual.ApplyDirectoryEmail("a.ad@corp.example"));
        Assert.Equal("a.admin@corp.example", manual.Email);

        var synced = FakeUserStore.DomainUser("b", "S-1-5-21-10");
        Assert.True(synced.ApplyDirectoryEmail(" b@corp.example "));
        Assert.Equal("b@corp.example", synced.Email);
        Assert.False(synced.ApplyDirectoryEmail(""));
        Assert.False(synced.ApplyDirectoryEmail("not-an-email"));
        Assert.False(synced.ApplyDirectoryEmail("B@corp.example"));
        Assert.Equal("b@corp.example", synced.Email);

        // Адміністратор перезаписав адресу з AD — тепер вона ручна, і AD її більше не чіпає.
        synced.SetEmail("b.manual@corp.example");
        Assert.False(synced.ApplyDirectoryEmail("b.new@corp.example"));
    }

    /// <summary>
    /// ✎ огляд #1289 (LOW): адмін зберіг ту саму адресу з AD — джерело лишається «AD»; адмін стер адресу з AD — це ручна
    /// порожня, і вхід її НЕ заповнює знову; новий запис, якому адмін нічого не вписував, заповнюється.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "integ-ad-email")]
    public void Повторне_збереження_і_стирання_адреси_з_AD()
    {
        var same = FakeUserStore.DomainUser("c", "S-1-5-21-11");
        Assert.True(same.ApplyDirectoryEmail("c@corp.example"));
        same.SetEmail(" C@corp.example ");
        Assert.True(same.EmailFromDirectory == true);
        Assert.True(same.ApplyDirectoryEmail("c.new@corp.example"));

        var cleared = FakeUserStore.DomainUser("d", "S-1-5-21-12");
        Assert.True(cleared.ApplyDirectoryEmail("d@corp.example"));
        cleared.SetEmail(null);
        Assert.Null(cleared.Email);
        Assert.False(cleared.ApplyDirectoryEmail("d@corp.example"));
        Assert.Null(cleared.Email);

        var untouched = FakeUserStore.DomainUser("e", "S-1-5-21-13");
        untouched.SetEmail(null);
        Assert.True(untouched.ApplyDirectoryEmail("e@corp.example"));
    }

    private void Found(string email)
        => _directory.FindEmailAsync(Sid, Arg.Any<CancellationToken>())
            .Returns(new DirectoryEmailResult(DirectoryEmailOutcome.Found, email));

    private Task<LoginResult> Login(string userName)
        => new LoginHandler(_users, Substitute.For<IPasswordHasher>(), _uow, _clock, _log, directory: _directory)
            .HandleWindowsAsync(Sid, userName, userName, [], "10.0.0.1", CancellationToken.None);
}

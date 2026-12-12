// tests/Ecr.Application.Tests/Security/LoginLockoutUniformityTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// WEB-1 (аудит 2026-12): стан блокування запису НЕ видно тому, хто не знає пароля.
/// </summary>
/// <remarks>
/// ⛔ Було: шоста спроба під ІСНУЮЧИМ локальним іменем отримувала 423, а під невідомим — завжди 401. Анонім за п'ять
/// хибних паролів і блокував чужий запис на 15 хв, і дізнавався, що ім'я існує. Тепер заблокований запис відповідає на
/// хибний пароль ТАК САМО, як невідоме ім'я (статус, код, ключ, один <c>Verify</c>), а 423 бачить лише той, хто
/// назвав правильний пароль (законний власник, D3-13). Перевірок пароля під час блокування — не більше стелі
/// (<see cref="LoginHandler.LockedVerificationCeiling"/>): інакше блокування перестало б обмежувати підбір.
/// </remarks>
public sealed class LoginLockoutUniformityTests
{
    private const string RealHash = "real-hash";
    private const int Max = 3;
    private static readonly DateTime Now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
    private static readonly PasswordPolicy Policy = new("P", minLength: 12, maxFailedAttempts: Max);

    private readonly FakeUserStore _users = new() { Policy = Policy };
    private readonly SpyHasher _hasher = new();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly User _user;

    public LoginLockoutUniformityTests()
    {
        _clock.UtcNow.Returns(Now);
        _user = new User("petrenko", "Петренко", AuthProvider.Local);
        _user.SetPassword(RealHash);
        _users.Seed(_user);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.4a")]
    public async Task Заблокований_запис_із_хибним_паролем_відповідає_як_невідоме_ім_я()
    {
        SetCounter(_user, LoginHandler.AccountLockThreshold(Policy), Now.AddMinutes(10));

        var unknown = await Assert.ThrowsAsync<AccessDeniedException>(
            () => NewHandler().HandleAsync("немає-такого", "wrong-password", "10.0.0.1", CancellationToken.None));
        var unknownVerifies = _hasher.TotalVerifies;

        var locked = await Assert.ThrowsAsync<AccessDeniedException>(
            () => NewHandler().HandleAsync("petrenko", "wrong-password", "10.0.0.1", CancellationToken.None));

        // ⛔ Мутаційний доказ: повернути `throw Locked(user)` у гілку IsLockedOut — тут BusinessRuleException 423.
        Assert.Equal(unknown.ErrorCode, locked.ErrorCode);
        Assert.Equal(unknown.Message, locked.Message);
        Assert.Equal(unknown.Details!["messageKey"], locked.Details!["messageKey"]);

        // Ціна — так само один PBKDF2: швидша відповідь сама казала б «запис існує й заблокований».
        Assert.Equal(unknownVerifies, _hasher.TotalVerifies - unknownVerifies);
        Assert.True(_user.IsLockedOut(Now));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.4a")]
    public async Task Заблокований_запис_із_правильним_паролем_отримує_423_власнику()
    {
        SetCounter(_user, LoginHandler.AccountLockThreshold(Policy), Now.AddMinutes(10));
        _hasher.AcceptAgainst = RealHash;

        var locked = await Assert.ThrowsAsync<BusinessRuleException>(
            () => NewHandler().HandleAsync("petrenko", "right-password", "10.0.0.1", CancellationToken.None));

        Assert.Equal("ECR-AUTH-0423", locked.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0423.lockedAfterFailures", locked.Details!["messageKey"]);
        Assert.Equal(1, _hasher.VerifiesAgainst(RealHash));
        Assert.DoesNotContain(_users.Attempts, a => a.IsSuccess);
        Assert.True(_user.IsLockedOut(Now), "правильний пароль під час блокування блокування не знімає");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "BE-12")]
    public async Task Адміністративне_блокування_хибний_пароль_401_правильний_423_з_причиною()
    {
        _user.LockByAdministrator();
        _hasher.AcceptAgainst = RealHash;

        var wrong = await Assert.ThrowsAsync<AccessDeniedException>(
            () => NewHandler().HandleAsync("petrenko", "wrong-password", "10.0.0.1", CancellationToken.None));
        Assert.Equal("ECR-AUTH-0401", wrong.ErrorCode);

        // Власник із правильним паролем дізнається, що запис зачинив адміністратор, — і йде до нього, а не підбирає.
        var right = await Assert.ThrowsAsync<BusinessRuleException>(
            () => NewHandler().HandleAsync("petrenko", "right-password", "10.0.0.1", CancellationToken.None));
        Assert.Equal("err.ECR-AUTH-0423.lockedByAdministrator", right.Details!["messageKey"]);
        Assert.True(_user.IsLockedByAdministrator);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.4a")]
    public async Task Під_час_блокування_перевірок_пароля_не_більше_стелі_далі_правильний_пароль_теж_401()
    {
        SetCounter(_user, LoginHandler.AccountLockThreshold(Policy), Now.AddMinutes(10));
        var ceiling = LoginHandler.LockedVerificationCeiling(Policy);

        for (var i = LoginHandler.AccountLockThreshold(Policy); i < ceiling; i++)
        {
            await Assert.ThrowsAsync<AccessDeniedException>(
                () => NewHandler().HandleAsync("petrenko", "wrong-password", "10.0.0.1", CancellationToken.None));
        }

        Assert.Equal(ceiling - LoginHandler.AccountLockThreshold(Policy), _hasher.VerifiesAgainst(RealHash));

        _hasher.AcceptAgainst = RealHash;
        var refusal = await Assert.ThrowsAsync<AccessDeniedException>(
            () => NewHandler().HandleAsync("petrenko", "right-password", "10.0.0.1", CancellationToken.None));

        // ⛔ Стеля вичерпана: пароль більше не звіряється (оракул «423 = вгадав» закритий), відповідь — як хибний.
        Assert.Equal("ECR-AUTH-0401", refusal.ErrorCode);
        Assert.Equal(ceiling - LoginHandler.AccountLockThreshold(Policy), _hasher.VerifiesAgainst(RealHash));
        Assert.Equal(ceiling, _user.FailedAttempts);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.4a")]
    public async Task Max_хибних_спроб_ще_не_блокують_запис_блокує_лише_вищий_поріг()
    {
        for (var i = 0; i < Max; i++)
        {
            await Assert.ThrowsAsync<AccessDeniedException>(
                () => NewHandler().HandleAsync("petrenko", "wrong-password", "10.0.0.1", CancellationToken.None));
        }

        // ⛔ Мутаційний доказ: поріг блокування = MaxFailedAttempts (як було) — запис уже заблоковано.
        Assert.False(_user.IsLockedOut(Now), "Max спроб з однієї адреси не мають блокувати запис — це межа адреси");

        for (var i = Max; i < LoginHandler.AccountLockThreshold(Policy); i++)
        {
            await Assert.ThrowsAsync<AccessDeniedException>(
                () => NewHandler().HandleAsync("petrenko", "wrong-password", "10.0.0.1", CancellationToken.None));
        }

        Assert.True(_user.IsLockedOut(Now));
        Assert.Equal(Max * LoginHandler.AccountLockoutFactor, LoginHandler.AccountLockThreshold(Policy));
    }

    private LoginHandler NewHandler()
        => new(_users, _hasher, Substitute.For<IUnitOfWork>(), _clock, NullLogger<LoginHandler>.Instance);

    private static void SetCounter(User user, int failed, DateTime? lockedUntil)
    {
        typeof(User).GetProperty(nameof(User.FailedAttempts))!.SetValue(user, failed);
        typeof(User).GetProperty(nameof(User.LockedUntil))!.SetValue(user, lockedUntil);
    }

    /// <summary>Хешер, що рахує виклики <c>Verify</c>; приймає лише пароль <c>right-password</c> проти заданого хеша.</summary>
    private sealed class SpyHasher : IPasswordHasher
    {
        private readonly List<string> _verified = [];

        public string? AcceptAgainst { get; set; }

        public int TotalVerifies
        {
            get
            {
                lock (_verified)
                {
                    return _verified.Count;
                }
            }
        }

        public int VerifiesAgainst(string hash)
        {
            lock (_verified)
            {
                return _verified.Count(h => h == hash);
            }
        }

        public string Hash(string password) => "decoy-hash";

        public bool Verify(string password, string hash)
        {
            lock (_verified)
            {
                _verified.Add(hash);
            }

            return AcceptAgainst is not null && hash == AcceptAgainst && password == "right-password";
        }

        public bool NeedsRehash(string hash) => false;
    }
}

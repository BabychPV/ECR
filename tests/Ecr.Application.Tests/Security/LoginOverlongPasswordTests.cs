// tests/Ecr.Application.Tests/Security/LoginOverlongPasswordTests.cs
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
/// WEB-2 (аудит 2026-12): пароль довший за стелю хешера відхиляється ДО пошуку запису — однаково для будь-якого імені.
/// </summary>
/// <remarks>
/// ⛔ Було: <c>PasswordHasher.Verify</c> на пароль понад 256 символів повертав <c>false</c> одразу, без PBKDF2 — і для
/// приманки, і для справжнього запису. Тоді час відповіді визначали самі звернення до бази, а їх у наявного локального
/// імені більше (політика, резервування, блокування), ніж у невідомого: без ~100 мс PBKDF2, що їх маскували, різниця
/// ставала видимою — перелічувач імен. Тепер такий пароль не доходить до пошуку взагалі: та сама відповідь, що й на
/// хибний пароль, жодного звернення до запису і жодної невдалої спроби на чийсь лічильник.
/// </remarks>
public sealed class LoginOverlongPasswordTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string Overlong = new('x', PasswordPolicyCheck.MaxLength + 1);

    private readonly IClock _clock = Substitute.For<IClock>();

    public LoginOverlongPasswordTests() => _clock.UtcNow.Returns(Now);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.11")]
    public async Task Задовгий_пароль_відхиляється_без_пошуку_запису_як_хибний()
    {
        var users = Substitute.For<IUserStore>();

        var refusal = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler(users).HandleAsync("petrenko", Overlong, "10.0.0.1", CancellationToken.None));

        Assert.Equal("ECR-AUTH-0401", refusal.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0401.invalidCredentials", refusal.Details!["messageKey"]);

        // ⛔ Мутаційний доказ: прибрати перевірку довжини пароля з початку `HandleAsync` — пошук запису відбувається.
        await users.DidNotReceiveWithAnyArgs().FindByUserNameAsync(default!, default);
        await users.DidNotReceiveWithAnyArgs().GetPolicyAsync(default!, default);
        await users.DidNotReceiveWithAnyArgs().TryReserveAttemptAsync(default, default, default, default);
        users.Received(1).RecordAttempt(Arg.Is<LoginAttempt>(a => !a.IsSuccess && a.FailReason == "PasswordTooLong"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.11")]
    public async Task Задовгий_пароль_однаковий_для_наявного_і_невідомого_імені_і_не_рахується_запису()
    {
        var users = new FakeUserStore();
        var user = new User("petrenko", "Петренко", AuthProvider.Local);
        user.SetPassword("real-hash");
        users.Seed(user);

        var existing = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler(users).HandleAsync("petrenko", Overlong, "10.0.0.1", CancellationToken.None));
        var unknown = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler(users).HandleAsync("немає-такого", Overlong, "10.0.0.1", CancellationToken.None));

        Assert.Equal(unknown.ErrorCode, existing.ErrorCode);
        Assert.Equal(unknown.Message, existing.Message);
        Assert.Equal(unknown.Details!["messageKey"], existing.Details!["messageKey"]);

        // Невдача не лягає на лічильник запису: задовгий пароль не може бути паролем цього запису.
        Assert.Equal(0, user.FailedAttempts);
    }

    private LoginHandler Handler(IUserStore users)
        => new(users, new RejectingHasher(), Substitute.For<IUnitOfWork>(), _clock, NullLogger<LoginHandler>.Instance);

    private sealed class RejectingHasher : IPasswordHasher
    {
        public string Hash(string password) => "decoy";

        public bool Verify(string password, string hash) => false;

        public bool NeedsRehash(string hash) => false;
    }
}

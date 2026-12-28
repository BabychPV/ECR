// tests/Ecr.Application.Tests/Security/BootstrapAdminTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>Життєвий цикл bootstrap-адміністратора (ФВ-6.18, D-97, D-115).</summary>
public sealed class BootstrapAdminTests
{
    private const string Password = "Tengiz-2026-Bootstrap!";
    private static readonly DateTime Now = new(2026, 3, 1, 6, 0, 0, DateTimeKind.Utc);

    private readonly FakeUserStore _users = new();
    private readonly IPasswordHasher _hasher = new FakePasswordHasher();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly List<SecurityEventRecord> _events = [];

    public BootstrapAdminTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.CorrelationId.Returns("c1");
        _audit.WriteSecurityEventAsync(Arg.Do<SecurityEventRecord>(_events.Add), Arg.Any<CancellationToken>())
              .Returns(Task.CompletedTask);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Створюється_лише_якщо_запису_ще_немає()
    {
        await Ensure().HandleAsync(Password, CancellationToken.None);

        var created = Assert.Single(_users.Users);
        Assert.True(created.IsBootstrapAdmin);
        Assert.True(created.MustChangePassword);
        Assert.Equal((BootstrapAdmin.UserName, BootstrapAdmin.RoleCode), Assert.Single(_users.Grants));

        // ⚠ Повторний старт із тією самою змінною не має ні перезаписати
        // пароль, ні «полагодити» запис. Інакше змінна, яку забули прибрати з
        // конфігурації, назавжди лишається чинним входом (D-97).
        var handler = Ensure();
        await handler.HandleAsync("зовсім-інший-пароль", CancellationToken.None);

        Assert.Single(_users.Users);
        Assert.Equal(BootstrapAdmin.Outcome.Skip, handler.LastOutcome);
        Assert.Equal(FakePasswordHasher.Prefix + Password, created.PasswordHash);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Відсутня_змінна_середовища_дає_попередження_а_не_помилку()
    {
        var handler = Ensure();

        await handler.HandleAsync(bootstrapPassword: null, CancellationToken.None);

        // Це нормальний стан контуру, де вхід уже переведено на домен (D-115).
        // Падіння тут зупинило б робочу систему через відсутність запису, який
        // їй не потрібен.
        Assert.Equal(BootstrapAdmin.Outcome.Warn, handler.LastOutcome);
        Assert.Empty(_users.Users);
        Assert.NotEmpty(handler.Warnings);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.18")]
    public void Доки_MustChangePassword_інші_запити_дають_ECR_PWD_0428()
    {
        var error = Assert.Throws<BusinessRuleException>(
            () => PasswordChangeGate.Ensure(mustChangePassword: true, "GET", "/api/v1/documents/7"));

        Assert.Equal("ECR-PWD-0428", error.ErrorCode);

        // Дозволені рівно чотири напрямки. Каталог рядків серед них не з
        // поблажливості: без нього екран зміни пароля показав би сирі ключі
        // замість підписів полів.
        //
        // ⛔ Шляхи тут — СПРАВЖНІ маршрути контролерів. До `A7-14` і перелік,
        // і цей тест писали `/api/v1/auth/logout` та `/api/v1/auth/me`, яких
        // не існує: тест підтверджував, що ворота пропускають вигаданий шлях,
        // і мовчав про те, що справжній вони закривають. Що ці шляхи існують,
        // окремо стежить архітектурний сторож.
        PasswordChangeGate.Ensure(true, "POST", "/api/v1/auth/change-password");
        PasswordChangeGate.Ensure(true, "POST", "/api/v1/logout");
        PasswordChangeGate.Ensure(true, "GET", "/api/v1/ui-strings/en?scope=public");

        // ⚠ `/me` — теж дозволений: саме з нього клієнт дізнається, що треба
        // на зміну пароля. Закритий, він робить вхід нескінченним колом.
        PasswordChangeGate.Ensure(true, "GET", "/api/v1/me");

        // А ось те, чого немає, ворота НЕ пропускають — інакше помилка в
        // переліку знову лишилася б непоміченою.
        Assert.Throws<BusinessRuleException>(
            () => PasswordChangeGate.Ensure(true, "POST", "/api/v1/auth/logout"));

        // Без прапорця не блокується нічого.
        PasswordChangeGate.Ensure(false, "GET", "/api/v1/documents/7");
        PasswordChangeGate.Ensure(false, "PUT", "/api/v1/ui-strings/en/common.save");
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.18")]
    public void Ворота_порівнюють_на_межі_сегмента_а_не_голим_префіксом()
    {
        // ⛔ Це та сама діра, через яку разовий пароль відкривав методологію:
        // «/api/v1/methodologies».StartsWith("/api/v1/me") == true, бо
        // «methodologies» починається на «me». Голий StartsWith пускав повний
        // CRUD над формулами й константами, разом із publish та simulate.
        foreach (var path in new[]
                 {
                     "/api/v1/methodologies",
                     "/api/v1/methodologies/7",
                     "/api/v1/methodologies/7/publish",
                     "/api/v1/methodologies/7/simulate",
                     "/api/v1/methodologies?projectId=1",
                     "/api/v1/logout-everywhere",
                     "/api/v1/ui-strings-export",
                 })
        {
            var blocked = Assert.Throws<BusinessRuleException>(
                () => PasswordChangeGate.Ensure(mustChangePassword: true, "GET", path));
            Assert.Equal("ECR-PWD-0428", blocked.ErrorCode);
        }

        // А справжні дозволені маршрути — із запитом і фрагментом — лишаються
        // відкритими: інакше вхід став би колом. ✎ PT-1: підшлях (`/api/v1/me/grants`,
        // такого маршруту й немає) більше НЕ дозволений — див. тести PT-1 нижче.
        PasswordChangeGate.Ensure(true, "GET", "/api/v1/me");
        PasswordChangeGate.Ensure(true, "GET", "/api/v1/me?include=grants");
        PasswordChangeGate.Ensure(true, "GET", "/api/v1/me#top");
        PasswordChangeGate.Ensure(true, "GET", "/api/v1/ui-strings/uk");
        PasswordChangeGate.Ensure(true, "POST", "/api/v1/logout");
    }

    /// <summary>
    /// ⛔ PT-1 (пентест 2026-11): підшлях дозволеного маршруту — ІНШИЙ маршрут. Під <c>/api/v1/me</c> живуть шість
    /// контролерів (налаштування, набори редактора, згадки чату, черга погодження, повернуті аркуші, передачі
    /// зрізів), і разовий пароль відкривав їх усі.
    /// </summary>
    /// <remarks>Без виправлення (межею сегмента вважався й <c>/</c>) кожен рядок червоний.</remarks>
    [Theory]
    [InlineData("GET", "/api/v1/me/preferences")]
    [InlineData("PUT", "/api/v1/me/preferences/language")]
    [InlineData("DELETE", "/api/v1/me/editor-sets/1")]
    [InlineData("GET", "/api/v1/me/table-discussion-mentions")]
    [InlineData("GET", "/api/v1/me/approval-queue")]
    [InlineData("GET", "/api/v1/me/returned-sheets")]
    [InlineData("GET", "/api/v1/me/project-tasks")]
    [InlineData("GET", "/api/v1/me/permit-tasks")]
    [InlineData("GET", "/api/v1/me/edit-assignments")]
    [InlineData("GET", "/API/V1/ME/Preferences")]
    [InlineData("GET", "/api/v1/me/")]
    [InlineData("GET", "/api/v1/me/grants")]
    [InlineData("POST", "/api/v1/auth/change-password/extra")]
    [InlineData("POST", "/api/v1/session/activity/extra")]
    [InlineData("POST", "/api/v1/logout/idle/extra")]
    [InlineData("POST", "/api/v1/logout/everywhere")]
    [InlineData("POST", "/api/v1/logout/x")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.18")]
    [Trait("Finding", "PT-1")]
    public void Разовий_пароль_не_відкриває_підшляхів_дозволених_маршрутів(string method, string path)
    {
        var blocked = Assert.Throws<BusinessRuleException>(
            () => PasswordChangeGate.Ensure(mustChangePassword: true, method, path));

        Assert.Equal("ECR-PWD-0428", blocked.ErrorCode);
    }

    [Theory]
    [InlineData("GET", "/api/v1/me")]
    [InlineData("GET", "/api/v1/me?include=grants")]
    [InlineData("POST", "/api/v1/logout")]
    [InlineData("POST", "/api/v1/logout/idle")]
    [InlineData("POST", "/api/v1/logout/idle?reason=timeout")]
    [InlineData("POST", "/api/v1/session/activity")]
    [InlineData("POST", "/api/v1/auth/change-password")]
    [InlineData("GET", "/api/v1/ui-strings/en")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.18")]
    [Trait("Finding", "PT-1")]
    public void Разовий_пароль_лишає_власні_маршрути(string method, string path)
        => PasswordChangeGate.Ensure(mustChangePassword: true, method, path);

    [Theory]
    [InlineData("PUT", "/api/v1/ui-strings/en/common.save")]
    [InlineData("POST", "/api/v1/ui-strings/import?lang=en&dryRun=false")]
    [InlineData("POST", "/api/v1/ui-strings/en")]
    [InlineData("DELETE", "/api/v1/ui-strings/en")]
    [InlineData("GET", "/api/v1/ui-strings")]
    [InlineData("GET", "/api/v1/ui-strings?lang=en&missingOnly=true")]
    [InlineData("GET", "/api/v1/ui-strings/coverage")]
    [InlineData("GET", "/api/v1/ui-strings/export.csv?lang=en")]
    [InlineData("GET", "/api/v1/ui-strings/en/common.save")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.18")]
    [Trait("Finding", "S16")]
    public void Разовий_пароль_не_пускає_ні_на_запис_ні_на_адмінські_зрізи_каталогу(string method, string path)
    {
        // ⛔ S16: префікс без методу пускав PUT і POST import — тобто власник
        // разового пароля (його знає й адміністратор, що видав) міг переписати
        // тексти інтерфейсу для всіх, ще не змінивши пароль.
        var blocked = Assert.Throws<BusinessRuleException>(
            () => PasswordChangeGate.Ensure(mustChangePassword: true, method, path));

        Assert.Equal("ECR-PWD-0428", blocked.ErrorCode);
    }

    [Theory]
    [InlineData("GET", "/api/v1/ui-strings/en")]
    [InlineData("GET", "/api/v1/ui-strings/kz?scope=private")]
    [InlineData("HEAD", "/api/v1/ui-strings/ru?scope=public")]
    [InlineData("get", "/API/V1/UI-STRINGS/en")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "S16")]
    public void Разовий_пароль_читає_тексти_екрана_однієї_мови(string method, string path)
        => PasswordChangeGate.Ensure(mustChangePassword: true, method, path);

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Зміна_пароля_знімає_прапорець_і_крутить_SecurityStamp()
    {
        await Ensure().HandleAsync(Password, CancellationToken.None);
        var created = Assert.Single(_users.Users);
        var stampBefore = created.SecurityStamp;

        _user.UserId.Returns(created.Id);
        await ChangePassword().HandleAsync(Password, "Новий-Пароль-2026", CancellationToken.None);

        Assert.False(created.MustChangePassword);

        // ⚠ Без нового штампа старі сесії лишилися б дійсними після зміни
        // пароля — тиха діра, якої не видно ні в логах, ні в UI (ФВ-6.7).
        Assert.NotEqual(stampBefore, created.SecurityStamp);
        Assert.Equal(FakePasswordHasher.Prefix + "Новий-Пароль-2026", created.PasswordHash);

        // Тепер закриті напрямки відкриті.
        PasswordChangeGate.Ensure(created.MustChangePassword, "GET", "/api/v1/documents/7");
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Поява_доменного_адміністратора_вимикає_запис_але_не_видаляє()
    {
        await Ensure().HandleAsync(Password, CancellationToken.None);
        var bootstrap = Assert.Single(_users.Users);

        // Поки доменного адміністратора немає — не вимикається.
        Assert.False(await Disable().HandleAsync(CancellationToken.None));
        Assert.True(bootstrap.IsActive);

        _users.HasDomainAdmin = true;
        Assert.True(await Disable().HandleAsync(CancellationToken.None));

        Assert.False(bootstrap.IsActive);

        // ⚠ Запис лишається в базі і лишається позначеним: за ним видно,
        // звідки взявся перший адміністратор системи. Видалення стерло б цю
        // відповідь назавжди (D-97).
        Assert.Contains(bootstrap, _users.Users);
        Assert.True(bootstrap.IsBootstrapAdmin);

        // Повторний виклик уже нічого не робить — і не пише другої події.
        Assert.False(await Disable().HandleAsync(CancellationToken.None));
        Assert.Single(_events);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.18")]
    [Trait("Finding", "S1-01")]
    public async Task Windows_вхід_доменного_адміністратора_вимикає_bootstrap_від_його_імені()
    {
        await Ensure().HandleAsync(Password, CancellationToken.None);
        var bootstrap = Assert.Single(_users.Users);
        var admin = _users.Seed(FakeUserStore.DomainUser("CORP\\ivanov", "S-1-5-21-10-20-30-1001"));
        var login = new LoginHandler(_users, _hasher, _uow, _clock, NullLogger<LoginHandler>.Instance, Disable());

        // Адміністратора за сховищем ще немає (напр., призначення «з понеділка») — вхід bootstrap не чіпає.
        await login.HandleWindowsAsync(admin.WindowsSid!, admin.UserName, admin.UserName, [], "10.0.0.1", CancellationToken.None);
        Assert.True(bootstrap.IsActive);
        Assert.Empty(_events);

        // ⛔ S1-01: адміністратор рахується лише після СВОГО Windows-входу, тож саме вхід
        // (а не лише призначення ролі) мусить вимкнути bootstrap — інакше він не вимкнувся б ніколи.
        _users.HasDomainAdmin = true;
        await login.HandleWindowsAsync(admin.WindowsSid!, admin.UserName, admin.UserName, [], "10.0.0.1", CancellationToken.None);

        Assert.False(bootstrap.IsActive);
        var disabled = Assert.Single(_events);
        Assert.Equal("BootstrapAdminDisabled", disabled.EventType);
        Assert.Equal(admin.Id, disabled.ChangedByUserId);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Пароль_не_потрапляє_в_лог()
    {
        var handler = Ensure();
        await handler.HandleAsync(Password, CancellationToken.None);
        var created = Assert.Single(_users.Users);

        _user.UserId.Returns(created.Id);
        _users.HasDomainAdmin = true;
        await Disable().HandleAsync(CancellationToken.None);

        // Спроба зі старим паролем після зміни — щоб перевірити ще й текст
        // винятку, а не лише вдалий шлях.
        var wrong = await Assert.ThrowsAsync<AccessDeniedException>(
            () => ChangePassword().HandleAsync("не-той-пароль", Password, CancellationToken.None));

        var surfaces = new List<string> { wrong.ToString() };
        surfaces.AddRange(handler.Warnings);
        surfaces.AddRange(_events.Select(e => JsonSerializer.Serialize(e)));

        // ⛔ Ні пароль, ні його хеш не з'являються в жодній поверхні, що
        // переживає запит: попередження старту, події аудиту і тексти винятків
        // потрапляють у лог, а лог живе довше за секрет (ФВ-6.11).
        foreach (var surface in surfaces)
        {
            Assert.DoesNotContain(Password, surface, StringComparison.Ordinal);
            Assert.DoesNotContain(created.PasswordHash!, surface, StringComparison.Ordinal);
        }
    }

    private EnsureBootstrapAdminHandler Ensure() => new(_users, _hasher, _uow, _clock);

    private DisableBootstrapAdminHandler Disable() => new(_users, _uow, _audit, _user, _clock);

    private ChangePasswordHandler ChangePassword()
        => new(_users, _hasher, _uow, _audit, _user, _clock);

    /// <summary>
    /// Хешер, чий результат видно в тесті.
    /// </summary>
    /// <remarks>
    /// Справжній PBKDF2 тут коштував би ~200 мс на виклик і нічого не додав би:
    /// перевіряється не стійкість хеша, а те, що пароль ніде не спливає.
    /// </remarks>
    private sealed class FakePasswordHasher : IPasswordHasher
    {
        public const string Prefix = "hash:";

        public string Hash(string password) => Prefix + password;

        public bool Verify(string password, string hash)
            => string.Equals(Prefix + password, hash, StringComparison.Ordinal);

        public bool NeedsRehash(string hash) => false;
    }
}

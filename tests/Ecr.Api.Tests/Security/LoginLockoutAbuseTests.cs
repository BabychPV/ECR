// tests/Ecr.Api.Tests/Security/LoginLockoutAbuseTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Api.Security;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>
/// WEB-1 (аудит 2026-12): анонім не блокує чужий локальний запис і не перелічує імена через блокування.
/// </summary>
/// <remarks>
/// ⛔ Було: п'ять хибних паролів з будь-якої адреси блокували запис на 15 хв (і зміну пароля в ньому), а шоста спроба
/// давала 423 лише ІСНУЮЧОМУ імені — невідоме завжди 401. Тепер: межа пари «ім'я + адреса» спрацьовує першою і
/// однаково для будь-якого імені (429 <c>ECR-AUTH-0429</c>); законний власник з іншої адреси входить; блокування запису —
/// лише на вищому порозі з кількох адрес, і його стан видно тільки з правильним паролем.
/// </remarks>
[Collection("SqlServer")]
public sealed class LoginLockoutAbuseTests(SqlServerFixture sql)
{
    private const string Password = "Lockout-Abuse-2026-Winter!";
    private const string WrongPassword = "не-той-пароль";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.4a")]
    public async Task Хибні_спроби_з_однієї_адреси_не_блокують_запис_власник_з_іншої_адреси_входить()
    {
        var name = await ArrangeUserAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var host = WithRemoteIp(app);
        using var attacker = Client(host, "203.0.113.50");
        using var owner = Client(host, "198.51.100.50");

        for (var i = 0; i < LoginFailureThrottle.FailuresPerWindow; i++)
        {
            var failure = await LoginAsync(attacker, name, WrongPassword).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.Unauthorized, failure.Status);
        }

        // Адреса нападника вичерпала межу пари — навіть правильний пароль з неї вже не звіряється.
        var throttled = await LoginAsync(attacker, name, Password).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.Status);
        Assert.Equal("ECR-AUTH-0429", throttled.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0429.tooManyAttempts", throttled.MessageKey);
        Assert.NotNull(throttled.RetryAfter);

        // ⛔ Мутаційний доказ: поріг блокування запису = MaxFailedAttempts (як було) — запис заблоковано, і власник
        // з ІНШОЇ адреси отримує відмову.
        var ownerLogin = await LoginAsync(owner, name, Password).ConfigureAwait(true);
        Assert.True(ownerLogin.Status == HttpStatusCode.OK, $"власник з іншої адреси: {ownerLogin.Status}; {app.ErrorsText}");

        await using var db = CreateContext();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.UserName == name).ConfigureAwait(true);
        Assert.Null(user.LockedUntil);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.11")]
    public async Task Межа_пари_однакова_для_існуючого_і_неіснуючого_імені()
    {
        var name = await ArrangeUserAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var host = WithRemoteIp(app);
        using var client = Client(host, "203.0.113.51");

        var existing = new List<(HttpStatusCode, string?, string?)>();
        var unknown = new List<(HttpStatusCode, string?, string?)>();
        for (var i = 0; i <= LoginFailureThrottle.FailuresPerWindow + 1; i++)
        {
            var a = await LoginAsync(client, name, WrongPassword).ConfigureAwait(true);
            var b = await LoginAsync(client, name + "_немає", WrongPassword).ConfigureAwait(true);
            existing.Add((a.Status, a.ErrorCode, a.Detail));
            unknown.Add((b.Status, b.ErrorCode, b.Detail));
        }

        // ⛔ Мутаційний доказ: повернути 423 у гілку IsLockedOut і поріг Max — послідовності розходяться (423 ≠ 401/429).
        Assert.Equal(unknown, existing);
        Assert.Equal(HttpStatusCode.TooManyRequests, existing[^1].Item1);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.4a")]
    public async Task Заблокований_запис_хибний_пароль_як_невідоме_ім_я_правильний_423()
    {
        var name = await ArrangeUserAsync().ConfigureAwait(true);
        await LockAsync(name).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var host = WithRemoteIp(app);
        using var client = Client(host, "203.0.113.52");

        var unknown = await LoginAsync(client, name + "_немає", WrongPassword).ConfigureAwait(true);
        var locked = await LoginAsync(client, name, WrongPassword).ConfigureAwait(true);

        // ⛔ Мутаційний доказ: повернути `throw Locked(user)` без звірки пароля — тут 423 замість 401.
        Assert.Equal(HttpStatusCode.Unauthorized, locked.Status);
        Assert.Equal(unknown.Status, locked.Status);
        Assert.Equal(unknown.ErrorCode, locked.ErrorCode);
        Assert.Equal(unknown.Detail, locked.Detail);
        Assert.Equal(unknown.MessageKey, locked.MessageKey);

        // Законний власник (правильний пароль) дізнається, що запис заблоковано (D3-13).
        var owner = await LoginAsync(client, name, Password).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Locked, owner.Status);
        Assert.Equal("ECR-AUTH-0423", owner.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.4a")]
    public async Task Запис_блокує_вищий_поріг_з_кількох_адрес_і_правильний_пароль_тоді_отримує_423()
    {
        var name = await ArrangeUserAsync().ConfigureAwait(true);
        var threshold = LoginHandler.AccountLockThreshold(await PolicyAsync().ConfigureAwait(true));

        using var app = new EcrApiFactory(sql);
        using var host = WithRemoteIp(app);

        // Розподілений підбір: кожна адреса — у межах своєї пари, разом — поріг запису.
        for (var i = 0; i < threshold; i++)
        {
            using var client = Client(host, $"203.0.113.{100 + (i / LoginFailureThrottle.FailuresPerWindow)}");
            var failure = await LoginAsync(client, name, WrongPassword).ConfigureAwait(true);
            Assert.True(failure.Status == HttpStatusCode.Unauthorized, $"спроба {i + 1}: {failure.Status}");
        }

        using var fresh = Client(host, "198.51.100.60");
        var owner = await LoginAsync(fresh, name, Password).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Locked, owner.Status);
        Assert.Equal("ECR-AUTH-0423", owner.ErrorCode);

        // Кожна спроба лишила слід — включно з тією, що отримала 423.
        await using var db = CreateContext();
        var attempts = await db.LoginAttempts.Where(a => a.UserName == name).ToListAsync().ConfigureAwait(true);
        Assert.Equal(threshold + 1, attempts.Count);
        Assert.All(attempts, a => Assert.False(a.IsSuccess));
    }

    private static WebApplicationFactory<Program> WithRemoteIp(EcrApiFactory app)
        => app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IStartupFilter, RemoteIpStartupFilter>()));

    private static HttpClient Client(WebApplicationFactory<Program> host, string remoteIp)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(RemoteIpStartupFilter.HeaderName, remoteIp);
        return client;
    }

    private static async Task<LoginReply> LoginAsync(HttpClient client, string userName, string password)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        string? Read(string property)
        {
            if (body.Length == 0 || response.StatusCode == HttpStatusCode.OK)
            {
                return null;
            }

            return JsonDocument.Parse(body).RootElement.TryGetProperty(property, out var value) ? value.GetString() : null;
        }

        return new LoginReply(
            response.StatusCode, Read("errorCode"), Read("detail"), Read("messageKey"), response.Headers.RetryAfter?.ToString());
    }

    private async Task<string> ArrangeUserAsync()
    {
        var name = $"lkab_{Guid.NewGuid():N}"[..20];
        await using var db = CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private async Task LockAsync(string name)
    {
        await using var db = CreateContext();
        var user = await db.Users.SingleAsync(u => u.UserName == name).ConfigureAwait(false);
        db.Entry(user).Property(u => u.LockedUntil).CurrentValue = DateTime.UtcNow.AddMinutes(15);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<PasswordPolicy> PolicyAsync()
    {
        await using var db = CreateContext();
        return await db.PasswordPolicies.FirstOrDefaultAsync(p => p.Code == "Default").ConfigureAwait(false)
               ?? new PasswordPolicy("Default", minLength: 12, maxFailedAttempts: 5);
    }

    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private sealed record LoginReply(
        HttpStatusCode Status, string? ErrorCode, string? Detail, string? MessageKey, string? RetryAfter);
}

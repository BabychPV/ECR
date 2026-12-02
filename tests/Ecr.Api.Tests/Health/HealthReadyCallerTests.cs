using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Ecr.Api.Health;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// PT2-4 (D-585): <c>/health/ready</c> віддає подробиці користувачеві після входу або запиту із самого сервера;
/// анонімові з мережі — назви перевірок, стани й фразу з білого списку, без <c>data</c>.
/// </summary>
/// <remarks>
/// ⛔ Мутаційний доказ (лише локально): у <c>WriteReadyForCallerAsync</c> завжди кликати <c>WriteReadyAsync</c> —
/// червоніють обидва <c>…_без_подробиць</c>; завжди віддавати скорочений звіт — червоніють <c>…_бачить_подробиці</c>.
/// </remarks>
public sealed class HealthReadyCallerTests
{
    private const string TransportText = "Auth:RequireHttps = false: the session cookie is not Secure.";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "PT2-4")]
    public async Task Анонім_з_мережі_отримує_стани_без_подробиць()
    {
        var context = Context(remote: "10.1.2.3", local: "10.1.2.10");

        var (body, checks) = await WriteAsync(context);

        Assert.Equal("Degraded", checks["transport"].GetProperty("status").GetString());
        Assert.Equal(PublicHealthReason.Generic, checks["transport"].GetProperty("description").GetString());
        Assert.Empty(checks["transport"].GetProperty("data").EnumerateObject());

        // Зелена перевірка: без опису й без даних.
        Assert.Equal("Healthy", checks["worker"].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, checks["worker"].GetProperty("description").ValueKind);
        Assert.Empty(checks["worker"].GetProperty("data").EnumerateObject());

        Assert.DoesNotContain("requireHttps", body, StringComparison.Ordinal);
        Assert.DoesNotContain("queueMode", body, StringComparison.Ordinal);
        Assert.DoesNotContain("RequireHttps", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "PT2-4")]
    public async Task Запит_через_проксі_на_тому_самому_хості_без_подробиць()
    {
        // З'єднання локальне, але X-Forwarded-For каже, що клієнт — деінде.
        var context = Context(remote: "127.0.0.1", local: "127.0.0.1");
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";

        var (body, checks) = await WriteAsync(context);

        Assert.Empty(checks["transport"].GetProperty("data").EnumerateObject());
        Assert.DoesNotContain("requireHttps", body, StringComparison.Ordinal);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "PT2-4")]
    [InlineData("127.0.0.1", "127.0.0.1")]   // скрипт розгортання: localhost
    [InlineData("::1", "::1")]
    [InlineData("10.1.2.10", "10.1.2.10")]   // із сервера за його ж іменем
    [InlineData(null, null)]                 // хост у пам'яті: мережі немає
    public async Task Запит_із_самого_сервера_бачить_подробиці(string? remote, string? local)
    {
        var (_, checks) = await WriteAsync(Context(remote, local));

        Assert.Equal(TransportText, checks["transport"].GetProperty("description").GetString());
        Assert.False(checks["transport"].GetProperty("data").GetProperty("requireHttps").GetBoolean());
        Assert.Equal("Quartz", checks["worker"].GetProperty("data").GetProperty("queueMode").GetString());

        // «db» приховано й тут — як було (Q-221, L1-11).
        Assert.Empty(checks["db"].GetProperty("data").EnumerateObject());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "PT2-4")]
    public async Task Користувач_після_входу_бачить_подробиці_і_з_мережі()
    {
        var context = Context(remote: "10.1.2.3", local: "10.1.2.10");
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "u")], "Cookies"));

        var (_, checks) = await WriteAsync(context);

        Assert.False(checks["transport"].GetProperty("data").GetProperty("requireHttps").GetBoolean());
    }

    private static DefaultHttpContext Context(string? remote, string? local)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);
        context.Connection.LocalIpAddress = local is null ? null : IPAddress.Parse(local);
        return context;
    }

    private static async Task<(string Body, Dictionary<string, JsonElement> Checks)> WriteAsync(HttpContext context)
    {
        var report = new HealthReport(
            new Dictionary<string, HealthReportEntry>(StringComparer.Ordinal)
            {
                ["db"] = new(
                    HealthStatus.Healthy, "ok", TimeSpan.FromMilliseconds(1), exception: null,
                    new Dictionary<string, object>(StringComparer.Ordinal) { ["edition"] = "Developer" }),
                ["worker"] = new(
                    HealthStatus.Healthy, "Recalculation runs in the application process.", TimeSpan.FromMilliseconds(1),
                    exception: null, new Dictionary<string, object>(StringComparer.Ordinal) { ["queueMode"] = "Quartz" }),
                ["transport"] = new(
                    HealthStatus.Degraded, TransportText, TimeSpan.FromMilliseconds(1), exception: null,
                    new Dictionary<string, object>(StringComparer.Ordinal) { ["requireHttps"] = false }),
            },
            TimeSpan.FromMilliseconds(3));

        using var stream = new MemoryStream();
        context.Response.Body = stream;

        await HealthResponse.WriteReadyForCallerAsync(context, report);

        var body = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        using var doc = JsonDocument.Parse(body);
        var checks = doc.RootElement.GetProperty("checks").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!, c => c.Clone(), StringComparer.Ordinal);

        return (body, checks);
    }
}

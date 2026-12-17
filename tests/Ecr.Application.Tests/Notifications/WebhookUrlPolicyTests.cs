// tests/Ecr.Application.Tests/Notifications/WebhookUrlPolicyTests.cs
using System.Text.Json;
using Ecr.Application.Notifications;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Notifications;

/// <summary>
/// Перелік дозволених хостів вебхука (<c>BE-33</c>; аудит безпеки 17.12, C-4): точний хост або суфікс
/// (<c>.domain</c> / <c>*.domain</c>), лише <c>https</c>, і дефолт без спільних доменів Azure.
/// </summary>
public sealed class WebhookUrlPolicyTests
{
    private const string Teams = "https://contoso.webhook.office.com/webhookb2/abc/IncomingWebhook/xyz";
    private const string LogicApps = "https://prod-00.westeurope.logic.azure.com/workflows/abc?sig=s";

    /// <remarks>
    /// ⛔ C-4: <c>*.logic.azure.com</c> і <c>*.powerplatform.com</c> — кінцеві точки БУДЬ-ЯКОГО тенанта Azure. Дефолт
    /// їх не пускає; мутація — повернути суфікси в <c>appsettings.json</c>, тест червоний.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "BE-33")]
    [InlineData(Teams, true)]
    [InlineData(LogicApps, false)]
    [InlineData("https://x.environment.api.powerplatform.com/powerautomate/hook", false)]
    [InlineData("https://webhook.office.com/hook", false)] // сам домен суфікса — не піддомен
    [InlineData("http://contoso.webhook.office.com/hook", false)]
    public void Дефолт_із_appsettings_пускає_лише_піддомени_webhook_office_com(string url, bool allowed)
        => Assert.Equal(allowed, new WebhookUrlPolicy(DefaultFromAppSettings()).IsAllowed(url));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "BE-33")]
    [InlineData(LogicApps, true)]
    [InlineData("https://PROD-00.WestEurope.logic.azure.com./workflows/abc", true)] // регістр і крапка в кінці
    [InlineData("https://prod-01.westeurope.logic.azure.com/workflows/abc", false)] // сусідній хост — ні
    [InlineData("https://a.prod-00.westeurope.logic.azure.com/workflows/abc", false)] // піддомен точного — ні
    [InlineData("http://prod-00.westeurope.logic.azure.com/workflows/abc", false)] // не https
    [InlineData("https://u:p@prod-00.westeurope.logic.azure.com/workflows/abc", false)] // облікові дані в URL
    public void Запис_без_крапки_попереду_це_точний_хост(string url, bool allowed)
        => Assert.Equal(allowed, new WebhookUrlPolicy(["prod-00.westeurope.logic.azure.com"]).IsAllowed(url));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "BE-33")]
    [InlineData(".hooks.corp.example")]
    [InlineData("*.hooks.corp.example")]
    [InlineData("  *.HOOKS.corp.example.  ")]
    public void Крапка_або_зірочка_попереду_це_суфікс_з_межею_домену(string entry)
    {
        var policy = new WebhookUrlPolicy([entry]);

        Assert.True(policy.IsAllowed("https://a.hooks.corp.example/x"));
        Assert.True(policy.IsAllowed("https://b.a.hooks.corp.example/x"));
        Assert.False(policy.IsAllowed("https://hooks.corp.example/x"));
        Assert.False(policy.IsAllowed("https://evilhooks.corp.example/x"));
        Assert.False(policy.IsAllowed("https://a.hooks.corp.example.evil.example/x"));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "BE-33")]
    [InlineData("")]
    [InlineData(" ; ")]
    [InlineData("*.")]
    [InlineData(".")]
    public void Порожні_записи_не_пускають_нічого(string entries)
        => Assert.False(new WebhookUrlPolicy(entries.Split(';')).IsAllowed(Teams));

    private static string[] DefaultFromAppSettings()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        using var json = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir.FullName, "src", "Ecr.Api", "appsettings.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var value = json.RootElement.GetProperty("Notifications").GetProperty("WebhookAllowedHostSuffixes").GetString() ?? string.Empty;

        // Так само, як DependencyInjection: `;` або `,`.
        return value.Split(';', ',');
    }
}

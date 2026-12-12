using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Ecr.Infrastructure.Notifications;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Notifications;

/// <summary>
/// CNT-3 (аудит 2026-12): <c>TextBlock</c> Adaptive Card рендерить Markdown, і <c>[текст](https://…)</c> у темі чи тексті
/// повідомлення (деталі збою містять дані користувача — назви, коди, тексти помилок) ставав клікабельним посиланням із
/// підставним текстом. Посилання Markdown розривається невидимим пробілом нульової ширини між <c>]</c> і <c>(</c>;
/// звичайний текст і голі адреси, які кладе сам продукт, — без змін.
/// </summary>
public sealed class TeamsCardMarkdownTests
{
    private static readonly DateTime At = new(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-3")]
    public void Посилання_Markdown_у_темі_й_тексті_не_стає_посиланням()
    {
        var texts = Texts(new NotificationMessage(
            "Збій [натисніть тут](https://example.invalid/x)",
            "Деталі: ![img](https://example.invalid/i.png) і [a]\r\n(b)"));

        Assert.DoesNotContain(texts, t => t.Contains("](", StringComparison.Ordinal));
        Assert.Contains("Збій [натисніть тут]​(https://example.invalid/x)", texts);
        Assert.Contains("Деталі: ![img]​(https://example.invalid/i.png) і [a]\r\n(b)", texts);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CNT-3")]
    public void Звичайний_текст_і_гола_адреса_продукту_без_змін()
    {
        const string body = "Аркуш W_1 подано: https://ecr.example.invalid/documents/5?period=202601&sheet=W_1 (*важливо*)";

        var texts = Texts(new NotificationMessage("Тема", body));

        Assert.Contains(body, texts);
        Assert.Contains("Тема", texts);
    }

    private static List<string> Texts(NotificationMessage message)
    {
        var channel = new NotificationChannel(NotificationChannelKind.TeamsWebhook, "c", "{}", At, byUserId: null);
        using var json = JsonDocument.Parse(TeamsWebhookSender.Card(channel, message));

        return [.. json.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body")
            .EnumerateArray().Select(b => b.GetProperty("text").GetString()!)];
    }
}

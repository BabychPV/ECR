// tests/Ecr.Application.Tests/Localization/StoredMessageTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Localization;

/// <summary>
/// ✎ 25.11: текст для людини, записаний у БД фоновим потоком, — конверт «ключ + параметри»; мовою читача він стає при
/// читанні, а старий готовий текст лишається як є.
/// </summary>
public sealed class StoredMessageTests
{
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Конверт_із_параметром_читається_мовою_каталогу_читача()
    {
        var raw = StoredMessage.Encode("notify.delivery.duplicateSuppressed", ("minutes", 5));

        Assert.True(JobProgressMessageCodec.TryDecode(raw, out var envelope));
        Assert.Equal("notify.delivery.duplicateSuppressed", envelope.Key);
        Assert.Equal("5", envelope.Params!["minutes"]);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Резолвер_віддає_текст_за_ключем_а_старий_рядок_лишає_як_є()
    {
        var catalog = Substitute.For<IUiStringCatalog>();
        catalog.GetScopedAsync("en", UiStringScope.Private, Arg.Any<CancellationToken>()).Returns(new UiStringCatalog("en", 1, new Dictionary<string, string>
        {
            ["notify.delivery.noSender"] = "No sender is registered for the transport {kind}.",
        }));

        var resolved = await JobProgressMessageResolver.ResolveManyAsync(
            catalog,
            "en",
            [StoredMessage.Encode("notify.delivery.noSender", ("kind", "Smtp")), "Старий готовий текст."],
            CancellationToken.None);

        Assert.Equal("No sender is registered for the transport Smtp.", resolved[0]);
        Assert.Equal("Старий готовий текст.", resolved[1]);
    }
}

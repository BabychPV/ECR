// tests/Ecr.Infrastructure.Tests/Jobs/FlertCompositionSyncJobTests.Config.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// no-hardcode-sources AC-2 (людина 14.12): код джерела і запит знімка — лише з конфігурації, без умовчань замовника.
/// Не задано — задача не звертається до джерела, пише попередження й завершується <c>notConfigured</c>.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті): (1) у <c>FlertCompositionSyncOptions.Read</c> повернути запасне значення коду
/// джерела замість <c>null</c> → <c>Без_налаштувань_код_і_запит_не_задані</c> червоний; (2) прибрати перевірку
/// <c>IsConfigured</c> у <c>RunAsync</c> → <c>Без_коду_джерела_задача_не_читає_джерело_і_попереджає</c> червоний (відмова
/// «джерела немає» замість попередження); (3) передавати адаптеру <c>null</c> замість налаштованого запиту →
/// <c>Налаштований_запит_іде_в_адаптер</c> червоний.
/// </remarks>
public sealed partial class FlertCompositionSyncJobTests
{
    private const string ConfiguredQuery = "EXEC dbo.usp_SyntheticSnapshot;";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-2")]
    public void Без_налаштувань_код_і_запит_не_задані()
    {
        var options = FlertCompositionSyncOptions.Read(new ConfigurationBuilder().Build());

        Assert.Null(options.DataSourceCode);
        Assert.Null(options.CompositionQuery);
        Assert.False(options.IsConfigured);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-2")]
    public void Задані_код_і_запит_беруться_з_конфігурації()
    {
        var options = FlertCompositionSyncOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [FlertCompositionSyncOptions.DataSourceCodeKey] = " SYN_SRC ",
                [FlertCompositionSyncOptions.CompositionQueryKey] = ConfiguredQuery,
            })
            .Build());

        Assert.Equal("SYN_SRC", options.DataSourceCode);
        Assert.Equal(ConfiguredQuery, options.CompositionQuery);
        Assert.True(options.IsConfigured);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Без_коду_джерела_задача_не_читає_джерело_і_попереджає()
    {
        var source = new FakeFlert(Snapshot());
        await using var provider = BuildProvider();
        var logger = new RecordingLogger<FlertCompositionSyncJob>();

        var outcome = await RunWithLoggerAsync(provider, source, logger, new FlertCompositionSyncOptions(true, null));

        Assert.Equal(FlertCompositionSyncJob.NotConfiguredReason, outcome.Reason);
        Assert.Equal(FlertCompositionSyncJob.Degraded, outcome.Status);
        Assert.Equal(0, source.Reads);
        Assert.Contains(
            logger.OfLevel(LogLevel.Warning),
            r => r.Message.Contains(FlertCompositionSyncOptions.DataSourceCodeKey, StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Без_запиту_ні_в_налаштуваннях_ні_в_секретах_попередження_а_не_збій()
    {
        var source = new FakeFlert(Snapshot())
        {
            Failure = new SourceNotConfiguredException(
                "ECR-INT-0503",
                "Запиту немає.",
                new Dictionary<string, object?> { ["messageKey"] = FlertCompositionSyncJob.QueryNotConfiguredMessageKey }),
        };
        var dataSource = await ArrangeSourceAsync();
        await using var provider = BuildProvider();
        var logger = new RecordingLogger<FlertCompositionSyncJob>();

        var outcome = await RunWithLoggerAsync(provider, source, logger, new FlertCompositionSyncOptions(true, dataSource));

        Assert.Equal(FlertCompositionSyncJob.NotConfiguredReason, outcome.Reason);
        Assert.Equal(FlertCompositionSyncOptions.CompositionQueryKey, outcome.SettingKey);
        Assert.Contains($"\"settingKey\":\"{FlertCompositionSyncOptions.CompositionQueryKey}\"", outcome.ToJson(), StringComparison.Ordinal);
        Assert.Null(source.LastFallbackQuery);
        Assert.Contains(
            logger.OfLevel(LogLevel.Warning),
            r => r.Message.Contains(FlertCompositionSyncOptions.CompositionQueryKey, StringComparison.Ordinal));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    [InlineData("err.ECR-INT-0503.endpointForbidden")]
    [InlineData("err.ECR-INT-0503.connectionStringBroken")]
    public async Task Зламана_адреса_джерела_лишається_збоєм_а_не_notConfigured(string messageKey)
    {
        var refusal = new SourceNotConfiguredException(
            "ECR-INT-0503", "Адресу відхилено.", new Dictionary<string, object?> { ["messageKey"] = messageKey });
        var source = new FakeFlert(Snapshot()) { Failure = refusal };
        var dataSource = await ArrangeSourceAsync();
        await using var provider = BuildProvider();
        var logger = new RecordingLogger<FlertCompositionSyncJob>();

        var thrown = await Assert.ThrowsAsync<SourceNotConfiguredException>(
            () => RunWithLoggerAsync(provider, source, logger, new FlertCompositionSyncOptions(true, dataSource)));

        Assert.Same(refusal, thrown);
        Assert.Empty(logger.OfLevel(LogLevel.Warning));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-2")]
    public void Підсумок_notConfigured_у_журналі_несе_ключ_якого_бракує()
    {
        var run = FlertSyncStatusReader.Map(
            Now, Now, FlertCompositionSyncJob.Degraded,
            "{\"status\":\"Degraded\",\"reason\":\"notConfigured\",\"settingKey\":\"Flert:Sync:DataSourceCode\",\"issueCount\":0,\"issues\":[]}");

        Assert.Equal(FlertCompositionSyncJob.NotConfiguredReason, run.Reason);
        Assert.Equal(FlertCompositionSyncOptions.DataSourceCodeKey, run.Message);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Налаштований_запит_іде_в_адаптер()
    {
        var source = new FakeFlert(Snapshot());
        var dataSource = await ArrangeSourceAsync();
        await using var provider = BuildProvider();

        await RunWithLoggerAsync(
            provider, source, new RecordingLogger<FlertCompositionSyncJob>(),
            new FlertCompositionSyncOptions(true, dataSource, CompositionQuery: ConfiguredQuery));

        Assert.Equal(1, source.Reads);
        Assert.Equal(ConfiguredQuery, source.LastFallbackQuery);
    }

    private async Task<FlertSyncOutcome> RunWithLoggerAsync(
        ServiceProvider provider, FakeFlert source, RecordingLogger<FlertCompositionSyncJob> logger, FlertCompositionSyncOptions options)
    {
        await using var db = Context();
        var job = new FlertCompositionSyncJob(
            db, [source], new IntegrationActor(db, new JobActorScope()), new TestClock(Now),
            provider.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), logger)
        {
            Codes = Codes,
        };
        return await job.RunAsync(options, Codes, CancellationToken.None);
    }
}

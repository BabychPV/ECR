// tests/Ecr.Infrastructure.Tests/Jobs/DocumentOpenWarmerTests.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.Core;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ AC-9: прогрів першого відкриття документа (<see cref="DocumentOpenWarmer"/>) — у фоні після <c>ApplicationStarted</c>,
/// не тримає старту й не валить його збоєм; вимикається <see cref="DocumentOpenWarmer.EnabledKey"/> (типово ввімкнено лише
/// в Api); кличе порти лише неіснуючими ідентифікаторами.
/// </summary>
/// <remarks>
/// Мутації: прибрати <c>|| options.WarmDocumentOpen</c> у <c>StartAsync</c> — червоний «Служба_гріє…»; прибрати
/// <c>catch</c> кроку — «Збій_кроку…»; підставити справжній ідентифікатор замість <c>NoId</c> — «Типові_кроки…».
/// </remarks>
public sealed class DocumentOpenWarmerTests : IDisposable
{
    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(30);

    private ServiceProvider? provider;

    public void Dispose() => provider?.Dispose();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Служба_гріє_відкриття_документа_у_фоні_не_тримаючи_старту()
    {
        using var lifetime = new TestLifetime();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();
        var service = Service(
            lifetime,
            new EditPathWarmupOptions(Enabled: false, MaxVersions: 5, WarmQuartz: false, WarmDocumentOpen: true),
            [("blocked", async (_, ct) => { await gate.Task.WaitAsync(ct); ran.Add("blocked"); })]);

        await service.StartAsync(CancellationToken.None).WaitAsync(Safety);
        Assert.Null(service.Completion);

        // ⛔ Готовність: ApplicationStarted повертається, поки крок прогріву ще стоїть.
        lifetime.NotifyStarted();
        Assert.NotNull(service.Completion);
        Assert.False(service.Completion!.IsCompleted);

        gate.SetResult();
        await service.Completion.WaitAsync(Safety);
        Assert.Equal(["blocked"], ran);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Збій_кроку_не_зупиняє_проходу_і_не_валить_служби()
    {
        using var lifetime = new TestLifetime();
        var ran = new List<string>();
        var service = Service(
            lifetime,
            new EditPathWarmupOptions(Enabled: false, MaxVersions: 5, WarmQuartz: false, WarmDocumentOpen: true),
            [
                ("broken", (_, _) => throw new InvalidOperationException("база недоступна")),
                ("next", (_, _) => { ran.Add("next"); return Task.CompletedTask; }),
            ]);

        await service.StartAsync(CancellationToken.None).WaitAsync(Safety);
        lifetime.NotifyStarted();

        // Прохід завершується успішно (без винятку), наступний крок виконано.
        await service.Completion!.WaitAsync(Safety);
        Assert.True(service.Completion.IsCompletedSuccessfully);
        Assert.Equal(["next"], ran);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public void Ключ_і_процес_вирішують_разом_типово_увімкнено_лише_в_Api()
    {
        var empty = Config([]);
        Assert.True(DocumentOpenWarmer.ReadEnabled(empty));
        Assert.True(EditPathWarmupOptions.Read(empty, warmQuartz: false, servesEdits: true).WarmDocumentOpen);
        Assert.False(EditPathWarmupOptions.Read(empty, warmQuartz: false).WarmDocumentOpen);
        Assert.False(EditPathWarmupOptions.Read(
            Config(new() { [DocumentOpenWarmer.EnabledKey] = "false" }), warmQuartz: false, servesEdits: true).WarmDocumentOpen);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Типові_кроки_кличуть_порти_лише_неіснуючими_ідентифікаторами()
    {
        var issues = Substitute.For<ICalculationIssueStore>();
        var errors = Substitute.For<IFormulaErrorStore>();
        var sources = Substitute.For<ISourceIssueReader>();
        var traces = Substitute.For<ICalculationTraceReader>();
        var status = Substitute.For<IDocumentCalcStatusStore>();
        object[] ports = [issues, errors, sources, traces, status];

        provider = new ServiceCollection()
            .AddScoped(_ => issues).AddScoped(_ => errors).AddScoped(_ => sources).AddScoped(_ => traces).AddScoped(_ => status)
            .AddSingleton(Config(new() { [DocumentOpenWarmer.HotIssuesEnabledKey] = "false" })) // b31: крок з реальними даними — окремо
            .BuildServiceProvider();
        var warmer = new DocumentOpenWarmer(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DocumentOpenWarmer>.Instance);

        var result = await warmer.WarmAsync(CancellationToken.None).WaitAsync(Safety);

        Assert.Empty(result.Failed);
        foreach (var port in ports)
        {
            Assert.NotEmpty(port.ReceivedCalls());
            Assert.All(port.ReceivedCalls(), c => Assert.Matches("^(List|Read|Stale|Active|Calculated|Last)", c.GetMethodInfo().Name));
            foreach (var call in port.ReceivedCalls())
            {
                foreach (var arg in call.GetArguments())
                {
                    AssertNoRealId(call, arg);
                }
            }
        }
    }

    /// <summary>
    /// ✎ b31: крок «проблеми найгарячішого документа» читає базу, тож за вимкненого ключа не кличе нічого (бази в scope
    /// немає, крок не падає); за ввімкненого — звертається до бази, а збій кроку лише в підсумок (прохід іде далі).
    /// Мутація: не читати <see cref="DocumentOpenWarmer.HotIssuesEnabledKey"/> → перший випадок червоний.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Крок_гарячих_проблем_слухає_ключ_і_не_валить_проходу(bool enabled)
    {
        provider = new ServiceCollection()
            .AddSingleton(Config(new() { [DocumentOpenWarmer.HotIssuesEnabledKey] = enabled ? "true" : "false" }))
            .BuildServiceProvider();
        var warmer = new DocumentOpenWarmer(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DocumentOpenWarmer>.Instance)
        {
            Steps = [DocumentOpenWarmer.DefaultSteps.Single(s => s.Name == "calculationIssuesHot")],
        };

        var result = await warmer.WarmAsync(CancellationToken.None).WaitAsync(Safety);

        Assert.Equal(enabled, result.Failed.Contains("calculationIssuesHot"));
        Assert.Equal(!enabled, result.Done.Contains("calculationIssuesHot"));
    }
    /// <summary>
    /// ✎ perf-doc-cold-open (A-14, AC-1): крок «відкриття найгарячішого документа» (картка, таблиці, шапка, перевірка, історія,
    /// ціль подання) є серед типових кроків, слухає СВІЙ ключ і ключ кроку проблем, а збій (бази в scope немає) лише потрапляє в
    /// підсумок — прохід іде далі. Мутація: прибрати крок із <see cref="DocumentOpenWarmer.DefaultSteps"/> чи не читати ключ →
    /// червоний.
    /// </summary>
    [Theory]
    [InlineData(DocumentOpenWarmer.HotOpenEnabledKey, false)]
    [InlineData(DocumentOpenWarmer.HotIssuesEnabledKey, false)]
    [InlineData(DocumentOpenWarmer.HotOpenEnabledKey, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Крок_гарячого_відкриття_документа_слухає_ключі_і_не_валить_проходу(string key, bool enabled)
    {
        provider = new ServiceCollection()
            .AddSingleton(Config(new() { [key] = enabled ? "true" : "false" }))
            .BuildServiceProvider();
        var warmer = new DocumentOpenWarmer(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DocumentOpenWarmer>.Instance)
        {
            Steps = [DocumentOpenWarmer.DefaultSteps.Single(s => s.Name == "documentOpenHot")],
        };

        var result = await warmer.WarmAsync(CancellationToken.None).WaitAsync(Safety);

        Assert.Equal(enabled, result.Failed.Contains("documentOpenHot"));
        Assert.Equal(!enabled, result.Done.Contains("documentOpenHot"));
    }

    private static void AssertNoRealId(ICall call, object? arg)
    {
        var where = $"{call.GetMethodInfo().DeclaringType?.Name}.{call.GetMethodInfo().Name}";
        switch (arg)
        {
            case int id when id != FirstEditWarmer.NoId && id != FirstEditWarmer.NoPeriod.Value:
                Assert.Fail($"{where}: справжній ідентифікатор {id}");
                break;
            case long id when id != FirstEditWarmer.NoId:
                Assert.Fail($"{where}: справжній ідентифікатор {id}");
                break;
            case System.Collections.IEnumerable items and not string:
                foreach (var item in items)
                {
                    AssertNoRealId(call, item);
                }

                break;
        }
    }

    /// <summary>b25: граф залежностей гріється після старту й не затримує решти; збій — не збій служби.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Граф_залежностей_гріється_у_фоні(bool fails)
    {
        var graph = Substitute.For<IDependencyGraphProvider>();
        var calls = 0;
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns<Task<Ecr.Application.DocumentDependencies.DependencyGraphSnapshot>>(_ =>
        {
            calls++;
            return fails
                ? Task.FromException<Ecr.Application.DocumentDependencies.DependencyGraphSnapshot>(new InvalidOperationException("db"))
                : Task.FromResult<Ecr.Application.DocumentDependencies.DependencyGraphSnapshot>(null!);
        });
        using var services = new ServiceCollection().AddScoped(_ => graph).BuildServiceProvider();
        using var lifetime = new TestLifetime();
        var service = new EditPathWarmupService(
            services.GetRequiredService<IServiceScopeFactory>(), lifetime, new EditPathWarmupOptions(true, 1, WarmQuartz: false),
            NullLogger<EditPathWarmupService>.Instance, NullLogger<EditPathWarmer>.Instance);

        await service.StartAsync(CancellationToken.None);
        Assert.Equal(0, calls);
        lifetime.NotifyStarted();
        await service.Completion!;

        Assert.Equal(1, calls);
    }

    private static IConfiguration Config(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private EditPathWarmupService Service(
        TestLifetime lifetime,
        EditPathWarmupOptions options,
        IReadOnlyList<(string Name, Func<IServiceProvider, CancellationToken, Task> Run)> steps)
    {
        provider = new ServiceCollection().BuildServiceProvider();
        return new EditPathWarmupService(
            provider.GetRequiredService<IServiceScopeFactory>(), lifetime, options,
            NullLogger<EditPathWarmupService>.Instance, NullLogger<EditPathWarmer>.Instance)
        {
            CreateDocumentOpenWarmer = scopes => new DocumentOpenWarmer(scopes, NullLogger<DocumentOpenWarmer>.Instance) { Steps = steps },
        };
    }

    /// <summary>Життєвий цикл хоста без хоста: старт і зупинку тест сигналізує сам.</summary>
    private sealed class TestLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource started = new();
        private readonly CancellationTokenSource stopping = new();
        private readonly CancellationTokenSource stopped = new();

        public CancellationToken ApplicationStarted => started.Token;

        public CancellationToken ApplicationStopping => stopping.Token;

        public CancellationToken ApplicationStopped => stopped.Token;

        public void NotifyStarted() => started.Cancel();

        public void StopApplication() => stopping.Cancel();

        public void Dispose()
        {
            started.Dispose();
            stopping.Dispose();
            stopped.Dispose();
        }
    }
}

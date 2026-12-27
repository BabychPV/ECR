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

    /// <summary>
    /// ✎ perf phase 2 (холодне відкриття doc 96): гаряче відкриття гріє ще й те, що сторінка документа кличе ПЕРШИМ і що раніше
    /// першим платив користувач — пакет цілей подання по всіх оригінальних аркушах, зрізи зі справжніми рядками таблиць першого
    /// аркуша і зведення переліку документів (проєкт і всі). Без читача зрізів немає (профіль нема з кого будувати). Мутація:
    /// прибрати з <see cref="DocumentOpenWarmer.HotOpenCalls"/> пакет цілей, зрізи чи зведення → червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public void Гаряче_відкриття_гріє_пакет_цілей_справжні_зрізи_і_зведення_переліку()
    {
        provider = new ServiceCollection()
            .AddScoped(_ => Uninitialized<Ecr.Application.Workflow.GetSubmissionTargetHandler>())
            .AddScoped(_ => Uninitialized<Ecr.Application.Documents.GetTableSliceHandler>())
            .AddScoped(_ => Uninitialized<Ecr.Application.Documents.GetDocumentListSummaryHandler>())
            .AddScoped(_ => Uninitialized<Ecr.Application.Documents.ListDocumentsHandler>())
            .AddScoped(_ => Substitute.For<Ecr.Application.Security.IAccessDecisionService>())
            .BuildServiceProvider();
        var plan = new DocumentOpenWarmer.HotOpenPlan([5, 6], [11, 12], ProjectId: 3, UserId: 7);

        var names = DocumentOpenWarmer.HotOpenCalls(provider, 96, 202_601, plan, CancellationToken.None).Select(c => c.Name).ToList();

        Assert.Equal(["submissionTarget", "submissionTargets", "slice:11", "slice:12", "summary.project", "summary.all", "summary.year", "list.year"], names);

        var anonymous = DocumentOpenWarmer.HotOpenCalls(provider, 96, 202_601, plan with { UserId = null, ProjectId = null }, CancellationToken.None)
            .Select(c => c.Name).ToList();
        Assert.Equal(["submissionTarget", "submissionTargets", "summary.all", "summary.year", "list.year"], anonymous);
    }

    /// <summary>
    /// perf-doc93: прохід пише в журнал старт і час КОЖНОГО кроку, а не лише підсумок (live b61: тестер не бачив прогріву).
    /// Мутація: прибрати <c>LogStarted</c> чи <c>LogStep</c> → червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Прохід_пише_старт_і_час_кожного_кроку()
    {
        provider = new ServiceCollection().BuildServiceProvider();
        var log = new ListLogger();
        var warmer = new DocumentOpenWarmer(provider.GetRequiredService<IServiceScopeFactory>(), log)
        {
            Steps = [("a", (_, _) => Task.CompletedTask), ("b", (_, _) => Task.CompletedTask)],
        };

        await warmer.WarmAsync(CancellationToken.None);

        Assert.Contains(log.Lines, l => l.Contains("start", StringComparison.Ordinal) && l.Contains('2'));
        Assert.Contains(log.Lines, l => l.Contains("step a", StringComparison.Ordinal));
        Assert.Contains(log.Lines, l => l.Contains("step b", StringComparison.Ordinal));
    }

    /// <summary>
    /// perf-doc93: крок прогріву не стартує, поки виконується запит користувача, і стартує, щойно той закінчився.
    /// Мутація: не чекати <see cref="UserRequestActivity.WaitQuietAsync"/> перед кроком → червоне (крок іде під запитом).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Крок_прогріву_чекає_запиту_користувача()
    {
        var activity = new UserRequestActivity();
        provider = new ServiceCollection().AddSingleton(activity).BuildServiceProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warmer = new DocumentOpenWarmer(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DocumentOpenWarmer>.Instance)
        {
            Steps = [("a", (_, _) => { started.TrySetResult(); return Task.CompletedTask; })],
        };

        activity.Enter();
        var pass = warmer.WarmAsync(CancellationToken.None);
        await Task.Delay(300);
        Assert.False(started.Task.IsCompleted);

        activity.Exit();
        await started.Task.WaitAsync(Safety);
        await pass.WaitAsync(Safety);
    }

    /// <summary>perf-doc93: тиша не настає — прогрів однаково йде після межі очікування, а не стоїть назавжди.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public async Task Очікування_тиші_обмежене()
    {
        var activity = new UserRequestActivity();
        Assert.True(await activity.WaitQuietAsync(TimeSpan.FromSeconds(1), CancellationToken.None));

        activity.Enter();
        Assert.False(await activity.WaitQuietAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None));
        activity.Exit();
        Assert.Equal(0, activity.InFlight);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<DocumentOpenWarmer>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    private static T Uninitialized<T>() where T : class
        => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void AssertNoRealId(ICall call, object? arg)
    {
        var where = $"{call.GetMethodInfo().DeclaringType?.Name}.{call.GetMethodInfo().Name}";
        switch (arg)
        {
            // The year of the period that does not exist is no real one either.
            case int id when id != FirstEditWarmer.NoId && id != FirstEditWarmer.NoPeriod.Value && id != FirstEditWarmer.NoPeriod.Value / 100:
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

// tests/Ecr.Worker.Tests/ChildCompositionTests.cs

using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Ecr.Worker.Child;
using Ecr.Worker.Isolation;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Worker.Tests;

/// <summary>
/// ФВ-9.8 (D-206, I1): складання дочірнього воркера — лише лейн перерахунку,
/// роль <c>wrk</c>, одна задача на процес, без фонових служб Api і без Data Protection.
/// </summary>
/// <remarks>
/// Контейнер будується без бази: створення <c>EcrDbContext</c> з'єднання не відкриває.
/// Мутаційні докази — в описі коміту.
/// </remarks>
public sealed class ChildCompositionTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-9.8")]
    public void Виконавець_дочірнього_бере_лише_recalc_з_роллю_wrk_по_одній_задачі()
    {
        var options = ChildComposition.WorkerOptions(new WorkerPoolOptions { MaxDuration = TimeSpan.FromMinutes(7) });

        Assert.Equal([JobLanes.Recalc], options.Lanes);
        Assert.Equal(JobProgressStore.RoleWorker, options.Role);
        Assert.Equal(1, options.MaxConcurrency);
        Assert.Equal(TimeSpan.FromMinutes(7), options.MaxDuration);

        // L2-03: зависла задача завершує дочірній — наглядач перезапустить слот.
        Assert.NotNull(options.OnHang);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-9.8")]
    [InlineData("Database", "InProcess")]
    [InlineData("Database", "Worker")]
    [InlineData("Quartz", null)]
    public void Дочірній_має_один_виконавець_черги_і_жодної_фонової_служби_Api(string mode, string? executor)
    {
        var services = Compose(mode, executor);

        // ⛔ Quartz і воркер з лейнами Api (ApiLanes) тут означали б, що дочірній
        // бере default або вдруге крутить розклади — по разу на процес пулу.
        // ✎ D-474: друга (і остання) фонова служба — оновлювач реєстру розкладок версій: без нього перерахунок
        // документа річної версії пішов би немаршрутизованим шляхом. Нічого з черг і розкладів він не бере.
        Assert.Equal(
            [typeof(DatabaseClockRefresher), typeof(TemplateLayoutRegistryRefresher), typeof(EditPathWarmupService), typeof(JobWorker)],
            services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToArray());

        var options = Assert.Single(services, d => d.ServiceType == typeof(JobWorkerOptions));
        Assert.Equal([JobLanes.Recalc], ((JobWorkerOptions)options.ImplementationInstance!).Lanes);

        var scheduler = Assert.Single(services, d => d.ServiceType == typeof(IBackgroundJobScheduler));
        Assert.Equal(typeof(DbBackgroundJobScheduler), scheduler.ImplementationType);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-9.8")]
    public async Task Граф_задачі_перерахунку_резолвиться_без_Data_Protection()
    {
        var services = Compose("Database", "Worker");

        // Передумова доказу: Data Protection у дочірньому не зареєстровано взагалі.
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IDataProtectionProvider));

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        // ⛔ Усе, що задача перерахунку бере з контейнера: сама задача, обробник
        // завершення (fencing), і те, що оркестратор резолвить у своїх scope на пакет.
        var recalculation = Assert.IsType<RecalculationJob>(sp.GetRequiredService<IRecalculationJob>());

        // ✎ B179 L7 (D-574): нічний розклад і дотик споживачів перед видаленням джерела беруть споживачів із графа
        // залежностей; параметр необов'язковий (ручні збірки в тестах), тож контейнер мусить дати його сам — інакше
        // нічний розклад мовчки не бачив би джерел. Мутація: зняти реєстрацію IDependencyGraphProvider → червоний.
        Assert.NotNull(CapturedGraph(recalculation));
        Assert.NotNull(CapturedGraph(Assert.IsType<DocumentDeletionStore>(sp.GetRequiredService<IDocumentDeletionStore>())));
        Assert.NotNull(sp.GetRequiredService<MethodologyResolver>());
        Assert.NotNull(sp.GetRequiredService<CalculationInputBuilder>());
        Assert.NotNull(sp.GetRequiredService<CalculationOutputWriter>());
        Assert.NotEmpty(sp.GetRequiredService<IEnumerable<ICalculationModule>>());

        // B80 N0: модуль «місяці в колонках» отримує роутер Q-17 — без нього прогін періоду m на місячному проєкті
        // рахував би всі місяці року (параметр необов'язковий, тож контейнер мовчки дав би null).
        var monthModule = Assert.Single(
            sp.GetRequiredService<IEnumerable<ICalculationModule>>().OfType<Ecr.Calculations.MonthColumnArgumentsModule>());
        Assert.NotNull(typeof(Ecr.Calculations.MonthColumnArgumentsModule)
            .GetField("_router", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(monthModule));
        Assert.NotNull(sp.GetRequiredService<IJobQueue>());
        Assert.NotNull(sp.GetRequiredService<IJobProgressStore>());
        Assert.NotNull(sp.GetRequiredService<JobLeaseContext>());

        // ⛔ B97: тригер автоперерахунку з ОБОВ'ЯЗКОВИМИ сховищами складу й копій аркушів резолвиться у складанні воркера
        // (без них повністю затверджений документ із копіями ставився б у чергу й відмовлявся вже в задачі).
        Assert.IsType<Ecr.Application.Calculations.CalculationTrigger>(sp.GetRequiredService<ICalculationTrigger>());

        // ПРД-13: дочірній процес теж міряє бюджет — саме воркер виконує перерахунок у режимі Worker;
        // без цього реєстрація в Api була б єдиною, а вимір — порожнім у найважливішому режимі.
        Assert.NotNull(sp.GetRequiredService<RecalculationBudgetMonitor>());
        Assert.Equal("Database", sp.GetRequiredService<RecalculationBudgetOptions>().Mode);

        // Задача без автора — анонім, як у Api поза запитом: права відмовляють, а не пропускають.
        var user = sp.GetRequiredService<ICurrentUser>();
        Assert.IsType<JobAwareCurrentUser>(user);
        Assert.Null(user.UserId);
        Assert.Empty(user.GroupSids);

        // ✎ D-474: поруч із виконавцем — оновлювач реєстру розкладок версій; AN-190: і прогрів шляху правки (без Quartz).
        Assert.Equal(
            [typeof(DatabaseClockRefresher), typeof(TemplateLayoutRegistryRefresher), typeof(EditPathWarmupService), typeof(JobWorker)],
            provider.GetServices<IHostedService>().Select(h => h.GetType()).ToArray());
        Assert.False(sp.GetRequiredService<EditPathWarmupOptions>().WarmQuartz);

        // The start of a run is stamped by the clock that is refreshed here, not by the clock of the machine.
        Assert.Same(sp.GetRequiredService<DatabaseClock>(), sp.GetRequiredService<IClock>());
    }

    /// <summary>
    /// ✎ PERF-1 (аудит calc-perf): прогін ПОТОКУ розрахунку — у лейні recalc (стеля D-564c, пул воркера), і дочірній процес
    /// резолвить увесь його граф: обробник, оцінювач скрипта, сховища рядків і довідкових потоків. Прогін суб'єкта без потоку
    /// й синк читають джерело адаптером, якого тут немає, — лишаються в default Api.
    /// </summary>
    /// <remarks>
    /// Мутації: прибрати ICalcSubjectStreamRunJob з JobLaneMap — червоне Assert лейна; зняти реєстрацію маркера — червоне
    /// резолвлення (воркер записав би «Задача не зареєстрована» і прогін ніколи б не пройшов).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Прогін_потоку_у_лейні_recalc_і_його_граф_резолвиться_у_дочірньому()
    {
        Assert.Equal(JobLanes.Recalc, JobLaneMap.Of<Ecr.Application.Calculations.Subjects.ICalcSubjectStreamRunJob>());
        Assert.Equal(JobLanes.Recalc, JobLaneMap.Of<CalcSubjectStreamRunJob>());
        Assert.Equal(JobLanes.Default, JobLaneMap.Of<Ecr.Application.Calculations.Subjects.ICalcSubjectRunJob>());
        Assert.Equal(JobLanes.Default, JobLaneMap.Of<CalcSubjectRunJob>());
        Assert.Equal(JobLanes.Default, JobLaneMap.Of<Ecr.Application.Calculations.Subjects.ICalcSubjectSyncJob>());

        var services = Compose("Database", "Worker");
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        // Воркер резолвить задачу за маркером (JobCode = повне ім'я маркера, QuartzJobAdapter.Resolve).
        Assert.IsType<CalcSubjectStreamRunJob>(sp.GetService(typeof(Ecr.Application.Calculations.Subjects.ICalcSubjectStreamRunJob)));
        Assert.NotNull(sp.GetRequiredService<Ecr.Application.Calculations.Subjects.RunCalcSubjectHandler>());
        Assert.NotNull(sp.GetRequiredService<ICalcSubjectEvaluator>());
        Assert.NotNull(sp.GetRequiredService<ICalcSubjectRowSource>());
        Assert.NotNull(sp.GetRequiredService<ICalcSubjectReferenceRows>());
        Assert.NotNull(sp.GetRequiredService<ICalcSubjectStore>());

        // Передумова «суб'єкт без потоку — не сюди»: адаптерів джерел у дочірньому справді немає.
        Assert.Empty(sp.GetServices<IExternalTableSource>());
        Assert.True(typeof(Ecr.Application.Calculations.Subjects.ICalcSubjectStreamRunJob).FullName!.Length <= 64);
    }

    /// <summary>Граф, захоплений первинним конструктором (поле <c>&lt;dependencyGraph&gt;P</c>).</summary>
    private static IDependencyGraphProvider? CapturedGraph(object instance)
        => (IDependencyGraphProvider?)(instance.GetType()
                .GetField("<dependencyGraph>P", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{instance.GetType().Name}: поля графа немає — перевір ім'я параметра."))
            .GetValue(instance);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-9.8")]
    public void Журнал_дочірнього_не_пише_SQL_команди_EF_на_Information()
    {
        // Той самий шлях конфігурації, що в WorkerProgram.CreateBuilder: тека exe
        // як корінь, worker.settings.json поверх. appsettings.json Api у теці
        // тестів немає — рівень мусить дати саме файл воркера (I2-2: 173 МБ
        // журналу за прогін, коли його не було).
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        builder.Configuration.AddJsonFile(WorkerProgram.SettingsFile, optional: false, reloadOnChange: false);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Ecr"] = "Server=.;Database=EcrChildCompositionProbe;Integrated Security=true",
            [DbBackgroundJobScheduler.ModeKey] = "Database",
            [JobLaneMap.ExecutorKey] = "Worker",
        });
        ChildComposition.AddChildWorker(builder.Services, builder.Configuration, new WorkerPoolOptions());

        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();

        var command = factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
        Assert.False(command.IsEnabled(LogLevel.Information));
        Assert.True(command.IsEnabled(LogLevel.Warning));

        // Власний журнал задач лишається на Information.
        Assert.True(factory.CreateLogger<JobWorker>().IsEnabled(LogLevel.Information));
    }

    /// <summary>
    /// L2-12: exe воркера лежить у теці Api; <c>appsettings.json</c> Api звідти не читається,
    /// і мітка режиму в бюджеті перерахунку дочірнього — не «Quartz» з файлу Api.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "L2-12")]
    public void Режим_у_мітці_бюджету_дочірнього_не_береться_з_файлу_Api()
    {
        var root = Directory.CreateTempSubdirectory("ecr-worker-root-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(root, "appsettings.json"),
                """{ "Jobs": { "Queue": { "Mode": "Quartz" } }, "Calculations": { "ApiOnly": "1" } }""");
            File.WriteAllText(
                Path.Combine(root, "appsettings.Production.json"),
                """{ "Telemetry": { "ApiOnly": "1" } }""");

            // U1-07: корінь %ProgramData% — та сама тимчасова тека (файлу майданчика в ній немає), а не машинний.
            var builder = WorkerProgram.CreateBuilder(stub: null, contentRoot: root, commonApplicationData: root);

            Assert.NotEqual("Quartz", builder.Configuration[DbBackgroundJobScheduler.ModeKey]);
            Assert.Null(builder.Configuration["Calculations:ApiOnly"]);
            Assert.Null(builder.Configuration["Telemetry:ApiOnly"]);

            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Ecr"] = "Server=.;Database=EcrChildCompositionProbe;Integrated Security=true",
            });
            ChildComposition.AddChildWorker(builder.Services, builder.Configuration, new WorkerPoolOptions());
            using var host = builder.Build();

            Assert.Equal("Database", host.Services.GetRequiredService<RecalculationBudgetOptions>().Mode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "L2-12")]
    public void Мітка_бюджету_дочірнього_Database_навіть_коли_конфігурація_каже_Quartz()
    {
        var services = Compose("Quartz", "Worker");

        var budget = Assert.Single(services, d => d.ServiceType == typeof(RecalculationBudgetOptions));
        Assert.Equal("Database", Assert.IsType<RecalculationBudgetOptions>(budget.ImplementationInstance).Mode);
    }

    /// <summary>
    /// AN-13 D4: дочірній воркер бере стелю відкладень із власної конфігурації (оточення служби
    /// <c>ECR_Jobs__Recalculation__MaxDeferralMinutes</c>), а не константу 30 хв.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-9.8")]
    public void Стеля_відкладень_дочірнього_з_конфігурації()
    {
        var services = Compose("Database", "Worker", maxDeferralMinutes: "45");

        var options = Assert.Single(services, d => d.ServiceType == typeof(JobWorkerOptions));
        Assert.Equal(TimeSpan.FromMinutes(45), ((JobWorkerOptions)options.ImplementationInstance!).MaxDeferral);
        Assert.Equal([JobLanes.Recalc], ((JobWorkerOptions)options.ImplementationInstance!).Lanes);
    }

    private static ServiceCollection Compose(string mode, string? executor, string? maxDeferralMinutes = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Ecr"] = "Server=.;Database=EcrChildCompositionProbe;Integrated Security=true",
                [DbBackgroundJobScheduler.ModeKey] = mode,
                [JobLaneMap.ExecutorKey] = executor,
                [JobDeferral.MaxDeferralMinutesKey] = maxDeferralMinutes,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // Хост дочірнього дає життєвий цикл сам; збірка без хоста — підставний (прогрів шляху правки його бере).
        services.AddSingleton<IHostApplicationLifetime, Microsoft.Extensions.Hosting.Internal.ApplicationLifetime>();
        ChildComposition.AddChildWorker(services, configuration, new WorkerPoolOptions());
        return services;
    }
}

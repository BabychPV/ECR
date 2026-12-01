using Ecr.Application.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Налаштування <see cref="EditPathWarmupService"/>, прочитані на реєстрації.</summary>
/// <param name="Enabled"><see cref="EditPathWarmer.EnabledKey"/>.</param>
/// <param name="MaxVersions"><see cref="EditPathWarmer.MaxVersionsKey"/> (уже обмежене).</param>
/// <param name="WarmQuartz">Чи виконує Quartz ЦЬОГО процесу разові задачі (Api в режимі черги <c>Quartz</c>).</param>
/// <param name="WarmFirstEdit">
/// AN-194: чи гріти перше читання зрізу й перший <c>PATCH</c> (<see cref="FirstEditWarmer"/>) — лише процес, що їх
/// обслуговує (Api), і лише за <see cref="FirstEditWarmer.EnabledKey"/>.
/// </param>
/// <param name="WarmDocumentOpen">
/// ✎ AC-9: чи гріти перше відкриття документа (<see cref="DocumentOpenWarmer"/>) — лише Api, і лише за
/// <see cref="DocumentOpenWarmer.EnabledKey"/>.
/// </param>
public sealed record EditPathWarmupOptions(
    bool Enabled, int MaxVersions, bool WarmQuartz, bool WarmFirstEdit = false, bool WarmDocumentOpen = false)
{
    /// <summary>Читає налаштування з конфігурації процесу.</summary>
    /// <param name="configuration">Конфігурація.</param>
    /// <param name="warmQuartz">Чи гріти Quartz (вирішує складання процесу, а не ключ).</param>
    /// <param name="servesEdits">Чи обслуговує процес зріз і <c>PATCH</c> (Api); <c>false</c> — прогріву AN-194 немає.</param>
    public static EditPathWarmupOptions Read(IConfiguration configuration, bool warmQuartz, bool servesEdits = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return new EditPathWarmupOptions(
            EditPathWarmer.ReadEnabled(configuration),
            EditPathWarmer.ReadMaxVersions(configuration),
            warmQuartz,
            servesEdits && FirstEditWarmer.ReadEnabled(configuration),
            servesEdits && DocumentOpenWarmer.ReadEnabled(configuration));
    }
}

/// <summary>
/// AN-190: запускає <see cref="EditPathWarmer"/> один раз у фоні після старту процесу (Api — завжди; дочірній воркер
/// перерахунку — бо в режимі <c>Executor = Worker</c> задачу виконує саме він).
/// </summary>
/// <remarks>
/// ⚠ Не блокує ні старт, ні готовність: робота йде після <c>ApplicationStarted</c> окремою задачею, будь-який збій
/// лише в журнал (прогрів — оптимізація, не вимога), зупинка хоста скасовує прохід і дочікується його.
/// Вимикається <see cref="EditPathWarmer.EnabledKey"/> = <c>false</c> (тестові фабрики).
/// AN-194: у процесі Api після метаданих той самий прохід гріє перше читання зрізу й перший <c>PATCH</c>
/// (<see cref="FirstEditWarmer"/>, ключ <see cref="FirstEditWarmer.EnabledKey"/>); служба стартує, якщо ввімкнено хоч один.
/// <para>
/// ⚠ Типово УВІМКНЕНО — судження: прогрів обмежений (<see cref="EditPathWarmer.MaxVersionsKey"/>), читає лише
/// метадані шаблону, які перша правка однаково завантажила б, і кладе їх у той самий кеш; виграш (~2–3 с на першій
/// правці після кожного рестарту) отримує користувач, а не адміністратор, який мав би знати про ключ. Так само
/// типово увімкнені <c>Health:WarmupOnStart</c> і <c>Documents:StaleMapWarm:Enabled</c>.
/// </para>
/// </remarks>
/// <param name="scopes">Коренева фабрика scope.</param>
/// <param name="lifetime">Життєвий цикл хоста.</param>
/// <param name="options">Налаштування.</param>
/// <param name="logger">Журнал служби.</param>
/// <param name="warmerLogger">Журнал прогріву.</param>
/// <param name="firstEditLogger">AN-194: журнал прогріву першої правки (<see cref="FirstEditWarmer"/>).</param>
/// <param name="quartz">Фабрика Quartz; береться лише за <see cref="EditPathWarmupOptions.WarmQuartz"/>.</param>
/// <param name="documentOpenLogger">✎ AC-9: журнал прогріву відкриття документа (<see cref="DocumentOpenWarmer"/>).</param>
public sealed partial class EditPathWarmupService(
    IServiceScopeFactory scopes,
    IHostApplicationLifetime lifetime,
    EditPathWarmupOptions options,
    ILogger<EditPathWarmupService> logger,
    ILogger<EditPathWarmer> warmerLogger,
    ILogger<FirstEditWarmer>? firstEditLogger = null,
    ISchedulerFactory? quartz = null,
    ILogger<DocumentOpenWarmer>? documentOpenLogger = null) : IHostedService
{
    private CancellationTokenSource? stop;
    private Task? run;

    /// <summary>Завершення фонового проходу (для тестів); <c>null</c> — прохід не запускався.</summary>
    public Task? Completion => run;

    /// <summary>Фабрика прогріву; тести підміняють джерело версій, застосунок бере типову.</summary>
    public Func<IServiceScopeFactory, ILogger<EditPathWarmer>, EditPathWarmer> CreateWarmer { get; init; }
        = (factory, log) => new EditPathWarmer(factory, log);

    /// <summary>AN-194: фабрика прогріву першої правки; тести підміняють кроки, застосунок бере типову.</summary>
    public Func<IServiceScopeFactory, FirstEditWarmer> CreateFirstEditWarmer { get; init; }
        = factory => new FirstEditWarmer(factory, firstEditLogger ?? NullLogger<FirstEditWarmer>.Instance);

    /// <summary>✎ AC-9: фабрика прогріву відкриття документа; тести підміняють кроки, застосунок бере типову.</summary>
    public Func<IServiceScopeFactory, DocumentOpenWarmer> CreateDocumentOpenWarmer { get; init; }
        = factory => new DocumentOpenWarmer(factory, documentOpenLogger ?? NullLogger<DocumentOpenWarmer>.Instance);

    /// <summary>✎ b25: прогрів графа залежностей; тести підміняють. Лише читання, не кидає нічого, крім скасування.</summary>
    public Func<IServiceScopeFactory, CancellationToken, Task> WarmGraph { get; init; }
        = (factory, ct) => WarmDependencyGraphAsync(factory, logger, ct);

    private static async Task WarmDependencyGraphAsync(
        IServiceScopeFactory factory, ILogger<EditPathWarmupService> log, CancellationToken ct)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var scope = factory.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                // Процес без графа (складання тестів) — нічого гріти.
                if (scope.ServiceProvider.GetService<IDependencyGraphProvider>() is { } graph)
                {
                    _ = await graph.GetAsync(ct).ConfigureAwait(false);
                    LogGraphWarmed(log, timer.ElapsedMilliseconds);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogGraphFailed(log, ex.GetType().Name);
        }
    }

    /// <summary>Реєструє службу і її налаштування.</summary>
    /// <param name="services">Колекція сервісів.</param>
    /// <param name="configuration">Конфігурація процесу.</param>
    /// <param name="warmQuartz">Чи виконує Quartz цього процесу разові задачі.</param>
    /// <param name="servesEdits">AN-194: процес обслуговує зріз і <c>PATCH</c> (Api).</param>
    public static void Register(IServiceCollection services, IConfiguration configuration, bool warmQuartz, bool servesEdits = false)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(EditPathWarmupOptions.Read(configuration, warmQuartz, servesEdits));
        services.AddHostedService<EditPathWarmupService>();
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled && !options.WarmFirstEdit && !options.WarmDocumentOpen)
        {
            return Task.CompletedTask;
        }

        _ = lifetime.ApplicationStarted.Register(() =>
        {
            stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            run = Task.Run(() => RunAsync(stop.Token));
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (stop is null || run is null)
        {
            return;
        }

        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await run.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Зупинка хоста: прохід завершується сам.
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            // ✎ AC-9: перше відкриття документа (проблеми й стан розрахунку) — ПЕРШИМ: прохід займає ~1 с, а прогрів
            // шляху правки нижче — 15–30 с на великій базі; документ відкривають раніше, ніж правлять.
            if (options.WarmDocumentOpen)
            {
                _ = await CreateDocumentOpenWarmer(scopes).WarmAsync(ct).ConfigureAwait(false);
            }

            // ✎ b25: граф залежностей документів (перша збірка на Land — секунди: розбір формул і скриптів) — ПОРУЧ із рештою,
            // нічого не відсуває: перша панель проблем, правка джерела чи перерахунок чекали б саме його.
            var graph = options.Enabled ? WarmGraph(scopes, ct) : Task.CompletedTask;

            IReadOnlyList<int> versions = [];
            var warmer = options.Enabled ? CreateWarmer(scopes, warmerLogger) : null;
            if (warmer is not null)
            {
                versions = (await warmer
                    .WarmAsync(options.MaxVersions, options.WarmQuartz ? quartz : null, ct)
                    .ConfigureAwait(false)).WarmedVersions;
            }

            // AN-194: після метаданих — шлях зрізу й запису (EF-запити, JIT); версії — ті, що щойно прогріто.
            if (options.WarmFirstEdit)
            {
                _ = await CreateFirstEditWarmer(scopes).WarmAsync(versions, ct).ConfigureAwait(false);
            }

            // B53: версії шкали проєктів (межі читання) — ОСТАННІМИ: до ~60 с бюджету не відсувають прогріву першої
            // правки й перегляду прив'язки; етап незалежний від того, чи вдався перелік версій відкритих періодів.
            if (warmer is not null)
            {
                _ = await warmer.WarmReadScopeVersionsAsync(options.MaxVersions, versions, ct).ConfigureAwait(false);
            }

            await graph.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Зупинка хоста посеред прогріву — не збій.
        }
        catch (Exception ex)
        {
            LogWarmupFailed(logger, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Прогрів графа залежностей: {ElapsedMs} мс.")]
    private static partial void LogGraphWarmed(ILogger logger, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Прогрів графа залежностей не вдався ({ExceptionType}); перший споживач збудує його сам.")]
    private static partial void LogGraphFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Прогрів шляху правки не вдався ({ExceptionType}).")]
    private static partial void LogWarmupFailed(ILogger logger, string exceptionType);
}

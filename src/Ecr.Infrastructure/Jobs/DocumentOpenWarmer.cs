using System.Diagnostics;
using Ecr.Application.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ AC-9: прогрів ПЕРШОГО відкриття документа після старту процесу Api — запити, яких не покривають
/// <see cref="EditPathWarmer"/> (метадані шаблону) і <see cref="FirstEditWarmer"/> (зріз і <c>PATCH</c>): проблеми
/// розрахунку (<c>GET …/calculation-issues</c> — найповільніший запит холодного відкриття, 1,2 с), стан розрахунку
/// (<c>GET …/calc-status</c>), і JIT коду їхніх обробників і порівнянь.
/// </summary>
/// <remarks>
/// ⛔ Ті самі межі, що в <see cref="FirstEditWarmer"/>: <b>жодного значення комірки й жодного рішення доступу</b> —
/// кожен порт кличеться з ідентифікаторами, яких не буває (<see cref="FirstEditWarmer.NoId"/>): EF компілює й виконує
/// запит (кеш — за формою виразу, не за значеннями), рядків немає. Лише читання. Кожен крок — окремо, у власному scope;
/// збій кроку — у лічильник і журнал, далі наступний; скасування — зупинкою хоста.
/// </remarks>
public sealed partial class DocumentOpenWarmer(IServiceScopeFactory scopes, ILogger<DocumentOpenWarmer> logger)
{
    /// <summary>Ключ вмикання прогріву (типово <c>true</c>).</summary>
    public const string EnabledKey = "Startup:WarmDocumentOpen";

    /// <summary>Чи увімкнено прогрів (<see cref="EnabledKey"/>, типово <c>true</c>).</summary>
    /// <param name="configuration">Конфігурація процесу.</param>
    public static bool ReadEnabled(IConfiguration configuration)
        => configuration.GetValue(EnabledKey, defaultValue: true);

    private const int NoId = FirstEditWarmer.NoId;

    private static readonly int NoPeriod = FirstEditWarmer.NoPeriod.Value;

    /// <summary>Кроки прогріву: ім'я → дія над провайдером scope. Тести підміняють.</summary>
    public IReadOnlyList<(string Name, Func<IServiceProvider, CancellationToken, Task> Run)> Steps { get; init; }
        = DefaultSteps;

    /// <summary>Типові кроки — порти відкриття документа з ідентифікаторами, яких не буває.</summary>
    public static IReadOnlyList<(string Name, Func<IServiceProvider, CancellationToken, Task> Run)> DefaultSteps { get; } =
    [
        ("calculationIssues", WarmCalculationIssuesAsync),
        ("calcStatus", WarmCalcStatusAsync),
    ];

    /// <summary>Один прохід прогріву. Не кидає нічого, крім скасування.</summary>
    /// <param name="ct">Скасування (зупинка хоста).</param>
    /// <returns>Підсумок проходу.</returns>
    /// <exception cref="OperationCanceledException">Прогрів скасовано.</exception>
    public async Task<DocumentOpenWarmResult> WarmAsync(CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        var done = new List<string>();
        var failed = new List<string>();
        foreach (var (name, run) in Steps)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var scope = scopes.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    await run(scope.ServiceProvider, ct).ConfigureAwait(false);
                }

                done.Add(name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed.Add(name);
                LogStepFailed(logger, name, ex.GetType().Name);
            }
        }

        var result = new DocumentOpenWarmResult(done, failed, total.ElapsedMilliseconds);
        LogWarmed(logger, done.Count, failed.Count, result.ElapsedMs);
        return result;
    }

    private static async Task WarmCalculationIssuesAsync(IServiceProvider sp, CancellationToken ct)
    {
        _ = await sp.GetRequiredService<ICalculationIssueStore>().ListAsync(NoId, NoPeriod, null, ct).ConfigureAwait(false);

        if (sp.GetService<IFormulaErrorStore>() is { } formulaErrors)
        {
            _ = await formulaErrors.ListAsync(NoId, NoPeriod, null, ct).ConfigureAwait(false);
        }

        if (sp.GetService<ISourceIssueReader>() is { } sourceIssues)
        {
            _ = await sourceIssues.ListSourceIssuesAsync(NoId, [NoPeriod], ct).ConfigureAwait(false);
        }

        if (sp.GetService<ICalculationTraceReader>() is { } traces)
        {
            _ = await traces.ReadRunProfilesAsync([NoId], ct).ConfigureAwait(false);
        }
    }

    private static async Task WarmCalcStatusAsync(IServiceProvider sp, CancellationToken ct)
    {
        var store = sp.GetRequiredService<IDocumentCalcStatusStore>();
        _ = await store.StaleMonthsAsync(NoId, NoId, NoPeriod, null, ct).ConfigureAwait(false);
        _ = await store.ActiveAsync(NoId, ct).ConfigureAwait(false);
        _ = await store.CalculatedAtAsync(NoId, NoId, [NoPeriod], ct).ConfigureAwait(false);
        _ = await store.LastFailureAsync(NoId, DateTime.UnixEpoch, ct).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Прогрів відкриття документа: кроків {Done}, збоїв {Failed}, усього {ElapsedMs} мс.")]
    private static partial void LogWarmed(ILogger logger, int done, int failed, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Прогрів відкриття документа: крок {Step} не вдався ({ExceptionType}).")]
    private static partial void LogStepFailed(ILogger logger, string step, string exceptionType);
}

/// <summary>Підсумок проходу <see cref="DocumentOpenWarmer"/>.</summary>
/// <param name="Done">Кроки, що пройшли.</param>
/// <param name="Failed">Кроки, що не вдалися (у журналі).</param>
/// <param name="ElapsedMs">Тривалість проходу.</param>
public sealed record DocumentOpenWarmResult(IReadOnlyList<string> Done, IReadOnlyList<string> Failed, long ElapsedMs);

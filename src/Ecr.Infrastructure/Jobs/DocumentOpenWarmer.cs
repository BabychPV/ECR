using System.Diagnostics;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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
        ("calculationIssuesHot", WarmHotDocumentIssuesAsync),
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

    /// <summary>
    /// ✎ b31 (issues-cold-start): ключ вмикання кроку «проблеми найгарячішого документа» (типово <c>true</c>).
    /// </summary>
    public const string HotIssuesEnabledKey = "Startup:WarmIssuesOfHotDocument";

    /// <summary>Скількох перших активних користувачів перебрати в пошуках того, хто має право <c>Document.View</c>.</summary>
    internal const int MaxActorCandidates = 20;

    /// <summary>
    /// ✎ b31: справжній перший виклик панелі проблем на справжніх даних — документ і період із НАЙБІЛЬШИМ числом
    /// проблем розрахунку, рік <c>year=true</c>. Холодна панель після прогріву «порожняками» ще коштувала ~3 с (JIT
    /// узагальнень над кортежами, компіляція EF-запитів, яких без даних не буває); виконана раз на старті, вона робить
    /// перше відкриття користувача таким самим, як наступні. Відповідь відкидається, ніщо не пишеться.
    /// </summary>
    /// <remarks>
    /// ⛔ Це ВИКЛЮЧЕННЯ з правила «жодного рішення доступу» цього класу, і воно вузьке: виконує обробник так само, як
    /// фонова задача виконує його від імені автора (<see cref="JobActorScope"/>); автор — перший активний користувач,
    /// якому профіль дає <c>Document.View</c> (службовий запис інтеграції пропускається). Результат нікуди не віддається,
    /// тож права не обходяться й нічого не витікає; кеші, які наповнюються, — метадані й профіль, ті самі, що наповнив би
    /// перший запит. Немає проблем, користувача чи права — крок нічого не робить. Вимикається <see cref="HotIssuesEnabledKey"/>.
    /// </remarks>
    private static async Task WarmHotDocumentIssuesAsync(IServiceProvider sp, CancellationToken ct)
    {
        if (sp.GetService<IConfiguration>() is { } configuration && !configuration.GetValue(HotIssuesEnabledKey, defaultValue: true))
        {
            return;
        }

        var db = sp.GetRequiredService<EcrDbContext>();
        var hot = await db.CalculationIssues.AsNoTracking()
            .GroupBy(i => new { i.DocumentId, i.PeriodKey })
            .Select(g => new { g.Key.DocumentId, g.Key.PeriodKey, Rows = g.Count() })
            .OrderByDescending(x => x.Rows)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (hot is null)
        {
            return;
        }

        var candidates = await db.Users.AsNoTracking()
            .Where(u => u.IsActive)
            .OrderBy(u => u.Id)
            .Select(u => new { u.Id, u.UserName })
            .Take(MaxActorCandidates)
            .ToListAsync(ct).ConfigureAwait(false);
        var access = sp.GetRequiredService<IAccessDecisionService>();
        var factory = sp.GetRequiredService<IServiceScopeFactory>();
        foreach (var candidate in candidates.Where(c => !User.IsServiceAccountName(c.UserName)))
        {
            var profile = await access.BuildProfileAsync(candidate.Id, ct).ConfigureAwait(false);
            if (!profile.Permissions.Contains(GetCalculationIssuesHandler.Permission))
            {
                continue;
            }

            var scope = factory.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var actor = scope.ServiceProvider.GetService<JobActorScope>();
                if (actor is null)
                {
                    return;
                }

                using var author = actor.Enter(new JobActor(candidate.Id, candidate.UserName, "en", [], "warmup-issues"));
                try
                {
                    _ = await scope.ServiceProvider.GetRequiredService<GetCalculationIssuesHandler>()
                        .HandleAsync(hot.DocumentId, hot.PeriodKey, null, ct, year: true).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is Ecr.Application.Errors.EcrException)
                {
                    // Документ цьому читачеві не видно (404/403) — наступний кандидат.
                }
            }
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

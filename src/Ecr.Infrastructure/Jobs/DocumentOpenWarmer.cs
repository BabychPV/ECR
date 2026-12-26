using System.Diagnostics;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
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
        ("documentOpenHot", WarmHotDocumentOpenAsync),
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

        // ✎ perf-doc93: початок і кожен крок — у журнал (live b61: прогін ішов 43 с, а в журналі був лише підсумок, і тестер
        // вирішив, що прогріву не було; без часу кроків не видно, який із них конкурує з першими користувачами).
        LogStarted(logger, Steps.Count);
        foreach (var (name, run) in Steps)
        {
            ct.ThrowIfCancellationRequested();
            var step = Stopwatch.StartNew();
            try
            {
                var scope = scopes.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    // ✎ perf-doc93: крок прогріву не стартує, поки виконуються запити користувачів (≤ UserYieldMax).
                    if (scope.ServiceProvider.GetService<UserRequestActivity>() is { } activity)
                    {
                        await activity.WaitQuietAsync(UserYieldMax, ct).ConfigureAwait(false);
                    }

                    await run(scope.ServiceProvider, ct).ConfigureAwait(false);
                }

                done.Add(name);
                LogStep(logger, name, step.ElapsedMilliseconds);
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

    /// <summary>Скільки таблиць першого аркуша гарячого документа гріти справжнім зрізом.</summary>
    internal const int MaxWarmSlices = 3;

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
    private static Task WarmHotDocumentIssuesAsync(IServiceProvider sp, CancellationToken ct)
        => RunAsHotReaderAsync(
            sp,
            (scope, documentId, periodKey, token) => scope.GetRequiredService<GetCalculationIssuesHandler>()
                .HandleAsync(documentId, periodKey, null, token, year: true),
            ct);

    /// <summary>
    /// ✎ perf-doc-cold-open (A-14, AC-1): ключ вмикання кроку «відкриття найгарячішого документа» (типово <c>true</c>).
    /// </summary>
    public const string HotOpenEnabledKey = "Startup:WarmHotDocumentOpen";

    /// <summary>
    /// ✎ perf-doc-cold-open: решта читань, якими клієнт відкриває документ (картка, таблиці й стан заповненості, шапка, останній
    /// результат перевірки, прогін розрахунку, стан розрахунку, історія погодження, ціль подання) — ті самі обробники, що
    /// викликають контролери, на тому самому «гарячому» документі й від імені того самого читача, що й крок проблем.
    /// </summary>
    /// <remarks>
    /// Перше відкриття після старту коштувало ~3,4 с / 21 запит проти 0,9–1,0 с теплого (live 06.12): кожен із цих запитів
    /// уперше компілює EF-запит і план SQL Server, а відбитки/кеші метаданих наповнюються лише першим читанням. Крок робить
    /// це раз на старті, ПІСЛЯ проблем розрахунку, і відкидає відповіді; нічого не пишеться. ⛔ Межі ті самі, що в
    /// <see cref="WarmHotDocumentIssuesAsync"/>: права не обходяться (читач має <c>Document.View</c>, документ йому видно),
    /// відмова доступу чи 404 — просто пропуск виклику. Вимикається <see cref="HotOpenEnabledKey"/>.
    /// </remarks>
    private static async Task WarmHotDocumentOpenAsync(IServiceProvider sp, CancellationToken ct)
    {
        if (sp.GetService<IConfiguration>() is { } configuration
            && (!configuration.GetValue(HotIssuesEnabledKey, defaultValue: true)
                || !configuration.GetValue(HotOpenEnabledKey, defaultValue: true)))
        {
            return;
        }

        await RunAsHotReaderAsync(
            sp,
            async (scope, documentId, periodKey, token) =>
            {
                var plan = await HotOpenPlanAsync(scope, documentId, periodKey, token).ConfigureAwait(false);
                var log = scope.GetService<ILogger<DocumentOpenWarmer>>();
                var activity = scope.GetService<UserRequestActivity>();
                foreach (var (name, call) in HotOpenCalls(scope, documentId, periodKey, plan, token))
                {
                    // ✎ perf-doc93: користувач першим — виклик прогріву чекає, доки його запити виконуються (≤ UserYieldMax).
                    if (activity is not null)
                    {
                        await activity.WaitQuietAsync(UserYieldMax, token).ConfigureAwait(false);
                    }

                    var watch = Stopwatch.StartNew();
                    await Guarded(call).ConfigureAwait(false);
                    if (log is not null && watch.ElapsedMilliseconds >= SlowCallMs)
                    {
                        LogSlowCall(log, name, documentId, watch.ElapsedMilliseconds);
                    }
                }
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Що гріти в гарячому документі: оригінальні аркуші, таблиці першого аркуша за місяцем, проєкт, читач.</summary>
    internal sealed record HotOpenPlan(IReadOnlyList<int> SheetDefIds, IReadOnlyList<long> FirstSheetInstanceIds, int? ProjectId, int? UserId);

    private static async Task<HotOpenPlan> HotOpenPlanAsync(IServiceProvider scope, long documentId, int periodKey, CancellationToken token)
    {
        var db = scope.GetRequiredService<EcrDbContext>();
        var sheetDefIds = await db.DocumentSheets.AsNoTracking()
            .Where(x => x.DocumentId == documentId && x.CopyOfId == null)
            .OrderBy(x => x.Id)
            .Select(x => x.SheetDefId)
            .Take(GetSubmissionTargetHandler.MaxSheetsPerBatch)
            .ToListAsync(token).ConfigureAwait(false);
        IReadOnlyList<long> instanceIds = [];
        if (sheetDefIds.Count > 0)
        {
            var firstSheet = sheetDefIds[0];
            instanceIds = await db.TableInstances.AsNoTracking()
                .Where(t => t.DocumentId == documentId && t.SheetCopyId == null && t.PeriodKeyValue == periodKey)
                .Join(db.TableDefs.AsNoTracking().Where(d => d.SheetDefId == firstSheet), t => t.TableDefId, d => d.Id, (t, d) => new { t.Id, d.Ordinal })
                .OrderBy(x => x.Ordinal)
                .Select(x => x.Id)
                .Take(MaxWarmSlices)
                .ToListAsync(token).ConfigureAwait(false);
        }

        var projectId = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(token).ConfigureAwait(false);
        return new HotOpenPlan(sheetDefIds, instanceIds, projectId, scope.GetService<ICurrentUser>()?.UserId);
    }

    /// <summary>
    /// Іменовані читання відкриття гарячого документа в тому порядку, у якому їх кличе сторінка документа. Кожне — окремий виклик
    /// обробника; відповіді відкидаються. ✎ perf phase 2: додано пакет цілей подання по всіх аркушах (<c>submissionTargets</c>),
    /// зрізи зі СПРАВЖНІМИ рядками таблиць першого аркуша (<c>slice:&lt;id&gt;</c>, не порожній NoId-зріз FirstEditWarmer) і
    /// зведення переліку документів за місяцем (<c>summary.project</c>, <c>summary.all</c>) — інакше першим їх платить користувач
    /// (JIT, плани SQL, буферний пул). Обробника в scope немає — його виклики пропускаються.
    /// </summary>
    internal static IReadOnlyList<(string Name, Func<Task> Call)> HotOpenCalls(
        IServiceProvider scope, long documentId, int periodKey, HotOpenPlan plan, CancellationToken token)
    {
        var key = Ecr.Domain.ValueObjects.PeriodKey.Parse(periodKey);
        var calls = new List<(string, Func<Task>)>();
        if (scope.GetService<GetDocumentHandler>() is { } document)
        {
            calls.Add(("document", () => document.HandleAsync(documentId, periodKey, includeStepApprovers: true, token)));
        }

        if (scope.GetService<GetDocumentTablesHandler>() is { } tables)
        {
            calls.Add(("tables", () => tables.HandleAsync(documentId, periodKey, token)));
        }

        if (scope.GetService<GetTableStatusHandler>() is { } status)
        {
            calls.Add(("tableStatus", () => status.HandleAsync(documentId, periodKey, token)));
        }

        if (scope.GetService<GetDocumentHeaderHandler>() is { } header)
        {
            calls.Add(("header", () => header.HandleAsync(documentId, token)));
        }

        if (scope.GetService<GetCalculationRunStatusHandler>() is { } runStatus)
        {
            calls.Add(("runStatus", () => runStatus.HandleAsync(documentId, periodKey, token)));
        }

        if (scope.GetService<GetValidationResultHandler>() is { } validation)
        {
            calls.Add(("validation", () => validation.ReadAsync(documentId, key, token)));
            calls.Add(("validation.year", () => validation.ReadYearAsync(documentId, key, token)));
        }

        if (scope.GetService<GetWorkflowHistoryHandler>() is { } history)
        {
            calls.Add(("history", () => history.HandleAsync(documentId, periodKey, token)));
            calls.Add(("history.year", () => history.HandleAsync(documentId, periodKey, token, null, year: true)));
        }

        if (scope.GetService<GetDocumentCalcStatusHandler>() is { } calcStatus)
        {
            calls.Add(("calcStatus", () => calcStatus.HandleAsync(documentId, periodKey, token)));
        }

        if (plan.SheetDefIds.Count > 0 && scope.GetService<GetSubmissionTargetHandler>() is { } target)
        {
            var first = plan.SheetDefIds[0];
            calls.Add(("submissionTarget", () => target.HandleAsync(documentId, first, periodKey, token)));
            var refs = plan.SheetDefIds.Select(id => new SubmissionSheetRef(id, null)).ToList();
            calls.Add(("submissionTargets", () => target.HandleManyAsync(documentId, periodKey, refs, token)));
        }

        if (plan.UserId is { } userId && scope.GetService<GetTableSliceHandler>() is { } slice)
        {
            var access = scope.GetRequiredService<IAccessDecisionService>();
            Task<AccessProfile>? profile = null;
            foreach (var instanceId in plan.FirstSheetInstanceIds)
            {
                calls.Add(($"slice:{instanceId}", async () =>
                {
                    profile ??= access.BuildProfileAsync(userId, token);
                    _ = await slice.HandleAsync(documentId, instanceId, await profile.ConfigureAwait(false), "en", token).ConfigureAwait(false);
                }));
            }
        }

        if (scope.GetService<GetDocumentListSummaryHandler>() is { } summary)
        {
            if (plan.ProjectId is { } projectId)
            {
                calls.Add(("summary.project", () => summary.HandleAsync(projectId, periodKey, null, token)));
            }

            calls.Add(("summary.all", () => summary.HandleAsync(null, periodKey, null, token)));

            // ✎ perf-doc93: стартова сторінка — перелік документів за РІК (`?year=`), зі своїм зведенням; місячне зведення вище
            // його запитів не гріє (copy b61: перший перелік 1,9 с + зведення 1,2 с проти 0,16 + 0,56 с теплих).
            calls.Add(("summary.year", () => summary.HandleAsync(null, null, key.Year, token)));
        }

        if (scope.GetService<ListDocumentsHandler>() is { } list)
        {
            calls.Add(("list.year", () => list.HandleAsync(
                null, null, null, false, null, null, null, null, null, null, null, key.Year, null, null, new Ecr.Application.Common.CursorRequest(), token)));
        }

        return calls;
    }

    /// <summary>Виклик, чия відмова доступу чи «не знайдено» (<see cref="Ecr.Application.Errors.EcrException"/>) — не збій прогріву.</summary>
    private static async Task Guarded(Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (Ecr.Application.Errors.EcrException)
        {
            // Документ чи розділ цьому читачеві не видно — решта викликів усе одно гріє спільний код.
        }
    }

    /// <summary>
    /// Виконує <paramref name="action"/> над документом і періодом із НАЙБІЛЬШИМ числом проблем розрахунку від імені першого
    /// активного користувача, якому профіль дає <c>Document.View</c> (службовий запис пропускається); документ цьому читачеві не
    /// видно — наступний кандидат. Немає проблем, користувача чи права — нічого не робить.
    /// </summary>
    private static async Task RunAsHotReaderAsync(
        IServiceProvider sp,
        Func<IServiceProvider, long, int, CancellationToken, Task> action,
        CancellationToken ct)
    {
        if (sp.GetService<IConfiguration>() is { } configuration && !configuration.GetValue(HotIssuesEnabledKey, defaultValue: true))
        {
            return;
        }

        var db = sp.GetRequiredService<EcrDbContext>();
        var hot = await db.CalculationIssues.AsNoTracking()
            .Where(i => i.DocumentId != null)
            .GroupBy(i => new { DocumentId = i.DocumentId!.Value, i.PeriodKey })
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
                    await action(scope.ServiceProvider, hot.DocumentId, hot.PeriodKey, ct).ConfigureAwait(false);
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
        _ = await store.ActiveAsync(NoId, NoPeriod / 100, ct).ConfigureAwait(false);
        _ = await store.CalculatedAtAsync(NoId, NoId, [NoPeriod], ct).ConfigureAwait(false);
        _ = await store.LastFailuresAsync(NoId, DateTime.UnixEpoch, ct).ConfigureAwait(false);
        if (sp.GetService<ISourceCascadePendingGate>() is { } gate)
        {
            _ = await gate.GetPendingReasonAsync(NoId, NoPeriod, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Виклик гарячого відкриття, довший за цей поріг, пишеться в журнал окремим рядком.</summary>
    internal const long SlowCallMs = 1000;

    /// <summary>✎ perf-doc93: найдовше очікування тиші перед кроком чи викликом прогріву (далі прогрів іде однаково).</summary>
    internal static readonly TimeSpan UserYieldMax = TimeSpan.FromSeconds(2);

    [LoggerMessage(Level = LogLevel.Information, Message = "Document open warmup: call {Call} of document {DocumentId} - {ElapsedMs} ms.")]
    private static partial void LogSlowCall(ILogger logger, string call, long documentId, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Document open warmup: start, steps {Steps}.")]
    private static partial void LogStarted(ILogger logger, int steps);

    [LoggerMessage(Level = LogLevel.Information, Message = "Document open warmup: step {Step} - {ElapsedMs} ms.")]
    private static partial void LogStep(ILogger logger, string step, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Document open warmup: steps {Done}, failures {Failed}, total {ElapsedMs} ms.")]
    private static partial void LogWarmed(ILogger logger, int done, int failed, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Document open warmup: step {Step} failed ({ExceptionType}).")]
    private static partial void LogStepFailed(ILogger logger, string step, string exceptionType);
}

/// <summary>Підсумок проходу <see cref="DocumentOpenWarmer"/>.</summary>
/// <param name="Done">Кроки, що пройшли.</param>
/// <param name="Failed">Кроки, що не вдалися (у журналі).</param>
/// <param name="ElapsedMs">Тривалість проходу.</param>
public sealed record DocumentOpenWarmResult(IReadOnlyList<string> Done, IReadOnlyList<string> Failed, long ElapsedMs);

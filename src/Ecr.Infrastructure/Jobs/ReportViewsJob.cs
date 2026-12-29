// src/Ecr.Infrastructure/Jobs/ReportViewsJob.cs
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ P-4b (D-479): перегенерація вʼюх SSRS <c>rpt.v_*</c> шаблону у фоні після публікації його версії —
/// тим самим <see cref="IReportViewGenerator"/> (ті самі процедури), що доти кликала публікація в HTTP-запиті.
/// </summary>
/// <remarks>
/// ⛔ P-4b P2 (F13 на великому бекапі: 25 версій — 42 хв, ~4 хв на версію, і злитий повтор стартував одразу): задача НЕ бере
/// всіх версій шаблону. <c>_vN</c> будуються лише для версій, що чекають (<see cref="IReportViewStatus.DrainWaitingVersions"/> —
/// набір наповнює публікація і він переживає злиття: payload, який злиття замінило, не губить своєї версії) і версії з
/// payload; лише ті з них, що ще Published/Deprecated у цьому шаблоні. Набір порожній (рестарт застосунку, старий payload) —
/// лише поточна Published версія. Стабільні вʼюхи шаблону (процедура з версією перебудовує їх для всього шаблону) — ОДИН
/// раз наприкінці прогону, а не на кожну версію.
/// ⚠ Блоку версії задача не бере й нічого не пише в <c>cfg.*</c>: публікація, правка чернетки чи друга публікація
/// того самого шаблону під час прогону не чекають на неї.
/// ⚠ Збій видно двічі: генератор фіксує причину для картки <c>reportviews</c> (<see cref="IReportViewStatus"/>), а
/// задача кидає далі — у черзі вона <c>Failed</c> з причиною, і її можна повторити («Restart»): забрані версії
/// повертаються в набір, тож повтор збудує їх знову. Картка «оновлюються» знімається в будь-якому разі
/// (<see cref="IReportViewStatus.Settled"/>) — якщо за прогін не з'явилась новіша позначка (тоді чекає злитий повтор,
/// і знімає вже він).
/// ✎ RDS (звітні набори, docs/design/report-datasets/PLAN.md): після стабільних вʼюх — вʼюхи наборів <c>rpt.ds_*</c>
/// (<see cref="IReportDatasetViewGenerator"/>, усі діючі набори). Набір читає стабільні вʼюхи, і нова версія шаблону
/// може змінити тип колонки джерела (тоді гілка набору дістає <c>TRY_CAST</c>) або повернути таблицю, якої бракувало
/// (набір зі станом «Kept» збирається). Набір без змін процедура лише порівнює текстом — DDL немає.
/// </remarks>
public sealed partial class ReportViewsJob(
    EcrDbContext db,
    IReportViewGenerator generator,
    IReportViewStatus? status = null,
    IReportDatasetViewGenerator? datasets = null,
    ILogger<ReportViewsJob>? logger = null,
    Application.Calculations.Subjects.CalcSubjectViewRefresh? calcSubjectViews = null) : IReportViewsJob
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var task = Parse(payload);

        // ✎ P-4b P3: усі шаблони (старт застосунку) — одна генерація по всіх, лише якщо входи змінилися, зі стелею команди
        // ReportViewGenerator.AllTemplatesTimeoutSeconds. Позначки «оновлюються» шаблонів не чіпає (ключ — шаблон).
        if (task.AllTemplates)
        {
            await progress.ReportKeyAsync(0, "jobs.reportViews.all", ct).ConfigureAwait(false);
            Exception? datasetsFailed = null;
            var datasetsTried = false;
            var watch = Stopwatch.StartNew();
            // One template held or failed: the views of the others are new all the same, and the data sets read them.
            var failedAll = await TryAsync(() => generator.GenerateAllAsync(onlyIfChanged: true, StableDoneAsync, ct)).ConfigureAwait(false);
            if (!datasetsTried)
            {
                await StableDoneAsync(false).ConfigureAwait(false);
            }

            Took(ReportViewsTarget.All, "versions", watch);

            async Task StableDoneAsync(bool everyTemplateTried)
            {
                datasetsTried = true;
                Took(ReportViewsTarget.All, "stable views", watch);
                await progress.ReportKeyAsync(50, "jobs.reportViews.datasets", ct).ConfigureAwait(false);
                datasetsFailed = await DatasetsAsync(ct).ConfigureAwait(false);
                Took(ReportViewsTarget.All, "data sets", watch);
                if (everyTemplateTried && datasetsFailed is null)
                {
                    await progress.ReportKeyAsync(60, OlderVersionsKey, ct).ConfigureAwait(false);
                }
            }

            NoteSecondFailure(failedAll, datasetsFailed);
            if ((failedAll ?? datasetsFailed) is { } failure)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
            return;
        }

        // ⚠ Покоління позначки і набір версій — ДО запиту версій: публікація, що закомітилась після цього рядка, ставить
        // новіше покоління, свою версію в набір і злитий повтор, тож Settled нижче картку «оновлюються» не зніме, доки повтор
        // (що забере її версію) не відпрацює.
        var generation = status?.PendingGeneration(task.TemplateId) ?? 0;
        var drained = status?.DrainWaitingVersions(task.TemplateId) ?? [];
        var completed = false;
        try
        {
            var versionIds = await VersionsAsync(task, drained, ct).ConfigureAwait(false);

            // ⚠ Збій однієї версії не відміняє решти (одна задовга таблиця не лишає без вʼюх інші версії) і стабільних вʼюх,
            // але перший кидається наприкінці — задача стає Failed, а не тихо Succeeded.
            Exception? first = null;
            var steps = versionIds.Count + 1;
            var target = ReportViewsTarget.Of(task.TemplateId);
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < versionIds.Count; i++)
            {
                var versionId = versionIds[i];
                await progress
                    .ReportKeyAsync(i * 100 / steps, "jobs.reportViews.version", Step(i + 1, versionIds.Count), ct)
                    .ConfigureAwait(false);
                var failed = await TryAsync(() => generator.GenerateVersionViewsAsync(versionId, ct)).ConfigureAwait(false);
                first ??= failed;
                Took(target, $"version {versionId}", watch);
            }

            if (versionIds.Count > 0)
            {
                await progress
                    .ReportKeyAsync(versionIds.Count * 100 / steps, "jobs.reportViews.stable", ct)
                    .ConfigureAwait(false);
                // Опорна версія — будь-яка версія шаблону (процедура бере її шаблон); найновіша з прогону.
                var failed = await TryAsync(() => generator.GenerateStableViewsAsync(task.TemplateId, versionIds[^1], ct))
                    .ConfigureAwait(false);
                first ??= failed;
                Took(target, "stable views", watch);

                // Набори — і тоді, коли стабільні вʼюхи впали: решта шаблонів ціла, а процедура наборів сама лишає
                // попередню вʼюху там, де джерело не читається.
                // ⚠ Not «first ??= await …»: that skips the call itself once anything has failed.
                var datasetsFailed = await DatasetsAsync(ct).ConfigureAwait(false);
                NoteSecondFailure(first, datasetsFailed);
                first ??= datasetsFailed;
                Took(target, "data sets", watch);

                // What reports read is new now; the views of other single versions come last (F336). This message says so to rpt.fn_ReportViewRebuilds.
                if (failed is null && datasetsFailed is null)
                {
                    await progress.ReportKeyAsync(95, OlderVersionsKey, ct).ConfigureAwait(false);
                }

                IReadOnlyList<int> others = [];
                var unknown = await TryAsync(async () => others = await generator.OtherVersionsAsync(versionIds, ct).ConfigureAwait(false))
                    .ConfigureAwait(false);
                first ??= unknown;
                foreach (var other in others)
                {
                    var behind = await TryAsync(() => generator.GenerateVersionViewsAsync(other, ct)).ConfigureAwait(false);
                    first ??= behind;
                    Took(target, $"version {other}", watch);
                }
            }

            if (first is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            }

            await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            if (!completed && drained.Count > 0)
            {
                status?.RequeueWaitingVersions(task.TemplateId, drained);
            }

            status?.Settled(task.TemplateId, generation);
        }
    }

    /// <summary>The views that reports and data sets read are done, those of single versions are left; <c>rpt.fn_ReportViewRebuilds</c> looks for it.</summary>
    public const string OlderVersionsKey = "jobs.reportViews.older";

    /// <summary>One line for each step with its time; the watch starts again.</summary>
    private void Took(string target, string step, Stopwatch watch)
    {
        if (logger is not null)
        {
            LogStep(logger, target, step, watch.Elapsed.TotalSeconds);
        }

        watch.Restart();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "ReportViewsJob: {Target}: {Step} took {Seconds:F1} s.")]
    private static partial void LogStep(ILogger logger, string target, string step, double seconds);

    private static Dictionary<string, string> Step(int step, int steps) => new(StringComparer.Ordinal)
    {
        ["step"] = step.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["steps"] = steps.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Версії прогону: (набір, що чекав) ∪ (версія з payload), лише Published/Deprecated цього шаблону — ті самі статуси, що
    /// бере процедура (05-rpt-views.sql: Status IN (1, 2), «застаріла версія вʼюх НЕ втрачає»); порожньо — поточна Published.
    /// </summary>
    private async Task<List<int>> VersionsAsync(ReportViewsTask task, IReadOnlyList<int> drained, CancellationToken ct)
    {
        var wanted = new HashSet<int>(drained);
        if (task.TemplateVersionId is { } fromPayload)
        {
            wanted.Add(fromPayload);
        }

        var live = db.TemplateVersions
            .AsNoTracking()
            .Where(v => v.TemplateId == task.TemplateId
                && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated));

        if (wanted.Count > 0)
        {
            var ids = wanted.ToList();
            var found = await live
                .Where(v => ids.Contains(v.Id))
                .OrderBy(v => v.Id)
                .Select(v => v.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (found.Count > 0)
            {
                return found;
            }
        }

        // ⚠ Нічого не чекало (рестарт застосунку стер набір у памʼяті, payload без версії) — лише поточна опублікована, а
        // НЕ всі версії: вʼюхи старих версій уже є (процедура ідемпотентна, але кожна версія коштує хвилини).
        return await live
            .Where(v => v.Status == TemplateVersionStatus.Published)
            .OrderByDescending(v => v.Id)
            .Select(v => v.Id)
            .Take(1)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Вʼюхи звітних наборів. Процедура на набір не кидає: набір, що не зібрався, лишається з попередньою вʼюхою і йде в
    /// журнал попередженням (його бачить і редактор набору — перевірка опису називає ту саму причину). Кидає лише збій
    /// самого виклику — він і повертається.
    /// </summary>
    private Task<Exception?> DatasetsAsync(CancellationToken ct)
    {
        if (datasets is null)
        {
            return Task.FromResult<Exception?>(null);
        }

        return TryAsync(async () =>
        {
            // ✎ calc-pi-2b (AC-4): вʼюхи потоків rpt.cs_* — усі (збій лише в журнал, CalcSubjectViewRefresh); набір може їх читати.
            if (calcSubjectViews is not null)
            {
                _ = await calcSubjectViews.RefreshAsync(null, ct).ConfigureAwait(false);
            }

            // Вʼюхи реєстрів, типів дозволів і шапки документа — перед наборами: набір із приєднанням читає їх.
            var registryViews = await datasets.GenerateRegistryViewsAsync(null, ct).ConfigureAwait(false);
            var headerViews = await datasets.GenerateHeaderViewsAsync(null, ct).ConfigureAwait(false);
            var results = registryViews.Concat(headerViews).Concat(await datasets.GenerateAsync(null, ct).ConfigureAwait(false)).ToList();
            if (logger is null)
            {
                return;
            }

            foreach (var result in results.Where(r => !r.IsCurrent))
            {
                LogDatasetNotCurrent(logger, result.ViewName, result.Action, result.Warning);
            }

            foreach (var result in results.Where(r => r.IsCurrent && r.Warning is not null))
            {
                LogViewWarning(logger, result.ViewName, result.Warning);
            }
        });
    }

    /// <summary>The job ends with the first failure; that of the data sets would be lost then.</summary>
    private void NoteSecondFailure(Exception? first, Exception? datasetsFailed)
    {
        if (first is not null && datasetsFailed is not null && logger is not null)
        {
            LogDatasetsFailedToo(logger, datasetsFailed);
        }
    }

    private static async Task<Exception?> TryAsync(Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
            return null;
        }
#pragma warning disable CA1031 // Решта кроків іде далі; перша помилка кидається після них.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return ex;
        }
    }

    /// <summary>Розбирає завдання черги.</summary>
    internal static ReportViewsTask Parse(object? payload)
    {
        if (payload is ReportViewsTask typed)
        {
            return typed;
        }

        var json = payload as string ?? System.Text.Json.JsonSerializer.Serialize(payload);

        var task = System.Text.Json.JsonSerializer.Deserialize<ReportViewsTask>(json, Options);
        return task is { TemplateId: > 0 } || task is { AllTemplates: true }
            ? task
            : throw new InvalidOperationException("View regeneration job cannot be parsed: no template.");
    }

    /// <summary>
    /// ✎ P-4b P3: крок старту «4b» — ставить задачу «усі шаблони, лише змінене» (ціль <see cref="ReportViewsTarget.All"/>,
    /// злиття) замість синхронної генерації в послідовності старту (F13: на великому бекапі вона впала на стелі 300 с, а
    /// картка лишалась Degraded назавжди).
    /// </summary>
    /// <param name="jobs">Планувальник; <c>null</c> — немає (усічений хост) → синхронно, як до P-4b.</param>
    /// <param name="generator">Генератор (лише для шляху без планувальника).</param>
    /// <param name="status">Стан картки <c>reportviews</c>: збій постановки — збій прогону по всіх.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — задачу поставлено.</returns>
    /// <remarks>
    /// ⚠ Збій постановки НЕ переходить у синхронну генерацію (вона й тримала б старт до пів години) — він на картці
    /// (ключ прогону по всіх; знімає його наступний успішний прогін по всіх) і в журналі викликача (виняток не кидається).
    /// Тестам і smoke вʼюхи одразу після старту не потрібні: <c>git grep</c> по tools, tests, e2e — жоден не читає
    /// <c>rpt.v_*</c>, створені стартом (тести інфраструктури кличуть генератор/процедуру самі).
    /// </remarks>
    public static Task<bool> QueueAllOnStartupAsync(
        IBackgroundJobScheduler? jobs, IReportViewGenerator generator, IReportViewStatus? status, CancellationToken ct)
        => QueueAllOnStartupAsync(jobs, generator, status, logger: null, ct);

    /// <summary>Те саме, з журналом: збій постановки — Warning із повним винятком і кореляцією картки.</summary>
    /// <param name="jobs">Планувальник; <c>null</c> — немає (усічений хост) → синхронно, як до P-4b.</param>
    /// <param name="generator">Генератор (лише для шляху без планувальника).</param>
    /// <param name="status">Стан картки <c>reportviews</c>: збій постановки — збій прогону по всіх.</param>
    /// <param name="logger">Журнал старту; <c>null</c> — без запису.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — задачу поставлено.</returns>
    public static async Task<bool> QueueAllOnStartupAsync(
        IBackgroundJobScheduler? jobs, IReportViewGenerator generator, IReportViewStatus? status, ILogger? logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(generator);
        if (jobs is null)
        {
            await generator.GenerateAllAsync(onlyIfChanged: true, ct).ConfigureAwait(false);
            return false;
        }

        try
        {
            await jobs
                .EnqueueCoalescedAsync<IReportViewsJob>(ReportViewsTarget.All, new ReportViewsTask(0, AllTemplates: true), ct)
                .ConfigureAwait(false);
            return true;
        }
#pragma warning disable CA1031 // Найкраще зусилля: вʼюхи потрібні SSRS, а не старту застосунку.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // ⛔ SEC (TIER2, F13 #872 delta P2): картку читає анонімний /health/ready — сирий ex.Message туди не йде
            // (ReportViewQueueFailure); повний виняток — у Warning під тією самою кореляцією (старт — поза запитом).
            var correlation = ReportViewQueueFailure.Correlation(null);
            status?.Failed(ReportViewQueueFailure.Of(null, ex, "Report view regeneration was not queued at startup.", correlation));
            if (logger is not null)
            {
                LogNotQueuedAtStartup(logger, ex, correlation);
            }

            return false;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportViewsJob: перегенерацію вʼюх rpt.* на старті не поставлено; кореляція {CorrelationId}. Повтор — перезапуск або EXEC rpt.usp_GenerateStableViews.")]
    private static partial void LogNotQueuedAtStartup(ILogger logger, Exception exception, string correlationId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportViewsJob: вʼюха звітного набору rpt.{ViewName} не оновлена ({Action}): {Reason}. Вʼюха лишилась попередньою; повтор — EXEC rpt.usp_GenerateDatasetViews.")]
    private static partial void LogDatasetNotCurrent(ILogger logger, string viewName, string action, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ReportViewsJob: the view rpt.{ViewName} is made, with a remark: {Warning}.")]
    private static partial void LogViewWarning(ILogger logger, string viewName, string? warning);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportViewsJob: the views of the data sets (rpt.ds_*) were not made again either; the next run repeats them, or EXEC rpt.usp_GenerateDatasetViews.")]
    private static partial void LogDatasetsFailedToo(ILogger logger, Exception exception);
}

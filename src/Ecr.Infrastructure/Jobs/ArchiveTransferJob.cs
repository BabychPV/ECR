using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Розклад кроків диригента відносно його старту (cron — 03:45, пояс сервера).</summary>
/// <param name="AnnounceLead">Від оголошення до паузи (03:45 → 04:00).</param>
/// <param name="DrainTimeout">Скільки чекати завершення запущених задач після паузи (04:00 → 04:30).</param>
/// <param name="PollInterval">Як часто перевіряти запущені задачі.</param>
/// <param name="Delay">Очікування (тести підміняють на зсув годинника).</param>
public sealed record ArchiveTransferTiming(
    TimeSpan AnnounceLead, TimeSpan DrainTimeout, TimeSpan PollInterval, Func<TimeSpan, CancellationToken, Task> Delay)
{
    /// <summary>Рішення власника П3: 03:45 оголошення, 04:00 пауза, до 04:30 очікування задач.</summary>
    public static ArchiveTransferTiming Default { get; } =
        new(TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(15), Task.Delay);
}

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a, §10.3): нічний диригент перенесення повністю готових років в архів.
/// </summary>
/// <remarks>
/// <para>
/// Послідовність (рішення власника П3; кожен крок — рядок <c>itg.MaintenanceRun</c> з кодом <see cref="Code"/> і рядок
/// журналу служби): план → оголошення (<see cref="MaintenanceWindowState.Announced"/>, лист) → через
/// <see cref="ArchiveTransferTiming.AnnounceLead"/> пауза (<see cref="MaintenanceWindowState.Paused"/>) → очікування
/// запущених задач до <see cref="ArchiveTransferTiming.DrainTimeout"/> (не встигли — «відкладено», лист, нічого не змінено)
/// → повторний план під паузою → <c>arc.usp_ArchiveYear</c> один раз на рік (<see cref="ArchiveYearExecutor"/>) → лист
/// результату → <c>finally</c>: стан вікна видалено ЗАВЖДИ.
/// </para>
/// <para>
/// ⛔ Чужі роки не чіпаються: процедура переносить лише діапазон року-кандидата, а кандидат — рік, де КОЖЕН проєкт
/// заархівований і готовий (<see cref="ArchiveTransferPlanner"/>). Відмова запобіжника процедури (50012/50013/50016/50017 —
/// до будь-якого запису) — це рядок «Refused» і лист, а не виняток: задача не падає, Quartz не повторює її по колу, наступна
/// спроба — наступної ночі. Так само збій процедури («Failed»): дані джерела на місці (процедура не звільняє партицію,
/// поки суми не зійшлися), решта років цієї ночі не переноситься.
/// </para>
/// <para>
/// ✎ P8a (§10.5): під тією ж паузою, ПЕРЕД перенесенням, — повернення років з архіву за чергою <c>itg.ArchiveTransferRequest</c>
/// (<c>arc.usp_RestoreYear</c> на увесь рік, тоді <see cref="ProjectUnarchiving.CompleteRestoreAsync"/>). Рік повернення тієї ж
/// ночі не переноситься; повернутий проєкт <c>Active</c> з вікном ≥ сьогодні + 7 днів, тож і наступні ночі планувальник
/// бачить його рік як <c>NotArchived</c>, доки вікно не закриється знову.
/// </para>
/// <para>
/// ✎ restore-retry: технічний збій повернення (<c>Failed</c>) повторюється автоматично — запит лишається <c>Pending</c> зі
/// спробою + 1 і листом <see cref="ArchiveTransferMail.RestoreRetrying"/>, доки спроб менше за
/// <see cref="ArchiveRestoreRetry.MaxAttempts"/>; решта ТІЄЇ ночі однаково не робиться. Відмова запобіжника (50015) і
/// скасування не повторюються.
/// </para>
/// <para>
/// ✎ restore-tails: ніч із поверненнями оголошується й відкладається листами і тоді, коли переносити нічого
/// (<see cref="ArchiveTransferMail.RestoreAnnounced"/>, <see cref="ArchiveTransferMail.RestoreDeferred"/> — тому, хто просив, і
/// власнику). Вікно повернутого проєкту перевіряється ще раз на момент повернення (<see cref="UnarchiveWindowRecheck"/>, П9).
/// </para>
/// <para>
/// ⚠ Тексти помилок бази — лише в журнал служби; у <c>DetailsJson</c> і листи — номер помилки (V-03 / L2-13).
/// </para>
/// </remarks>
[RunsDuringMaintenance] // сам диригент працює під власною паузою.
public sealed partial class ArchiveTransferJob(
    EcrDbContext db,
    ISqlCapabilities capabilities,
    ArchiveTransferPlanning planning,
    IMaintenanceWindow window,
    IArchiveTransferNotifier notifier,
    IClock clock,
    ILogger<ArchiveTransferJob>? logger = null,
    ArchiveTransferTiming? timing = null,
    ArchiveYearExecutor? executor = null,
    // ✎ P8a: черга повернень з архіву і ядро повернення в роботу; без них (старі тести) — лише перенесення.
    IArchiveRestoreQueue? restores = null,
    ProjectUnarchiving? unarchiving = null,
    ArchiveRestoreExecutor? restoreExecutor = null,
    IArchivedCalculationSnapshot? snapshots = null,
    // ✎ integ-archive-test-trigger: ручний запуск (лише тестові стенди) — стиснутий розклад; без реєстрації — вимкнено.
    ArchiveTransferManualRunOptions? manualRun = null,
    IMonthColumnRouter? months = null) : IBackgroundJob, IArchiveTransferJob
{
    /// <summary>Стан рядка журналу: відкладено до наступної ночі.</summary>
    public const string DeferredStatus = "Deferred";

    /// <summary>Стан рядка журналу: запобіжник процедури відмовив, нічого не змінено.</summary>
    public const string RefusedStatus = "Refused";

    /// <summary>Номери <c>THROW</c> запобіжників <c>arc.usp_ArchiveYear</c>, що спрацьовують ДО будь-якого запису.</summary>
    public static readonly IReadOnlySet<int> GuardErrorNumbers = new HashSet<int> { 50012, 50013, 50016, 50017, 50025, 50026 };

    /// <summary>A live result of an archived month differs from its archive copy: this month waits for a person, the others go on.</summary>
    private const int ArchivedResultsDiffer = 50019;

    private const string RunningState = "Running";

    private static readonly JsonSerializerOptions DetailsOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Задачі, що працюють і на паузі — їх не чекаємо (повні імена типів, як <c>itg.JobProgress.JobCode</c>). ✎ Разом із
    /// маркерами, якими такі задачі ставлять у чергу (<see cref="IArchiveTransferJob"/> — ручний запуск диригента): інакше
    /// диригент, поставлений маркером, чекав би сам на себе до межі й відкладав ніч.
    /// </summary>
    private static readonly string[] ExemptJobCodes = [.. typeof(ArchiveTransferJob).Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IBackgroundJob).IsAssignableFrom(t))
        .Where(MaintenancePause.IsExempt)
        .SelectMany(t => t.GetInterfaces()
            .Where(i => i != typeof(IBackgroundJob) && typeof(IBackgroundJob).IsAssignableFrom(i))
            .Prepend(t))
        .Select(t => t.FullName ?? t.Name)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)];

    private readonly ILogger log = logger ?? NullLogger<ArchiveTransferJob>.Instance;
    /// <summary>Розклад цього виконання: нічний, або стиснутий для ручного запуску (<see cref="ExecuteAsync"/>).</summary>
    private ArchiveTransferTiming steps = timing ?? ArchiveTransferTiming.Default;

    /// <summary>Ручний запуск (лише тестові стенди): кроки журналу позначаються <c>manual: true</c>.</summary>
    private ArchiveTransferRunRequest run = ArchiveTransferRunRequest.Nightly;

    /// <summary>Код задачі в журналі обслуговування.</summary>
    public static string Code => "archive-transfer";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        run = ArchiveTransferRunRequest.Parse(payload);
        if (run.Manual)
        {
            // ⛔ Ручний запуск — лише там, де його ввімкнено конфігурацією; поставлений в обхід ендпоінта — нічого не робить.
            if (manualRun is not { Enabled: true } manual)
            {
                LogManualDisabled(log, ArchiveTransferManualRunOptions.EnabledKey);
                await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
                return;
            }

            // Той самий шлях і те саме очікування (тести підміняють Delay годинником) — стиснуто лише час.
            steps = steps with
            {
                AnnounceLead = manual.AnnounceLead, DrainTimeout = manual.DrainTimeout, PollInterval = manual.PollInterval,
            };
            LogManualRun(log, run.RequestedBy, manual.AnnounceLead, manual.DrainTimeout);
        }

        await RunNightAsync(ct).ConfigureAwait(false);

        // H04: every night, with or without a transfer, and after the pause: small transactions that nobody waits for.
        await RemoveLiveResultsAsync(ct).ConfigureAwait(false);
        await progress.ReportAsync(100, null, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Plan, announcement, pause, returns, transfers.</summary>
    private async Task RunNightAsync(CancellationToken ct)
    {
        var started = clock.UtcNow;
        var plan = await planning.PlanAsync(started, ct).ConfigureAwait(false);
        IReadOnlyList<ArchiveRestoreRequest> pending = restores is null || unarchiving is null
            ? []
            : await restores.ListPendingAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        LogPlan(plan);
        if (plan.Years.Count == 0 && pending.Count == 0)
        {
            if (run.Manual)
            {
                // Ручний запуск без роботи теж лишає слід: тестувальник бачить, що диригент ходив і нічого не знайшов.
                await StepAsync("plan", "Succeeded", new { enabled = plan.Enabled, years = Array.Empty<object>(), restores = Array.Empty<object>() }, ct)
                    .ConfigureAwait(false);
            }

            return;
        }

        await StepAsync(
                "plan", "Succeeded",
                new { enabled = plan.Enabled, years = plan.Years.Select(Describe), restores = pending.Select(DescribeRestore) }, ct)
            .ConfigureAwait(false);

        // ⛔ P8a: рік, який цієї ночі повертають з архіву, не переноситься тієї ж ночі (повернення — першим, під тією ж паузою).
        var restoring = pending.Select(r => r.Year).ToHashSet();
        var candidates = plan.Candidates.Where(c => !restoring.Contains(c.Year)).ToList();
        if (candidates.Count == 0 && pending.Count == 0)
        {
            return;
        }

        var firstYear = pending.Count > 0 ? pending[0].Year : candidates[0].Year;
        var startsAt = started + steps.AnnounceLead;
        var expiresAt = startsAt + MaintenanceWindowSettings.DefaultLifetime;
        try
        {
            await WriteStateAsync(new MaintenanceWindowStatus(MaintenanceWindowState.Announced, firstYear, startsAt, expiresAt), ct)
                .ConfigureAwait(false);
            await StepAsync(
                    "announced", "Succeeded",
                    new { years = candidates.Select(c => c.Year), restores = pending.Select(r => r.Id), startsAtUtc = startsAt }, ct)
                .ConfigureAwait(false);
            LogAnnounced(log, string.Join(", ", candidates.Select(c => c.Year).Concat(pending.Select(r => r.Year))), startsAt);
            foreach (var year in candidates)
            {
                await MailAsync(ArchiveTransferMail.Announced, year, new() { ["startsAt"] = Utc(startsAt) }, ct).ConfigureAwait(false);
            }

            // ✎ restore-tails: і ніч лише з поверненнями оголошується листом — тому, хто просив, і власнику (ролям з керуванням).
            foreach (var request in pending)
            {
                if (await ToldOfHeldArchiveAsync(request.Id, ct).ConfigureAwait(false))
                {
                    continue; // H04: that mail said that every night tries again
                }

                await RestoreMailAsync(ArchiveTransferMail.RestoreAnnounced, request, new() { ["startsAt"] = Utc(startsAt) }, ct)
                    .ConfigureAwait(false);
            }

            var wait = startsAt - clock.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await steps.Delay(wait, ct).ConfigureAwait(false);
            }

            await WriteStateAsync(new MaintenanceWindowStatus(MaintenanceWindowState.Paused, firstYear, clock.UtcNow, expiresAt), ct)
                .ConfigureAwait(false);
            await StepAsync("paused", "Succeeded", new { years = candidates.Select(c => c.Year), restores = pending.Select(r => r.Id) }, ct)
                .ConfigureAwait(false);
            LogPaused(log, firstYear);

            var running = await DrainAsync(clock.UtcNow + steps.DrainTimeout, ct).ConfigureAwait(false);
            if (running.Count > 0)
            {
                // ⚠ Запити повернення лишаються Pending — наступна ніч.
                await StepAsync(
                        "deferred", DeferredStatus,
                        new { years = candidates.Select(c => c.Year), restores = pending.Select(r => r.Id), running }, ct)
                    .ConfigureAwait(false);
                LogDeferred(log, string.Join(", ", running));
                foreach (var year in candidates)
                {
                    await MailAsync(ArchiveTransferMail.Deferred, year, new() { ["reason"] = string.Join(", ", running) }, ct)
                        .ConfigureAwait(false);
                }

                // ✎ restore-tails: запит лишається Pending — лист «відкладено, наступної ночі».
                foreach (var request in pending)
                {
                    await RestoreMailAsync(
                            ArchiveTransferMail.RestoreDeferred, request, new() { ["reason"] = string.Join(", ", running) }, ct)
                        .ConfigureAwait(false);
                }

                return;
            }

            // ⛔ P8a: повернення — ПЕРШИМ; збій повернення (не відмова запобіжника) зупиняє решту ночі, як збій перенесення.
            if (await RestoreAllAsync(pending, ct).ConfigureAwait(false) && candidates.Count > 0)
            {
                await TransferAsync(candidates, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // ⛔ Стан видаляється ЗАВЖДИ — і на збої, і на скасуванні: пауза не має пережити диригента.
            await ClearStateAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// H04: the live calculation results of archived months go in portions, also those a stop left behind on another night. A step of the journal
    /// for each month that had some; a failure touches neither the archive nor the night: the rows are invisible and stay for the next one.
    /// </summary>
    private async Task RemoveLiveResultsAsync(CancellationToken ct)
    {
        var removal = new ArchivedResultRemoval(db);
        int? month = null;
        try
        {
            var leftovers = await removal.MonthsAsync(ct).ConfigureAwait(false);
            var wait = ArchivedResultRemoval.WaitFor(leftovers);
            if (wait > TimeSpan.Zero)
            {
                await steps.Delay(wait, ct).ConfigureAwait(false);
            }

            foreach (var next in leftovers)
            {
                month = next.PeriodKey;
                try
                {
                    if (await removal.RemoveAsync(next.PeriodKey, ct).ConfigureAwait(false) is { } removed)
                    {
                        await StepAsync("resultsRemoved", "Succeeded", new { period = next.PeriodKey, rows = removed }, ct).ConfigureAwait(false);
                    }
                }
                catch (SqlException ex) when (ex.Number == ArchivedResultsDiffer)
                {
                    await RemovalFailedAsync(next.PeriodKey, ex).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            await RemovalFailedAsync(month, ex).ConfigureAwait(false);
        }
    }

    private async Task RemovalFailedAsync(int? month, Exception ex)
    {
        LogRemovalFailed(log, month, ex);
        await StepAsync(
                "resultsNotRemoved", MaintenanceRunFailure.FailedStatus,
                new { period = month, errorNumber = (ex as SqlException)?.Number, error = ex.GetType().Name },
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>Під паузою: план ще раз (між 03:45 і 04:00 рік міг перестати бути готовим) і перенесення кандидатів.</summary>
    private async Task TransferAsync(IReadOnlyList<ArchiveTransferYearPlan> announced, CancellationToken ct)
    {
        var fresh = await planning.PlanAsync(clock.UtcNow, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        foreach (var year in announced)
        {
            var now = fresh.Candidates.FirstOrDefault(c => c.Year == year.Year);
            if (now is null)
            {
                var issues = fresh.Years.FirstOrDefault(y => y.Year == year.Year)?.Issues ?? [];
                await StepAsync("skipped", "Succeeded", new { year = year.Year, issues }, ct).ConfigureAwait(false);
                LogSkipped(log, year.Year);
                continue;
            }

            if (!await TransferYearAsync(now, ct).ConfigureAwait(false))
            {
                // ⛔ Збій (не відмова запобіжника): решта років цієї ночі не переноситься — людина дивиться спершу.
                break;
            }
        }
    }

    /// <summary>Переносить рік; <c>false</c> — збій, після якого решту років не переносимо.</summary>
    private async Task<bool> TransferYearAsync(ArchiveTransferYearPlan year, CancellationToken ct)
    {
        var started = clock.UtcNow;
        await WriteStateAsync(
                new MaintenanceWindowStatus(
                    MaintenanceWindowState.Paused, year.Year, started, started + MaintenanceWindowSettings.DefaultLifetime),
                ct)
            .ConfigureAwait(false);
        try
        {
            var run = await (executor ?? new ArchiveYearExecutor(db, capabilities))
                .ExecuteAsync(year.AnchorProjectId, year.FromPeriodKey!.Value, year.ToPeriodKey!.Value, ct)
                .ConfigureAwait(false);
            var duration = clock.UtcNow - started;
            var completed = run?.Status == "Completed";
            await StepAsync(
                    "transferred", completed ? "Succeeded" : MaintenanceRunFailure.FailedStatus,
                    new
                    {
                        year = year.Year, from = year.FromPeriodKey, to = year.ToPeriodKey, anchor = year.AnchorProjectId,
                        runId = run?.RunId, runStatus = run?.Status, rowsMoved = run?.RowsMoved ?? 0,
                        durationSeconds = (long)duration.TotalSeconds,
                    },
                    ct)
                .ConfigureAwait(false);
            LogTransferred(log, year.Year, run?.Status ?? "—", run?.RowsMoved ?? 0, duration);
            await MailAsync(
                    completed ? ArchiveTransferMail.Done : ArchiveTransferMail.Failed, year,
                    new()
                    {
                        ["duration"] = duration.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture),
                        ["rowsMoved"] = (run?.RowsMoved ?? 0).ToString(CultureInfo.InvariantCulture),
                        ["reason"] = run?.Status ?? "no run",
                    },
                    ct)
                .ConfigureAwait(false);
            return completed;
        }
        catch (SqlException ex) when (GuardErrorNumbers.Contains(ex.Number))
        {
            // ⛔ Запобіжник процедури: відмова ДО будь-якого запису. Журнал — відмова, не аварія; наступна ніч спробує знову.
            LogRefused(log, year.Year, ex.Number, ex);
            await StepAsync("refused", RefusedStatus, new { year = year.Year, errorNumber = ex.Number }, CancellationToken.None)
                .ConfigureAwait(false);
            await MailAsync(ArchiveTransferMail.Failed, year, new() { ["reason"] = Sql(ex.Number) }, CancellationToken.None)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(log, year.Year, ex);
            var number = ex is SqlException sql ? sql.Number : (int?)null;
            await StepAsync(
                    "failed", MaintenanceRunFailure.FailedStatus,
                    new { year = year.Year, errorNumber = number, error = ex.GetType().Name },
                    CancellationToken.None)
                .ConfigureAwait(false);
            await MailAsync(
                    ArchiveTransferMail.Failed, year,
                    new() { ["reason"] = number is { } n ? Sql(n) : ex.GetType().Name },
                    CancellationToken.None)
                .ConfigureAwait(false);
            return false;
        }
        finally
        {
            InvalidateSnapshotPeriodsCache(year.Year);
        }
    }

    /// <summary>
    /// ⚠ Кеш періодів зі знімком обчислень (P6, 30 с, на процес) після перенесення (і повернення, P8) скидається тут,
    /// інакше до 30 с зріз API бачив би рік ще «гарячим»; інші вузли підхоплюють зміну за строк кешу.
    /// </summary>
    /// <param name="year">Рік, що змінив місце.</param>
    private void InvalidateSnapshotPeriodsCache(int year)
    {
        snapshots?.InvalidatePeriodMarkers();
        LogSnapshotCacheHook(log, year);
    }

    /// <summary>✎ P8a: під паузою — повернення з архіву за чергою; <c>false</c> — збій, після якого решту ночі не робимо.</summary>
    private async Task<bool> RestoreAllAsync(IReadOnlyList<ArchiveRestoreRequest> pending, CancellationToken ct)
    {
        foreach (var request in pending)
        {
            if (!await RestoreYearAsync(request, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// ✎ P8a (§10.5, рішення власника П1): <c>arc.usp_RestoreYear</c> на рік запиту, тоді — тією самою транзакцією, що й
    /// кнопка, — проєкт у роботу, вікно, журнал, лист, запит <c>Done</c>. Відмова запобіжника — <c>Refused</c>, збій —
    /// <c>Failed</c>; обидва — рядок журналу й лист, не виняток (Quartz не повторює задачу по колу). ✎ restore-retry: збій,
    /// поки є спроби, лишає запит <c>Pending</c> на наступну ніч (<see cref="ProjectUnarchiving.FailRestoreAsync"/>); у
    /// <c>DetailsJson</c> кроку — <c>attempt</c> і <c>retryNextNight</c>.
    /// </summary>
    private async Task<bool> RestoreYearAsync(ArchiveRestoreRequest request, CancellationToken ct)
    {
        // ⛔ archive-tails: запит могли скасувати між читанням черги (03:45) і цією миттю (скасування під вікном
        // обслуговування сервер уже не приймає, але читання черги стоїть ДО оголошення) — перечитуємо й пропускаємо.
        var still = await restores!.FindPendingAsync(request.ProjectId, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        if (still?.Id != request.Id)
        {
            await StepAsync("restoreSkipped", "Succeeded", new { requestId = request.Id, project = request.ProjectId, year = request.Year }, ct)
                .ConfigureAwait(false);
            return true;
        }

        var started = clock.UtcNow;
        var (from, to) = ProjectUnarchiving.RangeOf(request.Year);
        var code = await db.Projects.AsNoTracking().Where(p => p.Id == request.ProjectId).Select(p => p.Code)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? request.ProjectId.ToString(CultureInfo.InvariantCulture);
        await WriteStateAsync(
                new MaintenanceWindowStatus(
                    MaintenanceWindowState.Paused, request.Year, started, started + MaintenanceWindowSettings.DefaultLifetime),
                ct)
            .ConfigureAwait(false);
        try
        {
            var run = await (restoreExecutor ?? new ArchiveRestoreExecutor(db, capabilities, months))
                .ExecuteAsync(request.ProjectId, from, to, ct)
                .ConfigureAwait(false);
            db.ChangeTracker.Clear();
            var duration = clock.UtcNow - started;
            var details = new
            {
                requestId = request.Id, year = request.Year, project = request.ProjectId, from, to,
                runId = run?.RunId, runStatus = run?.Status, rowsMoved = run?.RowsMoved ?? 0,
                durationSeconds = (long)duration.TotalSeconds,
            };
            if (run?.Status != "Completed")
            {
                await StepAsync(
                        "restoreFailed", MaintenanceRunFailure.FailedStatus,
                        new
                        {
                            details.requestId, details.year, details.project, details.from, details.to, details.runId, details.runStatus,
                            details.rowsMoved, details.durationSeconds, attempt = request.Attempts + 1,
                            retryNextNight = ArchiveRestoreRetry.WillRetry(ArchiveRestoreStatus.Failed, request.Attempts),
                        },
                        ct)
                    .ConfigureAwait(false);
                LogRestoreFailed(log, request.Year, request.ProjectId, null);
                await FailRestoreAsync(request, ArchiveRestoreStatus.Failed, run?.Status ?? "no run", code).ConfigureAwait(false);
                return false;
            }

            await StepAsync("restored", "Succeeded", details, ct).ConfigureAwait(false);
            LogRestored(log, request.Year, request.ProjectId, run.RowsMoved, duration);

            // ⚠ Дані вже гарячі (процедура закомітила); збій завершальної транзакції лишає проєкт Archived — запит Failed, а
            // повторне натискання піде коротким шляхом (рік уже не в архіві).
            var unarchived = await unarchiving!.CompleteRestoreAsync(request, clock.UtcNow, ct).ConfigureAwait(false);
            await StepAsync("unarchived", "Succeeded", new { requestId = request.Id, project = request.ProjectId, unarchived }, ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (SqlException ex) when (ex.Number == ArchiveRestoreExecutor.BusyErrorNumber)
        {
            // H04: nothing is wrong with the request. It stays in the queue as it is, no attempt is counted, the night goes on.
            LogRestoreBusy(log, request.Year, ex);
            db.ChangeTracker.Clear();
            // One mail for a series of such nights, before the step that remembers it: a stop between the two costs a second mail, not the only one.
            var told = await ToldOfHeldArchiveAsync(request.Id, CancellationToken.None).ConfigureAwait(false)
                       || await RestoreMailAsync(
                               ArchiveTransferMail.RestoreDeferred, request, new() { ["reason"] = Sql(ex.Number) }, CancellationToken.None)
                           .ConfigureAwait(false);
            await StepAsync("restoreDeferred", DeferredStatus, new { requestId = request.Id, year = request.Year, errorNumber = ex.Number, told }, CancellationToken.None)
                .ConfigureAwait(false);
            return true;
        }
        catch (SqlException ex) when (ArchiveRestoreExecutor.GuardErrorNumbers.Contains(ex.Number))
        {
            LogRestoreRefused(log, request.Year, ex.Number, ex);
            db.ChangeTracker.Clear();
            await StepAsync("restoreRefused", RefusedStatus, new { requestId = request.Id, year = request.Year, errorNumber = ex.Number }, CancellationToken.None)
                .ConfigureAwait(false);
            await FailRestoreAsync(request, ArchiveRestoreStatus.Refused, Sql(ex.Number), code).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogRestoreFailed(log, request.Year, request.ProjectId, ex);
            db.ChangeTracker.Clear();
            var number = ex is SqlException sql ? sql.Number : (int?)null;
            await StepAsync(
                    "restoreFailed", MaintenanceRunFailure.FailedStatus,
                    new
                    {
                        requestId = request.Id, year = request.Year, errorNumber = number, error = ex.GetType().Name,
                        attempt = request.Attempts + 1,
                        retryNextNight = ArchiveRestoreRetry.WillRetry(ArchiveRestoreStatus.Failed, request.Attempts),
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
            await FailRestoreAsync(request, ArchiveRestoreStatus.Failed, number is { } n ? Sql(n) : ex.GetType().Name, code)
                .ConfigureAwait(false);
            return false;
        }
        finally
        {
            InvalidateSnapshotPeriodsCache(request.Year);
        }
    }

    private async Task FailRestoreAsync(ArchiveRestoreRequest request, string status, string error, string code)
    {
        try
        {
            db.ChangeTracker.Clear();
            _ = await unarchiving!.FailRestoreAsync(request, status, error, code, clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Крок уже в журналі обслуговування; запит лишиться Pending (без нової спроби в лічильнику) — наступна ніч спробує знову.
            db.ChangeTracker.Clear();
            LogRestoreCloseFailed(log, request.Id, ex);
        }
    }

    private static object DescribeRestore(ArchiveRestoreRequest request)
        => new { id = request.Id, year = request.Year, project = request.ProjectId, requestedBy = request.RequestedBy };

    /// <summary>Чекає, доки не лишиться запущених задач поза білим списком; повертає ті, що не завершились до межі.</summary>
    private async Task<IReadOnlyList<string>> DrainAsync(DateTime deadline, CancellationToken ct)
    {
        while (true)
        {
            var threshold = clock.UtcNow - IJobProgressStore.StaleAfter;
            var running = await db.JobProgresses
                .AsNoTracking()
                .Where(j => j.State == RunningState
                            && (j.HeartbeatAt ?? j.UpdatedAt) >= threshold
                            && !ExemptJobCodes.Contains(j.JobCode))
                .OrderBy(j => j.StartedAt)
                .Select(j => j.JobCode)
                .Take(20)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (running.Count == 0 || clock.UtcNow >= deadline)
            {
                return running;
            }

            await steps.Delay(steps.PollInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task WriteStateAsync(MaintenanceWindowStatus status, CancellationToken ct)
    {
        var key = MaintenanceWindowSettings.Key;
        var value = MaintenanceWindowSettings.Format(status);
        var at = clock.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE sys_ecr.SystemSetting WITH (UPDLOCK, HOLDLOCK)
               SET Value = {value}, ModifiedAt = {at}, ModifiedByUserId = NULL
             WHERE [Key] = {key};
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES ({key}, {value}, N'Maintenance window of the nightly archive transfer (written by the conductor)', {at}, NULL);
            """,
            ct).ConfigureAwait(false);
        window.Invalidate();
    }

    private async Task ClearStateAsync()
    {
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {MaintenanceWindowSettings.Key};",
                CancellationToken.None).ConfigureAwait(false);
            await StepAsync("cleared", "Succeeded", new { }, CancellationToken.None).ConfigureAwait(false);
            LogCleared(log);
        }
        catch (Exception ex) when (ex is DbUpdateException or SqlException or InvalidOperationException)
        {
            // Стан однаково прострочиться (ExpiresAtUtc = старт + 4 год 30 хв) — пауза не вічна.
            LogClearFailed(log, ex);
        }
        finally
        {
            window.Invalidate();
        }
    }

    private async Task StepAsync(string step, string status, object details, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var now = clock.UtcNow;
        var row = new MaintenanceRun(Code, now);
        row.Complete(
            status,
            run.Manual
                ? JsonSerializer.Serialize(new { step, manual = true, requestedBy = run.RequestedBy, details }, DetailsOptions)
                : JsonSerializer.Serialize(new { step, details }, DetailsOptions),
            now);
        db.MaintenanceRuns.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogStep(log, step, status);
    }

    private async Task MailAsync(
        ArchiveTransferMail kind, ArchiveTransferYearPlan year, Dictionary<string, string> args, CancellationToken ct)
    {
        args["year"] = year.Year.ToString(CultureInfo.InvariantCulture);
        args["projects"] = string.Join(", ", year.Projects.Select(p => p.Code));
        foreach (var key in new[] { "startsAt", "duration", "rowsMoved", "reason" })
        {
            args.TryAdd(key, string.Empty);
        }

        try
        {
            db.ChangeTracker.Clear();
            await notifier.TransferAsync(kind, [.. year.Projects.Select(p => p.ProjectId)], args, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Лист — не причина зупиняти перенесення: крок уже в журналі обслуговування.
            db.ChangeTracker.Clear();
            LogMailFailed(log, kind, year.Year, ex);
        }
    }

    /// <summary>
    /// ✎ restore-tails: лист про нічне повернення (оголошено / відкладено) — тому, хто просив, і власнику проєкту (ролям з
    /// керуванням). Збій листа ніч не зупиняє: крок уже в журналі обслуговування.
    /// </summary>
    /// <returns>Whether the mail is in the queue.</returns>
    private async Task<bool> RestoreMailAsync(
        ArchiveTransferMail kind, ArchiveRestoreRequest request, Dictionary<string, string> args, CancellationToken ct)
    {
        try
        {
            db.ChangeTracker.Clear();
            var code = await db.Projects.AsNoTracking().Where(p => p.Id == request.ProjectId).Select(p => p.Code)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? request.ProjectId.ToString(CultureInfo.InvariantCulture);
            args["year"] = request.Year.ToString(CultureInfo.InvariantCulture);
            args["projects"] = code;
            foreach (var key in new[] { "startsAt", "reason" })
            {
                args.TryAdd(key, string.Empty);
            }

            await notifier.RestoreAsync(kind, request.ProjectId, request.RequestedBy, args, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            LogMailFailed(log, kind, request.Year, ex);
            return false;
        }
    }

    /// <summary>
    /// H04: the last thing that happened to this request was a night on which another session held the archive (50025), and the requester knows it.
    /// Any other outcome in between ends the series.
    /// </summary>
    private async Task<bool> ToldOfHeldArchiveAsync(long requestId, CancellationToken ct)
    {
        var code = Code;
        var mark = string.Create(CultureInfo.InvariantCulture, $"\"requestId\":{requestId},");
        var last = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == code && r.DetailsJson != null && r.DetailsJson.Contains(mark))
            .OrderByDescending(r => r.Id)
            .Select(r => r.DetailsJson!)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return last is not null
               && last.Contains("\"step\":\"restoreDeferred\"", StringComparison.Ordinal)
               && last.Contains("\"told\":true", StringComparison.Ordinal);
    }

    private static object Describe(ArchiveTransferYearPlan year)
        => new
        {
            year = year.Year,
            candidate = year.IsCandidate,
            from = year.FromPeriodKey,
            to = year.ToPeriodKey,
            projects = year.Projects.Select(p => p.Code),
            issues = year.Issues.Select(i => new { kind = i.Kind.ToString(), project = i.ProjectCode, detail = i.Detail }),
        };

    private void LogPlan(ArchiveTransferPlan plan)
    {
        foreach (var year in plan.Years)
        {
            var projects = string.Join(", ", year.Projects.Select(p => p.Code));
            if (year.IsCandidate)
            {
                LogCandidate(log, year.Year, projects, plan.Enabled);
            }
            else
            {
                var issues = string.Join("; ", year.Issues.Select(i => $"{i.Kind} {i.ProjectCode} ({i.Detail})"));
                LogBlocked(log, year.Year, projects, issues);
            }
        }
    }

    private static string Utc(DateTime value) => value.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string Sql(int number) => string.Create(CultureInfo.InvariantCulture, $"SQL {number}");

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive transfer: year {Year} is ready (projects {Projects}); switch enabled: {Enabled} - without it the year would be transferred.")]
    private static partial void LogCandidate(ILogger logger, int year, string projects, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive transfer: year {Year} (projects {Projects}) is not transferred: {Issues}.")]
    private static partial void LogBlocked(ILogger logger, int year, string projects, string issues);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive transfer: MANUAL run (test stands only) by user {UserId}; announcement -> pause {AnnounceLead}, waiting for jobs up to {DrainTimeout}.")]
    private static partial void LogManualRun(ILogger logger, int? userId, TimeSpan announceLead, TimeSpan drainTimeout);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive transfer: manual run rejected - it is disabled ({Key} != true); nothing changed.")]
    private static partial void LogManualDisabled(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive transfer: live calculation results of the archived month {PeriodKey} were not all removed. The archive is complete and is what everybody reads; the next night goes on.")]
    private static partial void LogRemovalFailed(ILogger logger, int? periodKey, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive transfer: step {Step} - {Status}.")]
    private static partial void LogStep(ILogger logger, string step, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive transfer: years {Years} announced; background jobs pause at {StartsAtUtc:o}.")]
    private static partial void LogAnnounced(ILogger logger, string years, DateTime startsAtUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive transfer: background jobs paused (year {Year}).")]
    private static partial void LogPaused(ILogger logger, int year);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive transfer postponed to the next night: jobs {Running} did not finish. Nothing changed.")]
    private static partial void LogDeferred(ILogger logger, string running);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive transfer: year {Year} stopped being ready under the pause - skipped.")]
    private static partial void LogSkipped(ILogger logger, int year);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive transfer: year {Year} - run {Status}, rows {RowsMoved}, duration {Duration}.")]
    private static partial void LogTransferred(ILogger logger, int year, string status, long rowsMoved, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive transfer: year {Year} - procedure safeguard refused (SQL {Number}); nothing changed, next attempt tomorrow night.")]
    private static partial void LogRefused(ILogger logger, int year, int number, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive transfer: year {Year} - failure; the remaining years are not transferred tonight.")]
    private static partial void LogFailed(ILogger logger, int year, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Archive transfer: maintenance window state cleared.")]
    private static partial void LogCleared(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive transfer: could not clear the maintenance window state; it will expire on its own.")]
    private static partial void LogClearFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive transfer: email {Kind} about year {Year} was not queued.")]
    private static partial void LogMailFailed(ILogger logger, ArchiveTransferMail kind, int year, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Archive transfer: year {Year} moved - snapshot period cache reset point (P6).")]
    private static partial void LogSnapshotCacheHook(ILogger logger, int year);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive restore: year {Year} restored (project {ProjectId}), rows {RowsMoved}, duration {Duration}.")]
    private static partial void LogRestored(ILogger logger, int year, int projectId, long rowsMoved, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive restore: year {Year} - procedure safeguard refused (SQL {Number}); archive unchanged.")]
    private static partial void LogRestoreRefused(ILogger logger, int year, int number, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Archive restore: year {Year} - another session works on the archive; nothing changed, the request waits for the next night.")]
    private static partial void LogRestoreBusy(ILogger logger, int year, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive restore: year {Year} (project {ProjectId}) - failure; the rest of the night is not executed.")]
    private static partial void LogRestoreFailed(ILogger logger, int year, int projectId, Exception? exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Archive restore: request {RequestId} not closed after the failure; it stays in the queue.")]
    private static partial void LogRestoreCloseFailed(ILogger logger, long requestId, Exception exception);
}

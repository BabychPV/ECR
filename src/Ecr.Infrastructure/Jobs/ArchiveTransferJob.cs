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
    IArchivedCalculationSnapshot? snapshots = null) : IBackgroundJob
{
    /// <summary>Стан рядка журналу: відкладено до наступної ночі.</summary>
    public const string DeferredStatus = "Deferred";

    /// <summary>Стан рядка журналу: запобіжник процедури відмовив, нічого не змінено.</summary>
    public const string RefusedStatus = "Refused";

    /// <summary>Номери <c>THROW</c> запобіжників <c>arc.usp_ArchiveYear</c>, що спрацьовують ДО будь-якого запису.</summary>
    public static readonly IReadOnlySet<int> GuardErrorNumbers = new HashSet<int> { 50012, 50013, 50016, 50017 };

    private const string RunningState = "Running";

    private static readonly JsonSerializerOptions DetailsOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Задачі, що працюють і на паузі — їх не чекаємо (повні імена типів, як <c>itg.JobProgress.JobCode</c>).</summary>
    private static readonly string[] ExemptJobCodes = [.. typeof(ArchiveTransferJob).Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IBackgroundJob).IsAssignableFrom(t))
        .Where(MaintenancePause.IsExempt)
        .Select(t => t.FullName ?? t.Name)
        .Order(StringComparer.Ordinal)];

    private readonly ILogger log = logger ?? NullLogger<ArchiveTransferJob>.Instance;
    private readonly ArchiveTransferTiming steps = timing ?? ArchiveTransferTiming.Default;

    /// <summary>Код задачі в журналі обслуговування.</summary>
    public static string Code => "archive-transfer";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var started = clock.UtcNow;
        var plan = await planning.PlanAsync(started, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        LogPlan(plan);
        if (plan.Years.Count == 0)
        {
            await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
            return;
        }

        await StepAsync("plan", "Succeeded", new { enabled = plan.Enabled, years = plan.Years.Select(Describe) }, ct)
            .ConfigureAwait(false);
        var candidates = plan.Candidates;
        if (candidates.Count == 0)
        {
            await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
            return;
        }

        var startsAt = started + steps.AnnounceLead;
        var expiresAt = startsAt + MaintenanceWindowSettings.DefaultLifetime;
        try
        {
            await WriteStateAsync(new MaintenanceWindowStatus(MaintenanceWindowState.Announced, candidates[0].Year, startsAt, expiresAt), ct)
                .ConfigureAwait(false);
            await StepAsync("announced", "Succeeded", new { years = candidates.Select(c => c.Year), startsAtUtc = startsAt }, ct)
                .ConfigureAwait(false);
            LogAnnounced(log, string.Join(", ", candidates.Select(c => c.Year)), startsAt);
            foreach (var year in candidates)
            {
                await MailAsync(ArchiveTransferMail.Announced, year, new() { ["startsAt"] = Utc(startsAt) }, ct).ConfigureAwait(false);
            }

            var wait = startsAt - clock.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                await steps.Delay(wait, ct).ConfigureAwait(false);
            }

            await WriteStateAsync(new MaintenanceWindowStatus(MaintenanceWindowState.Paused, candidates[0].Year, clock.UtcNow, expiresAt), ct)
                .ConfigureAwait(false);
            await StepAsync("paused", "Succeeded", new { years = candidates.Select(c => c.Year) }, ct).ConfigureAwait(false);
            LogPaused(log, candidates[0].Year);

            var running = await DrainAsync(clock.UtcNow + steps.DrainTimeout, ct).ConfigureAwait(false);
            if (running.Count > 0)
            {
                await StepAsync("deferred", DeferredStatus, new { years = candidates.Select(c => c.Year), running }, ct)
                    .ConfigureAwait(false);
                LogDeferred(log, string.Join(", ", running));
                foreach (var year in candidates)
                {
                    await MailAsync(ArchiveTransferMail.Deferred, year, new() { ["reason"] = string.Join(", ", running) }, ct)
                        .ConfigureAwait(false);
                }

                return;
            }

            await TransferAsync(candidates, ct).ConfigureAwait(false);
        }
        finally
        {
            // ⛔ Стан видаляється ЗАВЖДИ — і на збої, і на скасуванні: пауза не має пережити диригента.
            await ClearStateAsync().ConfigureAwait(false);
        }

        await progress.ReportAsync(100, null, CancellationToken.None).ConfigureAwait(false);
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
        var run = new MaintenanceRun(Code, now);
        run.Complete(status, JsonSerializer.Serialize(new { step, details }, DetailsOptions), now);
        db.MaintenanceRuns.Add(run);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Перенесення в архів: рік {Year} готовий (проєкти {Projects}); перемикач увімкнено: {Enabled} — без нього рік було б перенесено.")]
    private static partial void LogCandidate(ILogger logger, int year, string projects, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "Перенесення в архів: рік {Year} (проєкти {Projects}) не переноситься: {Issues}.")]
    private static partial void LogBlocked(ILogger logger, int year, string projects, string issues);

    [LoggerMessage(Level = LogLevel.Information, Message = "Перенесення в архів: крок {Step} — {Status}.")]
    private static partial void LogStep(ILogger logger, string step, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Перенесення в архів: оголошено роки {Years}; пауза фонових задач о {StartsAtUtc:o}.")]
    private static partial void LogAnnounced(ILogger logger, string years, DateTime startsAtUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Перенесення в архів: фонові задачі на паузі (рік {Year}).")]
    private static partial void LogPaused(ILogger logger, int year);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Перенесення в архів відкладено до наступної ночі: не завершились задачі {Running}. Нічого не змінено.")]
    private static partial void LogDeferred(ILogger logger, string running);

    [LoggerMessage(Level = LogLevel.Information, Message = "Перенесення в архів: рік {Year} перестав бути готовим під паузою — пропущено.")]
    private static partial void LogSkipped(ILogger logger, int year);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Перенесення в архів: рік {Year} — прогін {Status}, рядків {RowsMoved}, тривалість {Duration}.")]
    private static partial void LogTransferred(ILogger logger, int year, string status, long rowsMoved, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Перенесення в архів: рік {Year} — запобіжник процедури відмовив (SQL {Number}); нічого не змінено, наступна спроба — наступної ночі.")]
    private static partial void LogRefused(ILogger logger, int year, int number, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Перенесення в архів: рік {Year} — збій; решта років цієї ночі не переноситься.")]
    private static partial void LogFailed(ILogger logger, int year, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Перенесення в архів: стан вікна обслуговування знято.")]
    private static partial void LogCleared(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Перенесення в архів: не вдалося зняти стан вікна обслуговування; він прострочиться сам.")]
    private static partial void LogClearFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Перенесення в архів: лист {Kind} про рік {Year} не поставлено в чергу.")]
    private static partial void LogMailFailed(ILogger logger, ArchiveTransferMail kind, int year, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Перенесення в архів: рік {Year} змінив місце — точка скидання кешу періодів знімка (P6).")]
    private static partial void LogSnapshotCacheHook(ILogger logger, int year);
}

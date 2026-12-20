// src/Ecr.Infrastructure/Jobs/ProjectRolloverJob.cs
using System.Text.Encodings.Web;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ project-window (етап 5b, §8.3): щогодинне завдання переходу року — створює чернетки проєктів наступного року,
/// нагадує про неактивовані й називає «дані PI без активного проєкту». Саму роботу робить
/// <see cref="ProjectRolloverRunner"/>; тут — журнал обслуговування (<c>itg.MaintenanceRun</c>) і вердикт прогону.
/// </summary>
/// <remarks>
/// <para>
/// Розподілений замок — у <c>QuartzJobAdapter</c> (повторювана задача, <c>QuartzJobScheduler.RecurringLockName</c>), як у
/// <see cref="PeriodStateJob"/>: два екземпляри на один тик не працюють одночасно. Навіть якби працювали — наступник
/// один (замок рядка попередника у фабриці).
/// </para>
/// <para>
/// ⚠ Рядок журналу пишеться лише коли є що сказати: тихий прогін щогодини привчив би зведення не читати. Стан
/// <c>Degraded</c> — те, що потребує дії людини (нагадування, «проєкт уже є», відмова, дані PI без проєкту); брак
/// партицій після чернетки — лише попередження в подробицях (F-5). Degraded потрапляє у зведення адміністраторам
/// наявним шляхом (<see cref="NotificationJob"/>).
/// </para>
/// <para>
/// ✎ Етап 6: адресні листи отримувачам переходу року (<see cref="ProjectRolloverNotifier"/>) — «створено» в транзакції
/// фабрики, «нагадування» в транзакції <c>RemindedAt</c>, «дані PI без активного проєкту» — тут, тим самим
/// <c>SaveChanges</c>, що й рядок журналу (саме він і є фактом «повідомлено»). Після прогону, якщо щось поставлено,
/// — разове «відправити зараз» (<see cref="IOutboxFlushJob"/>, злиттям).
/// </para>
/// <para>
/// «Дані PI без активного проєкту» повідомляється, коли кількість рядків ЗРОСЛА проти останнього повідомленого значення
/// (воно читається з попереднього рядка журналу цього завдання) — не щогодини.
/// </para>
/// </remarks>
public sealed partial class ProjectRolloverJob(
    EcrDbContext db,
    ProjectRolloverRunner runner,
    IClock clock,
    ILogger<ProjectRolloverJob>? logger = null,
    ProjectRolloverNotifier? notifier = null,
    IBackgroundJobScheduler? jobs = null)
    : IBackgroundJob
{
    private static readonly JsonSerializerOptions DetailsOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ILogger log = logger ?? NullLogger<ProjectRolloverJob>.Instance;

    /// <summary>Код завдання в журналі обслуговування.</summary>
    public static string Code => "project-rollover";

    /// <summary>Скільки попередніх рядків журналу переглядається в пошуку останнього повідомленого числа рядків.</summary>
    public const int UnownedHistoryDepth = 50;

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var summary = await runner.RunAsync(ct).ConfigureAwait(false);

        // Контекст спільний із прогоном: чистий аркуш перед власним записом (збій проєкту вже відкинуто там).
        db.ChangeTracker.Clear();
        var reported = await LastReportedUnownedAsync(ct).ConfigureAwait(false);
        var unowned = summary.Unowned.Where(u => u.Rows > reported.GetValueOrDefault(u.ProjectId)).ToList();

        // ✎ F-5 (нічний прогін L9, 16.12): брак меж партицій на рік після чернетки — ПОПЕРЕДЖЕННЯ в подробицях і в журналі
        // служби, а не Degraded (як `edgeWarning` у PartitionCheckJob): чернетка рядків не має (`rows` 0), дії тут і зараз
        // немає, а запас партицій стереже `partition-check` — він і стає Degraded, коли меж попереду замало. Інакше кожен
        // прогін зі створеною чернеткою на базі без запасу був Degraded і шумів у `maintenance.failures`.
        var warnings = summary.ManualExists.Count + summary.Refused.Count + summary.Reminders.Count + unowned.Count;
        foreach (var item in summary.PartitionWarnings)
        {
            LogPartitionShortage(log, item.Code, item.ProjectId, item.TargetYear + 1);
        }

        if (summary.Created.Count + warnings + summary.PartitionWarnings.Count + summary.Errors.Count > 0)
        {
            var now = clock.UtcNow;
            var run = new MaintenanceRun(Code, now);
            run.Complete(
                summary.Errors.Count > 0 ? MaintenanceRunFailure.FailedStatus : warnings > 0 ? "Degraded" : "Succeeded",
                JsonSerializer.Serialize(
                    new Details(
                        Item.Of(summary.Created), Item.Of(summary.ManualExists), Item.Of(summary.Refused),
                        Item.Of(summary.Reminders), Item.Of(unowned), Item.Of(summary.PartitionWarnings),
                        [.. summary.Errors.Select(e => new Failure(e.ProjectId, e.Code, Shorten(e.Error.Message)))]),
                    DetailsOptions),
                now);
            db.MaintenanceRuns.Add(run);

            // ⛔ Етап 6: лист «дані PI без активного проєкту» — тим самим SaveChanges, що й рядок журналу, з якого
            // наступний прогін читає «вже повідомлене число»: або обидва, або жодного (повтору листа немає).
            if (notifier is not null)
            {
                foreach (var item in unowned)
                {
                    await notifier.UnownedDataAsync(item.ProjectId, item.Code, item.TargetYear, item.Rows, ct)
                        .ConfigureAwait(false);
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        // Листи переходу року поставлено (створено / нагадування / дані без проєкту) — відправити зараз, а не за годину.
        // Збій постановки листа не губить: його забере щогодинне зведення.
        if (jobs is not null && notifier is not null && summary.Created.Count + summary.Reminders.Count + unowned.Count > 0)
        {
            try
            {
                await jobs.EnqueueCoalescedAsync<IOutboxFlushJob>(OutboxFlushTarget.SheetMail, payload: null, ct)
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Лист уже в черзі: постановка задачі — прискорення, а не умова прогону.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogFlushNotQueued(log, ex);
            }
        }

        foreach (var error in summary.Errors)
        {
            LogProjectFailed(log, error.Code, error.ProjectId, error.Error);
        }

        await progress.ReportAsync(100, null, ct).ConfigureAwait(false);

        // ⛔ Збій не ковтається: рядок журналу вже записано, а задача в /jobs має бути Failed (як PeriodStateJob).
        if (summary.Errors.Count > 0)
        {
            throw new AggregateException(
                $"Year rollover: failure on {summary.Errors.Count} projects.", summary.Errors.Select(e => e.Error));
        }
    }

    /// <summary>Останнє повідомлене число рядків без активного проєкту — за попередником.</summary>
    private async Task<Dictionary<int, int>> LastReportedUnownedAsync(CancellationToken ct)
    {
        var code = Code;
        var history = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == code && r.DetailsJson != null && r.DetailsJson.Contains("\"unowned\":[{"))
            .OrderByDescending(r => r.Id)
            .Take(UnownedHistoryDepth)
            .Select(r => r.DetailsJson!)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new Dictionary<int, int>();
        foreach (var json in history)
        {
            try
            {
                foreach (var item in JsonSerializer.Deserialize<Details>(json, DetailsOptions)?.Unowned ?? [])
                {
                    // Від найновішого до старішого: перше значення попередника — останнє повідомлене.
                    result.TryAdd(item.ProjectId, item.Rows);
                }
            }
            catch (JsonException)
            {
                // Чужий чи зіпсований рядок журналу — не привід зупиняти прогін.
            }
        }

        return result;
    }

    private static string Shorten(string message)
        => message.Length <= MaintenanceRunFailure.MaxErrorLength ? message : message[..MaintenanceRunFailure.MaxErrorLength];

    [LoggerMessage(Level = LogLevel.Warning, Message = "ProjectRolloverJob: 'send now' was not enqueued; the hourly digest will send the emails.")]
    private static partial void LogFlushNotQueued(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ProjectRolloverJob: draft successor {ProjectCode} ({ProjectId}) created, but the pf_ByPeriodKey partition boundary for year {Year} does not exist yet (partition-check guards the headroom).")]
    private static partial void LogPartitionShortage(ILogger logger, string projectCode, int projectId, int year);

    [LoggerMessage(Level = LogLevel.Error, Message = "ProjectRolloverJob: project {ProjectCode} ({ProjectId}) - year rollover failure.")]
    private static partial void LogProjectFailed(ILogger logger, string projectCode, int projectId, Exception exception);

    private sealed record Details(
        IReadOnlyList<Item> Created, IReadOnlyList<Item> ManualExists, IReadOnlyList<Item> Refused,
        IReadOnlyList<Item> Reminders, IReadOnlyList<Item> Unowned, IReadOnlyList<Item> PartitionWarnings,
        IReadOnlyList<Failure> Errors);

    private sealed record Item(int ProjectId, string Code, int TargetYear, int? SuccessorProjectId, string? SuccessorCode, int Rows)
    {
        public static IReadOnlyList<Item> Of(IReadOnlyList<ProjectRolloverRunItem> items)
            => [.. items.Select(i => new Item(i.ProjectId, i.Code, i.TargetYear, i.SuccessorProjectId, i.SuccessorCode, i.Rows))];
    }

    private sealed record Failure(int ProjectId, string Code, string Error);
}

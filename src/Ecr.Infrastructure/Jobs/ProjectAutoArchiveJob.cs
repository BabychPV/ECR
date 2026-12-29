using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ project-window (етап 7, §10.1): щогодинне завдання автоматичної позначки «заархівовано» для проєктів, вікно яких
/// закрите й рік готовий. Роботу робить <see cref="ProjectAutoArchiveRunner"/>; тут — журнал обслуговування
/// (<c>itg.MaintenanceRun</c>) і вердикт прогону.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ ТИПОВО ВИМКНЕНО (<see cref="ProjectAutoArchiveRunner.EnabledKey"/>): без рядка налаштування прогін нічого не читає,
/// крім самого налаштування, і журналу не пише.
/// </para>
/// <para>
/// ⚠ Рядок журналу — лише коли щось позначено або збій: «не готовий» повторювався б щогодини (сповіщення про нього —
/// <see cref="IArchiveReadinessNotifier"/> у транзакції позначки, з приборканням повторів; ✎ порція 2, P2). Дані не
/// рухаються — <c>arc.*</c> не чіпається.
/// </para>
/// </remarks>
public sealed partial class ProjectAutoArchiveJob(
    EcrDbContext db, ProjectAutoArchiveRunner runner, IClock clock, ILogger<ProjectAutoArchiveJob>? logger = null)
    : IBackgroundJob
{
    private static readonly JsonSerializerOptions DetailsOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ILogger log = logger ?? NullLogger<ProjectAutoArchiveJob>.Instance;

    /// <summary>What the page of the jobs says when a project was left alone because of an unfinished move to another version.</summary>
    internal const string MovingKey = "jobs.autoArchiveVersionMove";

    /// <summary>Код завдання в журналі обслуговування.</summary>
    public static string Code => "project-auto-archive";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var summary = await runner.RunAsync(ct).ConfigureAwait(false);

        if (summary.Archived.Count + summary.Errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            var now = clock.UtcNow;
            var run = new MaintenanceRun(Code, now);
            run.Complete(
                summary.Errors.Count > 0 ? MaintenanceRunFailure.FailedStatus : "Succeeded",
                JsonSerializer.Serialize(
                    new Details(
                        [.. summary.Archived.Select(a => new Item(a.ProjectId, a.Code))],
                        [.. summary.Errors.Select(e => new Failure(e.ProjectId, Shorten(e.Error.Message)))]),
                    DetailsOptions),
                now);
            db.MaintenanceRuns.Add(run);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        foreach (var item in summary.NotReady)
        {
            LogNotReady(log, item.Code, item.ProjectId, item.Blockers);
        }

        foreach (var error in summary.Errors)
        {
            LogProjectFailed(log, error.ProjectId, error.Error);
        }

        if (summary.Moving.Count > 0)
        {
            var more = summary.Moving.Count - MessageNames.MaxListed;
            await progress.ReportKeyAsync(
                100,
                MovingKey,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["count"] = summary.Moving.Count.ToString(CultureInfo.InvariantCulture),
                    ["projects"] = string.Join(", ", summary.Moving.Take(MessageNames.MaxListed).Select(m => m.Code))
                        + (more > 0 ? string.Create(CultureInfo.InvariantCulture, $" … (+{more})") : string.Empty),
                },
                ct).ConfigureAwait(false);
        }
        else
        {
            await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
        }

        // ⛔ Збій не ковтається: задача в /jobs має бути Failed (як ProjectRolloverJob).
        if (summary.Errors.Count > 0)
        {
            throw new AggregateException(
                $"Automatic archive marking: failure on {summary.Errors.Count} projects.", summary.Errors.Select(e => e.Error));
        }
    }

    private static string Shorten(string message)
        => message.Length <= MaintenanceRunFailure.MaxErrorLength ? message : message[..MaintenanceRunFailure.MaxErrorLength];

    [LoggerMessage(Level = LogLevel.Debug, Message = "ProjectAutoArchiveJob: project {ProjectCode} ({ProjectId}) is not ready: {Blockers}.")]
    private static partial void LogNotReady(ILogger logger, string projectCode, int projectId, IReadOnlyList<ArchiveBlocker> blockers);

    [LoggerMessage(Level = LogLevel.Error, Message = "ProjectAutoArchiveJob: project {ProjectId} - archive mark failure.")]
    private static partial void LogProjectFailed(ILogger logger, int projectId, Exception exception);

    private sealed record Details(IReadOnlyList<Item> Archived, IReadOnlyList<Failure> Errors);

    private sealed record Item(int ProjectId, string Code);

    private sealed record Failure(int ProjectId, string Error);
}

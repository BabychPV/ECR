// src/Ecr.Api/Health/CalcPurgeHealthCheck.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Картка <c>calcpurge</c> на <c>/health/ready</c>: чи не стоїть нічне прибирання неактуальних прогонів розрахунку
/// (<see cref="SupersededResultsSweepJob"/>, <c>D-560</c>).
/// </summary>
/// <remarks>
/// fx-purge-logfull-degraded (live 11–16.12): прохід шість ночей поспіль зупинявся на журналі транзакцій (FULL без
/// копій журналу) і нічого не видаляв, а журнал обслуговування писав <c>Succeeded</c>, і жодна картка цього не
/// показувала. Тепер такий прохід закривається <c>Degraded</c>, а ця картка — жовта за останнім ЗНАЧУЩИМ проходом
/// (пробував видаляти або завершився не <c>Succeeded</c>), з причиною й дією для адміністратора. Окрема картка,
/// а не <c>db</c>: та віддає лише першу причину, і на стенді її вже займають ключі сесій — зупинене прибирання
/// сховалося б за ними. Лише <c>Degraded</c>, ніколи <c>Unhealthy</c>:
/// тло не виводить інстанс із ротації (той самий принцип, що в <see cref="JobsHealthCheck"/>). Жовтий гасне сам,
/// щойно наступний прохід ВИДАЛЕННЯ завершиться звичайно.
/// <para>
/// ⛔ Огляд #1272 (MED): проходи, що журнал не перевіряють, — dry-run удень і на старті служби
/// (<c>deleteDeferred=outsideWindow</c>), другий у вікні (<c>nightBudgetSpent</c>), вимкнений, <c>DeleteEnabled=false</c> —
/// закриваються <c>Succeeded</c> і жовтий не гасять: інакше перший денний запуск знову ховав би зупинене прибирання.
/// Ознака «пробував видаляти» — та сама, що в нічному бюджеті задачі (<c>"mode":"delete"</c> у подробицях).
/// </para>
/// </remarks>
public sealed partial class CalcPurgeHealthCheck(
    Ecr.Infrastructure.Persistence.EcrDbContext db,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    ILogger<CalcPurgeHealthCheck> logger) : IHealthCheck
{
    /// <summary>Причина: прохід завершився не <c>Succeeded</c> з іншої причини (невідомий статус, збій).</summary>
    public const string Stopped = "stopped";

    /// <summary>Ознака проходу, що пробував видаляти (той самий маркер, що в нічному бюджеті задачі).</summary>
    private const string DeleteModeMarker = "\"mode\":\"delete\"";

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        LastRun? last;
        try
        {
            last = await db.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == SupersededResultsSweepJob.Code && r.FinishedAt != null)
                .Where(r => r.Status != "Succeeded" || (r.DetailsJson != null && r.DetailsJson.Contains(DeleteModeMarker)))
                .OrderByDescending(r => r.StartedAt)
                .Select(r => new LastRun(r.Status, r.DetailsJson, r.StartedAt))
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogStateUnavailable(logger, ex);
            var unknown = await Text(
                "health.calcpurge.unknown",
                "The state of the cleanup of superseded calculation runs could not be read. See the application log.",
                null,
                cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Degraded(unknown);
        }

        var reason = last is null ? null : Evaluate(last.Status, last.DetailsJson);
        if (reason is null)
        {
            var ok = await Text(
                "health.calcpurge.ok", "The cleanup of superseded calculation runs is not blocked.", null, cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Healthy(ok);
        }

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["at"] = last!.StartedAt.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
            ["status"] = last.Status,
        };
        var (key, fallback) = reason switch
        {
            SupersededSweepOutcome.LogBackupRequired => (
                "health.calcpurge.logBackupRequired",
                "The cleanup of superseded calculation runs stopped at {at} without deleting: the transaction log is full and "
                + "only a log backup can free it (FULL recovery model). Take regular transaction log backups or switch the "
                + "database to the SIMPLE recovery model (operations runbook, section 8)."),
            SupersededSweepOutcome.LogFull => (
                "health.calcpurge.logFull",
                "The cleanup of superseded calculation runs stopped at {at}: the transaction log stayed above the pause "
                + "threshold. Check the log size and what holds it (sys.databases.log_reuse_wait_desc)."),
            SupersededSweepOutcome.LogUnknown => (
                "health.calcpurge.logUnknown",
                "The cleanup of superseded calculation runs stopped at {at}: the transaction log usage could not be read, so "
                + "nothing is deleted. See the application log."),
            _ => (
                "health.calcpurge.stopped",
                "The last cleanup of superseded calculation runs ({at}) ended with the status {status}. See the job log "
                + "(superseded-results-sweep) and the operations runbook, section 8."),
        };

        var text = await Text(key, fallback, parameters, cancellationToken).ConfigureAwait(false);
        return HealthCheckResult.Degraded(
            text,
            data: new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["reason"] = reason,
                ["lastRunAt"] = last.StartedAt,
            });
    }

    /// <summary>
    /// Чому останній завершений прохід прибирання робить картку жовтою: <c>null</c> — не робить (<c>Succeeded</c>);
    /// інакше причина зупинки на журналі (<see cref="SupersededSweepOutcome.LogBackupRequired"/>,
    /// <see cref="SupersededSweepOutcome.LogFull"/>, <see cref="SupersededSweepOutcome.LogUnknown"/>) або
    /// <see cref="Stopped"/>.
    /// </summary>
    /// <param name="status">Статус запису журналу обслуговування.</param>
    /// <param name="detailsJson">Подробиці проходу (<see cref="SupersededSweepOutcome.ToJson"/>); чужий вхід — розбір толерантний.</param>
    public static string? Evaluate(string? status, string? detailsJson)
    {
        if (string.Equals(status, "Succeeded", StringComparison.Ordinal))
        {
            return null;
        }

        var stopReason = StopReasonOf(detailsJson);
        return stopReason is SupersededSweepOutcome.LogBackupRequired or SupersededSweepOutcome.LogFull
            or SupersededSweepOutcome.LogUnknown
            ? stopReason
            : Stopped;
    }

    private static string? StopReasonOf(string? detailsJson)
    {
        if (string.IsNullOrWhiteSpace(detailsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(detailsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("stopReason", out var reason)
                   && reason.ValueKind == JsonValueKind.String
                ? reason.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    private sealed record LastRun(string Status, string? DetailsJson, DateTime StartedAt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CalcPurgeHealthCheck: стан нічного прибирання прогонів (itg.MaintenanceRun superseded-results-sweep) не прочитано.")]
    private static partial void LogStateUnavailable(ILogger logger, Exception exception);
}

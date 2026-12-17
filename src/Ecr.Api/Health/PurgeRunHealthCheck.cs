// src/Ecr.Api/Health/PurgeRunHealthCheck.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Спільні правила карток нічних прибирань на <c>/health/ready</c> (<see cref="CalcPurgeHealthCheck"/>,
/// <see cref="SnapshotPurgeHealthCheck"/>): жовта за останнім ЗНАЧУЩИМ проходом задачі (пробував видаляти або
/// завершився не <c>Succeeded</c>), з причиною й дією для адміністратора.
/// </summary>
/// <remarks>
/// fx-purge-logfull-degraded (live 11–16.12): прохід, зупинений журналом транзакцій, закривається <c>Degraded</c>, і
/// картка це показує. Окрема картка, а не <c>db</c>: та віддає лише першу причину. Лише <c>Degraded</c>, ніколи
/// <c>Unhealthy</c>: тло не виводить інстанс із ротації (той самий принцип, що в <see cref="JobsHealthCheck"/>).
/// Жовтий гасне сам, щойно наступний прохід ВИДАЛЕННЯ завершиться звичайно.
/// <para>
/// ⛔ Огляд #1272 (MED): проходи, що журнал не перевіряють (dry-run, вимкнений, <c>DeleteEnabled=false</c>, відкладений),
/// закриваються <c>Succeeded</c> і жовтий не гасять. Ознака «пробував видаляти» — <c>"mode":"delete"</c> у подробицях
/// (обидві задачі пишуть її однаково).
/// </para>
/// <para>✎ debts-1216: спільна база замість копії для другої задачі (огляд #1272 — сліпа пляма прибирання зрізів); картки —
/// у цьому ж файлі (сторож «перевірка не відповідає константою» читає файл картки: запит — тут, у базі).</para>
/// </remarks>
public abstract partial class PurgeRunHealthCheck : IHealthCheck
{
    /// <summary>Причина: прохід завершився не <c>Succeeded</c> з іншої причини (невідомий статус, збій).</summary>
    public const string Stopped = "stopped";

    /// <summary>Ознака проходу, що пробував видаляти (той самий маркер, що в нічному бюджеті задачі).</summary>
    private const string DeleteModeMarker = "\"mode\":\"delete\"";

    private readonly Ecr.Infrastructure.Persistence.EcrDbContext _db;
    private readonly IUiStringCatalog _catalog;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger _logger;
    private readonly PurgeCard _card;

    /// <summary>Картка задачі <paramref name="card"/>.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="catalog">Каталог текстів.</param>
    /// <param name="currentUser">Користувач (мова).</param>
    /// <param name="logger">Журнал.</param>
    /// <param name="card">Задача, ключі й запасні тексти картки.</param>
    protected PurgeRunHealthCheck(
        Ecr.Infrastructure.Persistence.EcrDbContext db,
        IUiStringCatalog catalog,
        ICurrentUser currentUser,
        ILogger logger,
        PurgeCard card)
    {
        _db = db;
        _catalog = catalog;
        _currentUser = currentUser;
        _logger = logger;
        _card = card;
    }

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        LastRun? last;
        try
        {
            last = await _db.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == _card.JobCode && r.FinishedAt != null)
                .Where(r => r.Status != "Succeeded" || (r.DetailsJson != null && r.DetailsJson.Contains(DeleteModeMarker)))
                .OrderByDescending(r => r.StartedAt)
                .Select(r => new LastRun(r.Status, r.DetailsJson, r.StartedAt))
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogStateUnavailable(_logger, _card.JobCode, ex);
            var unknown = await Text("unknown", _card.Unknown, null, cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Degraded(unknown);
        }

        var reason = last is null ? null : Evaluate(last.Status, last.DetailsJson);
        if (reason is null)
        {
            var ok = await Text("ok", _card.Ok, null, cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy(ok);
        }

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["at"] = last!.StartedAt.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
            ["status"] = last.Status,
        };
        var fallback = reason switch
        {
            SupersededSweepOutcome.LogBackupRequired => _card.LogBackupRequired,
            SupersededSweepOutcome.LogFull => _card.LogFull,
            SupersededSweepOutcome.LogUnknown => _card.LogUnknown,
            _ => _card.Stopped,
        };

        var text = await Text(reason, fallback, parameters, cancellationToken).ConfigureAwait(false);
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
    /// <param name="detailsJson">Подробиці проходу; чужий вхід — розбір толерантний.</param>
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
        string suffix, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(_catalog, _currentUser, $"{_card.KeyPrefix}.{suffix}", fallback, parameters, ct);

    private sealed record LastRun(string Status, string? DetailsJson, DateTime StartedAt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Картка прибирання: стан задачі {JobCode} (itg.MaintenanceRun) не прочитано.")]
    private static partial void LogStateUnavailable(ILogger logger, string jobCode, Exception exception);
}

/// <summary>Картка прибирання: задача, префікс ключів <c>&lt;префікс&gt;.ok|unknown|stopped|logFull|…</c> і запасні тексти (en).</summary>
/// <param name="JobCode">Код задачі в журналі обслуговування.</param>
/// <param name="KeyPrefix">Префікс ключів каталогу.</param>
/// <param name="Ok">Не заблоковано.</param>
/// <param name="Unknown">Стан не прочитано.</param>
/// <param name="LogBackupRequired">Зупинено: потрібні копії журналу.</param>
/// <param name="LogFull">Зупинено: журнал понад поріг.</param>
/// <param name="LogUnknown">Зупинено: заповненість журналу не прочитано.</param>
/// <param name="Stopped">Інший не-<c>Succeeded</c> статус.</param>
public sealed record PurgeCard(
    string JobCode, string KeyPrefix, string Ok, string Unknown, string LogBackupRequired, string LogFull, string LogUnknown,
    string Stopped);

/// <summary>
/// Картка <c>calcpurge</c> на <c>/health/ready</c>: чи не стоїть нічне прибирання неактуальних прогонів розрахунку
/// (<see cref="SupersededResultsSweepJob"/>, <c>D-560</c>).
/// </summary>
/// <remarks>
/// fx-purge-logfull-degraded (live 11–16.12): прохід шість ночей поспіль зупинявся на журналі транзакцій (FULL без
/// копій журналу) і нічого не видаляв, а журнал обслуговування писав <c>Succeeded</c>, і жодна картка цього не
/// показувала. Правила картки — <see cref="PurgeRunHealthCheck"/> (спільні з <see cref="SnapshotPurgeHealthCheck"/>).
/// </remarks>
public sealed class CalcPurgeHealthCheck(
    Ecr.Infrastructure.Persistence.EcrDbContext db,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    ILogger<CalcPurgeHealthCheck> logger,
    Ecr.Domain.Abstractions.IClock clock)
    : PurgeRunHealthCheck(db, catalog, currentUser, logger, Card)
{
    /// <summary>Причина: кандидати є, а видалення не було понад добу (заглушка [TEST]-коміту).</summary>
    public const string NotDeleting = "notDeleting";

    internal DateTime Now => clock.UtcNow;

    private static readonly PurgeCard Card = new(
        SupersededResultsSweepJob.Code,
        "health.calcpurge",
        Ok: "The cleanup of superseded calculation runs is not blocked.",
        Unknown: "The state of the cleanup of superseded calculation runs could not be read. See the application log.",
        LogBackupRequired: "The cleanup of superseded calculation runs stopped at {at} without deleting: the transaction log is full and "
            + "only a log backup can free it (FULL recovery model). Take regular transaction log backups or switch the "
            + "database to the SIMPLE recovery model (operations runbook, section 8).",
        LogFull: "The cleanup of superseded calculation runs stopped at {at}: the transaction log stayed above the pause "
            + "threshold. Check the log size and what holds it (sys.databases.log_reuse_wait_desc).",
        LogUnknown: "The cleanup of superseded calculation runs stopped at {at}: the transaction log usage could not be read, so "
            + "nothing is deleted. See the application log.",
        Stopped: "The last cleanup of superseded calculation runs ({at}) ended with the status {status}. See the job log "
            + "(superseded-results-sweep) and the operations runbook, section 8.");
}

/// <summary>
/// ✎ debts-1216 (огляд #1272): картка <c>snapshotpurge</c> на <c>/health/ready</c> — чи не стоїть прибирання старих зрізів
/// подання (<see cref="SubmissionSnapshotRetentionJob"/>, AN-134). Та сама сліпа пляма, що була в прибиранні прогонів:
/// видалення, зупинене журналом транзакцій, тепер закривається <c>Degraded</c> із причиною, і ця картка його показує.
/// </summary>
public sealed class SnapshotPurgeHealthCheck(
    Ecr.Infrastructure.Persistence.EcrDbContext db,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    ILogger<SnapshotPurgeHealthCheck> logger)
    : PurgeRunHealthCheck(db, catalog, currentUser, logger, Card)
{
    private static readonly PurgeCard Card = new(
        SubmissionSnapshotRetentionJob.Code,
        "health.snapshotpurge",
        Ok: "The cleanup of old submission snapshots is not blocked.",
        Unknown: "The state of the cleanup of old submission snapshots could not be read. See the application log.",
        LogBackupRequired: "The cleanup of old submission snapshots stopped at {at} without deleting: the transaction log is full and "
            + "only a log backup can free it (FULL recovery model). Take regular transaction log backups or switch the "
            + "database to the SIMPLE recovery model (operations runbook, section 8).",
        LogFull: "The cleanup of old submission snapshots stopped at {at}: the transaction log is above the threshold. Check the "
            + "log size and what holds it (sys.databases.log_reuse_wait_desc).",
        LogUnknown: "The cleanup of old submission snapshots stopped at {at}: the transaction log usage could not be read, so "
            + "nothing is deleted. See the application log.",
        Stopped: "The last cleanup of old submission snapshots ({at}) ended with the status {status}. See the job log "
            + "(submission-snapshot-retention) and the operations runbook, section 8.");
}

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
    /// <summary>Reason: the pass finished not as <c>Succeeded</c> for another reason (unknown status, failure).</summary>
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
            // ✎ Review L #1295 (MED): deletion switched off by a key — a deliberate dry-run: a separate informational state (green),
            // not notDeleting.
            if (InformationalReason() is { } info && _card.DryRunOnly is { } infoText)
            {
                var informational = await Text(info, infoText, null, cancellationToken).ConfigureAwait(false);
                return HealthCheckResult.Healthy(
                    informational, new Dictionary<string, object>(StringComparer.Ordinal) { ["reason"] = info });
            }

            Stale? stale;
            try
            {
                stale = await NotDeletingAsync(_db, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogStateUnavailable(_logger, _card.JobCode, ex);
                var unknown = await Text("unknown", _card.Unknown, null, cancellationToken).ConfigureAwait(false);
                return HealthCheckResult.Degraded(unknown);
            }

            if (stale is not null && _card.NotDeleting is { } notDeletingText)
            {
                var staleText = await Text(
                        CalcPurgeHealthCheck.NotDeleting,
                        notDeletingText,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["since"] = stale.Since.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
                            ["candidates"] = stale.Candidates.ToString(CultureInfo.InvariantCulture),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                return HealthCheckResult.Degraded(
                    staleText,
                    data: new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["reason"] = CalcPurgeHealthCheck.NotDeleting,
                        ["lastDeletedAt"] = stale.Since,
                        ["candidates"] = stale.Candidates,
                    });
            }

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
    /// <param name="status">Status of the maintenance journal record.</param>
    /// <param name="detailsJson">Pass details; foreign input — parsing is tolerant.</param>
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

    /// <summary>Прибирання «не зупинене», але й не видаляє: кандидати є, останнє звичайне видалення — <paramref name="Since"/>.</summary>
    /// <param name="Since">Старт останнього проходу, що видаляв або доїв усе (або перший прохід задачі).</param>
    /// <param name="Candidates">Скільки прогонів чекає за останнім проходом.</param>
    protected sealed record Stale(DateTime Since, int Candidates);

    /// <summary>Правило «кандидати є, а видалення немає задовго»; база — <c>null</c> (картка його не має).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Скасування.</param>
    protected virtual Task<Stale?> NotDeletingAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, CancellationToken ct)
        => Task.FromResult<Stale?>(null);

    /// <summary>Informational (green) state instead of "not blocked"; the base has <c>null</c>.</summary>
    protected virtual string? InformationalReason() => null;

    /// <summary>Integer field <paramref name="name"/> of the pass details; foreign input — <c>null</c>.</summary>
    /// <param name="detailsJson">Details.</param>
    /// <param name="name">Field name.</param>
    protected static int? IntField(string? detailsJson, string name)
    {
        if (string.IsNullOrWhiteSpace(detailsJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(detailsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty(name, out var value)
                   && value.ValueKind == JsonValueKind.Number
                   && value.TryGetInt32(out var number)
                ? number
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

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
    string Stopped)
{
    /// <summary>Кандидати є, а видалення немає понад поріг (<c>{since}</c>, <c>{candidates}</c>); <c>null</c> — правила немає.</summary>
    public string? NotDeleting { get; init; }

    /// <summary>Інформаційний стан: видалення вимкнено ключем (прохід лише лічить); <c>null</c> — стану немає.</summary>
    public string? DryRunOnly { get; init; }
}

/// <summary>
/// <c>calcpurge</c> card on <c>/health/ready</c>: whether the nightly cleanup of stale calculation runs is stuck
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
    Ecr.Domain.Abstractions.IClock clock,
    IConfiguration configuration)
    : PurgeRunHealthCheck(db, catalog, currentUser, logger, Card)
{
    /// <summary>
    /// Informational state (card is green): cleanup or deletion switched off by a key
    /// (<c>Calculations:SupersededPurge:Enabled</c>/<c>DeleteEnabled</c> = <c>false</c>) — a deliberate dry-run.
    /// </summary>
    public const string DryRunOnly = "dryRunOnly";

    private readonly Ecr.Infrastructure.Persistence.SupersededPurgeOptions _options =
        Ecr.Infrastructure.Persistence.SupersededPurgeOptions.Read(configuration);

    /// <inheritdoc />
    protected override string? InformationalReason()
        => _options.Enabled && _options.DeleteEnabled ? null : DryRunOnly;

    /// <summary>
    /// Reason: runs are waiting for cleanup (the last pass counts them), but there was no regular deletion pass beyond
    /// the threshold <c>Calculations:SupersededPurge:NotDeletingAfterHours</c> (default 48 h).
    /// </summary>
    /// <remarks>
    /// ✎ fx-calc-purge-schedule (live 17.12): проходи поза вікном лише лічать (<c>outsideWindow</c>) і закриваються
    /// <c>Succeeded</c> — картка писала «не заблоковано», хоча 115 996 рядків не видалялись.
    /// </remarks>
    public const string NotDeleting = "notDeleting";

    /// <inheritdoc />
    /// <remarks>
    /// «Звичайний» прохід — видалення (<c>mode=delete</c>), що або видалило хоч один пакет, або доїло все
    /// (<c>complete=true</c>). Без такого в журналі — відлік від першого проходу задачі (свіжа база не жовтіє одразу).
    /// Кандидати — з останнього проходу, що їх лічив (пропущений <c>busy</c>/<c>calcRunning</c> їх не лічить).
    /// </remarks>
    protected override async Task<Stale?> NotDeletingAsync(
        Ecr.Infrastructure.Persistence.EcrDbContext db, CancellationToken ct)
    {
        var code = SupersededResultsSweepJob.Code;
        var skipped = $"\"mode\":\"{SupersededSweepOutcome.SkippedMode}\"";
        var latest = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == code && r.FinishedAt != null
                        && (r.DetailsJson == null || !r.DetailsJson.Contains(skipped)))
            .OrderByDescending(r => r.StartedAt)
            .Select(r => r.DetailsJson)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (IntField(latest, "runCandidates") is not { } candidates || candidates <= 0)
        {
            return null;
        }

        var cleared = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == code && r.FinishedAt != null && r.DetailsJson != null
                        && r.DetailsJson.Contains("\"mode\":\"delete\"")
                        && (r.DetailsJson.Contains("\"complete\":true")
                            || !(r.DetailsJson.Contains("\"batches\":0,") || r.DetailsJson.Contains("\"batches\":0}"))))
            .OrderByDescending(r => r.StartedAt)
            .Select(r => (DateTime?)r.StartedAt)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var since = cleared
                    ?? await db.MaintenanceRuns.AsNoTracking()
                        .Where(r => r.JobCode == code)
                        .MinAsync(r => (DateTime?)r.StartedAt, ct).ConfigureAwait(false);

        return since is { } at && clock.UtcNow - at > _options.NotDeletingAfter ? new Stale(at, candidates) : null;
    }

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
            + "(superseded-results-sweep) and the operations runbook, section 8.")
    {
        NotDeleting = "The cleanup of superseded calculation runs has deleted nothing since {since}, although {candidates} runs "
            + "are waiting. Check that the service runs during the night window (Jobs, Schedules tab) "
            + "and the job log (superseded-results-sweep).",
        DryRunOnly = "Deletion by the cleanup of superseded calculation runs is switched off "
            + "(Calculations:SupersededPurge:Enabled or DeleteEnabled = false): passes only count candidates.",
    };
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

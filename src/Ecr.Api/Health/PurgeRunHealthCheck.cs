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
/// Shared rules of the nightly cleanup cards on <c>/health/ready</c> (<see cref="CalcPurgeHealthCheck"/>,
/// <see cref="SnapshotPurgeHealthCheck"/>): yellow by the last SIGNIFICANT run of the job (tried to delete or
/// finished not as <c>Succeeded</c>), with a reason and an action for the administrator.
/// </summary>
/// <remarks>
/// fx-purge-logfull-degraded (live 11–16.12): a pass stopped by the transaction log is closed as <c>Degraded</c>, and
/// the card shows it. A separate card, not <c>db</c>: that one returns only the first reason. Only <c>Degraded</c>, never
/// <c>Unhealthy</c>: the background does not take the instance out of rotation (the same principle as in <see cref="JobsHealthCheck"/>).
/// The yellow clears by itself as soon as the next DELETION pass completes normally.
/// <para>
/// ⛔ Review #1272 (MED): passes that do not check the log (dry-run, disabled, <c>DeleteEnabled=false</c>, deferred)
/// are closed as <c>Succeeded</c> and do not clear the yellow. The "tried to delete" marker is <c>"mode":"delete"</c> in the details
/// (both jobs write it identically).
/// </para>
/// <para>✎ debts-1216: a shared base instead of a copy for the second job (review #1272 — blind spot of snapshot cleanup); the cards are
/// in this same file (the guard "check does not answer with a constant" reads the card file: the query is here, in the base).</para>
/// </remarks>
public abstract partial class PurgeRunHealthCheck : IHealthCheck
{
    /// <summary>Reason: the pass finished not as <c>Succeeded</c> for another reason (unknown status, failure).</summary>
    public const string Stopped = "stopped";

    /// <summary>Marker of a pass that tried to delete (the same marker as in the job's nightly budget).</summary>
    private const string DeleteModeMarker = "\"mode\":\"delete\"";

    private readonly Ecr.Infrastructure.Persistence.EcrDbContext _db;
    private readonly IUiStringCatalog _catalog;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger _logger;
    private readonly PurgeCard _card;

    /// <summary>Card of the job <paramref name="card"/>.</summary>
    /// <param name="db">Context.</param>
    /// <param name="catalog">Text catalog.</param>
    /// <param name="currentUser">User (language).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="card">The job, keys and fallback texts of the card.</param>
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
    /// Why the last completed cleanup pass makes the card yellow: <c>null</c> — it does not (<c>Succeeded</c>);
    /// otherwise the reason for stopping on the log (<see cref="SupersededSweepOutcome.LogBackupRequired"/>,
    /// <see cref="SupersededSweepOutcome.LogFull"/>, <see cref="SupersededSweepOutcome.LogUnknown"/>) or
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

    /// <summary>Cleanup is "not stopped" but not deleting either: there are candidates, the last regular deletion was <paramref name="Since"/>.</summary>
    /// <param name="Since">Start of the last pass that deleted or finished everything (or the job's first pass).</param>
    /// <param name="Candidates">How many runs are waiting after the last pass.</param>
    protected sealed record Stale(DateTime Since, int Candidates);

    /// <summary>The rule "there are candidates but no deletion for a long time"; the base has <c>null</c> (the card does not have it).</summary>
    /// <param name="db">Context.</param>
    /// <param name="ct">Cancellation.</param>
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

/// <summary>Cleanup card: the job, the key prefix <c>&lt;prefix&gt;.ok|unknown|stopped|logFull|…</c> and fallback texts (en).</summary>
/// <param name="JobCode">Job code in the maintenance journal.</param>
/// <param name="KeyPrefix">Catalog key prefix.</param>
/// <param name="Ok">Not blocked.</param>
/// <param name="Unknown">State not read.</param>
/// <param name="LogBackupRequired">Stopped: log backups are required.</param>
/// <param name="LogFull">Stopped: the log is above the threshold.</param>
/// <param name="LogUnknown">Stopped: log fullness not read.</param>
/// <param name="Stopped">Another non-<c>Succeeded</c> status.</param>
public sealed record PurgeCard(
    string JobCode, string KeyPrefix, string Ok, string Unknown, string LogBackupRequired, string LogFull, string LogUnknown,
    string Stopped)
{
    /// <summary>There are candidates but no deletion beyond the threshold (<c>{since}</c>, <c>{candidates}</c>); <c>null</c> — no such rule.</summary>
    public string? NotDeleting { get; init; }

    /// <summary>Informational state: deletion switched off by a key (the pass only counts); <c>null</c> — no such state.</summary>
    public string? DryRunOnly { get; init; }
}

/// <summary>
/// <c>calcpurge</c> card on <c>/health/ready</c>: whether the nightly cleanup of stale calculation runs is stuck
/// (<see cref="SupersededResultsSweepJob"/>, <c>D-560</c>).
/// </summary>
/// <remarks>
/// fx-purge-logfull-degraded (live 11–16.12): the pass stopped on the transaction log (FULL without
/// log backups) six nights in a row and deleted nothing, while the maintenance journal wrote <c>Succeeded</c>, and no card
/// showed it. The card rules are <see cref="PurgeRunHealthCheck"/> (shared with <see cref="SnapshotPurgeHealthCheck"/>).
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
    /// ✎ fx-calc-purge-schedule (live 17.12): passes outside the window only count (<c>outsideWindow</c>) and are closed as
    /// <c>Succeeded</c> — the card said "not blocked" although 115 996 rows were not being deleted.
    /// </remarks>
    public const string NotDeleting = "notDeleting";

    /// <inheritdoc />
    /// <remarks>
    /// A "regular" pass is a deletion (<c>mode=delete</c>) that either deleted at least one batch or finished everything
    /// (<c>complete=true</c>). Without one in the journal — the countdown starts from the job's first pass (a fresh database does not turn yellow at once).
    /// Candidates — from the last pass that counted them (a skipped <c>busy</c>/<c>calcRunning</c> one does not count them).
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
/// ✎ debts-1216 (review #1272): the <c>snapshotpurge</c> card on <c>/health/ready</c> — whether cleanup of old submission
/// snapshots is stuck (<see cref="SubmissionSnapshotRetentionJob"/>, AN-134). The same blind spot that existed in run cleanup:
/// deletion stopped by the transaction log is now closed as <c>Degraded</c> with a reason, and this card shows it.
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

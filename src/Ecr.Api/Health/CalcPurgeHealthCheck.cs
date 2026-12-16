// src/Ecr.Api/Health/CalcPurgeHealthCheck.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;

namespace Ecr.Api.Health;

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
    ILogger<CalcPurgeHealthCheck> logger)
    : PurgeRunHealthCheck(db, catalog, currentUser, logger, Card)
{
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

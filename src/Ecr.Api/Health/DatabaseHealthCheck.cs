using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// DB state: edition, version, RCSI, filegroups, partition reserve.
/// </summary>
/// <remarks>
/// **Must report the current edition mode and what the system
/// loses in it** — for example "index rebuild requires a maintenance window"
/// (ARCH-7 item 5). A health check that says only "healthy" does not help the administrator
/// understand why the nightly operation behaves differently than in the test.
/// </remarks>
public sealed class DatabaseHealthCheck(
    ISqlCapabilities capabilities,
    Ecr.Infrastructure.Persistence.EcrDbContext db,
    Ecr.Domain.Abstractions.IClock clock,
    IUiStringCatalog catalog,
    ICurrentUser currentUser,
    DataProtectionKeyProtection keyProtection,
    IHostEnvironment? environment = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
    HealthResultCache? cache = null) : IHealthCheck
{
    /// <summary>How many free partitions ahead are considered sufficient.</summary>
    /// <remarks>
    /// Fewer than two is Degraded, and this must be learned at startup, not
    /// at night, when archiving runs into a missing boundary.
    /// </remarks>
    private const int MinimumPartitionsAhead = 2;

    /// <summary>Fallback text for the key <c>health.db.limitation.dataProtectionKeys</c>.</summary>
    private const string UnprotectedKeysFallback =
        "Session keys are stored unencrypted in sec.DataProtectionKey: no certificate is configured "
        + "(Auth:DataProtection:CertificateThumbprint). Restrict the table to the service account with DENY for everyone else.";

    /// <summary>The script that enables RCSI (deployment runs it BEFORE the application starts).</summary>
    internal const string RcsiScript = "Sql/06-rcsi.sql";

    /// <summary>F139: field with the state of <c>CE_FEEDBACK_FOR_EXPRESSIONS</c>; deployment switches it off.</summary>
    private const string ExpressionFeedbackField = "ceFeedbackForExpressions";

    /// <summary>Filegroups without which the physical model does not work.</summary>
    private static readonly string[] RequiredFilegroups =
        ["DATA_HOT", "DATA_ARCHIVE", "AUDIT", "INDEXES"];

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        // ⛔ P1-03 (AUDIT-2026-10-09b): the check has the `ready` tag, i.e. it runs on every anonymous
        // probe: `sys.filegroups`, the partition reserve, `sys.databases`, the limitations and the whole ring of
        // `DataProtectionKeys.Xml` — in its own scope and connection. The cache is the same as in
        // `JobsHealthCheck` (TTL `HealthResultCache.Ttl`, single-flight); U18 is not violated:
        // RCSI is still read with a live query, just no more often than once per TTL.
        if (cache is null)
        {
            return await ComputeAsync(cancellationToken).ConfigureAwait(false);
        }

        var language = await catalog.ResolveLanguageAsync(currentUser.Language, cancellationToken).ConfigureAwait(false);
        return await cache.GetOrAddAsync($"ready:db:{language}", ComputeAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HealthCheckResult> ComputeAsync(CancellationToken cancellationToken)
    {
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["edition"] = capabilities.EditionName,
            ["effectiveMode"] = capabilities.EffectiveMode.ToString(),
            ["majorVersion"] = capabilities.ProductMajorVersion,
            ["rcsi"] = capabilities.IsReadCommittedSnapshotOn,
            ["archiveBatchSize"] = capabilities.ArchiveBatchSize,
        };

        try
        {
            var filegroups = await db.Database
                .SqlQueryRaw<string>("SELECT name AS Value FROM sys.filegroups")
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            data["filegroups"] = filegroups;

            var missing = RequiredFilegroups
                .Where(fg => !filegroups.Contains(fg, StringComparer.OrdinalIgnoreCase))
                .ToList();
            data["missingFilegroups"] = missing;

            var partitionsAhead = await PartitionsAheadAsync(cancellationToken).ConfigureAwait(false);
            data["partitionsAhead"] = partitionsAhead;

            // ✎ PSS-L6b: the nightly PartitionCheck warning about rows in the edge partitions — data for the card only,
            // it does not change the status (runbook §7.5).
            await AddEdgeWarningAsync(data, cancellationToken).ConfigureAwait(false);

            // ⛔ U18: RCSI — by a LIVE query, not from the startup probe. The probe reads it
            // once per process, so after `06-rcsi.sql` (runbook §5) the check
            // stayed red until the service restarted, and RCSI switched off on the fly
            // was shown as green. The query is one `sys.databases` row, cheaper than
            // `sys.filegroups` above.
            var rcsi = await ReadCommittedSnapshotOnAsync(cancellationToken).ConfigureAwait(false);
            data["rcsi"] = rcsi;

            // F139: information only, never a status. No field on a server that does not know the setting.
            if (await ExpressionFeedbackOnAsync(cancellationToken).ConfigureAwait(false) is { } feedback)
            {
                data[ExpressionFeedbackField] = feedback;
            }

            data["limitations"] = await LimitationsAsync(rcsi, cancellationToken).ConfigureAwait(false);

            // F413: every finding is named. One that returned at once hid the next until it was repaired. The most serious are asked first:
            // the first one gives the public reason.
            var findings = new List<Finding>();

            if (!rcsi)
            {
                // Not Degraded but Unhealthy: without RCSI the peak of the last day of the period
                // runs into locking (D-29), and this is not "slightly worse" but
                // inoperability on the one day when the system is needed.
                // D-102/FR-7.9: the administrator must immediately see WHAT to run. The link
                // to the script is not a translation, so it is appended in code to the catalog text.
                var message = await Text(
                    "health.db.rcsiDisabled", "RCSI is disabled.", null, cancellationToken)
                    .ConfigureAwait(false);
                findings.Add(new Finding(HealthStatus.Unhealthy, PublicHealthReason.RcsiDisabled, $"{message} [{RcsiScript}]"));
            }

            if (missing.Count > 0)
            {
                var message = await Text(
                    "health.db.missingFilegroups", "Missing filegroups: {names}.",
                    Param("names", string.Join(", ", missing)), cancellationToken)
                    .ConfigureAwait(false);
                findings.Add(new Finding(HealthStatus.Unhealthy, PublicHealthReason.FilegroupsMissing, message));
            }

            // ⛔ S11: in Production an unprotected ring starts only with the explicit consent
            // `Auth:DataProtection:AllowUnprotectedKeys` (one-off stands, startup
            // writes Critical). Degraded, not Unhealthy (coordinator's decision):
            // the stand stays operational, but the state is not green and the reason is named.
            // After the Unhealthy checks — they matter more than this state. The text is the same
            // catalog key as the limitation: the fact is the same.
            if (!keyProtection.IsProtected && environment?.IsProduction() == true)
            {
                var message = await Text(
                    "health.db.limitation.dataProtectionKeys", UnprotectedKeysFallback, null, cancellationToken)
                    .ConfigureAwait(false);
                findings.Add(new Finding(HealthStatus.Degraded, PublicHealthReason.SessionKeysUnprotected, message));
            }

            // D-267: ring keys encrypted with a certificate the service cannot
            // use (neither the current one nor from PreviousCertificateThumbprints) are
            // irrecoverably unreadable, while the failure is silent. Thumbprints only, no secrets.
            if (keyProtection.IsProtected)
            {
                var xml = await db.DataProtectionKeys.AsNoTracking()
                    .Select(k => k.Xml).ToListAsync(cancellationToken).ConfigureAwait(false);
                var readable = new HashSet<string>(
                    keyProtection.ReadableThumbprints ?? [], StringComparer.OrdinalIgnoreCase);
                if (keyProtection.CertificateThumbprint is { } own)
                {
                    readable.Add(own);
                }

                var unreadable = DataProtectionKeyProtection.ThumbprintsInKeyRing(xml.OfType<string>())
                    .Where(t => !readable.Contains(t)).Order(StringComparer.Ordinal).ToList();
                data["unreadableKeyCertificates"] = unreadable;
                if (unreadable.Count > 0)
                {
                    findings.Add(new Finding(
                        HealthStatus.Degraded,
                        PublicHealthReason.KeyCertificateUnavailable,
                        "Data Protection key ring holds keys encrypted with certificate(s) that are not available to the service: "
                        + string.Join(", ", unreadable)
                        + ". Install them in LocalMachine\\My and list the thumbprints in "
                        + "Auth:DataProtection:PreviousCertificateThumbprints, otherwise sessions and channel secrets protected by them cannot be read."));
                }
            }

            if (partitionsAhead < MinimumPartitionsAhead)
            {
                var message = await Text(
                    "health.db.partitionsLow", "Partitions ahead: {count} — below the minimum of {minimum}.",
                    Params(
                        ("count", partitionsAhead.ToString(CultureInfo.InvariantCulture)),
                        ("minimum", MinimumPartitionsAhead.ToString(CultureInfo.InvariantCulture))),
                    cancellationToken)
                    .ConfigureAwait(false);
                findings.Add(new Finding(HealthStatus.Degraded, PublicHealthReason.PartitionsLow, message));
            }

            // R2-rescope: size of ext.RawDataPoint against the review threshold (sys.partitions, 10 min cache).
            // A failure of the estimate itself does not make the DB Unhealthy — it is a reference indicator.
            var threshold = configuration?.GetValue<long?>(RawDataPointHealth.ThresholdConfigKey)
                ?? RawDataPointHealth.DefaultThreshold;
            long? rawRows = null;
            try
            {
                rawRows = await RawDataPointHealth.ApproximateRowsAsync(db, clock.UtcNow, cancellationToken)
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // reference indicator: a failure does not spoil the DB check
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                data["rawDataPointRowsError"] = ex.GetType().Name;
            }

            if (rawRows is { } rows)
            {
                data["rawDataPointRows"] = rows;
                data["rawDataPointWarnRows"] = threshold;
                var (rawStatus, rawKey) = RawDataPointHealth.Evaluate(rows, threshold);
                if (rawKey is not null)
                {
                    var message = await Text(
                        rawKey,
                        rawKey == RawDataPointHealth.OverThresholdKey
                            ? "ext.RawDataPoint holds about {rows} rows: the R2 review threshold of {threshold} is exceeded."
                            : "ext.RawDataPoint holds about {rows} rows and is approaching the R2 review threshold of {threshold}.",
                        RawDataPointHealth.Parameters(rows, threshold), cancellationToken)
                        .ConfigureAwait(false);
                    findings.Add(new Finding(rawStatus, rawStatus == HealthStatus.Degraded ? PublicHealthReason.RawDataVolume : null, message));
                }
            }

            if (findings.Count > 0)
            {
                if (findings[0].Reason is { } reason)
                {
                    data[PublicHealthReason.DataKey] = reason;
                }

                return new HealthCheckResult(
                    findings.Min(finding => finding.Status), string.Join(" ", findings.Select(finding => finding.Text)), data: data);
            }

            var available = await Text("health.db.available", "Database is available.", null, cancellationToken)
                .ConfigureAwait(false);
            return HealthCheckResult.Healthy(available, data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = await Text(
                "health.db.unavailable", "Database is unavailable.", null, cancellationToken)
                .ConfigureAwait(false);
            data[PublicHealthReason.DataKey] = PublicHealthReason.DatabaseUnavailable;
            return HealthCheckResult.Unhealthy(message, ex, data);
        }
    }

    /// <summary>One thing the check has found; without a reason it is a note and does not change the status.</summary>
    private sealed record Finding(HealthStatus Status, string? Reason, string Text);

    /// <summary>Wrapper over <see cref="HealthCatalogText.ResolveAsync"/> with its own catalog/user.</summary>
    private Task<string> Text(
        string key, string fallback, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct)
        => HealthCatalogText.ResolveAsync(catalog, currentUser, key, fallback, parameters, ct);

    private static Dictionary<string, string> Param(string name, string value) => new(1) { [name] = value };

    private static Dictionary<string, string> Params(params (string Name, string Value)[] pairs)
    {
        var result = new Dictionary<string, string>(pairs.Length);
        foreach (var (name, value) in pairs)
        {
            result[name] = value;
        }

        return result;
    }

    /// <summary>
    /// Кладе в <paramref name="data"/> <c>edgeWarning</c> (і, якщо він є, <c>edgeRowsFirst</c>/<c>edgeRowsLast</c>)
    /// з подробиць останнього завершеного прогону <c>partition-check</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Довідковий показник: відсутність прогону, нечитний JSON чи збій читання дають <c>edgeWarning = false</c> і
    /// не псують перевірку БД. Один рядок за індексом <c>JobCode</c>/<c>StartedAt</c>; результат живе в кеші перевірки.
    /// </remarks>
    private async Task AddEdgeWarningAsync(Dictionary<string, object> data, CancellationToken cancellationToken)
    {
        var warning = false;
        try
        {
            var details = await db.MaintenanceRuns.AsNoTracking()
                .Where(r => r.JobCode == Ecr.Infrastructure.Jobs.PartitionCheckJob.Code && r.FinishedAt != null)
                .OrderByDescending(r => r.StartedAt)
                .Select(r => r.DetailsJson)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(details))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(details);
                var root = doc.RootElement;
                warning = root.TryGetProperty("edgeWarning", out var flag) && flag.ValueKind == System.Text.Json.JsonValueKind.True;
                if (warning && root.TryGetProperty("edgeRows", out var rows))
                {
                    if (rows.TryGetProperty("first", out var first) && first.TryGetInt64(out var firstRows))
                    {
                        data["edgeRowsFirst"] = firstRows;
                    }

                    if (rows.TryGetProperty("last", out var last) && last.TryGetInt64(out var lastRows))
                    {
                        data["edgeRowsLast"] = lastRows;
                    }
                }
            }
        }
#pragma warning disable CA1031 // reference indicator: a failure does not spoil the DB check
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            data["edgeWarningError"] = ex.GetType().Name;
        }

        data["edgeWarning"] = warning;
    }

    /// <summary>Whether RCSI is enabled for the current database — now, not at process start.</summary>
    /// <remarks>
    /// ⚠ From <c>sys.databases</c>, like the startup probe (<c>SqlCapabilitiesProbe</c>, <c>Q-052</c>):
    /// <c>DATABASEPROPERTYEX(…, 'IsReadCommittedSnapshotOn')</c> has no such property.
    /// </remarks>
    private async Task<bool> ReadCommittedSnapshotOnAsync(CancellationToken cancellationToken)
    {
        var flags = await db.Database
            .SqlQueryRaw<int>(
                "SELECT CAST(is_read_committed_snapshot_on AS int) AS Value FROM sys.databases WHERE name = DB_NAME()")
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return flags.Count > 0 && flags[0] == 1;
    }

    /// <summary>Whether <c>CE_FEEDBACK_FOR_EXPRESSIONS</c> is on; <c>null</c> - the server does not know it (before 2025).</summary>
    private async Task<bool?> ExpressionFeedbackOnAsync(CancellationToken cancellationToken)
    {
        var flags = await db.Database
            .SqlQueryRaw<int>(
                "SELECT CASE WHEN CONVERT(nvarchar(60), value) IN (N'0', N'OFF') THEN 0 ELSE 1 END AS Value "
                + "FROM sys.database_scoped_configurations WHERE name = N'CE_FEEDBACK_FOR_EXPRESSIONS'")
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return flags.Count > 0 ? flags[0] == 1 : null;
    }

    /// <summary>Скільки меж партиціонування лежить попереду поточного періоду.</summary>
    private async Task<int> PartitionsAheadAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var currentKey = (now.Year * 100) + now.Month;

        var ahead = await db.Database
            .SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value
                FROM sys.partition_range_values rv
                JOIN sys.partition_functions pf ON pf.function_id = rv.function_id
                WHERE pf.name = 'pf_ByPeriodKey' AND CAST(rv.value AS int) > {0}
                """,
                currentKey)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return ahead.Count > 0 ? ahead[0] : 0;
    }

    /// <summary>
    /// What is unavailable in the current mode — for display in `/health/db`
    /// (`Q-304`).
    /// </summary>
    /// <remarks>
    /// ⛔ Раніше йшло через `probe.Limitations()` — рядковий метод самого
    /// `SqlCapabilitiesProbe` (`Ecr.Infrastructure`), готовий український
    /// текст призначений для ЛОГУ (`StartupSequence.cs`, інший, легітимний
    /// українськомовний споживач — залишений без змін). Той самий готовий
    /// рядок ішов і сюди, у клієнтську відповідь — звідси й був сирий
    /// український текст незалежно від мови інтерфейсу. `capabilities`
    /// (`ISqlCapabilities`) уже несе прапорці напряму
    /// (`SupportsOnlineIndexRebuild`, `SupportsResourceGovernor`,
    /// `IsReadCommittedSnapshotOn`, `ArchiveBatchSize`) — a runtime type check
    /// (`is SqlCapabilitiesProbe`) is not needed at all.
    /// </remarks>
    private async Task<IReadOnlyList<string>> LimitationsAsync(bool rcsi, CancellationToken ct)
    {
        var list = new List<string>();

        if (!capabilities.SupportsOnlineIndexRebuild)
        {
            list.Add(await Text(
                "health.db.limitation.onlineIndexRebuild",
                "Online index rebuild requires a maintenance window (ONLINE = ON is not available).",
                null, ct).ConfigureAwait(false));
        }

        if (!capabilities.SupportsResourceGovernor)
        {
            list.Add(await Text(
                "health.db.limitation.resourceGovernor",
                "Background jobs are not isolated from the interactive peak (no Resource Governor).",
                null, ct).ConfigureAwait(false));
        }

        if (!rcsi)
        {
            list.Add(await Text(
                "health.db.limitation.rcsi",
                "RCSI is disabled: reads will block writes during the peak of the last day of the period.",
                null, ct).ConfigureAwait(false));
        }

        // ⛔ `MI-01`/`D14-08`: a temporary decision must not become an invisible
        // permanent one. The keys that sign the session sit in `sec.DataProtectionKey`
        // in the open until there is a certificate, and the only protection against reading them is
        // database permissions. The administrator must learn about this from health, not from
        // an audit.
        if (!keyProtection.IsProtected)
        {
            list.Add(await Text(
                "health.db.limitation.dataProtectionKeys", UnprotectedKeysFallback, null, ct).ConfigureAwait(false));
        }

        list.Add(await Text(
            "health.db.limitation.archiveBatchSize",
            "Archive batch size: {size}.",
            Param("size", capabilities.ArchiveBatchSize.ToString(CultureInfo.InvariantCulture)),
            ct).ConfigureAwait(false));

        return list;
    }
}

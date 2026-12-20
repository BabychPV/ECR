using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Short neutral state reason for anonymous <c>/health/ready</c> (A2-11).
/// </summary>
/// <remarks>
/// ⛔ L1-11/Q-221: the full description of the <c>db</c> check carries the RCSI script, filegroup
/// names, certificate thumbprints and configuration keys — we do not give it out anonymously. But
/// <c>description: null</c> with <c>Degraded</c> left monitoring
/// without a reason (it was visible only in <c>/admin/health</c> with permission).
///
/// So the check puts only the reason CODE into <c>Data</c> under <see cref="DataKey"/>, and the writer
/// translates it into a fixed phrase from
/// <see cref="Phrases"/> — but only for codes from <see cref="AnonymousReasons"/>
/// (empty by default: everything yields <see cref="Generic"/>, decision R1),
/// and codes from <see cref="AdminOnly"/> (session keys) — NEVER. Arbitrary text from the check does not reach here by
/// construction: an unknown code yields the generic phrase, not the code itself. The key
/// <see cref="DataKey"/> is internal — the writer does not return it in any report.
///
/// ⚠ Phrases are in English and without the catalog: this is a signal for monitoring/the installer,
/// not UI text; the human localized description is in <c>/health/db</c>.
/// </remarks>
public static class PublicHealthReason
{
    /// <summary>Internal <c>Data</c> key under which the check puts the reason code.</summary>
    public const string DataKey = "publicReason";

    /// <summary>RCSI is disabled.</summary>
    public const string RcsiDisabled = "rcsi-disabled";

    /// <summary>Required filegroups are missing.</summary>
    public const string FilegroupsMissing = "filegroups-missing";

    /// <summary>Session keys are not protected by a certificate.</summary>
    public const string SessionKeysUnprotected = "session-keys-unprotected";

    /// <summary>The key ring has keys under an unavailable certificate.</summary>
    public const string KeyCertificateUnavailable = "key-certificate-unavailable";

    /// <summary>Partition reserve is below the minimum.</summary>
    public const string PartitionsLow = "partitions-low";

    /// <summary>Raw point volume is above the review threshold.</summary>
    public const string RawDataVolume = "raw-data-volume";

    /// <summary>Database unavailable.</summary>
    public const string DatabaseUnavailable = "database-unavailable";

    /// <summary>Generic phrase when the reason is not named or unknown.</summary>
    public const string Generic = "details are available to administrators";

    /// <summary>Phrase in place of the exception text, which the check did not catch itself.</summary>
    public const string CheckFailed = "check failed; details are in the service log";

    private static readonly Dictionary<string, string> Phrases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RcsiDisabled] = "RCSI is disabled",
            [FilegroupsMissing] = "required filegroups are missing",
            [SessionKeysUnprotected] = "session keys not protected",
            [KeyCertificateUnavailable] = "key ring certificate unavailable",
            [PartitionsLow] = "partitions running low",
            [RawDataVolume] = "raw data volume above review threshold",
            [DatabaseUnavailable] = "database unavailable",
        };

    /// <summary>
    /// ⛔ L1-11: codes that NEVER become a phrase for the anonymous report — the state of the session key ring
    /// (open ring or unavailable certificate) is not named by security even in a "generic" form.
    /// The detail stays in <c>/health/db</c> and <c>/admin/health</c> (with permission). This set does not depend
    /// on <see cref="AnonymousReasons"/>: it cannot be "switched on" with the R1 switch.
    /// </summary>
    private static readonly HashSet<string> AdminOnly =
        new HashSet<string>(StringComparer.Ordinal) { SessionKeysUnprotected, KeyCertificateUnavailable };

    /// <summary>
    /// Decision R1 (AUDIT-2026-10-09): which reasons anonymous <c>/health/ready</c> may name with a phrase.
    /// Option A (default, until the human decides) — none, everything yields <see cref="Generic"/>.
    /// Option B — add <see cref="RcsiDisabled"/> and <see cref="FilegroupsMissing"/> here
    /// (<see cref="AdminOnly"/> still wins). Changed with one line; the key ring tests do not depend on R1,
    /// the rest expect <see cref="Generic"/> (option A) — update them for B.
    /// </summary>
    private static readonly HashSet<string> AnonymousReasons =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>All phrases that <see cref="Describe"/> can produce (for leak guards).</summary>
    public static IReadOnlyCollection<string> KnownDescriptions { get; } =
        [.. Phrases.Where(p => AnonymousReasons.Contains(p.Key) && !AdminOnly.Contains(p.Key)).Select(p => p.Value), Generic];

    /// <summary>
    /// Neutral description for the anonymous report: <c>null</c> for <c>Healthy</c>,
    /// otherwise a phrase from the allow list (<see cref="AnonymousReasons"/>) or <see cref="Generic"/>.
    /// </summary>
    public static string? Describe(HealthReportEntry entry)
    {
        if (entry.Status == HealthStatus.Healthy)
        {
            return null;
        }

        return entry.Data.TryGetValue(DataKey, out var code)
            && code is string text
            && !AdminOnly.Contains(text)
            && AnonymousReasons.Contains(text)
            && Phrases.TryGetValue(text, out var phrase)
                ? phrase
                : Generic;
    }
}

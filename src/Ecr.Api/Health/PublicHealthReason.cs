using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ecr.Api.Health;

/// <summary>
/// Short neutral state reason for anonymous <c>/health/ready</c> (A2-11).
/// </summary>
/// <remarks>
/// ⛔ L1-11/Q-221: повний опис перевірки <c>db</c> несе RCSI-скрипт, імена
/// файлових груп, відбитки сертифікатів і ключі конфігурації — анонімно його не
/// віддаємо. Але <c>description: null</c> при <c>Degraded</c> лишав моніторинг
/// без причини (вона була видна лише в <c>/admin/health</c> з правом).
///
/// Тому перевірка кладе в <c>Data</c> під <see cref="DataKey"/> лише КОД
/// причини, а писар перекладає його у фіксовану фразу з
/// <see cref="Phrases"/> — але лише для кодів із <see cref="AnonymousReasons"/>
/// (за замовчуванням порожній: усе дає <see cref="Generic"/>, рішення R1),
/// а коди з <see cref="AdminOnly"/> (ключі сесій) — НІКОЛИ. Довільний текст із перевірки сюди не доходить за
/// побудовою: невідомий код дає загальну фразу, а не сам код. Ключ
/// <see cref="DataKey"/> службовий — писар не віддає його в жоден звіт.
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
    /// ⛔ L1-11: коди, які НІКОЛИ не стають фразою для анонімного звіту — стан кільця ключів сесій
    /// (відкрите кільце чи недоступний сертифікат) безпека не називає навіть у «загальному» вигляді.
    /// Подробиця лишається в <c>/health/db</c> і <c>/admin/health</c> (за правом). Цей набір не залежить
    /// від <see cref="AnonymousReasons"/>: його не можна «ввімкнути» перемикачем R1.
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

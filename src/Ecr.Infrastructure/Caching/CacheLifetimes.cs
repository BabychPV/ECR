using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// Cache entry lifetime ceilings taken from configuration (<c>Cache:*</c>).
/// </summary>
/// <remarks>
/// ⛔ Before `D14-06` both keys (<c>Cache:MetadataSlidingMinutes</c>,
/// <c>Cache:AccessProfileSlidingMinutes</c>) sat in <c>appsettings.json</c>
/// with NO reader at all, while the code had a hard-coded <c>TimeSpan.FromMinutes(30)</c>
/// (`S-13`). An administrator who set 240 minutes would get 30 — and
/// would never see it anywhere. This is a real knob, so the keys are wired up, not
/// removed.
///
/// ⚠ The key names say "Sliding", but the mechanism is <c>AbsoluteExpiration</c>
/// (i.e. a ceiling from the write, not from the last access). This is not a typo
/// in the implementation: both caches are invalidated by KEY (template revision, security
/// stamp), and the lifetime is only needed against unbounded memory growth — a sliding
/// lifetime would keep a hot entry in memory forever, which is exactly what the
/// ceiling cures. Renaming a key affects
/// <c>tools/deploy-ecr.ps1</c> and <c>11-install-guide.md</c>, so it is left as
/// a separate step; the semantics here are what they were.
///
/// ⚠ Zero and negative are treated as "not set" and yield the default: a cache without a
/// lifetime is a memory leak, and it must not be silently enabled.
/// </remarks>
public sealed class CacheLifetimes
{
    /// <summary>
    /// Default revision memoization window.
    /// </summary>
    /// <remarks>
    /// ⛔ Exactly the same five seconds and for the same reason as in
    /// <c>SecurityStampValidator</c> (`RD-05`): without this window every
    /// <c>IMetadataCache.GetAsync</c> goes to <c>cfg.TemplateVersion</c> for
    /// a single number, and there are ≥ 2 such calls per slice.
    ///
    /// ⚠ The cost is stated plainly: the staleness ceiling for a PRESENTATION edit becomes 5 s
    /// instead of instant. This is a deliberate trade-off of directive No. 14 (`RD-05`), not a
    /// side effect. <c>Publish</c> and migration do not suffer from it:
    /// <c>MetadataCache.InvalidateAsync</c> drops the memoized number together with
    /// the snapshots, i.e. it takes effect immediately.
    /// </remarks>
    public static readonly TimeSpan DefaultRevision = TimeSpan.FromSeconds(5);

    /// <summary>Default metadata ceiling, min — the same number as in <c>appsettings.json</c>.</summary>
    /// <remarks>
    /// ⚠ Before alignment this was 30 versus 240 in the file; the single source of truth
    /// is guarded by <c>ConfigurationKeysTests</c>.
    /// </remarks>
    public const int DefaultMetadataMinutes = 240;

    /// <summary>Default access profile ceiling, min (60 in the file).</summary>
    public const int DefaultAccessProfileMinutes = 60;

    /// <summary>Default values — the same as in <c>appsettings.json</c>.</summary>
    public static CacheLifetimes Default { get; } = new(
        TimeSpan.FromMinutes(DefaultMetadataMinutes), TimeSpan.FromMinutes(DefaultAccessProfileMinutes));

    /// <summary>Creates the set of lifetimes.</summary>
    /// <param name="metadata">Ceiling for the template metadata snapshot.</param>
    /// <param name="accessProfile">Ceiling for the access profile.</param>
    /// <param name="revision">
    /// Revision memoization window; <c>null</c> — <see cref="DefaultRevision"/>,
    /// <see cref="TimeSpan.Zero"/> — memoization disabled (the revision is read on
    /// every call, as before `RD-05`).
    /// </param>
    public CacheLifetimes(TimeSpan metadata, TimeSpan accessProfile, TimeSpan? revision = null)
    {
        Metadata = metadata;
        AccessProfile = accessProfile;
        Revision = revision ?? DefaultRevision;
    }

    /// <summary>Metadata snapshot lifetime ceiling (<c>Cache:MetadataSlidingMinutes</c>).</summary>
    public TimeSpan Metadata { get; }

    /// <summary>Access profile lifetime ceiling (<c>Cache:AccessProfileSlidingMinutes</c>).</summary>
    public TimeSpan AccessProfile { get; }

    /// <summary>
    /// Window during which the template version revision is not re-read from the database.
    /// </summary>
    /// <remarks>
    /// ⚠ There is deliberately NO knob in <c>appsettings.json</c> here, and this is not an oversight.
    /// The <c>ConfigurationKeysTests</c> guard requires the file and the code to agree both ways,
    /// and the file lies outside the scope of this PR (`RD-05` writes only to
    /// <c>Caching/**</c> and <c>DependencyInjection.cs</c>). The key
    /// <c>Cache:RevisionSeconds</c> is a separate step; until then the value
    /// is set by the constructor, which the tests use.
    /// </remarks>
    public TimeSpan Revision { get; }

    /// <summary>Reads lifetimes from configuration.</summary>
    /// <param name="configuration">Application configuration.</param>
    /// <remarks>
    /// Parsing is manual, not <c>GetValue&lt;int&gt;</c>, for the same reason as
    /// in <c>DependencyInjection.ReadInt</c>: <c>Ecr.Infrastructure</c>
    /// deliberately depends only on <c>Configuration.Abstractions</c>.
    /// </remarks>
    public static CacheLifetimes FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return new CacheLifetimes(
            Minutes(configuration, "Cache:MetadataSlidingMinutes", DefaultMetadataMinutes),
            Minutes(configuration, "Cache:AccessProfileSlidingMinutes", DefaultAccessProfileMinutes));
    }

    private static TimeSpan Minutes(IConfiguration configuration, string key, int fallbackMinutes)
        => TimeSpan.FromMinutes(
            int.TryParse(configuration[key], CultureInfo.InvariantCulture, out var minutes) && minutes > 0
                ? minutes
                : fallbackMinutes);
}

// src/Ecr.Infrastructure/Persistence/MethodologyReadCache.cs
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// PR4b (SQL profile W6): the methodology reads of a calculation (script text, outputs, substances, resolved imports) were
/// repeated by every step of a press, about 90 queries of each kind per step. This process cache serves them across steps
/// and presses.
/// </summary>
/// <remarks>
/// <para>
/// The key carries a REVISION of the methodology data: a SHA-256 over the rows of every methodology table these reads
/// depend on (methodology, version, output, substance, import, formula, rule). The script text itself is not read (it is a
/// LOB, ~3 thousand reads): <c>ScriptHash</c> stands for it, because <c>MethodologyVersion.SetScript</c> — the only writer of
/// the text — always writes both. Any write
/// changes it — publication, draft edits, the derived-rule backfill of published versions and script migrations alike — so
/// no write path has to remember to invalidate. The revision is read once per calculation job (one cheap aggregate query);
/// outside a job nothing is cached and every read goes to the database, as before (authoring and publication read fresh).
/// </para>
/// <para>
/// Bounded: at most <see cref="MaxEntriesKey"/> entries (size 1 each); entries of an older revision are never hit again and
/// age out under the size limit. Cached values are shared read-only between jobs.
/// </para>
/// </remarks>
public sealed class MethodologyReadCache(int maxEntries) : IDisposable
{
    /// <summary>Configuration key of the entry ceiling.</summary>
    public const string MaxEntriesKey = "Jobs:Recalculation:MethodologyCacheEntries";

    /// <summary>Fallback ceiling, equal to appsettings.json (pinned by a test).</summary>
    public const int DefaultMaxEntries = 4096;

    private const string RevisionJobKey = "methodology-revision";

    /// <summary>One aggregate over the methodology tables; any changed row changes the hash.</summary>
    internal const string RevisionSql = """
        SELECT CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
            (SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(m.Id, ':', BINARY_CHECKSUM(*))), ',') WITHIN GROUP (ORDER BY m.Id) FROM calc.Methodology m),
            '#', (SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(v.Id, ':', BINARY_CHECKSUM(v.MethodologyId, v.Version, v.Level,
                    v.EffectiveFrom, v.Status, v.NumericMode, v.CalendarMode, v.TraceLevel, v.ContentHash, v.PublishedAt, v.Engine,
                    v.UnrecognizedCondition), ':', CONVERT(varchar(64), v.ScriptHash, 2))), ',') WITHIN GROUP (ORDER BY v.Id)
                  FROM calc.MethodologyVersion v),
            '#', (SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(o.Id, ':', BINARY_CHECKSUM(*))), ',') WITHIN GROUP (ORDER BY o.Id) FROM calc.MethodologyOutput o),
            '#', (SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(s.Id, ':', BINARY_CHECKSUM(*))), ',') WITHIN GROUP (ORDER BY s.Id) FROM calc.MethodologySubstance s),
            '#', (SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(i.MethodologyVersionId, '/', i.ImportedMethodologyId, ':', BINARY_CHECKSUM(*))), ',')
                    WITHIN GROUP (ORDER BY i.MethodologyVersionId, i.ImportedMethodologyId) FROM calc.MethodologyImport i),
            '#', (SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(f.Id, ':', BINARY_CHECKSUM(*))), ',') WITHIN GROUP (ORDER BY f.Id) FROM calc.MethodologyFormula f),
            '#', (SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(r.Id, ':', BINARY_CHECKSUM(*))), ',') WITHIN GROUP (ORDER BY r.Id) FROM calc.MethodologyRule r)
        )), 2) AS [Value]
        """;

    private readonly MemoryCache _memory = new(new MemoryCacheOptions
    {
        SizeLimit = Math.Max(1, maxEntries),
        CompactionPercentage = 0.25,
    });

    /// <summary>Database loads made through the cache (tests).</summary>
    internal int Loads => _loads;

    private int _loads;

    /// <summary>
    /// The value for <paramref name="key"/> at the current methodology revision; outside a calculation job —
    /// <paramref name="load"/> every time.
    /// </summary>
    /// <typeparam name="T">Value type (shared read-only).</typeparam>
    /// <param name="db">Context of the caller (reads the revision).</param>
    /// <param name="key">Method and arguments.</param>
    /// <param name="load">Database read.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The value.</returns>
    public async Task<T> GetAsync<T>(EcrDbContext db, string key, Func<Task<T>> load, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(load);

        if (CalculationJobCache.Current is not { } job)
        {
            return await load().ConfigureAwait(false);
        }

        var revision = await job
            .GetOrAddAsync(RevisionJobKey, () => RevisionAsync(db, ct), ct)
            .ConfigureAwait(false);
        var full = revision + "|" + key;
        if (_memory.TryGetValue(full, out T? cached) && cached is not null)
        {
            return cached;
        }

        Interlocked.Increment(ref _loads);
        var value = await load().ConfigureAwait(false);
        if (value is not null)
        {
            _memory.Set(full, value, new MemoryCacheEntryOptions { Size = 1 });
        }

        return value;
    }

    /// <summary>The current methodology revision (hash of the methodology tables).</summary>
    /// <param name="db">Context.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Hex SHA-256.</returns>
    internal static async Task<string> RevisionAsync(EcrDbContext db, CancellationToken ct)
        => await db.Database.SqlQueryRaw<string>(RevisionSql).SingleAsync(ct).ConfigureAwait(false) ?? string.Empty;

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();
}

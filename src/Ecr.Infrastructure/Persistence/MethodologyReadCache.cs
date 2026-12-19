// src/Ecr.Infrastructure/Persistence/MethodologyReadCache.cs
using System.Collections;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// PR4b (SQL profile W6): the methodology reads of a calculation (script text, outputs, substances, resolved imports) were
/// repeated by every step of a press. This process cache serves them across steps and presses.
/// </summary>
/// <remarks>
/// <para>
/// The key carries the REVISION of the methodology version: a SHA-256 over the full serialized rows
/// (<c>FOR JSON PATH, INCLUDE_NULL_VALUES</c>, every column, NULLs explicit) the reads depend on — the version and its
/// methodology, its outputs, substances, imports, formulas and rules, and the versions, formulas and methodology rows of
/// the libraries it imports. Any write changes it — publication, draft edits, the derived-rule backfill of published
/// versions and script migrations alike — so no write path has to remember to invalidate. The script text itself is a LOB
/// and is not serialized: <c>ScriptHash</c> stands for it, because <c>MethodologyVersion.SetScript</c> — the only writer of
/// the text — always writes both. The revision is read once per (calculation job, version) by index seeks, so its cost grows
/// with the versions a job uses, not with the corpus. Outside a job nothing is cached and every read goes to the database
/// (authoring and publication read fresh).
/// </para>
/// <para>
/// Bounded in BYTES (<see cref="MaxBytesKey"/>): each entry is weighted by its estimated size (script length, list
/// length); entries of an older revision are never hit again and age out under the limit. Cached values are shared
/// read-only between jobs.
/// </para>
/// </remarks>
public sealed class MethodologyReadCache(long maxBytes) : IDisposable
{
    /// <summary>Configuration key of the size bound, in bytes.</summary>
    public const string MaxBytesKey = "Jobs:Recalculation:MethodologyCacheMaxBytes";

    /// <summary>Fallback bound (64 MiB), equal to appsettings.json (pinned by a test).</summary>
    public const long DefaultMaxBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Revision of one methodology version. Version columns are listed explicitly to leave the script LOB out
    /// (<c>ScriptHash</c> stands for it); every other table is serialized whole. The CTEs keep every read an index seek
    /// (an OR over two key sets scanned MethodologyVersion: ~4.1k reads; now ~60 per version).
    /// </summary>
    internal const string RevisionSql = """
        WITH lib AS (SELECT i.ImportedMethodologyId AS MethodologyId FROM calc.MethodologyImport i WHERE i.MethodologyVersionId = @v),
             vers AS (SELECT @v AS Id UNION SELECT lv.Id FROM calc.MethodologyVersion lv JOIN lib ON lv.MethodologyId = lib.MethodologyId),
             meths AS (SELECT ov.MethodologyId AS Id FROM calc.MethodologyVersion ov WHERE ov.Id = @v UNION SELECT lib.MethodologyId FROM lib)
        SELECT CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
            (SELECT v.Id, v.MethodologyId, v.Version, v.Level, v.EffectiveFrom, v.Status, v.NumericMode, v.CalendarMode,
                    v.TraceLevel, v.ContentHash, v.CreatedAt, v.CreatedByUserId, v.PublishedByUserId, v.PublishedAt,
                    v.ChangeReason, v.Engine, v.ScriptHash, v.UnrecognizedCondition
               FROM calc.MethodologyVersion v WHERE v.Id IN (SELECT Id FROM vers)
              ORDER BY v.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT m.* FROM calc.Methodology m WHERE m.Id IN (SELECT Id FROM meths) ORDER BY m.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT o.* FROM calc.MethodologyOutput o WHERE o.MethodologyVersionId = @v ORDER BY o.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT s.* FROM calc.MethodologySubstance s WHERE s.MethodologyVersionId = @v ORDER BY s.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT i.* FROM calc.MethodologyImport i WHERE i.MethodologyVersionId = @v ORDER BY i.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT f.* FROM calc.MethodologyFormula f WHERE f.MethodologyVersionId IN (SELECT Id FROM vers) ORDER BY f.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT r.* FROM calc.MethodologyRule r WHERE r.MethodologyVersionId = @v ORDER BY r.Id FOR JSON PATH, INCLUDE_NULL_VALUES)
        )), 2) AS [Value]
        """;

    private const string RevisionJobKey = "methodology-revision|";

    private readonly MemoryCache _memory = new(new MemoryCacheOptions
    {
        SizeLimit = Math.Max(1, maxBytes),
        CompactionPercentage = 0.25,
    });

    private int _loads;

    /// <summary>Database loads made through the cache (tests).</summary>
    internal int Loads => _loads;

    /// <summary>
    /// The value for <paramref name="key"/> of version <paramref name="versionId"/> at its current revision; outside a
    /// calculation job — <paramref name="load"/> every time.
    /// </summary>
    /// <typeparam name="T">Value type (shared read-only).</typeparam>
    /// <param name="db">Context of the caller (reads the revision).</param>
    /// <param name="versionId">Methodology version the value belongs to.</param>
    /// <param name="key">Method and arguments.</param>
    /// <param name="load">Database read.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The value.</returns>
    public async Task<T> GetAsync<T>(EcrDbContext db, int versionId, string key, Func<Task<T>> load, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(load);

        if (CalculationJobCache.Current is not { } job)
        {
            return await load().ConfigureAwait(false);
        }

        var revision = await job
            .GetOrAddAsync(
                RevisionJobKey + versionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                () => RevisionAsync(db, versionId, ct),
                ct)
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
            _memory.Set(full, value, new MemoryCacheEntryOptions { Size = EstimateBytes(value) });
        }

        return value;
    }

    /// <summary>Estimated size of a cached value: script text in UTF-16 plus a per-item allowance for lists.</summary>
    /// <param name="value">Cached value.</param>
    /// <returns>Bytes, at least 64.</returns>
    internal static long EstimateBytes(object value) => value switch
    {
        MethodologyScript script => 128 + (2L * script.Text.Length),
        ICollection list => 64 + (256L * list.Count),
        _ => 64,
    };

    /// <summary>The current revision of one methodology version.</summary>
    /// <param name="db">Context.</param>
    /// <param name="versionId">Methodology version.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Hex SHA-256.</returns>
    internal static async Task<string> RevisionAsync(EcrDbContext db, int versionId, CancellationToken ct)
    {
        // ToListAsync, not SingleAsync: the raw query is not composed into a derived table.
        var rows = await db.Database
            .SqlQueryRaw<string>(RevisionSql, new SqlParameter("@v", versionId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.Single() ?? string.Empty;
    }

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();
}

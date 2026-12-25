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
    /// Revisions of methodology versions, one row per version: <c>@v</c> and every version of the methodologies in
    /// <c>@m</c> (JSON array of ids). Version columns are listed explicitly to leave the script LOB out (<c>ScriptHash</c>
    /// stands for it); every other table is serialized whole. Every read is an index seek per version (~60 reads each)
    /// and is told to be one: left to itself the server scans whole tables, because their primary key gives the order asked for (F151: 2,200 pages for two
    /// versions next to 1,000 of other methodologies).
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⛔ <c>FORCESEEK</c> needs an index that starts with the column asked for. Without it the statement is not slow, it fails (error 8622 or 8618), and no
    /// calculation job runs. Needed are the primary keys of <c>MethodologyVersion</c> and <c>Methodology</c>, <c>UQ_MethodologyVersion</c> (the filtered
    /// <c>UQ_MV_Effective</c> does not do instead), and <c>UQ_MethodologyImport</c>, <c>UQ_MethodologyOutput</c>, <c>UQ_MethodologySubstance</c>,
    /// <c>UQ_MethodologyFormula</c>, <c>UQ_MethodologyRule</c>, which start with the version. A test checks them in the migrated database.
    /// </para>
    /// <para>Few rows or none are no trouble: a seek in an empty table finds nothing.</para>
    /// </remarks>
    internal const string RevisionSql = """
        WITH want AS (SELECT wv.Id FROM calc.MethodologyVersion wv WITH (FORCESEEK) WHERE wv.Id = @v
                      UNION SELECT wv.Id FROM calc.MethodologyVersion wv WITH (FORCESEEK) JOIN OPENJSON(@m) j ON wv.MethodologyId = CONVERT(int, j.[value]))
        SELECT w.Id, CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
            (SELECT v.Id, v.MethodologyId, v.Version, v.Level, v.EffectiveFrom, v.Status, v.NumericMode, v.CalendarMode,
                    v.TraceLevel, v.ContentHash, v.CreatedAt, v.CreatedByUserId, v.PublishedByUserId, v.PublishedAt,
                    v.ChangeReason, v.Engine, v.ScriptHash, v.UnrecognizedCondition
               FROM calc.MethodologyVersion v WITH (FORCESEEK)
              WHERE v.Id IN (SELECT w.Id UNION SELECT lv.Id FROM calc.MethodologyVersion lv WITH (FORCESEEK)
                               JOIN calc.MethodologyImport li WITH (FORCESEEK) ON lv.MethodologyId = li.ImportedMethodologyId WHERE li.MethodologyVersionId = w.Id)
              ORDER BY v.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT m.* FROM calc.Methodology m WITH (FORCESEEK)
                    WHERE m.Id IN (SELECT ov.MethodologyId FROM calc.MethodologyVersion ov WITH (FORCESEEK) WHERE ov.Id = w.Id
                                   UNION SELECT mi.ImportedMethodologyId FROM calc.MethodologyImport mi WITH (FORCESEEK) WHERE mi.MethodologyVersionId = w.Id)
                    ORDER BY m.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT o.* FROM calc.MethodologyOutput o WITH (FORCESEEK) WHERE o.MethodologyVersionId = w.Id ORDER BY o.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT s.* FROM calc.MethodologySubstance s WITH (FORCESEEK) WHERE s.MethodologyVersionId = w.Id ORDER BY s.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT i.* FROM calc.MethodologyImport i WITH (FORCESEEK) WHERE i.MethodologyVersionId = w.Id ORDER BY i.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT f.* FROM calc.MethodologyFormula f WITH (FORCESEEK)
                    WHERE f.MethodologyVersionId IN (SELECT w.Id UNION SELECT fv.Id FROM calc.MethodologyVersion fv WITH (FORCESEEK)
                            JOIN calc.MethodologyImport fi WITH (FORCESEEK) ON fv.MethodologyId = fi.ImportedMethodologyId WHERE fi.MethodologyVersionId = w.Id)
                    ORDER BY f.Id FOR JSON PATH, INCLUDE_NULL_VALUES),
            N'#', (SELECT r.* FROM calc.MethodologyRule r WITH (FORCESEEK) WHERE r.MethodologyVersionId = w.Id ORDER BY r.Id FOR JSON PATH, INCLUDE_NULL_VALUES)
        )), 2) AS [Revision]
          FROM want w
        """;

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
            .MethodologyRevisionAsync(versionId, (methodologies, version, token) => RevisionsAsync(db, methodologies, version, token), ct)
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

    /// <summary>Current revisions of <paramref name="versionId"/> and of every version of <paramref name="methodologyIds"/>.</summary>
    /// <param name="db">Context.</param>
    /// <param name="methodologyIds">Methodologies announced by the job.</param>
    /// <param name="versionId">Version asked for.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Version → hex SHA-256.</returns>
    internal static async Task<IReadOnlyDictionary<int, string>> RevisionsAsync(
        EcrDbContext db, IReadOnlyCollection<int> methodologyIds, int versionId, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<RevisionRow>(
                RevisionSql,
                new SqlParameter("@v", versionId),
                new SqlParameter("@m", System.Data.SqlDbType.NVarChar, -1) { Value = "[" + string.Join(',', methodologyIds) + "]" })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => r.Revision ?? string.Empty);
    }

    /// <summary>One row of <see cref="RevisionSql"/>.</summary>
    internal sealed class RevisionRow
    {
        /// <summary>Methodology version.</summary>
        public int Id { get; set; }

        /// <summary>Hex SHA-256.</summary>
        public string? Revision { get; set; }
    }

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();
}

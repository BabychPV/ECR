// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.States.cs
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-recalc-source-skew (review L #1353, MED 1-2): source-state fingerprints are set-based. All sources of a press go through
/// one set of queries (tables, chosen documents, tokens, fingerprints) rather than one query per link; the fingerprint of the
/// <c>F_</c> results is computed by SQL (<c>HASHBYTES</c> of each row, a 128-bit sum), without pulling all results of 12 periods into
/// the application; the fingerprint cache is a bounded <see cref="MemoryCache"/> (size-based eviction), not a full dictionary clear.
/// </summary>
/// <remarks>
/// <para>
/// v2 fingerprint format: <c>{rows}:{RowVersion sum}|F2:{F_ count}:{sum A}:{sum B}</c>; A and B are the first and second 8 bytes of
/// <c>SHA2_256</c> of the result row text (instance, row, code, <c>CONVERT(nvarchar(80), Value)</c> - the same precision and
/// the same "NULL != 0" as in v1). The sum does not depend on row order; changing any value changes the 128-bit sum.
/// </para>
/// <para>
/// ⚠ States recorded earlier (v1: <c>…|{SHA256 hex}</c>) remain in runs (approved periods carry the state over, B79), so
/// comparison happens in one format only: for a v1 record "now" is computed as v1 (<see cref="SourceStateChangedAsync"/>), and
/// the year-press detector treats different formats as "unknown" (decision left to the journals, as before) - no false marks and no skips.
/// </para>
/// </remarks>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>Marker of the results part of a v2 fingerprint.</summary>
    internal const string ResultsMarkerV2 = "|F2:";

    /// <summary>Whether the fingerprints are in the same format (both v2 or both v1) - only those can be compared.</summary>
    /// <param name="a">Fingerprint.</param>
    /// <param name="b">Fingerprint.</param>
    internal static bool SameFormat(string a, string b)
        => IsV2(a) == IsV2(b);

    /// <summary>Whether the fingerprint is in v2 format.</summary>
    /// <param name="state">Fingerprint.</param>
    internal static bool IsV2(string state) => state.Contains(ResultsMarkerV2, StringComparison.Ordinal);

    /// <summary>
    /// The instance part: the versions of the source's table instances, which a formula write raises (it leaves the rows alone).
    /// Only for sources with formulas in the tables the document has in that period - the tables of the template include those of
    /// its other versions, drafts too; the text of all others stays as it was. A state recorded before this part existed is
    /// different from one with it, so for a source with formulas it counts as changed once.
    /// </summary>
    /// <remarks>
    /// Expects <c>s</c> (document D, period P), <c>t</c> (document D, table T) and <c>ft</c> (those tables with formulas,
    /// <see cref="SourceFormulaTables"/>) of the statement around it.
    /// </remarks>
    private const string InstancePart =
        """
        (SELECT CONCAT(N'|I:', SUM(CAST(CAST(i.RowVersion AS bigint) AS decimal(38, 0))))
           FROM ft
           JOIN doc.TableInstance AS i ON i.PeriodKey = s.P AND i.DocumentId = s.D AND i.TableDefId = ft.T AND i.SheetCopyId IS NULL
          WHERE ft.D = s.D
         HAVING COUNT(*) > 0)
        """;

    /// <summary>
    /// Setting key: how many entries the fingerprint cache holds (per process; an entry is a source document x periods x tables).
    /// The value comes from <c>appsettings.json</c>; if unset or not a number >= 1 - <see cref="StateCacheLimitFallback"/>.
    /// </summary>
    internal const string StateCacheLimitKey = "Jobs:Recalculation:SourceStateCacheLimit";

    /// <summary>
    /// Setting key: what share of entries (percent, 1-100) the fingerprint cache evicts when the limit is reached.
    /// The value comes from <c>appsettings.json</c>; if unset or outside 1-100 - <see cref="StateCacheCompactionPercentFallback"/>.
    /// </summary>
    internal const string StateCacheCompactionPercentKey = "Jobs:Recalculation:SourceStateCacheCompactionPercent";

    /// <summary>Fallback limit when the key is absent (tests without configuration); equals the value in <c>appsettings.json</c> - guarded by a test.</summary>
    internal const int StateCacheLimitFallback = 4096;

    /// <summary>Fallback eviction share when the key is absent; equals the value in <c>appsettings.json</c> - guarded by a test.</summary>
    internal const int StateCacheCompactionPercentFallback = 25;

    private static StateCacheSettings stateCacheSettings = new(StateCacheLimitFallback, StateCacheCompactionPercentFallback);

    private static MemoryCache stateCache = NewStateCache();

    /// <summary>Limit and eviction share of the fingerprint cache.</summary>
    /// <param name="Limit">Maximum number of entries.</param>
    /// <param name="CompactionPercent">Eviction share, percent.</param>
    internal sealed record StateCacheSettings(int Limit, int CompactionPercent);

    /// <summary>Effective fingerprint cache settings (tests).</summary>
    internal static StateCacheSettings CurrentStateCacheSettings => Volatile.Read(ref stateCacheSettings);

    /// <summary>Fingerprint cache settings from configuration (<see cref="StateCacheLimitKey"/>, <see cref="StateCacheCompactionPercentKey"/>).</summary>
    /// <param name="configuration">Configuration.</param>
    internal static StateCacheSettings ReadStateCacheSettings(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var limit = int.TryParse(configuration[StateCacheLimitKey], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var l) && l >= 1
            ? l
            : StateCacheLimitFallback;
        var percent = int.TryParse(configuration[StateCacheCompactionPercentKey], System.Globalization.NumberStyles.Integer,
                          System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 100
            ? p
            : StateCacheCompactionPercentFallback;
        return new StateCacheSettings(limit, percent);
    }

    /// <summary>Applies the fingerprint cache settings (application start, tests): the cache is recreated with the new limit.</summary>
    /// <param name="settings">Settings.</param>
    internal static void ConfigureStateCache(StateCacheSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Volatile.Read(ref stateCacheSettings) == settings)
        {
            return; // the same host start a second time (tests with several hosts) - do not reset the cache
        }

        Volatile.Write(ref stateCacheSettings, settings);
        ClearStateCache();
    }

    private static long stateComputations;

    /// <summary>How many times a source state fingerprint was actually computed (not taken from the cache) - a counter for tests.</summary>
    internal static long StateComputations => Interlocked.Read(ref stateComputations);

    /// <summary>Clears the source state fingerprint cache (tests).</summary>
    internal static void ClearStateCache() => Interlocked.Exchange(ref stateCache, NewStateCache()).Dispose();

    private static MemoryCache NewStateCache()
    {
        var settings = Volatile.Read(ref stateCacheSettings);
        return new(new MemoryCacheOptions { SizeLimit = settings.Limit, CompactionPercentage = settings.CompactionPercent / 100d });
    }

    /// <summary>A source document, its link tables and the periods whose fingerprint is needed.</summary>
    private sealed record StateSource(long DocumentId, List<int> TableIds, IReadOnlyCollection<int> Periods);

    /// <summary>
    /// Chosen source documents for the keys (source template, year, choice project) - one table query and one document query
    /// for all keys (the same rule as <see cref="DocumentSourceStore.ChosenSourceDocumentAsync"/>: the largest document Id
    /// with an original of the source table in the year, excluding projects excluded from sources). A year only in the archive - a store rule (rare).
    /// </summary>
    private async Task<Dictionary<(int Template, int Year, int? Project), (long DocumentId, PeriodKind Kind, List<int> Tables)>> ResolveSourcesAsync(
        IReadOnlyCollection<(int Template, int Year, int? Project)> keys, CancellationToken ct)
    {
        var result = new Dictionary<(int Template, int Year, int? Project), (long DocumentId, PeriodKind Kind, List<int> Tables)>();
        if (keys.Count == 0)
        {
            return result;
        }

        var tables = await SourceLinks.TableIdsByTemplateAsync(db, [.. keys.Select(k => k.Template)], ct).ConfigureAwait(false);
        List<(int Template, int Year, int? Project)> asked = [.. keys.Distinct().Where(k => tables.GetValueOrDefault(k.Template) is { Count: > 0 })];
        var rows = asked.Count == 0 ? [] : await ChosenDocumentsAsync(asked, tables, ct).ConfigureAwait(false);
        var chosen = rows.ToDictionary(r => asked[r.N]);

        foreach (var key in keys.Distinct())
        {
            var own = tables.GetValueOrDefault(key.Template) ?? [];
            if (chosen.TryGetValue(key, out var best))
            {
                result[key] = (best.DocumentId, (PeriodKind)best.PeriodKind, own);
            }
            else if (own.Count > 0
                     && await new DocumentSourceStore(db, graph).ChosenSourceDocumentAsync(own, key.Year, ct, key.Project).ConfigureAwait(false) is { } archived)
            {
                result[key] = (archived.DocumentId, archived.PeriodKind, own);
            }
        }

        return result;
    }

    /// <summary>
    /// The source document of each asked key. Not from the instances of the year (they are those of every project), but from the documents
    /// of the template from the largest Id down, with a seek per month for each (<c>UQ_TableInstance</c>), as
    /// <see cref="DocumentSourceStore.ChosenSourceDocumentAsync"/> does for one key; the second branch finds a period key of the year
    /// that is not month 1-12 (normally none).
    /// </summary>
    private async Task<List<ChosenDocumentRow>> ChosenDocumentsAsync(
        List<(int Template, int Year, int? Project)> asked, Dictionary<int, List<int>> tables, CancellationToken ct)
    {
        var keys = System.Text.Json.JsonSerializer.Serialize(asked.Select((k, n) => new[] { n, k.Template, k.Year, k.Project }));
        var own = System.Text.Json.JsonSerializer.Serialize(
            asked.Select(k => k.Template).Distinct().SelectMany(t => tables[t].Select(id => new[] { t, id })));
        return await db.Database.SqlQuery<ChosenDocumentRow>($"""
            WITH k AS (SELECT j.N, j.T, j.Y, j.P
                         FROM OPENJSON({keys}) WITH (N int '$[0]', T int '$[1]', Y int '$[2]', P int '$[3]') AS j),
                 own AS (SELECT j.T, j.Id FROM OPENJSON({own}) WITH (T int '$[0]', Id int '$[1]') AS j)
            SELECT k.N, chosen.DocumentId, chosen.PeriodKind
              FROM k
             CROSS APPLY (SELECT TOP (1) d.Id AS DocumentId, p.PeriodKind
                            FROM doc.Document AS d
                            JOIN doc.Project AS p ON p.Id = d.ProjectId
                           CROSS APPLY (SELECT TOP (1) x.TableDefId
                                          FROM (SELECT i.TableDefId
                                                  FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (M)
                                                 INNER LOOP JOIN doc.[TableInstance] AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                                       ON i.PeriodKey = k.Y * 100 + m.M AND i.DocumentId = d.Id
                                                 WHERE i.SheetCopyId IS NULL
                                                UNION ALL
                                                SELECT i.TableDefId
                                                  FROM (VALUES (0, 0), (13, 99)) AS g (Lo, Hi)
                                                 INNER LOOP JOIN doc.[TableInstance] AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey)))
                                                       ON i.PeriodKey >= k.Y * 100 + g.Lo AND i.PeriodKey <= k.Y * 100 + g.Hi AND i.DocumentId = d.Id
                                                 WHERE i.SheetCopyId IS NULL) AS x
                                          JOIN own ON own.Id = x.TableDefId AND own.T = k.T) AS has
                           WHERE (d.TemplateId IS NULL OR d.TemplateId = k.T)
                             AND (k.P IS NULL OR d.ProjectId = k.P) AND p.[ExcludeFromSources] = 0
                           ORDER BY d.Id DESC) AS chosen
            """).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The source document of the asked key number <paramref name="N"/>.</summary>
    private sealed record ChosenDocumentRow(int N, long DocumentId, byte PeriodKind);

    /// <summary>
    /// "Now" fingerprints of each source document by its periods: validity tokens in one query for all sources; fingerprints
    /// of sources whose token changed (or that are not in the cache) in one query for all such sources. In a transaction - no cache (the reader
    /// sees its own uncommitted writes).
    /// </summary>
    /// <param name="input">Sources.</param>
    /// <param name="legacy">v1 format (for comparison with a v1 record).</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<Dictionary<(long DocumentId, int Period), string>> CurrentStatesAsync(
        IReadOnlyCollection<StateSource> input, bool legacy, CancellationToken ct)
    {
        var sources = input
            .GroupBy(s => s.DocumentId)
            .Select(g => new StateSource(
                g.Key, [.. g.SelectMany(s => s.TableIds).Distinct().Order()], [.. g.SelectMany(s => s.Periods).Distinct().Order()]))
            .ToList();
        var result = new Dictionary<(long DocumentId, int Period), string>();
        if (sources.Count == 0)
        {
            return result;
        }

        var misses = sources;
        Dictionary<long, string>? tokens = null;
        if (db.Database.CurrentTransaction is null)
        {
            // ✎ perf-live-doc96: within a batch of view targets (20 sheets of a yearly document) the tokens are shared by the batch.
            var memo = Ecr.Application.Ports.ReadBatchMemo.Current;
            tokens = memo is null
                ? await TokensAsync(sources, ct).ConfigureAwait(false)
                : await memo.GetOrAddAsync(
                        "source-state-tokens|" + string.Join(';', sources.Select(s => CacheText(s))),
                        () => TokensAsync(sources, ct))
                    .ConfigureAwait(false);
            misses = [];
            foreach (var source in sources)
            {
                if (stateCache.TryGetValue(CacheText(source, legacy), out CachedStates? hit)
                    && string.Equals(hit!.Token, tokens.GetValueOrDefault(source.DocumentId), StringComparison.Ordinal))
                {
                    foreach (var (period, state) in hit.States)
                    {
                        result[(source.DocumentId, period)] = state;
                    }
                }
                else
                {
                    misses.Add(source);
                }
            }
        }

        if (misses.Count == 0)
        {
            return result;
        }

        Interlocked.Add(ref stateComputations, misses.Count);
        var computed = legacy
            ? await LegacyStatesAsync(misses, ct).ConfigureAwait(false)
            : await FingerprintsAsync(misses, ct).ConfigureAwait(false);
        foreach (var source in misses)
        {
            var states = computed.GetValueOrDefault(source.DocumentId) ?? [];
            foreach (var (period, state) in states)
            {
                result[(source.DocumentId, period)] = state;
            }

            if (tokens is not null)
            {
                stateCache.Set(
                    CacheText(source, legacy),
                    new CachedStates(tokens.GetValueOrDefault(source.DocumentId) ?? string.Empty, states),
                    new MemoryCacheEntryOptions { Size = 1 });
            }
        }

        return result;
    }

    private sealed record CachedStates(string Token, Dictionary<int, string> States);

    private static string CacheText(StateSource source, bool legacy = false)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{(legacy ? "v1" : "v2")}|{source.DocumentId}|{string.Join(',', source.Periods)}|{string.Join(',', source.TableIds)}");

    private (HashSet<(long DocumentId, int Period)> Periods, HashSet<int> Asked, IReadOnlySet<int> WithFormulas)? formulaTables;

    /// <summary>Parameters <c>@src</c>, <c>@tab</c> and <c>@ftab</c> of the statements below.</summary>
    private async Task<Microsoft.Data.SqlClient.SqlParameter[]> SourceParametersAsync(
        IReadOnlyCollection<StateSource> sources, CancellationToken ct)
    {
        var src = System.Text.Json.JsonSerializer.Serialize(sources.SelectMany(s => s.Periods.Select(p => new { d = s.DocumentId, p })));
        // Token and fingerprint of one question ask for the same tables.
        var tables = sources.SelectMany(s => s.TableIds).ToHashSet();
        var periods = sources.SelectMany(s => s.Periods.Select(p => (s.DocumentId, p))).ToHashSet();
        if (formulaTables is not { } known || !tables.IsSubsetOf(known.Asked) || !periods.IsSubsetOf(known.Periods))
        {
            formulaTables = known = (periods, tables, await SourceFormulaTables.OfAsync(db, tables, src, ct).ConfigureAwait(false));
        }

        var withFormulas = known.WithFormulas;
        string Tables(Func<int, bool> which) => System.Text.Json.JsonSerializer.Serialize(
            sources.SelectMany(s => s.TableIds.Where(which).Select(t => new { d = s.DocumentId, t })));
        return
        [
            new("@src", src),
            new("@tab", Tables(_ => true)),
            new("@ftab", Tables(withFormulas.Contains)),
        ];
    }

    /// <summary>
    /// The asked (document, period) and (document, table) pairs. perf-recalc-source-scan: instances are joined by the whole key
    /// (<c>PeriodKey, DocumentId, TableDefId</c> - a seek on <c>UQ_TableInstance</c>); without the period each read scans the
    /// instances of all documents of the database.
    /// </summary>
    private const string SourcesCte =
        """
        WITH s AS (SELECT j.D, j.P FROM OPENJSON(@src) WITH (D bigint '$.d', P int '$.p') AS j),
             t AS (SELECT j.D, j.T FROM OPENJSON(@tab) WITH (D bigint '$.d', T int '$.t') AS j),
             ft AS (SELECT j.D, j.T FROM OPENJSON(@ftab) WITH (D bigint '$.d', T int '$.t') AS j)
        """;

    /// <summary>Statement of <see cref="TokensAsync"/>; parameters <c>@src</c> (document, period) <c>@tab</c> (document, table) and <c>@ftab</c> (those with formulas).</summary>
    /// <remarks>
    /// The rows of an instance are created together, so their ids lie together: the index gives their first and last id and the versions
    /// are read as one range of the primary key instead of a look-up per row (19,445 -> 1,493 pages for a source with 6,000 rows). An
    /// instance whose rows are scattered (the range is eight times their number or more) is read row by row, so a row added
    /// later never makes the statement read the month of other documents. The text is the one of the plain statement; a test compares the two.
    /// The current runs are two seeks per month, the document's own and the one of the whole project, by the whole key of their index:
    /// asked with OR, the runs of all documents of the project are walked (82 pages more beside 1,000 documents).
    /// </remarks>
    internal const string SourceTokenSql =
        SourcesCte + "\n" +
        """
        SELECT s.D AS Doc, CONCAT(N'R', s.P, N'=', ISNULL(rs.Cnt, 0), N':', rs.Sm,
        """ + "\n" + InstancePart + ") AS Value\n" + """
          FROM s
         OUTER APPLY (SELECT SUM(x.Cnt) AS Cnt, SUM(x.Sm) AS Sm
                        FROM t
                       INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                             ON i.PeriodKey = s.P AND i.DocumentId = s.D AND i.TableDefId = t.T AND i.SheetCopyId IS NULL
                       CROSS APPLY (SELECT COUNT_BIG(*) AS N, MIN(l.Id) AS Lo, MAX(l.Id) AS Hi
                                      FROM doc.TableRow AS l WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                                     WHERE l.PeriodKey = s.P AND l.TableInstanceId = i.Id AND l.IsDeleted = 0) AS b
                       CROSS APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                      FROM doc.TableRow AS r WITH (FORCESEEK (PK_TableRow (PeriodKey, Id)))
                                     WHERE r.PeriodKey = s.P AND r.Id >= b.Lo AND r.Id <= b.Hi AND r.TableInstanceId = i.Id
                                       AND r.IsDeleted = 0 AND b.Hi - b.Lo < b.N * 8
                                    UNION ALL
                                    SELECT COUNT_BIG(*), SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0)))
                                      FROM doc.TableRow AS r WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                                     WHERE r.PeriodKey = s.P AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
                                       AND b.Hi - b.Lo >= b.N * 8) AS x
                       WHERE t.D = s.D) AS rs
        UNION ALL
        SELECT res.DocumentId, CONCAT(N'C', res.PeriodKey, N'=', COUNT_BIG(*), N':', MAX(res.Id))
          FROM s
         INNER LOOP JOIN calc.CalculationResult AS res WITH (FORCESEEK, INDEX (IX_CalculationResult_DocRun))
               ON res.PeriodKey = s.P AND res.DocumentId = s.D
         GROUP BY res.DocumentId, res.PeriodKey
        UNION ALL
        SELECT s.D, CONCAT(N'U', cr.PeriodKey, N'=', cr.Id)
          FROM s
         INNER LOOP JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = s.D
         CROSS APPLY (SELECT own.PeriodKey, own.Id
                        FROM calc.CalculationRun AS own WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                       WHERE own.Status = N'Current' AND own.ProjectId = d.ProjectId AND own.PeriodKey = s.P AND own.DocumentId = s.D
                      UNION ALL
                      SELECT whole.PeriodKey, whole.Id
                        FROM calc.CalculationRun AS whole WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                       WHERE whole.Status = N'Current' AND whole.ProjectId = d.ProjectId AND whole.PeriodKey = s.P
                         AND whole.DocumentId IS NULL) AS cr
        """;

    /// <summary>Statement of <see cref="FingerprintsAsync"/>; the same parameters.</summary>
    /// <remarks>
    /// Its values are stored in runs and compared later: a change of any value marks every calculated month as out of date.
    /// A row always has the period of its instance (<c>FK_TableRow_Instance</c>); a result has no such key, so a result whose
    /// instance is not in its own period is looked up in the other periods of the project (the last branch, executed only for such a result).
    /// The results are those of the calculated rows (<c>RowDef.CalculationRole</c>), as the source reader takes them.
    /// The price (F253): the pages and the calculated rows of the asked tables are read once and matched to the results by hash joins, with the results
    /// last: only the small sides are kept in memory. A look-up of the page, the row and the run for each result was most of the time (144,000
    /// results: 1,240,782 -> 458,576 pages, 7.1 -> 4.7 s). The runs are those the results name, so each is looked up once. The stamps of
    /// the rows are read as in <see cref="SourceTokenSql"/>.
    /// Every period and every table of a document is asked once (<see cref="CurrentStatesAsync"/> makes them distinct): one given twice would count its results twice.
    /// </remarks>
    internal const string SourceFingerprintSql =
        SourcesCte + "\n" +
        """
        SELECT s.D AS Doc, s.P AS Period,
               CONCAT(ISNULL(rs.Cnt, 0), N':', rs.Sm, N'|F2:', ISNULL(fs.Cnt, 0), N':', fs.A, N':', fs.B,
        """ + "\n" + InstancePart + ") AS Value\n" + """
          FROM s
         OUTER APPLY (SELECT SUM(x.Cnt) AS Cnt, SUM(x.Sm) AS Sm
                        FROM t
                       INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                             ON i.PeriodKey = s.P AND i.DocumentId = s.D AND i.TableDefId = t.T AND i.SheetCopyId IS NULL
                       CROSS APPLY (SELECT COUNT_BIG(*) AS N, MIN(l.Id) AS Lo, MAX(l.Id) AS Hi
                                      FROM doc.TableRow AS l WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                                     WHERE l.PeriodKey = s.P AND l.TableInstanceId = i.Id AND l.IsDeleted = 0) AS b
                       CROSS APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                      FROM doc.TableRow AS r WITH (FORCESEEK (PK_TableRow (PeriodKey, Id)))
                                     WHERE r.PeriodKey = s.P AND r.Id >= b.Lo AND r.Id <= b.Hi AND r.TableInstanceId = i.Id
                                       AND r.IsDeleted = 0 AND b.Hi - b.Lo < b.N * 8
                                    UNION ALL
                                    SELECT COUNT_BIG(*), SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0)))
                                      FROM doc.TableRow AS r WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                                     WHERE r.PeriodKey = s.P AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
                                       AND b.Hi - b.Lo >= b.N * 8) AS x
                       WHERE t.D = s.D) AS rs
          LEFT HASH JOIN
               (SELECT w.D, w.P, COUNT_BIG(*) AS Cnt,
                       SUM(CAST(CAST(SUBSTRING(w.H, 1, 8) AS bigint) AS decimal(38, 0))) AS A,
                       SUM(CAST(CAST(SUBSTRING(w.H, 9, 8) AS bigint) AS decimal(38, 0))) AS B
                  FROM (SELECT v.D, v.P, HASHBYTES('SHA2_256', CONCAT(v.TableInstanceId, N'|', v.SourceRowKey, N'|',
                                                   v.OutputCode, N'|', CONVERT(nvarchar(80), v.[Value]))) AS H
                          FROM (SELECT def.TableDefId, def.RowKey
                                  FROM (SELECT f.T FROM (SELECT t.T, ROW_NUMBER() OVER (PARTITION BY t.T ORDER BY t.D) AS N FROM t) AS f WHERE f.N = 1) AS mt
                                 INNER LOOP JOIN cfg.RowDef AS def WITH (FORCESEEK) ON def.TableDefId = mt.T
                                 WHERE def.IsDeleted = 0 AND def.CalculationRole <> 0) AS rd
                         INNER HASH JOIN
                               (SELECT res.D, res.P, res.TableInstanceId, res.SourceRowKey, res.OutputCode, res.[Value], ISNULL(page.T, other.T) AS T
                                  FROM (SELECT p.D, p.P, i.Id, i.TableDefId AS T
                                          FROM s AS p
                                         INNER LOOP JOIN t ON t.D = p.D
                                         INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                                               ON i.PeriodKey = p.P AND i.DocumentId = p.D AND i.TableDefId = t.T AND i.SheetCopyId IS NULL) AS page
                                 RIGHT HASH JOIN
                                       (SELECT m.D, m.P, r.TableInstanceId, r.SourceRowKey, r.OutputCode, r.[Value]
                                          FROM s AS m
                                         CROSS APPLY (SELECT f.Id FROM (SELECT run.CalculationRunId AS Id, ROW_NUMBER() OVER (PARTITION BY run.CalculationRunId ORDER BY (SELECT NULL)) AS N
                                                                        FROM calc.CalculationResult AS run WITH (FORCESEEK, INDEX (IX_CalculationResult_DocRun))
                                                                       WHERE run.PeriodKey = m.P AND run.DocumentId = m.D) AS f WHERE f.N = 1) AS u
                                         INNER LOOP JOIN calc.CalculationRun AS cr WITH (FORCESEEK) ON cr.Id = u.Id AND cr.Status = N'Current'
                                               AND (cr.DocumentId = m.D
                                                    OR (cr.DocumentId IS NULL
                                                        AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = m.D)
                                                        AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                                                         WHERE own.Status = N'Current' AND own.ProjectId = cr.ProjectId
                                                                           AND own.DocumentId = m.D AND own.PeriodKey = m.P)))
                                         INNER LOOP JOIN calc.CalculationResult AS r WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                                               ON r.PeriodKey = m.P AND r.DocumentId = m.D AND r.CalculationRunId = cr.Id) AS res
                                       ON page.D = res.D AND page.P = res.P AND page.Id = res.TableInstanceId
                                 OUTER APPLY (SELECT TOP (1) i.TableDefId AS T
                                                FROM (SELECT 1 AS One WHERE page.T IS NULL AND res.TableInstanceId IS NOT NULL
                                                         AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS there WHERE there.PeriodKey = res.P AND there.Id = res.TableInstanceId)) AS lost
                                               CROSS APPLY (SELECT m.P FROM s AS m WHERE m.D = res.D
                                                            UNION ALL
                                                            SELECT per.PeriodKey
                                                              FROM doc.Document AS d
                                                             INNER LOOP JOIN doc.Period AS per WITH (FORCESEEK (UQ_Period (ProjectId))) ON per.ProjectId = d.ProjectId
                                                             WHERE d.Id = res.D) AS y
                                               INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))
                                                     ON i.PeriodKey = y.P AND i.Id = res.TableInstanceId AND i.DocumentId = res.D AND i.SheetCopyId IS NULL
                                               INNER LOOP JOIN t ON t.D = res.D AND t.T = i.TableDefId) AS other
                               ) AS v ON v.T = rd.TableDefId AND v.SourceRowKey = rd.RowKey) AS w
                 GROUP BY w.D, w.P) AS fs
               ON fs.D = s.D AND fs.P = s.P
        """;

    /// <summary>
    /// ⚡ b32 docopen-followup: the validity token of each source's fingerprint - the row stamp (<c>R</c>), the count and the largest Id
    /// of the results (<c>C</c>), the current runs of the document or project (<c>U</c>) for each period; one query for all sources.
    /// </summary>
    private async Task<Dictionary<long, string>> TokensAsync(IReadOnlyCollection<StateSource> sources, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<TokenRow>(
                SourceTokenSql, [.. await SourceParametersAsync(sources, ct).ConfigureAwait(false)])
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .GroupBy(r => r.Doc)
            .ToDictionary(g => g.Key, g => string.Join('|', g.Select(r => r.Value).Order(StringComparer.Ordinal)));
    }

    /// <summary>v2 fingerprints of sources - one query, hash in SQL (<see cref="DocumentSourceIssues"/>, format note).</summary>
    private async Task<Dictionary<long, Dictionary<int, string>>> FingerprintsAsync(
        IReadOnlyCollection<StateSource> sources, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<FingerprintRow>(
                FingerprintsSql, [.. await SourceParametersAsync(sources, ct).ConfigureAwait(false)])
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .GroupBy(r => r.Doc)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(r => r.Period).ToDictionary(
                    p => p.Key,
                    p => string.Concat(p.Select(r => r.Value).OrderBy(v => v.StartsWith(MonthCopiesMarker, StringComparison.Ordinal)))));
    }

    /// <summary>The state of one source document as v1 recorded it: <c>@doc</c>, <c>@periods</c>, <c>@tables</c>, <c>@ftab</c>.</summary>
    /// <remarks>
    /// Of the instances the original pages of the asked tables count, in whatever period of the project a result names them. They are asked for period by
    /// period, for no index of the instances begins with the document: without a period the pages of all documents are read (G01-C6). The runs are made distinct by a row number: with DISTINCT the server finds no plan
    /// (error 8622).
    /// </remarks>
    internal const string LegacyStatesSql =
        """
        WITH s AS (SELECT @doc AS D, CAST(j.[value] AS int) AS P FROM OPENJSON(@periods) AS j),
             t AS (SELECT @doc AS D, CAST(j.[value] AS int) AS T FROM OPENJSON(@tables) AS j),
             ft AS (SELECT j.D, j.T FROM OPENJSON(@ftab) WITH (D bigint '$.d', T int '$.t') AS j)
        SELECT p.Period AS Period, N'R' AS Kind, CONCAT(rs.Cnt, ':', rs.Sm) AS Value
          FROM (SELECT CAST(j.[value] AS int) AS Period FROM OPENJSON(@periods) AS j) AS p
         OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                        FROM (SELECT DISTINCT t.T FROM t) AS mt
                       INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                             ON i.PeriodKey = p.Period AND i.DocumentId = @doc AND i.TableDefId = mt.T AND i.SheetCopyId IS NULL
                       INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                             ON r.PeriodKey = p.Period AND r.TableInstanceId = i.Id AND r.IsDeleted = 0) AS rs
        UNION ALL
        SELECT s.P, N'I', CONCAT(N'',
        """ + "\n" + InstancePart + """
        ) FROM s
        UNION ALL
        SELECT v.P, N'F',
               CONCAT(v.TableInstanceId, N'|', v.SourceRowKey, N'|', v.OutputCode, N'|', CONVERT(nvarchar(80), v.[Value]))
          FROM (SELECT def.TableDefId, def.RowKey
                  FROM (SELECT DISTINCT t.T FROM t) AS mt
                 INNER LOOP JOIN cfg.RowDef AS def WITH (FORCESEEK) ON def.TableDefId = mt.T
                 WHERE def.IsDeleted = 0 AND def.CalculationRole <> 0) AS rd
         INNER HASH JOIN
               (SELECT res.P, res.TableInstanceId, res.SourceRowKey, res.OutputCode, res.[Value], page.T
                  FROM (SELECT i.Id, i.TableDefId AS T
                          FROM (SELECT s.P FROM s
                                UNION
                                SELECT per.PeriodKey
                                  FROM doc.Document AS d
                                 INNER LOOP JOIN doc.Period AS per WITH (FORCESEEK (UQ_Period (ProjectId))) ON per.ProjectId = d.ProjectId
                                 WHERE d.Id = @doc) AS y
                         CROSS JOIN (SELECT DISTINCT t.T FROM t) AS mt
                         INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                               ON i.PeriodKey = y.P AND i.DocumentId = @doc AND i.TableDefId = mt.T AND i.SheetCopyId IS NULL) AS page
                 INNER HASH JOIN
                       (SELECT m.P, r.TableInstanceId, r.SourceRowKey, r.OutputCode, r.[Value]
                          FROM (SELECT DISTINCT s.P FROM s) AS m
                         CROSS APPLY (SELECT f.Id FROM (SELECT run.CalculationRunId AS Id, ROW_NUMBER() OVER (PARTITION BY run.CalculationRunId ORDER BY (SELECT NULL)) AS N
                                                        FROM calc.CalculationResult AS run WITH (FORCESEEK, INDEX (IX_CalculationResult_DocRun))
                                                       WHERE run.PeriodKey = m.P AND run.DocumentId = @doc) AS f WHERE f.N = 1) AS u
                         INNER LOOP JOIN calc.CalculationRun AS cr WITH (FORCESEEK) ON cr.Id = u.Id AND cr.Status = N'Current'
                               AND (cr.DocumentId = @doc
                                    OR (cr.DocumentId IS NULL
                                        AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc)
                                        AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                                         WHERE own.Status = N'Current' AND own.ProjectId = cr.ProjectId
                                                           AND own.DocumentId = @doc AND own.PeriodKey = m.P)))
                         INNER LOOP JOIN calc.CalculationResult AS r WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                               ON r.PeriodKey = m.P AND r.DocumentId = @doc AND r.CalculationRunId = cr.Id) AS res
                       ON page.Id = res.TableInstanceId) AS v ON v.T = rd.TableDefId AND v.SourceRowKey = rd.RowKey
        """;

    /// <summary>
    /// v1 fingerprint (before integ-recalc-source-skew): F_ rows into the application, SHA256 here. Only for comparison with a recorded v1
    /// (approved periods carry the state over); there are no new v1 records.
    /// </summary>
    private async Task<Dictionary<long, Dictionary<int, string>>> LegacyStatesAsync(
        IReadOnlyCollection<StateSource> sources, CancellationToken ct)
    {
        var result = new Dictionary<long, Dictionary<int, string>>();
        foreach (var source in sources)
        {
            var rows = await db.Database
                .SqlQueryRaw<SourceStateRow>(
                    LegacyStatesSql,
                    new Microsoft.Data.SqlClient.SqlParameter("@doc", source.DocumentId),
                    new Microsoft.Data.SqlClient.SqlParameter("@periods", System.Text.Json.JsonSerializer.Serialize(source.Periods)),
                    new Microsoft.Data.SqlClient.SqlParameter("@tables", System.Text.Json.JsonSerializer.Serialize(source.TableIds)),
                    (await SourceParametersAsync([source], ct).ConfigureAwait(false))[2])
                .ToListAsync(ct).ConfigureAwait(false);

            var states = new Dictionary<int, string>();
            foreach (var period in rows.Where(r => r.Kind == "R"))
            {
                var results = rows
                    .Where(r => r.Kind == "F" && r.Period == period.Period)
                    .Select(r => r.Value)
                    .Order(StringComparer.Ordinal);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(string.Join('\n', results))));
                var instancePart = rows.First(r => r.Kind == "I" && r.Period == period.Period).Value;
                states[period.Period] = period.Value + "|" + hash + instancePart;
            }

            result[source.DocumentId] = states;
        }

        return result;
    }

    /// <summary>Token row: source document and token part.</summary>
    private sealed record TokenRow(long Doc, string Value);

    /// <summary>v2 fingerprint row: source document, period and fingerprint.</summary>
    private sealed record FingerprintRow(long Doc, int Period, string Value);

    /// <summary>v1 fingerprint row: <c>R</c> - the period row stamp, <c>F</c> - one calculation result, <c>I</c> - the instance part.</summary>
    private sealed record SourceStateRow(int Period, string Kind, string Value);
}

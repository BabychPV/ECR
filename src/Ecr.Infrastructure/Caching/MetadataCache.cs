using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// Template metadata cache.
/// </summary>
/// <remarks>
/// The key <c>v{id}:r{rev}</c> makes invalidation **unnecessary**: a presentation
/// edit creates a new key rather than corrupting the old one. This removes cache coherence
/// between instances as a class of problem — which is why ≥2 instances are cheap here (D-16).
///
/// ⛔ Y6-01: this is true only for a STRUCTURALLY FROZEN version
/// (<c>Published</c>/<c>Deprecated</c>). Structural edits of a DRAFT
/// do not raise <c>PresentationRevision</c>, so its key does not change, and
/// <see cref="InvalidateAsync"/> resets only the LOCAL <see cref="IMemoryCache"/>.
/// Another node (D-32, ≥2 instances) would serve the pre-edit snapshot for up to 240 min —
/// including after <c>Publish</c>. So a draft snapshot lives no longer than the revision
/// window (<see cref="DraftLifetime"/>, 5 s — the same staleness ceiling already
/// accepted for presentation edits, `RD-05`), while a frozen one lives as before.
/// A freshly published version on another node sees the pre-publish snapshot for
/// at most these 5 s: after that it is evicted and a new one is built already with
/// <c>Frozen = true</c>, i.e. from the immutable structure.
///
/// ⛔ Y6-01, a race on a single node: a build that started BEFORE an edit put
/// the old snapshot into the cache AFTER <see cref="InvalidateAsync"/> (there was nothing to reset yet).
/// Every entry now carries the version's invalidation token, taken BEFORE reading the
/// structure; <see cref="InvalidateAsync"/> cancels it, and <c>Set</c> with a
/// cancelled token puts nothing into the cache.
/// </remarks>
public sealed class MetadataCache(
    IMemoryCache memory,
    EcrDbContext db,
    CacheLifetimes? lifetimes = null,
    SingleFlight<TemplateVersionSnapshot>? flight = null,
    Domain.Services.MonthColumnCodes? monthCodes = null) : IMetadataCache
{
    /// <summary>
    /// Shared "one flight per key".
    /// </summary>
    /// <remarks>
    /// ⛔ Comes in as a PARAMETER and must be SHARED per process, because
    /// <c>MetadataCache</c> itself is <c>Scoped</c>: each HTTP request gets its own
    /// instance. A private dictionary in each instance would merge nothing —
    /// exactly the half-state where the merge code exists but the merge does not.
    ///
    /// ⚠ The default (<c>new</c>) is kept for direct <c>new MetadataCache(...)</c>
    /// calls in tests: the container does not apply default values, and
    /// <c>DependencyInjection</c> passes the registered
    /// <c>SingleFlight&lt;TemplateVersionSnapshot&gt;</c> explicitly. The merge test
    /// (`RD-05`) builds instances exactly as the container does — otherwise it would have proved
    /// the working of something that does not exist in the product.
    /// </remarks>
    private readonly SingleFlight<TemplateVersionSnapshot> _flight =
        flight ?? new SingleFlight<TemplateVersionSnapshot>();

    /// <summary>
    /// Entry lifetime ceiling.
    /// </summary>
    /// <remarks>
    /// The same as in <see cref="RegistryEntryCache"/> and
    /// <see cref="AccessProfileCache"/>: not for correctness — that is held by
    /// the revision in the key (D-16) — but for memory. Without a ceiling a snapshot cached
    /// on a revision that then fell outside the current window of
    /// <c>InvalidateAsync</c> (several presentation edits in a row without
    /// Publish/migration — each merely shifts <c>PresentationRevision</c>, not
    /// necessarily calling invalidation) would live in the process FOREVER: neither TTL
    /// nor <c>SizeLimit</c> would evict it. 30 min — longer than the 15 min of
    /// <see cref="RegistryEntryCache"/>, because rebuilding here is heavier (six
    /// queries per structure snapshot versus one registry entry list) and
    /// a template version editing session is comparable to the user
    /// session, for which <see cref="AccessProfileCache"/> already takes the same
    /// 30 min.
    ///
    /// ⚠ 30 min is a DEFAULT, not a constant: the value is taken from
    /// <c>Cache:MetadataSlidingMinutes</c> (`S-13`). The key was in
    /// <c>appsettings.json</c> without a reader, i.e. the 240 min set there
    /// had no effect.
    /// </remarks>
    private TimeSpan Lifetime => (lifetimes ?? CacheLifetimes.Default).Metadata;

    /// <summary>Window in which the revision is not re-read from the database (`RD-05`).</summary>
    private TimeSpan RevisionWindow => (lifetimes ?? CacheLifetimes.Default).Revision;

    /// <summary>
    /// DRAFT snapshot lifetime ceiling (Y6-01).
    /// </summary>
    /// <remarks>
    /// The revision window, and when memoization is disabled (zero) — its default: a
    /// draft cannot be cached without a ceiling, and zero in <c>MemoryCacheEntryOptions</c>
    /// is invalid. And not longer than the overall ceiling <see cref="Lifetime"/>.
    /// </remarks>
    private TimeSpan DraftLifetime
    {
        get
        {
            var window = RevisionWindow > TimeSpan.Zero ? RevisionWindow : CacheLifetimes.DefaultRevision;
            return window < Lifetime ? window : Lifetime;
        }
    }

    /// <summary>Lock for creating/removing the version invalidation token (Y6-01).</summary>
    private static readonly object InvalidationGate = new();

    /// <inheritdoc />
    public async Task<TemplateVersionSnapshot> GetAsync(int templateVersionId, CancellationToken ct)
    {
        var state = await RevisionAsync(templateVersionId, ct).ConfigureAwait(false);
        var key = CacheKey(templateVersionId, state.Revision);

        if (memory.TryGetValue(key, out TemplateVersionSnapshot? cached) && cached is not null)
        {
            Observability.InfrastructureMetrics.RecordCache(Observability.InfrastructureMetrics.MetadataCacheName, hit: true);
            return cached;
        }

        Observability.InfrastructureMetrics.RecordCache(Observability.InfrastructureMetrics.MetadataCacheName, hit: false);

        // ⛔ A key miss is NOT "go and build". Between `TryGetValue` and
        // `Set` there was nothing here, and on a cold key N simultaneous
        // requests produced N builds of six queries each (`RD-05`, defect `D`).
        // Merging turns them into one; the rest wait for its result.
        return await _flight
            .RunAsync(key, token => BuildAsync(templateVersionId, state, key, token), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Shared "one flight per key" for derived data (different types → <c>object</c>; the key contains the kind).</summary>
    private static readonly SingleFlight<object> DerivedFlight = new();

    /// <inheritdoc />
    public async Task<T> GetDerivedAsync<T>(
        int templateVersionId, string kind, Func<CancellationToken, Task<T>> load, CancellationToken ct,
        Func<T, bool>? shortLived = null)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(load);

        var state = await RevisionAsync(templateVersionId, ct).ConfigureAwait(false);
        var key = $"d:{kind}:{CacheKey(templateVersionId, state.Revision)}";

        if (memory.TryGetValue(key, out T? cached) && cached is not null)
        {
            return cached;
        }

        var built = await DerivedFlight
            .RunAsync(
                key,
                async token =>
                {
                    if (memory.TryGetValue(key, out T? ready) && ready is not null)
                    {
                        return ready;
                    }

                    // ⛔ Y6-01, the same race as in `BuildAsync`: the token comes BEFORE reading. An invalidation that arrives while
                    // we are reading cancels the token, and the `Set` below puts nothing (the value is still returned to this
                    // caller — it is honest at the moment of reading, like the snapshot).
                    var invalidation = InvalidationToken(templateVersionId);
                    var value = await load(token).ConfigureAwait(false);

                    var options = new MemoryCacheEntryOptions
                    {
                        Priority = CacheItemPriority.High,
                        AbsoluteExpirationRelativeToNow =
                            state.Frozen && shortLived?.Invoke(value) != true ? Lifetime : DraftLifetime,
                    };
                    options.AddExpirationToken(new CancellationChangeToken(invalidation));
                    memory.Set(key, value, options);

                    return value;
                },
                ct)
            .ConfigureAwait(false);

        return (T)built;
    }

    /// <summary>Builds the snapshot and puts it into the cache — inside a single flight.</summary>
    private async Task<TemplateVersionSnapshot> BuildAsync(
        int templateVersionId, VersionState state, string key, CancellationToken ct)
    {
        // Repeated check already inside the flight: while we were queueing,
        // the previous flight may have completed and stored the finished result.
        if (memory.TryGetValue(key, out TemplateVersionSnapshot? ready) && ready is not null)
        {
            return ready;
        }

        // ⛔ Y6-01: the token is taken BEFORE reading the structure. If while we read,
        // someone committed an edit and called InvalidateAsync, the token is already
        // cancelled — and the `Set` below will not put the pre-edit snapshot into the cache.
        var invalidation = InvalidationToken(templateVersionId);

        var snapshot = await LoadAsync(templateVersionId, state.Revision, ct).ConfigureAwait(false);

        // The lifetime is not for correctness — the revision in the key holds that, the entry
        // does not "go stale" as long as it sits there — but for memory (Q-252):
        // without a ceiling a snapshot of a revision that fell out of the narrow window of
        // InvalidateAsync (several presentation edits in a row without
        // Publish/migration) would stay in the process forever.
        //
        // ⚠ `Size` is NO LONGER here, and this is not an oversight — see the explanation next to
        // `AddMemoryCache` in `DependencyInjection.cs`: the store has no limit,
        // and a size without a limit restricts nothing and merely pretends to be a ceiling.
        var options = new MemoryCacheEntryOptions
        {
            Priority = CacheItemPriority.High,

            // ⛔ Y6-01: a draft — briefly, because the key for it is not honest across nodes.
            AbsoluteExpirationRelativeToNow = state.Frozen ? Lifetime : DraftLifetime,
        };
        options.AddExpirationToken(new CancellationChangeToken(invalidation));
        memory.Set(key, snapshot, options);

        return snapshot;
    }

    /// <summary>
    /// The current version revision — memoized for <see cref="RevisionWindow"/>.
    /// </summary>
    /// <remarks>
    /// ⛔ Before `RD-05` this was a query to <c>cfg.TemplateVersion</c> on EVERY
    /// <c>GetAsync</c>, and there are ≥ 2 calls per table slice. The technique is taken
    /// verbatim from <c>SecurityStampValidator</c>: five seconds in the shared
    /// <see cref="IMemoryCache"/>, after which the number is re-read.
    ///
    /// ⚠ What exactly becomes stale. The key <c>v{id}:r{rev}</c> stays honest —
    /// it is just that the new <c>rev</c> is noticed not instantly but within the window.
    /// That is, a PRESENTATION edit of a draft reaches the reader within ≤ 5 s. For
    /// <c>Publish</c> and migrations that is too little, so
    /// <see cref="InvalidateAsync"/> also drops the memoized number.
    ///
    /// ⚠ A missing version is NOT memoized: zero benefit (the path throws
    /// anyway) and unnecessary hassle with <c>null</c> in the value store.
    /// </remarks>
    private async Task<VersionState> RevisionAsync(int templateVersionId, CancellationToken ct)
    {
        var window = RevisionWindow;
        var key = RevisionKey(templateVersionId);

        if (window > TimeSpan.Zero && memory.TryGetValue(key, out VersionState memoized))
        {
            return memoized;
        }

        // Y6-01: the same query also returns the version state (frozen or draft).
        // ⚠ A "draft" memo, stale for up to 5 s after Publish on another node,
        // is safe: it gives only a short snapshot lifetime, not a long one.
        var row = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => v.Id == templateVersionId)
            .Select(v => new
            {
                v.PresentationRevision,
                Frozen = v.Status == TemplateVersionStatus.Published
                    || v.Status == TemplateVersionStatus.Deprecated,
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            // ⛔ V-17: previously a bare InvalidOperationException, i.e. a 500
            // "internal error" on diff/structure of a nonexistent version — although
            // the cause is the user's (a stale link, a typo in the id).
            throw new Ecr.Application.Errors.NotFoundException(
                "ECR-TMPL-0404",
                $"Версії шаблону {templateVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                    ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var state = new VersionState(row.PresentationRevision, row.Frozen);

        if (window > TimeSpan.Zero)
        {
            memory.Set(key, state, new MemoryCacheEntryOptions
            {
                Priority = CacheItemPriority.High,
                AbsoluteExpirationRelativeToNow = window,
            });
        }

        return state;
    }

    /// <summary>Revision and structural frozenness of a version (Y6-01).</summary>
    /// <param name="Revision">Presentation revision.</param>
    /// <param name="Frozen"><c>Published</c> or <c>Deprecated</c>.</param>
    private readonly record struct VersionState(int Revision, bool Frozen);

    /// <summary>
    /// The current version invalidation token (Y6-01) — shared per process, because it lives
    /// in the same <see cref="IMemoryCache"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>NeverRemove</c> and no lifetime: an evicted token would mean that entries
    /// with the old token stopped reacting to <see cref="InvalidateAsync"/>.
    /// There is one entry per version the process has read, i.e. they are bounded
    /// by the number of versions.
    /// </remarks>
    private CancellationToken InvalidationToken(int templateVersionId)
    {
        var key = InvalidationKey(templateVersionId);
        lock (InvalidationGate)
        {
            if (!memory.TryGetValue(key, out CancellationTokenSource? source) || source is null)
            {
                source = new CancellationTokenSource();
                memory.Set(key, source, new MemoryCacheEntryOptions { Priority = CacheItemPriority.NeverRemove });
            }

            return source.Token;
        }
    }

    /// <summary>Version invalidation token key (Y6-01).</summary>
    /// <param name="templateVersionId">Template version.</param>
    private static string InvalidationKey(int templateVersionId) => $"inv:{templateVersionId}";

    /// <inheritdoc />
    public async Task InvalidateAsync(int templateVersionId, CancellationToken ct)
    {
        // Needed only after Publish and migration: in normal operation the key
        // changes by itself. We remove both the current revision and the neighbouring ones — after
        // Publish a snapshot of the previous one may remain in memory.
        var revision = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => v.Id == templateVersionId)
            .Select(v => (int?)v.PresentationRevision)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // ⛔ The memoized number is removed FIRST. Publish and migration are exactly the
        // cases where a 5 s staleness ceiling is unacceptable, and leaving the old
        // number here would mean explicit invalidation does not work for those five seconds.
        memory.Remove(RevisionKey(templateVersionId));

        // ⛔ Y6-01: cancelling the token removes both the stored snapshots (of all
        // revisions) and the build currently in flight: its `Set` with a cancelled
        // token will put nothing into the cache.
        CancellationTokenSource? source;
        lock (InvalidationGate)
        {
            if (memory.TryGetValue(InvalidationKey(templateVersionId), out source))
            {
                memory.Remove(InvalidationKey(templateVersionId));
            }
        }

        // Not Dispose: a parallel build may still take source.Token (as in AccessProfileCache).
        source?.Cancel();

        var current = revision ?? 0;
        for (var r = Math.Max(0, current - 1); r <= current + 1; r++)
        {
            memory.Remove(CacheKey(templateVersionId, r));
        }
    }

    /// <summary>
    /// The key under which the memoized version revision lies (`RD-05`).
    /// </summary>
    /// <remarks>
    /// ⚠ Previously this number was put into the cache FOREVER and on EVERY call — for
    /// the synchronous <c>ITemplateStructure</c>, which had no consumers
    /// at all (`Q-192`, `AR-06`). The port and its implementation were removed along with
    /// this entry; the key remained, but now with a lifetime and in a different role — the window in
    /// which the revision is not re-read.
    /// </remarks>
    /// <param name="templateVersionId">Версія шаблону.</param>
    private static string RevisionKey(int templateVersionId) => $"rev:{templateVersionId}";

    /// <summary>Snapshot key: <c>v{id}:r{rev}</c> (D-16).</summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="revision">Presentation revision.</param>
    public static string CacheKey(int templateVersionId, int revision)
        => $"v{templateVersionId}:r{revision}";

    /// <summary>
    /// Loads the full version structure.
    /// </summary>
    /// <remarks>
    /// Four queries instead of one with <c>Include</c>: <c>Include</c> over the graph
    /// "sheets → tables → columns/rows" gives a Cartesian product in which each
    /// table row is repeated as many times as the table has columns. On a
    /// template with 24 sheets that is tens of thousands of extra rows over the network.
    /// </remarks>
    private async Task<TemplateVersionSnapshot> LoadAsync(
        int templateVersionId, int revision, CancellationToken ct)
    {
        // D-230: the "has an active Rollup/Check" flag — as a subquery projection IN THIS very sheets query
        // (one column per row), not a separate round trip: the number of cache-build queries does not grow.
        var sheetRows = await db.SheetDefs
            .AsNoTracking()
            .Select(s => new
            {
                Sheet = s,
                HasRelations = db.TableRelations.Any(r =>
                    r.IsActive
                    && (r.RelationKind == Ecr.Domain.Enums.TableRelationKind.Rollup
                        || r.RelationKind == Ecr.Domain.Enums.TableRelationKind.Check)
                    && db.TableDefs.Any(t => t.Id == r.SourceTableDefId
                        && db.SheetDefs.Any(s2 => s2.Id == t.SheetDefId && s2.TemplateVersionId == templateVersionId))),

                // PM-11c: the "has a valid permit binding" flag - with the same projection, without a separate round trip.
                HasPermitBindings = db.PermitSheetBindings.Any(b => b.TemplateVersionId == templateVersionId && b.IsActive),

                // ✎ LAND-YEAR L0a: version layout — with the same projection; aliases of monthly inputs are read only by YearWithMonthColumns.
                YearLayout = db.TemplateVersions.Any(v =>
                    v.Id == templateVersionId && v.Layout == Ecr.Domain.Enums.TemplateLayout.YearWithMonthColumns),

                // ✎ B75: the "no approval" mode — with the same projection (the write decision does not read old sheet states).
                WorkflowNone = db.TemplateVersions.Any(v =>
                    v.Id == templateVersionId && v.WorkflowMode == Ecr.Domain.Enums.WorkflowMode.None),

                // Numbers outside the limits of their unit are errors in this version, with the same projection.
                EnforcesUnitLimits = db.TemplateVersions.Any(v => v.Id == templateVersionId && v.EnforcesUnitLimits),
            })
            .Where(x => x.Sheet.TemplateVersionId == templateVersionId && !x.Sheet.IsDeleted)
            .OrderBy(x => x.Sheet.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var sheets = sheetRows.Select(x => x.Sheet).ToList();
        var hasRelations = sheetRows.Any(x => x.HasRelations);
        var hasPermitBindings = sheetRows.Any(x => x.HasPermitBindings);
        var yearLayout = sheetRows.Any(x => x.YearLayout);
        var workflowNone = sheetRows.Any(x => x.WorkflowNone);
        var enforcesUnitLimits = sheetRows.Any(x => x.EnforcesUnitLimits);

        var sheetIds = sheets.Select(s => s.Id).ToArray();

        var tables = await db.TableDefs
            .AsNoTracking()
            .Where(t => sheetIds.Contains(t.SheetDefId) && !t.IsDeleted)
            .OrderBy(t => t.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var tableIds = tables.Select(t => t.Id).ToArray();

        var columns = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => tableIds.Contains(c.TableDefId) && !c.IsDeleted)
            .OrderBy(c => c.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var rows = await db.RowDefs
            .AsNoTracking()
            .Where(r => tableIds.Contains(r.TableDefId) && !r.IsDeleted)
            .OrderBy(r => r.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ The fifth query is the VALIDATION RULES, and without it there was no validation
        // at all (directive No. 09 `W8`, `S-19`/`S-28`). `ValidateDocumentHandler`
        // reads exactly `table.ValidationRules` of this snapshot; the snapshot did not
        // load them, the collection was always empty — and `POST …/validate`
        // answered "no remarks" on any data, with any rules
        // defined. The response looked like work, though: `200`,
        // an empty list, a green toast. The rules existed in the database, passed the
        // publish check (`PublishChecks` takes the structure by another path —
        // `ITemplateVersionStore.GetWithStructureAsync` with `Include`) and
        // were NEVER executed.
        var validationRules = await db.ValidationRules
            .AsNoTracking()
            .Where(r => tableIds.Contains(r.TableDefId))
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ The sixth query is the TEMPLATE FORMULAS, and without it formula recalculation
        // calculated nothing (directive No. 09 `W6`/`W8`, `S-21`; `Q-158`/`Q-160`
        // — the same class of gap as `ValidationRule` above).
        // `RecalculationService` takes formulas exactly from here —
        // `tables.Values.SelectMany(t => t.Formulas...)` — and the snapshot did not
        // load them: columns, rows, rules were there, formulas were not. A formula
        // was stored via `PUT .../formulas/column/{columnId}` (`W5.3`),
        // passed the publish check (the same other structure loading path as for the rules)
        // and was NEVER calculated.
        var formulas = await db.FormulaDefs
            .AsNoTracking()
            .Where(f => tableIds.Contains(f.TableDefId) && !f.IsDeleted)
            .OrderBy(f => f.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Column header groups (presentation): one lightweight query per version.
        var headerGroups = await db.ColumnHeaderGroupDefs
            .AsNoTracking()
            .Where(g => tableIds.Contains(g.TableDefId))
            .OrderBy(g => g.Ordinal).ThenBy(g => g.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The seventh query is the DOCUMENT HEADER FIELDS. Version level, not table level,
        // so the filter is by TemplateVersionId, not by tableIds (unlike
        // the other six queries above).
        var headerFields = await db.HeaderFieldDefs
            .AsNoTracking()
            .Where(f => f.TemplateVersionId == templateVersionId && !f.IsDeleted)
            .OrderBy(f => f.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The graph is assembled in memory: this way each entity arrives exactly once.
        // It is assembled with the domain AddColumn/AddRow/AddTable, not with
        // a separate "fast" path: the duplicate code checks must be
        // the same as when building the template, otherwise the cache would become the only
        // place where an inconsistent structure passes silently.
        var columnsByTable = columns.ToLookup(c => c.TableDefId);
        var rowsByTable = rows.ToLookup(r => r.TableDefId);
        var rulesByTable = validationRules.ToLookup(r => r.TableDefId);
        var formulasByTable = formulas.ToLookup(f => f.TableDefId);
        var groupsByTable = headerGroups.ToLookup(g => g.TableDefId);

        foreach (var table in tables)
        {
            foreach (var group in groupsByTable[table.Id])
            {
                table.AddHeaderGroup(group);
            }

            foreach (var column in columnsByTable[table.Id])
            {
                table.AddColumn(column);
            }

            foreach (var row in rowsByTable[table.Id])
            {
                table.AddRow(row);
            }

            foreach (var rule in rulesByTable[table.Id])
            {
                table.AddValidationRule(rule);
            }

            foreach (var formula in formulasByTable[table.Id])
            {
                table.AddFormula(formula);
            }
        }

        // ✎ LAND-YEAR L0a: aliases of methodology monthly inputs — only the YearWithMonthColumns version (other layouts
        // do not pay for the query: the number of snapshot-build queries for them is unchanged).
        var monthInputAliases = new Dictionary<(int TableDefId, int MonthNumber), IReadOnlyList<MonthInputAlias>>();
        if (yearLayout && tableIds.Length > 0)
        {
            var aliases = await db.MonthInputAliases
                .AsNoTracking()
                .Where(a => tableIds.Contains(a.TableDefId))
                .OrderBy(a => a.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var group in aliases.GroupBy(a => (a.TableDefId, (int)a.MonthNumber)))
            {
                monthInputAliases[group.Key] = [.. group];
            }
        }

        var tablesBySheet = tables.ToLookup(t => t.SheetDefId);
        foreach (var sheet in sheets)
        {
            foreach (var table in tablesBySheet[sheet.Id])
            {
                sheet.AddTable(table);
            }
        }

        return new TemplateVersionSnapshot(
            templateVersionId,
            revision,
            sheets,
            columns.ToDictionary(c => c.Id),
            rows.ToDictionary(r => (r.TableDefId, r.RowKeyValue)))
        {
            HeaderFields = headerFields,
            HasActiveRollupOrCheck = hasRelations,
            HasActivePermitBindings = hasPermitBindings,
            YearLayout = yearLayout,
            MonthInputAliases = monthInputAliases,
            MonthCodes = monthCodes ?? Domain.Services.MonthColumnCodes.Default,
            WorkflowNone = workflowNone,
            EnforcesUnitLimits = enforcesUnitLimits,
        };
    }
}

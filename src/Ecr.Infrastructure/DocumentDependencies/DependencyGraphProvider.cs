// src/Ecr.Infrastructure/DocumentDependencies/DependencyGraphProvider.cs
using System.Globalization;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.DocumentDependencies;

/// <summary>
/// B179 L1: <see cref="IDependencyGraphProvider"/> — reads the edges that publishing already writes, and caches the graph under the revision key
/// (D-16, like <see cref="MetadataCache"/>).
/// </summary>
/// <remarks>
/// <para>
/// Template versions in the graph — published ones plus those effective for an unclosed document period (<c>VersionOf</c> /
/// <c>TemplateVersionOf</c>, without <c>doc.TableInstance</c>). Version formulas: <c>cfg.FormulaDependency</c> kind 2 without a
/// table (RT-21, <c>RowKey</c> = registry code) — only those; a version with no such edge at all (published before RT-21) takes the
/// fallback path: parsing ALL its formulas in memory (AST, <see cref="RegistryReadScopes"/>). The period scope is
/// always taken from the AST (period dependency rows do not carry it).
/// </para>
/// <para>
/// ⛔ The graph does NOT read <c>cfg.DocumentSourceBindingConsumer</c> (design §7: the manual consumer list is being phased out).
/// Methodology tables — only via <see cref="IMethodologyRegistryEdges"/> (guard
/// <c>DependencyGraphMethodologyReadGuardTests</c>).
/// </para>
/// <para>
/// ⚠ Invalidation is by key: the revision covers publishing/deprecating template versions, documents and unclosed periods,
/// source links, registry definitions and rules, publishing methodology versions, and bindings (adapter). It is read
/// no more often than the revision window (<see cref="CacheLifetimes.Revision"/>). The entry lifetime ceiling is <see cref="GraphLifetime"/>
/// (a change of the project version scale does not affect the revision).
/// </para>
/// </remarks>
public sealed partial class DependencyGraphProvider(
    EcrDbContext db,
    IMemoryCache memory,
    IFormulaEngine formulaEngine,
    IMethodologyRegistryEdges methodologies,
    CacheLifetimes? lifetimes = null,
    FormulaMentionCache? mentions = null,
    IServiceScopeFactory? scopes = null,
    ILogger<DependencyGraphProvider>? log = null) : IDependencyGraphProvider
{
    /// <summary>Lifetime ceiling of the built graph.</summary>
    public static readonly TimeSpan GraphLifetime = TimeSpan.FromMinutes(30);

    private const string RevisionKey = "dependency-graph:rev";

    /// <summary>How many formula parses to keep in process memory; beyond that the cache is reset entirely.</summary>
    internal const int MaxParsedScopes = 50_000;

    private readonly FormulaMentionCache _mentions = mentions ?? new FormulaMentionCache();

    /// <summary>
    /// b25: read scopes by formula TEXT (same text — same parse; the engine is stateless): a new graph revision does not
    /// re-parse thousands of formulas of unchanged versions. <c>null</c> as a value — failed to parse.
    /// </summary>
    internal static readonly Ecr.Application.Common.BoundedCache<(ExpressionDialect Dialect, string Expression), IReadOnlyDictionary<string, PeriodScope>?>
        ParsedScopes = new(MaxParsedScopes);

    private static readonly SingleFlight<DependencyGraphSnapshot> Flight = new();

    /// <inheritdoc />
    public Task<DependencyGraphSnapshot> GetAsync(CancellationToken ct) => GetCoreAsync(fresh: false, ct);

    /// <inheritdoc />
    public Task<DependencyGraphSnapshot> GetFreshAsync(CancellationToken ct) => GetCoreAsync(fresh: true, ct);

    /// <summary>
    /// ✎ b31 (graph-warm-refresh): how long the "last good" graph of the same revision lives after
    /// <see cref="GraphLifetime"/> expires: <see cref="GetAsync"/> returns it while a replacement is built in the background.
    /// </summary>
    public static readonly TimeSpan StaleLifetime = TimeSpan.FromHours(4);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Refreshing = new(StringComparer.Ordinal);

    private async Task<DependencyGraphSnapshot> GetCoreAsync(bool fresh, CancellationToken ct)
    {
        var (revision, structure) = await RevisionAsync(fresh, ct).ConfigureAwait(false);
        var key = "dependency-graph:" + revision;
        if (memory.TryGetValue(key, out DependencyGraphSnapshot? cached) && cached is not null)
        {
            return cached;
        }

        // ✎ b31: stale-while-revalidate. The lifetime ceiling has passed but the revision is the same (the structure has not changed) — the graph is still valid:
        // we return it immediately, and a background task (one per revision) rebuilds it. A new revision (publishing, methodology
        // revision, documents) will not find the key — the build is synchronous, as before. `GetFreshAsync` (loops in a transaction) —
        // always without the "old" graph.
        if (!fresh && scopes is not null && memory.TryGetValue(StaleKey(key), out DependencyGraphSnapshot? stale) && stale is not null)
        {
            StartRefresh(key, revision, structure);
            return stale;
        }

        return await BuildAsync(key, revision, structure, ct).ConfigureAwait(false);
    }

    private static string StaleKey(string key) => key + "|last";

    private Task<DependencyGraphSnapshot> BuildAsync(string key, string revision, string structure, CancellationToken ct)
        => Flight.RunAsync(
            key,
            async token =>
            {
                var (inputs, until) = await ReadAsync(revision, structure, token).ConfigureAwait(false);
                var graph = DependencyGraphAssembler.Assemble(inputs);
                memory.Set(key, graph, new MemoryCacheEntryOptions { AbsoluteExpiration = until });
                memory.Set(StaleKey(key), graph, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = StaleLifetime });
                return graph;
            },
            ct);

    /// <summary>Background rebuild: its own scope (its own <c>DbContext</c>), one per key; a failure goes to the log, the next call tries again.</summary>
    private void StartRefresh(string key, string revision, string structure)
    {
        if (!Refreshing.TryAdd(key, 0))
        {
            return;
        }

        if (memory.TryGetValue(key, out DependencyGraphSnapshot? done) && done is not null)
        {
            Refreshing.TryRemove(key, out _);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var scope = scopes!.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var provider = scope.ServiceProvider.GetRequiredService<IDependencyGraphProvider>() as DependencyGraphProvider
                                   ?? throw new InvalidOperationException("IDependencyGraphProvider не є DependencyGraphProvider.");
                    _ = await provider.BuildAsync(key, revision, structure, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (log is not null)
                {
                    LogRefreshFailed(log, ex.GetType().Name);
                }
            }
            finally
            {
                Refreshing.TryRemove(key, out _);
            }
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background dependency graph rebuild failed ({ExceptionType}); the previous graph is served, the next call retries.")]
    private static partial void LogRefreshFailed(ILogger logger, string exceptionType);
    /// <summary>Graph revision: full (the graph key) and structural — without documents and periods (<see cref="ReadAsync"/>).</summary>
    private sealed record GraphRevision(string Full, string Structure);

    private async Task<GraphRevision> RevisionAsync(bool fresh, CancellationToken ct)
    {
        var window = (lifetimes ?? CacheLifetimes.Default).Revision;
        if (!fresh && window > TimeSpan.Zero && memory.TryGetValue(RevisionKey, out GraphRevision? memoized) && memoized is not null)
        {
            return memoized;
        }

        var versions = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Status != TemplateVersionStatus.Draft)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Published = g.Max(v => v.PublishedAt), Deprecated = g.Max(v => v.DeprecatedAt) })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        // b30: a draft version for an unclosed period enters the graph (ReadAsync), but not the `versions` above; its edit
        // (TouchDraft → UpdatedAt) must change the key, otherwise the graph keeps the draft's old formulas.
        var drafts = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Status == TemplateVersionStatus.Draft)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Updated = g.Max(v => v.UpdatedAt) })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var documents = await db.Documents.AsNoTracking()
            .GroupBy(_ => 1).Select(g => new { Count = g.Count(), Max = g.Max(d => d.Id) })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var openPeriods = await RecalculablePeriods(db).CountAsync(ct).ConfigureAwait(false);
        var registries = await db.RegistryDefs.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Definition = g.Sum(r => (long)r.DefinitionVersion), Updated = g.Max(r => r.DefinitionUpdatedAt) })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var rules = await db.RegistryUses.AsNoTracking()
            .Where(u => u.SourceKind == RegistryUse.RegistryRuleSource)
            .GroupBy(_ => 1).Select(g => new { Count = g.Count(), Max = g.Max(u => u.Id) })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var methodology = await methodologies.RevisionAsync(ct).ConfigureAwait(false);

        var structure = string.Create(
            CultureInfo.InvariantCulture,
            $"tv{versions?.Count}:{versions?.Published?.Ticks}:{versions?.Deprecated?.Ticks}"
            + $"|dv{drafts?.Count}:{drafts?.Updated?.Ticks}"
            + $"|r{registries?.Count}:{registries?.Definition}:{registries?.Updated?.Ticks}"
            + $"|rr{rules?.Count}:{rules?.Max}|{methodology}");
        var revision = new GraphRevision(
            string.Create(CultureInfo.InvariantCulture, $"{structure}|d{documents?.Count}:{documents?.Max}:{openPeriods}"), structure);

        if (fresh)
        {
            // ⚠ A fresh revision is often read INSIDE the caller's transaction (a loop failure rolls it back): we do not memoize it,
            // and we reset the old memoization — the next `GetAsync` recomputes the revision from the committed state.
            memory.Remove(RevisionKey);
        }
        else if (window > TimeSpan.Zero)
        {
            memory.Set(RevisionKey, revision, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = window });
        }

        return revision;
    }

    /// <summary>Graph inputs and the moment until which they are valid (the <see cref="GraphLifetime"/> ceiling counted from reading).</summary>
    /// <remarks>
    /// ⚠ b25: a new document or an open period changes the revision, but the inputs only when the set of versions changed: the same versions of the same
    /// structure are taken from memory (the next edit or recalculation does not wait for a new build). A draft version is not
    /// immutable — its inputs are read every time, as before.
    /// </remarks>
    private async Task<(DependencyGraphInputs Inputs, DateTimeOffset Until)> ReadAsync(
        string revision, string structure, CancellationToken ct)
    {
        var inUse = await InUseVersionsAsync(db, ct).ConfigureAwait(false);
        var found = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Status == TemplateVersionStatus.Published || inUse.Contains(v.Id))
            .Select(v => new { v.Id, v.TemplateId, v.Status })
            .ToListAsync(ct).ConfigureAwait(false);
        var versions = found.ToDictionary(v => v.Id, v => v.TemplateId);
        var until = DateTimeOffset.UtcNow + GraphLifetime;
        if (found.Exists(v => v.Status == TemplateVersionStatus.Draft))
        {
            return (await ReadInputsAsync(revision, versions, ct).ConfigureAwait(false), until);
        }

        var key = string.Create(
            CultureInfo.InvariantCulture, $"dependency-graph:inputs:{structure}|{string.Join(',', versions.Keys.Order())}");
        if (memory.TryGetValue(key, out (DependencyGraphInputs Inputs, DateTimeOffset Until)? known) && known is { } cached)
        {
            return (cached.Inputs with { Revision = revision }, cached.Until);
        }

        var inputs = await ReadInputsAsync(revision, versions, ct).ConfigureAwait(false);
        (DependencyGraphInputs Inputs, DateTimeOffset Until)? entry = (inputs, until);
        memory.Set(key, entry, new MemoryCacheEntryOptions { AbsoluteExpiration = until });
        return (inputs, until);
    }

    private async Task<DependencyGraphInputs> ReadInputsAsync(string revision, Dictionary<int, int> versions, CancellationToken ct)
    {
        var diagnostics = new List<DependencyGraphDiagnostic>();

        var versionIds = versions.Keys.ToList();

        var registries = await db.RegistryDefs.AsNoTracking()
            .Select(r => new { r.Id, r.Code })
            .ToDictionaryAsync(r => r.Id, r => r.Code, ct).ConfigureAwait(false);
        var registryByCode = registries.GroupBy(r => r.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(r => r.Key), StringComparer.OrdinalIgnoreCase);

        var templateReads = await TemplateReadsAsync(versions, versionIds, registryByCode, diagnostics, ct).ConfigureAwait(false);

        var rules = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.RegistryRuleSource
                join rule in db.RegistryRuleDefs.AsNoTracking() on use.SourceId equals rule.Id
                where rule.IsActive
                select new RegistryRuleRead(rule.Id, rule.RegistryDefId, use.RegistryDefId))
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        var methodologyReads = new List<MethodologyScopedRead>();
        var methodologyCodes = new Dictionary<int, string>();
        var methodologySeen = new HashSet<(int Version, string Formula, int Registry)>();
        var scriptScopes = new Dictionary<int, IReadOnlyDictionary<string, PeriodScope>>();
        foreach (var row in await methodologies.ListReadsAsync(ct).ConfigureAwait(false))
        {
            // Field paths (FieldPath) of one formula — one piece of evidence.
            if (!methodologySeen.Add((row.MethodologyVersionId, row.FormulaCode, row.RegistryDefId)))
            {
                continue;
            }

            methodologyCodes[row.MethodologyId] = row.MethodologyCode;
            var scope = PeriodScope.All;
            if (row.ScriptText is not null && registries.TryGetValue(row.RegistryDefId, out var scriptRegistry))
            {
                // Script: scope from the AST of the compiled text (REG* in expressions), if unsure — All (ScriptRegistryScopes).
                scope = ScriptScope(row, scriptRegistry, scriptScopes);
            }
            else if (row.Expression is not null && registries.TryGetValue(row.RegistryDefId, out var code))
            {
                var parsed = ParsedOf(row.Expression, ExpressionDialect.Methodology);
                scope = parsed is null
                    ? Failed(diagnostics, $"methodology version {row.MethodologyVersionId} formula {row.FormulaCode}")
                    : parsed.GetValueOrDefault(code, PeriodScope.All);
            }

            methodologyReads.Add(new MethodologyScopedRead(row.MethodologyId, row.MethodologyVersionId, row.RegistryDefId, row.FormulaCode, scope));
        }

        // Reading results between methodologies (script and formulas): the reader becomes a consumer of the source registries.
        var resultReads = new List<MethodologyResultRead>();
        foreach (var row in await methodologies.ListResultReadsAsync(ct).ConfigureAwait(false))
        {
            methodologyCodes[row.ReaderMethodologyId] = row.ReaderCode;
            methodologyCodes[row.SourceMethodologyId] = row.SourceCode;
            resultReads.Add(new MethodologyResultRead(row.ReaderMethodologyId, row.SourceMethodologyId));
        }

        var calculationBindings = await methodologies.ListBindingsAsync(ct).ConfigureAwait(false);
        var bindingTables = calculationBindings.Select(b => b.TableDefId).Distinct().ToList();
        var tableTemplates = await (
                from table in db.TableDefs.AsNoTracking()
                where bindingTables.Contains(table.Id)
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where versionIds.Contains(sheet.TemplateVersionId)
                select new { table.Id, sheet.TemplateVersionId })
            .ToDictionaryAsync(t => t.Id, t => versions[t.TemplateVersionId], ct).ConfigureAwait(false);
        var writes = new List<MethodologyTemplateWrite>();
        foreach (var binding in calculationBindings.Where(b => tableTemplates.ContainsKey(b.TableDefId)))
        {
            methodologyCodes[binding.MethodologyId] = binding.MethodologyCode;
            writes.Add(new MethodologyTemplateWrite(
                binding.MethodologyId, tableTemplates[binding.TableDefId], binding.CalculationBindingId,
                $"table {binding.TableDefId} column {binding.ColumnDefId} output {binding.OutputCode}"));
        }

        // ✎ hse400-direct-ref P2: direct DOCVALUE reference — template formulas (an edge of kind 6, AST fallback path) and methodologies.
        var templateDocumentReads = await TemplateDocumentReadsAsync(versions, versionIds, diagnostics, ct).ConfigureAwait(false);
        var methodologyDocumentReads = await MethodologyDocumentReadsAsync(methodologyCodes, diagnostics, ct).ConfigureAwait(false);

        var templateIds = versions.Values
            .Concat(templateDocumentReads.Select(r => r.SourceTemplateId))
            .Concat(methodologyDocumentReads.Select(r => r.SourceTemplateId))
            .Distinct()
            .ToList();
        var templateCodes = await db.Templates.AsNoTracking()
            .Where(t => templateIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Code })
            .ToDictionaryAsync(t => t.Id, t => t.Code, ct).ConfigureAwait(false);

        return new DependencyGraphInputs(
            revision, templateCodes, registries, methodologyCodes, templateReads, methodologyReads, writes, rules, diagnostics)
        {
            MethodologyResultReads = resultReads,
            TemplateDocumentReads = templateDocumentReads,
            MethodologyDocumentReads = methodologyDocumentReads,
        };
    }

    /// <summary>
    /// fx-cascade-skips-closed-months: periods a change may still recalculate. A closed month counts while its project is active: it is
    /// recalculated until the project window ends. The end of the window itself is not checked: then the graph only knows
    /// edges that nobody uses, and the trigger refuses the month.
    /// </summary>
    private static IQueryable<Domain.Entities.Documents.Period> RecalculablePeriods(EcrDbContext db)
        => from period in db.Periods.AsNoTracking()
           where period.State != PeriodState.Closed
                 || db.Projects.Any(x => x.Id == period.ProjectId && x.Status == ProjectStatus.Active)
           select period;

    /// <summary>
    /// Template versions effective for at least one unclosed period of projects with documents (rule <c>doc.fn_VersionOf</c> /
    /// <c>doc.fn_TemplateVersionOf</c>), as sets: project scale steps are intersected with unclosed periods in memory.
    /// </summary>
    /// <remarks>
    /// ⛔ Until then the query evaluated the function for EVERY "document × period" pair and took DISTINCT: 1,540 documents × 13,211 periods —
    /// 2.2 s CPU (22.8 s under load). Now — five selects, the function at most once per project; equality of the sets —
    /// <c>DependencyGraphInUseVersionsTests</c>.
    /// </remarks>
    internal static async Task<List<int>> InUseVersionsAsync(EcrDbContext db, CancellationToken ct)
    {
        var recalculable = RecalculablePeriods(db);
        var open = (await recalculable
                .Select(p => new { p.ProjectId, p.PeriodKeyValue })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(p => p.ProjectId, p => p.PeriodKeyValue);
        var pairs = await db.Documents.AsNoTracking()
            .Where(d => recalculable.Any(p => p.ProjectId == d.ProjectId))
            .GroupBy(d => new { d.ProjectId, d.TemplateId })
            .Select(g => new { g.Key.ProjectId, g.Key.TemplateId })
            .ToListAsync(ct).ConfigureAwait(false);

        var months = pairs.SelectMany(p => open[p.ProjectId].Select(k => (p.ProjectId, p.TemplateId, PeriodKey: k))).ToList();
        return [.. (await VersionsOfMonthsAsync(db, months, ct).ConfigureAwait(false)).Select(v => v.VersionId).Distinct()];
    }

    /// <summary>The template version that each month of a pair "project, template of the document" is calculated with.</summary>
    /// <param name="db">Context.</param>
    /// <param name="months">Months; a <c>null</c> template is the main template of the project.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<List<(int VersionId, int PeriodKey)>> VersionsOfMonthsAsync(
        EcrDbContext db, IReadOnlyCollection<(int ProjectId, int? TemplateId, int PeriodKey)> months, CancellationToken ct)
    {
        var projectIds = months.Select(m => m.ProjectId).Distinct().ToList();
        // The project's main template (documents without their own) and the fallback version of a pair with no step and no effective one — via the function ONCE per
        // such project, without periods (for period 0 the very first step of the same template applies).
        var owners = db.Documents
            .Where(d => d.TemplateId == null
                        || !db.ProjectTemplates.Any(x => x.ProjectId == d.ProjectId && x.TemplateId == d.TemplateId))
            .Where(d => projectIds.Contains(d.ProjectId))
            .Select(d => d.ProjectId)
            .Distinct();
        var main = await (
                from owner in owners
                join version in db.TemplateVersions.AsNoTracking() on EcrDbContext.VersionOf(owner, 0) equals version.Id
                select new { Id = owner, VersionId = version.Id, version.TemplateId })
            .ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var steps = (await db.ProjectTemplateVersions.AsNoTracking()
                .Where(s => projectIds.Contains(s.ProjectId))
                .Select(s => new { s.ProjectId, s.TemplateId, s.FromPeriodKey, s.TemplateVersionId })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(s => (s.ProjectId, s.TemplateId));
        var current = await db.ProjectTemplates.AsNoTracking()
            .Select(t => new { t.ProjectId, t.TemplateId, t.CurrentTemplateVersionId })
            .ToDictionaryAsync(t => (t.ProjectId, t.TemplateId), t => t.CurrentTemplateVersionId, ct).ConfigureAwait(false);

        var result = new List<(int VersionId, int PeriodKey)>();
        foreach (var pair in months.GroupBy(m => (m.ProjectId, m.TemplateId)))
        {
            var own = main.GetValueOrDefault(pair.Key.ProjectId);
            if ((pair.Key.TemplateId ?? own?.TemplateId) is not { } template)
            {
                continue;
            }

            var key = (pair.Key.ProjectId, template);
            var timeline = steps[key].OrderBy(s => s.FromPeriodKey).ToList();
            foreach (var period in pair.Select(m => m.PeriodKey))
            {
                if (timeline.Count > 0)
                {
                    // A step is effective from its first period until the next step; the very first one — also for periods before it.
                    result.Add(((timeline.FindLast(s => s.FromPeriodKey <= period) ?? timeline[0]).TemplateVersionId, period));
                }
                else if (current.TryGetValue(key, out var version))
                {
                    result.Add((version, period));
                }
                else if (own is not null && own.TemplateId == template)
                {
                    result.Add((own.VersionId, period));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// ✎ hse400-direct-ref P2: graph version formulas that read the source document directly (<c>DOCVALUE</c>): edges
    /// <c>cfg.FormulaDependency</c> of kind 6 (publishing P2+), and for a version with no such edge — the AST of formulas whose text
    /// mentions <c>DOCVALUE</c> (case-insensitive). The scope is the month of the formula column (<see cref="PeriodScope.FixedMonth"/>) or the month
    /// of the period (<see cref="PeriodScope.Month"/>); the month owner follows the same rule as for a registry (PERF-06b).
    /// </summary>
    private async Task<List<TemplateDocumentRead>> TemplateDocumentReadsAsync(
        Dictionary<int, int> versions, List<int> versionIds, List<DependencyGraphDiagnostic> diagnostics, CancellationToken ct)
    {
        var formulas = from formula in db.FormulaDefs.AsNoTracking()
                       where !formula.IsDeleted
                       join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                       join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                       where versionIds.Contains(sheet.TemplateVersionId)
                       select new { formula.Id, sheet.TemplateVersionId, formula.TableDefId, formula.ColumnDefId, formula.Expression, formula.Dialect };

        var persisted = await (
                from dependency in db.FormulaDependencies.AsNoTracking()
                where dependency.DependsOnKind == FormulaDependency.SourceDocumentKind && dependency.SourceTemplateId != null
                join formula in formulas on dependency.FormulaDefId equals (int?)formula.Id
                select new { formula.Id, formula.TemplateVersionId, formula.TableDefId, formula.ColumnDefId, formula.Expression, Source = dependency.SourceTemplateId!.Value })
            .ToListAsync(ct).ConfigureAwait(false);

        var found = persisted
            .Select(row => (row.Id, VersionId: row.TemplateVersionId, row.TableDefId, row.ColumnDefId, row.Expression, SourceTemplateId: row.Source, Evidence: "formulaDependency"))
            .ToList();

        var covered = persisted.Select(row => row.TemplateVersionId).ToHashSet();
        var fallbackIds = versionIds.Where(v => !covered.Contains(v)).ToList();
        if (fallbackIds.Count > 0)
        {
            var candidates = (await _mentions
                    .GetAsync(db, fallbackIds, Ecr.Expressions.Evaluation.SourceDocumentForms.Name, ct).ConfigureAwait(false))
                .SelectMany(v => v.Value.Select(f => new { f.Id, TemplateVersionId = v.Key, f.TableDefId, f.ColumnDefId, f.Expression, f.Dialect }))
                .OrderBy(f => f.Id)
                .ToList();
            var byCode = new List<(int Id, int VersionId, int TableDefId, int? ColumnDefId, string Expression, string Code)>();
            foreach (var f in candidates)
            {
                var parsed = formulaEngine.Parse(f.Expression, f.Dialect);
                if (parsed.Expression is null)
                {
                    Failed(diagnostics, $"template formula {f.Id}");
                    continue;
                }

                byCode.AddRange(Ecr.Expressions.Evaluation.SourceDocumentForms.TemplateCodes(parsed.Expression.Root)
                    .Select(code => (f.Id, f.TemplateVersionId, f.TableDefId, f.ColumnDefId, f.Expression, code)));
            }

            var ids = await TemplateIdsAsync([.. byCode.Select(b => b.Code)], diagnostics, ct).ConfigureAwait(false);
            found.AddRange(byCode
                .Where(b => ids.ContainsKey(b.Code))
                .Select(b => (b.Id, b.VersionId, b.TableDefId, b.ColumnDefId, b.Expression, ids[b.Code], "ast")));

            // A version without stored edges — visible on the graph screen (same as for registry reading); without a duplicate.
            diagnostics.AddRange(byCode
                .Where(b => ids.ContainsKey(b.Code))
                .Select(b => b.VersionId)
                .Distinct()
                .Order()
                .Select(v => new DependencyGraphDiagnostic("astFallback", $"template version {v}"))
                .Where(d => !diagnostics.Contains(d))
                .ToList());
        }

        if (found.Count == 0)
        {
            return [];
        }

        var columnIds = found.Where(f => f.ColumnDefId is not null).Select(f => f.ColumnDefId!.Value).Distinct().ToList();
        var columns = await db.ColumnDefs.AsNoTracking()
            .Where(c => columnIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Code, c.IsMonthColumn, c.MonthNumber })
            .ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var tableIds = found.Select(f => f.TableDefId).Distinct().ToList();
        var tableCodes = await db.TableDefs.AsNoTracking()
            .Where(t => tableIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Code })
            .ToDictionaryAsync(t => t.Id, t => t.Code, ct).ConfigureAwait(false);
        var monthFormulas = found
            .Where(f => f.ColumnDefId is { } c && columns.TryGetValue(c, out var col) && col.IsMonthColumn && col.MonthNumber is not null)
            .Select(f => f.Id)
            .Distinct()
            .ToList();
        var owners = await MonthOwnerShapesAsync(monthFormulas, ct).ConfigureAwait(false);

        var reads = new List<TemplateDocumentRead>();
        foreach (var f in found.DistinctBy(f => (f.Id, f.SourceTemplateId)))
        {
            var column = f.ColumnDefId is { } c ? columns.GetValueOrDefault(c) : null;
            int? month = column is { IsMonthColumn: true, MonthNumber: { } m } ? m : null;
            var scope = month is { } fixedMonth ? PeriodScope.FixedMonth(fixedMonth) : PeriodScope.Month;
            var owned = month is { } owner && owners.TryGetValue(f.Id, out var shape) && shape == owner;
            reads.Add(new TemplateDocumentRead(
                versions[f.VersionId], f.VersionId, f.SourceTemplateId, scope, f.Id, f.Evidence,
                FormulaEvidenceDetail(tableCodes.GetValueOrDefault(f.TableDefId), column?.Code, f.Expression), owned));
        }

        return reads;
    }

    /// <summary>
    /// ✎ hse400-direct-ref P2: methodologies whose published version's formulas or script read the source document directly
    /// (<c>DOCVALUE</c>); the scope is the month of the period (the methodology takes the month of the period being calculated).
    /// </summary>
    private async Task<List<MethodologyDocumentRead>> MethodologyDocumentReadsAsync(
        Dictionary<int, string> methodologyCodes, List<DependencyGraphDiagnostic> diagnostics, CancellationToken ct)
    {
        var byCode = new List<(MethodologyRegistryReadRow Row, string Code)>();
        foreach (var row in await methodologies.ListSourceDocumentCandidatesAsync(ct).ConfigureAwait(false))
        {
            IEnumerable<string> codes;
            if (row.ScriptText is not null)
            {
                codes = Ecr.Application.Calculations.Scripting.ScriptRegistryScopeReader.SourceTemplates(
                    row.ScriptText, row.NumericMode, row.IsLibrary, row.IsModuleLevel);
            }
            else
            {
                var parsed = row.Expression is null ? null : formulaEngine.Parse(row.Expression, ExpressionDialect.Methodology);
                if (parsed?.Expression is null)
                {
                    Failed(diagnostics, $"methodology version {row.MethodologyVersionId} formula {row.FormulaCode}");
                    continue;
                }

                codes = Ecr.Expressions.Evaluation.SourceDocumentForms.TemplateCodes(parsed.Expression.Root);
            }

            byCode.AddRange(codes.Select(code => (row, code)));
        }

        if (byCode.Count == 0)
        {
            return [];
        }

        var ids = await TemplateIdsAsync([.. byCode.Select(b => b.Code)], diagnostics, ct).ConfigureAwait(false);
        var reads = new List<MethodologyDocumentRead>();
        foreach (var (row, code) in byCode.Where(b => ids.ContainsKey(b.Code)))
        {
            methodologyCodes[row.MethodologyId] = row.MethodologyCode;
            reads.Add(new MethodologyDocumentRead(row.MethodologyId, row.MethodologyVersionId, ids[code], row.FormulaCode, PeriodScope.Month));
        }

        return [.. reads.Distinct()];
    }

    /// <summary>Template ids by codes (case-insensitive); an unknown code — an <c>unknownTemplate</c> remark.</summary>
    private async Task<Dictionary<string, int>> TemplateIdsAsync(
        List<string> codes, List<DependencyGraphDiagnostic> diagnostics, CancellationToken ct)
    {
        var wanted = codes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var ids = (await db.Templates.AsNoTracking()
                .Where(t => wanted.Contains(t.Code))
                .Select(t => new { t.Id, t.Code })
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(t => t.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(t => t.Id), StringComparer.OrdinalIgnoreCase);
        diagnostics.AddRange(wanted.Where(c => !ids.ContainsKey(c)).Select(c => new DependencyGraphDiagnostic("unknownTemplate", c)));
        return ids;
    }

    private async Task<List<TemplateRegistryRead>> TemplateReadsAsync(
        Dictionary<int, int> versions,
        List<int> versionIds,
        Dictionary<string, int> registryByCode,
        List<DependencyGraphDiagnostic> diagnostics,
        CancellationToken ct)
    {
        var formulas = from formula in db.FormulaDefs.AsNoTracking()
                       where !formula.IsDeleted
                       join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                       join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                       where versionIds.Contains(sheet.TemplateVersionId)
                       select new { formula.Id, sheet.TemplateVersionId, formula.TableDefId, formula.ColumnDefId, formula.Expression, formula.Dialect };

        var rows = await (
                from dependency in db.FormulaDependencies.AsNoTracking()
                where dependency.DependsOnKind == DependencyExtractor.KindRegistry
                join formula in formulas on dependency.FormulaDefId equals (int?)formula.Id
                select new { Formula = formula, dependency.TableDefId, dependency.RowKey, dependency.ColumnDefId })
            .ToListAsync(ct).ConfigureAwait(false);

        var lookupColumns = rows.Where(r => r.TableDefId is not null && r.ColumnDefId is not null).Select(r => r.ColumnDefId!.Value).Distinct().ToList();
        var lookupRegistry = await db.ColumnDefs.AsNoTracking()
            .Where(c => lookupColumns.Contains(c.Id) && c.LookupRegistryDefId != null)
            .ToDictionaryAsync(c => c.Id, c => c.LookupRegistryDefId!.Value, ct).ConfigureAwait(false);

        // Fallback path: a version with no "registry by code" edge at all (published before RT-21) — the AST of all its formulas.
        var covered = rows.Where(r => r.TableDefId is null).Select(r => r.Formula.TemplateVersionId).ToHashSet();
        var fallbackIds = versionIds.Where(v => !covered.Contains(v)).ToList();
        var fallbackFormulas = await formulas.Where(f => fallbackIds.Contains(f.TemplateVersionId)).ToListAsync(ct).ConfigureAwait(false);

        // Human-readable codes for evidence (one query for tables and one for columns — no N+1; the graph is cached together with them).
        var evidenceFormulas = rows.Select(r => r.Formula).Concat(fallbackFormulas).ToList();
        var tableIds = evidenceFormulas.Select(f => f.TableDefId).Distinct().ToList();
        var tableCodes = await db.TableDefs.AsNoTracking()
            .Where(t => tableIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Code })
            .ToDictionaryAsync(t => t.Id, t => t.Code, ct).ConfigureAwait(false);
        var columnIds = evidenceFormulas.Where(f => f.ColumnDefId is not null).Select(f => f.ColumnDefId!.Value).Distinct().ToList();
        var columnCodes = await db.ColumnDefs.AsNoTracking()
            .Where(c => columnIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Code })
            .ToDictionaryAsync(c => c.Id, c => c.Code, ct).ConfigureAwait(false);

        string Detail(int tableId, int? columnId, string expression)
            => FormulaEvidenceDetail(
                tableCodes.GetValueOrDefault(tableId), columnId is { } c ? columnCodes.GetValueOrDefault(c) : null, expression);

        var reads = new List<TemplateRegistryRead>();
        var scopes = new Dictionary<int, IReadOnlyDictionary<string, PeriodScope>?>();
        var seen = new HashSet<(int Formula, int Registry)>();
        foreach (var row in rows)
        {
            var f = row.Formula;
            var detail = Detail(f.TableDefId, f.ColumnDefId, f.Expression);
            if (row.TableDefId is null && row.RowKey is not null)
            {
                if (!scopes.TryGetValue(f.Id, out var parsed))
                {
                    scopes[f.Id] = parsed = Scopes(f.Expression, f.Dialect, f.Id, diagnostics);
                }

                // One formula yields several edges to the same registry (the registry itself and field paths) — one piece of evidence.
                if (Registry(row.RowKey, registryByCode, diagnostics) is { } registryId && seen.Add((f.Id, registryId)))
                {
                    reads.Add(new TemplateRegistryRead(versions[f.TemplateVersionId], f.TemplateVersionId, registryId,
                        parsed?.GetValueOrDefault(row.RowKey, PeriodScope.All) ?? PeriodScope.All, f.Id, "formulaDependency", detail));
                }
            }
            else if (row.ColumnDefId is { } column && lookupRegistry.TryGetValue(column, out var lookup) && seen.Add((f.Id, lookup)))
            {
                reads.Add(new TemplateRegistryRead(versions[f.TemplateVersionId], f.TemplateVersionId, lookup, PeriodScope.All, f.Id, "lookupColumn", detail));
            }
        }

        var fallbackVersions = new SortedSet<int>();
        foreach (var f in fallbackFormulas)
        {
            foreach (var (code, scope) in Scopes(f.Expression, f.Dialect, f.Id, diagnostics) ?? new Dictionary<string, PeriodScope>())
            {
                if (Registry(code, registryByCode, diagnostics) is { } registryId)
                {
                    reads.Add(new TemplateRegistryRead(versions[f.TemplateVersionId], f.TemplateVersionId, registryId, scope, f.Id, "ast",
                        Detail(f.TableDefId, f.ColumnDefId, f.Expression)));
                    fallbackVersions.Add(f.TemplateVersionId);
                }
            }
        }

        diagnostics.AddRange(fallbackVersions.Select(v => new DependencyGraphDiagnostic("astFallback", $"template version {v}")));
        return await MarkMonthOwnedAsync(reads, ct).ConfigureAwait(false);
    }

    /// <summary>Month of a literal scope (<see cref="PeriodScope.FixedMonth"/> of a single month); otherwise <c>null</c>.</summary>
    internal static int? SingleFixedMonth(PeriodScope scope)
        => scope.Kind == PeriodScopeKind.Year && scope.MonthMask != 0 && System.Numerics.BitOperations.IsPow2(scope.MonthMask)
            ? System.Numerics.BitOperations.Log2((uint)scope.MonthMask)
            : null;

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>, live Quartz): marks a read whose cell is calculated only by the period that owns the literal month
    /// (<see cref="TemplateRegistryRead.MonthOwned"/>): a column formula (without a row) of a CALCULATED monthly column
    /// <c>M{m}</c> (the same m as in <c>REGFIND(…, [Period].Year, m, …)</c>) of a "months in columns" table of a
    /// <c>YearWithMonthColumns</c> version — monthly column routing (D-474, LAND-YEAR L1) hands such a cell to period m.
    /// Everything else — without the mark (the whole year, as before). One round trip — only when there is a read with a single literal month.
    /// </summary>
    private async Task<List<TemplateRegistryRead>> MarkMonthOwnedAsync(List<TemplateRegistryRead> reads, CancellationToken ct)
    {
        var candidates = reads.Where(r => r.Source != "lookupColumn" && SingleFixedMonth(r.Scope) is not null)
            .Select(r => r.FormulaDefId).Distinct().ToList();
        if (candidates.Count == 0)
        {
            return reads;
        }

        var shapes = await MonthOwnerShapesAsync(candidates, ct).ConfigureAwait(false);

        return [.. reads.Select(r => SingleFixedMonth(r.Scope) is { } month
                                     && r.Source != "lookupColumn"
                                     && shapes.TryGetValue(r.FormulaDefId, out var owner) && owner == month
            ? r with { MonthOwned = true }
            : r)];
    }

    /// <summary>
    /// Formulas from <paramref name="formulaIds"/> whose cell is calculated only by the month-owner period (a column formula of a CALCULATED
    /// monthly column of a "months in columns" table of a <c>YearWithMonthColumns</c> version) → the column's month number. One round trip.
    /// </summary>
    private async Task<Dictionary<int, int?>> MonthOwnerShapesAsync(List<int> formulaIds, CancellationToken ct)
    {
        if (formulaIds.Count == 0)
        {
            return [];
        }

        return await (
                from formula in db.FormulaDefs.AsNoTracking()
                where formulaIds.Contains(formula.Id) && formula.Scope == FormulaScope.Column && formula.RowDefId == null
                join column in db.ColumnDefs.AsNoTracking() on formula.ColumnDefId equals (int?)column.Id
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where !column.IsDeleted && !table.IsDeleted && column.IsMonthColumn
                      && (column.DataType == CellDataType.Formula || column.DataType == CellDataType.Calculated)
                      && table.LayoutKind == TableLayoutKind.MonthsInColumns
                      && version.Layout == TemplateLayout.YearWithMonthColumns
                select new { formula.Id, Month = (int?)column.MonthNumber })
            .ToDictionaryAsync(s => s.Id, s => s.Month, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Length of the formula excerpt in the evidence.</summary>
    internal const int ExpressionSnippetLength = 60;

    /// <summary>
    /// Template formula evidence for a human: <c>TableCode/ColumnCode: formula excerpt</c> (there may be no column — a row formula).
    /// Internal ids are not shown (T-25).
    /// </summary>
    internal static string FormulaEvidenceDetail(string? tableCode, string? columnCode, string expression)
    {
        var snippet = string.Join(' ', expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (snippet.Length > ExpressionSnippetLength)
        {
            snippet = snippet[..ExpressionSnippetLength].TrimEnd() + "…";
        }

        var where = columnCode is null ? tableCode ?? "?" : $"{tableCode ?? "?"}/{columnCode}";
        return snippet.Length == 0 ? where : $"{where}: {snippet}";
    }

    /// <summary>Registry scope for a version's script; the text is parsed once per version.</summary>
    private static PeriodScope ScriptScope(
        MethodologyRegistryReadRow row, string registryCode, Dictionary<int, IReadOnlyDictionary<string, PeriodScope>> cache)
    {
        if (!cache.TryGetValue(row.MethodologyVersionId, out var scopes))
        {
            cache[row.MethodologyVersionId] = scopes = Ecr.Application.Calculations.Scripting.ScriptRegistryScopeReader.Read(
                row.ScriptText!, row.NumericMode, row.IsLibrary, row.IsModuleLevel);
        }

        return scopes.GetValueOrDefault(registryCode, PeriodScope.All);
    }

    private IReadOnlyDictionary<string, PeriodScope>? Scopes(
        string expression, ExpressionDialect dialect, int formulaId, List<DependencyGraphDiagnostic> diagnostics)
    {
        var scopes = ParsedOf(expression, dialect);
        if (scopes is null)
        {
            Failed(diagnostics, $"template formula {formulaId}");
        }

        return scopes;
    }

    internal IReadOnlyDictionary<string, PeriodScope>? ParsedOf(string expression, ExpressionDialect dialect)
    {
        if (ParsedScopes.TryGetValue((dialect, expression), out var known))
        {
            return known;
        }

        var parsed = formulaEngine.Parse(expression, dialect);
        var scopes = parsed.Expression is null ? null : RegistryReadScopes.Collect(parsed.Expression.Root, dialect);
        ParsedScopes.Set((dialect, expression), scopes);
        return scopes;
    }

    private static int? Registry(string code, Dictionary<string, int> registryByCode, List<DependencyGraphDiagnostic> diagnostics)
    {
        if (registryByCode.TryGetValue(code, out var id))
        {
            return id;
        }

        diagnostics.Add(new DependencyGraphDiagnostic("unknownRegistry", code));
        return null;
    }

    private static PeriodScope Failed(List<DependencyGraphDiagnostic> diagnostics, string what)
    {
        diagnostics.Add(new DependencyGraphDiagnostic("parseFailed", what));
        return PeriodScope.All;
    }
}


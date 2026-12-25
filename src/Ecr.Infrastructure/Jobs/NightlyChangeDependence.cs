using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-nightly-dependent-docs: does a document depend on a registry or a methodology that changed? Asked only when
/// <see cref="NightlyInputChangeQuery"/> has found such a change, so an ordinary night pays nothing for it.
/// </summary>
/// <remarks>
/// <para>
/// A registry is read by the live formulas of the template versions of the document (<c>cfg.RegistryUse</c>, <c>SourceKind = 0</c>) and by
/// the methodologies that calculate it (<c>SourceKind = 1</c>, every published version). The methodologies are the bound ones, the ones
/// that gave its current results (a binding may be gone), the libraries they import and the methodologies whose results they read.
/// </para>
/// <para>
/// Read as they are now, not from the record made at the publication, because they change without one: the substances and the row filter
/// (<see cref="MethodologyImplicitRegistryUses"/>); the lookup columns of the bound tables, if a text of the methodologies has
/// <c>REGFIELD</c> - there the value of a cell chooses the registry - or if the column has a default value; and what a registry refers to
/// (the run loads all of it, <see cref="RegistrySnapshotLoader"/>). The last one can name a registry nobody reads.
/// </para>
/// <para>
/// ⛔ Not known means "depends": the uses of published versions are not worked out (<see cref="RegistryUseCompletionState"/> absent, of an
/// older rule or not finished), a version of the document failed there, was given up or is a draft, a journal record names no registry.
/// Rules of a registry (<c>SourceKind = 2</c>) are not followed: they only check an entry when it is saved and give no value to a calculation.
/// </para>
/// </remarks>
internal static class NightlyChangeDependence
{
    /// <summary>The first change since the moment that concerns the document; <c>null</c> - none of them does.</summary>
    /// <param name="db">Context.</param>
    /// <param name="probe">Document and moment.</param>
    /// <param name="since">Moment, UTC.</param>
    /// <param name="memory">What the other documents of the night have already read.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<NightlyReason?> ReasonAsync(
        EcrDbContext db, NightlyInputProbe probe, DateTime since, NightlyDependenceMemory memory, CancellationToken ct)
    {
        var changes = await ChangesAsync(db, since, ct).ConfigureAwait(false);
        if (changes.Count == 0)
        {
            return null;
        }

        var scope = await memory.ScopeAsync(Key([.. probe.TemplateVersionIds, 0, .. probe.SourceDocumentIds]), token => ScopeAsync(db, probe, token), ct)
            .ConfigureAwait(false);
        var starts = scope.Bound.Union(await CalculatedByAsync(db, probe, ct).ConfigureAwait(false)).Order().ToList();
        var key = Key([.. scope.Tables.Order(), 0, .. starts]);
        var methodologies = await memory.MethodologiesAsync(key, token => ReachedAsync(db, starts, token), ct).ConfigureAwait(false);
        var registries = changes.Exists(c => c.Kind != MethodologyChange)
            ? await memory.RegistriesAsync(key, token => RegistriesAsync(db, scope, methodologies, token), ct).ConfigureAwait(false)
            : [];
        bool Concerns(Change change)
            => change.Id is not { } id || (change.Kind == MethodologyChange ? methodologies.Contains(id) : registries?.Contains(id) ?? true);

        return changes.Where(Concerns).Select(c => (NightlyReason?)c.Kind).Min();
    }

    private const int MethodologyChange = (int)NightlyReason.Publication;

    private static string Key(IEnumerable<long> ids)
        => string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// Changed registries and methodologies, each with the reason it gives. No id - the record names none that can be found (a purged entry,
    /// a version that is gone, a change of several registries). An import is one record without an entry, an unlinked key is gone: there the
    /// registry code is in the text of the record.
    /// </summary>
    private static async Task<List<Change>> ChangesAsync(EcrDbContext db, DateTime since, CancellationToken ct)
    {
        var (definition, entry, externalKey) = (
            NightlyInputChangeQuery.RegistryStructureEntityTypes[0], NightlyInputChangeQuery.RegistryStructureEntityTypes[1],
            NightlyInputChangeQuery.RegistryStructureEntityTypes[2]);
        var version = NightlyInputChangeQuery.PublicationEntityTypes[1];
        var (data, publication, journal) = ((int)NightlyReason.Registry, MethodologyChange, (int)NightlyReason.Configuration);
        return await db.Database
            .SqlQuery<Change>($"""
                /* ecr:nightly-changed-globals */
                SELECT {data} AS Kind, rd.Id AS Id
                  FROM cfg.RegistryDef AS rd
                 WHERE rd.DataChangedAt >= {since}
                UNION
                SELECT {publication}, v.MethodologyId
                  FROM aud.PublicationEvent AS pe
                  LEFT JOIN calc.MethodologyVersion AS v ON v.Id = pe.EntityId
                 WHERE pe.ChangedAt >= {since} AND pe.EntityType = {version}
                UNION
                SELECT {journal}, COALESCE(
                         CASE WHEN sc.EntityType = {definition} THEN NULLIF(sc.EntityId, 0) END,
                         CASE WHEN sc.EntityType = {entry}
                              THEN (SELECT e.RegistryDefId FROM dic.RegistryEntry AS e WHERE e.Id = sc.EntityId) END,
                         CASE WHEN sc.EntityType = {externalKey}
                              THEN (SELECT e.RegistryDefId FROM dic.RegistryExternalKey AS k
                                      JOIN dic.RegistryEntry AS e ON e.Id = k.RegistryEntryId WHERE k.Id = sc.EntityId) END,
                         (SELECT rd.Id FROM cfg.RegistryDef AS rd WHERE rd.Code = named.Code))
                  FROM aud.StructureChange AS sc
                 CROSS APPLY (SELECT CASE WHEN ISJSON(sc.NewJson) = 1 THEN sc.NewJson WHEN ISJSON(sc.OldJson) = 1 THEN sc.OldJson END AS Text) AS j
                 CROSS APPLY (SELECT COALESCE(JSON_VALUE(j.Text, '$.registryCode'), JSON_VALUE(j.Text, '$.registry')) COLLATE DATABASE_DEFAULT AS Code) AS named
                 WHERE sc.ChangedAt >= {since} AND sc.TemplateVersionId = 0 AND sc.EntityType IN ({definition}, {entry}, {externalKey})
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Template versions of the document and of the documents it reads, their tables and the methodologies bound to them. A source that
    /// itself reads another document is not followed: when it is recalculated, its new run wakes this document.
    /// </summary>
    private static async Task<NightlyDependenceScope> ScopeAsync(EcrDbContext db, NightlyInputProbe probe, CancellationToken ct)
    {
        var sources = probe.SourceDocumentIds;
        List<int> versions = [.. probe.TemplateVersionIds];
        if (sources.Length > 0)
        {
            var ofSources = await (
                    from d in db.Documents.AsNoTracking()
                    where sources.Contains(d.Id)
                    from p in db.Periods.AsNoTracking().Where(p => p.ProjectId == d.ProjectId)
                    from i in db.TableInstances.AsNoTracking().Where(i => i.PeriodKeyValue == p.PeriodKeyValue && i.DocumentId == d.Id)
                    join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    select s.TemplateVersionId)
                .Distinct().ToListAsync(ct).ConfigureAwait(false);
            versions = [.. versions.Union(ofSources)];
        }

        var tables = await db.TableDefs.AsNoTracking()
            .Where(t => db.SheetDefs.Any(s => s.Id == t.SheetDefId && versions.Contains(s.TemplateVersionId)))
            .Select(t => t.Id).ToListAsync(ct).ConfigureAwait(false);

        // An inactive binding counts too: it may have been switched off after the last run.
        var bound = await db.CalculationBindings.AsNoTracking()
            .Where(b => tables.Contains(b.TableDefId)).Select(b => b.MethodologyId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return new NightlyDependenceScope(versions, tables, bound);
    }

    /// <summary>Methodologies that gave the current results of the document and of the documents it reads.</summary>
    private static Task<List<int>> CalculatedByAsync(EcrDbContext db, NightlyInputProbe probe, CancellationToken ct)
    {
        long[] documents = [probe.DocumentId, .. probe.SourceDocumentIds];
        return (
                from d in db.Documents.AsNoTracking()
                where documents.Contains(d.Id)
                join run in db.CalculationRuns.AsNoTracking() on d.ProjectId equals run.ProjectId
                where run.Status == CalculationRun.CurrentStatus && (run.DocumentId == d.Id || run.DocumentId == null)
                from result in db.CalculationResults.AsNoTracking()
                    .Where(r => r.PeriodKey == run.PeriodKey && r.DocumentId == d.Id && r.CalculationRunId == run.Id)
                join version in db.MethodologyVersions.AsNoTracking() on result.MethodologyVersionId equals version.Id
                select version.MethodologyId)
            .Distinct().ToListAsync(ct);
    }

    /// <summary>The methodologies with the libraries they import and the ones whose results they read, at any depth.</summary>
    private static async Task<HashSet<int>> ReachedAsync(EcrDbContext db, List<int> starts, CancellationToken ct)
    {
        var found = starts.ToHashSet();
        for (var frontier = starts; frontier.Count > 0;)
        {
            var step = frontier;
            var next = await (
                    from import in db.MethodologyImports.AsNoTracking()
                    join version in db.MethodologyVersions.AsNoTracking() on import.MethodologyVersionId equals version.Id
                    where step.Contains(version.MethodologyId) && version.Status != TemplateVersionStatus.Draft
                    select import.ImportedMethodologyId)
                .Union(db.MethodologyDependencies.AsNoTracking()
                    .Where(d => step.Contains(d.FromMethodologyId)).Select(d => d.ToMethodologyId))
                .ToListAsync(ct).ConfigureAwait(false);
            frontier = [.. next.Where(found.Add)];
        }

        return found;
    }

    /// <summary>Registries the documents read; <c>null</c> - not known.</summary>
    private static async Task<HashSet<int>?> RegistriesAsync(
        EcrDbContext db, NightlyDependenceScope scope, HashSet<int> methodologies, CancellationToken ct)
    {
        var (templateVersions, tables, _) = scope;
        var ids = methodologies.ToList();
        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => ids.Contains(v.MethodologyId) && v.Status != TemplateVersionStatus.Draft)
            .Select(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
        if (!await AreKnownAsync(db, templateVersions, versions, ct).ConfigureAwait(false))
        {
            return null;
        }

        var recorded = await db.RegistryUses.AsNoTracking()
            .Where(u => (u.SourceKind == RegistryUse.MethodologyVersionSource && versions.Contains(u.SourceId))
                        || (u.SourceKind == RegistryUse.TemplateFormulaSource
                            && db.FormulaDefs.Any(f => f.Id == u.SourceId && !f.IsDeleted && tables.Contains(f.TableDefId))))
            .Select(u => u.RegistryDefId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var implied = await db.Database
            .SqlQueryRaw<ImpliedUse>(
                $"SELECT i.MethodologyVersionId, i.RegistryDefId FROM {MethodologyImplicitRegistryUses.PublishedVersionsSql}")
            .Where(i => versions.Contains(i.MethodologyVersionId))
            .Select(i => i.RegistryDefId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var lookups = await LookupRegistriesAsync(db, tables, ids, versions, ct).ConfigureAwait(false);
        return await WithReferencesAsync(db, [.. recorded, .. implied, .. lookups], ct).ConfigureAwait(false);
    }

    /// <summary>The uses of every one of these versions are worked out.</summary>
    private static async Task<bool> AreKnownAsync(
        EcrDbContext db, List<int> templateVersions, List<int> methodologyVersions, CancellationToken ct)
    {
        static IEnumerable<int> Unread(RegistryUseCompletionPart part) => part.Failed.Concat(part.GivenUp.Keys);

        var state = await RegistryUseCompletionState.ReadAsync(db, RegistryUseCompletionState.Key, ct).ConfigureAwait(false);
        return state is { Done: true, Revision: RegistryUseCompletionBackfill.CurrentRevision }
               && !Unread(state.Templates).Intersect(templateVersions).Any()
               && !Unread(state.Methodologies).Concat(Unread(state.Libraries)).Intersect(methodologyVersions).Any()
               && !await db.TemplateVersions.AsNoTracking()
                   .AnyAsync(v => templateVersions.Contains(v.Id) && v.Status == TemplateVersionStatus.Draft, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Registries of the lookup columns of the bound tables: a table can be bound after the publication, and then the record does not have its
    /// columns until the job after the change has run. Only if a text can read a field of an entry; a default value is an entry code and
    /// counts always.
    /// </summary>
    private static async Task<List<int>> LookupRegistriesAsync(
        EcrDbContext db, IReadOnlyList<int> tables, List<int> methodologies, List<int> versions, CancellationToken ct)
    {
        const string field = "%REGFIELD%";
        const string binary = MethodologyRegistryEdges.BinaryCollation;
        var reads = await db.MethodologyVersions.AsNoTracking()
                        .AnyAsync(v => versions.Contains(v.Id) && v.ScriptText != null
                                       && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), binary), field), ct)
                        .ConfigureAwait(false)
                    || await db.MethodologyFormulas.AsNoTracking()
                        .AnyAsync(f => versions.Contains(f.MethodologyVersionId)
                                       && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(f.Expression), binary), field), ct)
                        .ConfigureAwait(false)
                    || await db.MethodologyCategoryRules.AsNoTracking()
                        .AnyAsync(r => versions.Contains(r.MethodologyVersionId)
                                       && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(r.Expression), binary), field), ct)
                        .ConfigureAwait(false);
        return await (
                from column in db.ColumnDefs.AsNoTracking()
                where tables.Contains(column.TableDefId) && !column.IsDeleted && column.LookupRegistryDefId != null
                      && db.CalculationBindings.Any(b => b.TableDefId == column.TableDefId && methodologies.Contains(b.MethodologyId))
                      && (reads || (column.DefaultValue != null && column.DefaultValue != "")
                          || db.RowDefs.Any(r => r.TableDefId == column.TableDefId && r.CellDefaultsJson != null))
                select column.LookupRegistryDefId!.Value)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The registries with everything their fields refer to, at any depth, as the run loads them: a field can get its target, and a registry
    /// its owner, after the publication that recorded the uses.
    /// </summary>
    private static async Task<HashSet<int>> WithReferencesAsync(EcrDbContext db, HashSet<int> registries, CancellationToken ct)
    {
        if (registries.Count == 0)
        {
            return registries;
        }

        var edges = (await db.RegistryFieldDefs.AsNoTracking()
                .Where(f => f.RefRegistryDefId != null)
                .Select(f => new { f.RegistryDefId, Target = f.RefRegistryDefId!.Value })
                .Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(e => e.RegistryDefId, e => e.Target);
        for (var frontier = registries.ToList(); frontier.Count > 0;)
        {
            frontier = [.. frontier.SelectMany(id => edges[id]).Where(registries.Add)];
        }

        return registries;
    }

    /// <summary>A changed registry or methodology.</summary>
    /// <param name="Kind">The <see cref="NightlyReason"/> it gives.</param>
    /// <param name="Id">Its id; <c>null</c> - not known.</param>
    private sealed record Change(int Kind, int? Id);

    /// <summary>A row of <see cref="MethodologyImplicitRegistryUses.PublishedVersionsSql"/>.</summary>
    private sealed record ImpliedUse(int MethodologyVersionId, int RegistryDefId);
}

/// <summary>Template versions of a document and of its sources, their tables and the methodologies bound to them.</summary>
internal sealed record NightlyDependenceScope(List<int> TemplateVersions, IReadOnlyList<int> Tables, IReadOnlyList<int> Bound);

/// <summary>
/// What the documents of one night share: documents of one template with the same methodologies read the same registries. It lives as long as
/// the decisions of one project and year and is limited in size.
/// </summary>
/// <remarks>
/// ⛔ Only what a document depends on is kept, never what has changed: that is read for every document anew. A use that appears after it was
/// kept (a publication, a binding) leaves a record of its own, which wakes the document this night or the next one.
/// </remarks>
internal sealed class NightlyDependenceMemory
{
    /// <summary>Above it everything is forgotten and read again; a project has a few templates.</summary>
    internal const int MaxEntries = 64;

    private readonly Dictionary<string, NightlyDependenceScope> _scopes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<int>> _methodologies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<int>?> _registries = new(StringComparer.Ordinal);

    /// <summary>Tables and bound methodologies of a set of template versions and sources.</summary>
    public Task<NightlyDependenceScope> ScopeAsync(string key, Func<CancellationToken, Task<NightlyDependenceScope>> read, CancellationToken ct)
        => GetAsync(_scopes, key, read, ct);

    /// <summary>Methodologies reached from a set of them.</summary>
    public Task<HashSet<int>> MethodologiesAsync(string key, Func<CancellationToken, Task<HashSet<int>>> read, CancellationToken ct)
        => GetAsync(_methodologies, key, read, ct);

    /// <summary>Registries read by tables and methodologies; <c>null</c> - not known.</summary>
    public Task<HashSet<int>?> RegistriesAsync(string key, Func<CancellationToken, Task<HashSet<int>?>> read, CancellationToken ct)
        => GetAsync(_registries, key, read, ct);

    private static async Task<T> GetAsync<T>(Dictionary<string, T> kept, string key, Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        if (kept.TryGetValue(key, out var known))
        {
            return known;
        }

        var value = await read(ct).ConfigureAwait(false);
        if (kept.Count >= MaxEntries)
        {
            kept.Clear();
        }

        kept[key] = value;
        return value;
    }
}

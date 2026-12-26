using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-nightly-dependent-docs: the registries and methodologies documents depend on. Asked only when <see cref="NightlyPassChanges"/> has found
/// such a change, so an ordinary night pays nothing for it.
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
/// <para>
/// F27: read for many documents together, and every step is one statement whatever the number of documents, templates and libraries. It is
/// read again every night: a use that appears after the read (a publication, a binding) leaves a record of its own.
/// </para>
/// </remarks>
internal static class NightlyChangeDependence
{
    /// <summary>What every document depends on, in the order of the probes.</summary>
    /// <param name="db">Context.</param>
    /// <param name="probes">Documents.</param>
    /// <param name="withRegistries">A registry has changed; otherwise the registries are not read and are not known.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<NightlyDependence>> ReadAsync(
        EcrDbContext db, IReadOnlyList<NightlyInputProbe> probes, bool withRegistries, CancellationToken ct)
    {
        var ofSources = await SourceVersionsAsync(db, probes, ct).ConfigureAwait(false);
        var versionsOf = probes
            .Select(p => p.TemplateVersionIds.Concat(p.SourceDocumentIds.SelectMany(id => ofSources[id])).Distinct().Order().ToList())
            .ToList();
        var bound = await BoundAsync(db, [.. versionsOf.SelectMany(v => v).Distinct()], ct).ConfigureAwait(false);
        var calculated = await CalculatedByAsync(db, probes, ct).ConfigureAwait(false);
        var edges = await EdgesAsync(db, ct).ConfigureAwait(false);

        // Documents of one template with the same methodologies depend on the same things.
        var scopes = new Dictionary<string, Scope>(StringComparer.Ordinal);
        var scopeOf = new List<Scope>(probes.Count);
        for (var i = 0; i < probes.Count; i++)
        {
            var results = probes[i].SourceDocumentIds.Prepend(probes[i].DocumentId).SelectMany(id => calculated[id]).Distinct().Order().ToList();
            var key = string.Join(',', versionsOf[i].Append(0).Concat(results).Select(id => id.ToString(CultureInfo.InvariantCulture)));
            if (!scopes.TryGetValue(key, out var scope))
            {
                var starts = versionsOf[i].SelectMany(v => bound[v]).Select(b => b.MethodologyId).Concat(results);
                scopes[key] = scope = new Scope(versionsOf[i], Reached(starts, edges));
            }

            scopeOf.Add(scope);
        }

        var registries = withRegistries
            ? await RegistriesAsync(db, [.. scopes.Values], bound, ct).ConfigureAwait(false)
            : new Dictionary<Scope, HashSet<int>?>();
        return [.. scopeOf.Select(s => new NightlyDependence(s.Methodologies, registries.GetValueOrDefault(s)))];
    }

    /// <summary>
    /// Template versions of the documents the documents read. A source that itself reads another document is not followed: when it is
    /// recalculated, its new run wakes this document.
    /// </summary>
    private static async Task<ILookup<long, int>> SourceVersionsAsync(
        EcrDbContext db, IReadOnlyList<NightlyInputProbe> probes, CancellationToken ct)
    {
        var sources = probes.SelectMany(p => p.SourceDocumentIds).Distinct().ToList();
        if (sources.Count == 0)
        {
            return Array.Empty<(long DocumentId, int VersionId)>().ToLookup(x => x.DocumentId, x => x.VersionId);
        }

        var rows = await (
                from d in db.Documents.AsNoTracking()
                where EF.Parameter(sources).Contains(d.Id)
                from p in db.Periods.AsNoTracking().Where(p => p.ProjectId == d.ProjectId)
                from i in db.TableInstances.AsNoTracking().Where(i => i.PeriodKeyValue == p.PeriodKeyValue && i.DocumentId == d.Id)
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                select new { DocumentId = d.Id, s.TemplateVersionId })
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        return rows.ToLookup(x => x.DocumentId, x => x.TemplateVersionId);
    }

    /// <summary>
    /// Tables of the template versions with the methodologies bound to them. An inactive binding counts too: it may have been switched off
    /// after the last run.
    /// </summary>
    private static async Task<ILookup<int, Bound>> BoundAsync(EcrDbContext db, List<int> templateVersions, CancellationToken ct)
        => (await (
                    from b in db.CalculationBindings.AsNoTracking()
                    join t in db.TableDefs.AsNoTracking() on b.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    where EF.Parameter(templateVersions).Contains(s.TemplateVersionId)
                    select new { s.TemplateVersionId, b.TableDefId, b.MethodologyId })
                .Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(x => x.TemplateVersionId, x => new Bound(x.TableDefId, x.MethodologyId));

    /// <summary>Methodologies that gave the current results of the documents and of the documents they read.</summary>
    private static async Task<ILookup<long, int>> CalculatedByAsync(
        EcrDbContext db, IReadOnlyList<NightlyInputProbe> probes, CancellationToken ct)
    {
        var documents = probes.SelectMany(p => p.SourceDocumentIds.Prepend(p.DocumentId)).Distinct().ToList();
        var rows = await (
                from d in db.Documents.AsNoTracking()
                where EF.Parameter(documents).Contains(d.Id)
                join run in db.CalculationRuns.AsNoTracking() on d.ProjectId equals run.ProjectId
                where run.Status == CalculationRun.CurrentStatus && (run.DocumentId == d.Id || run.DocumentId == null)
                from result in db.CalculationResults.AsNoTracking()
                    .Where(r => r.PeriodKey == run.PeriodKey && r.DocumentId == d.Id && r.CalculationRunId == run.Id)
                join version in db.MethodologyVersions.AsNoTracking() on result.MethodologyVersionId equals version.Id
                select new { DocumentId = d.Id, version.MethodologyId })
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        return rows.ToLookup(x => x.DocumentId, x => x.MethodologyId);
    }

    /// <summary>All steps from a methodology to a library it imports or to one whose results it reads: two short tables, read whole.</summary>
    private static async Task<ILookup<int, int>> EdgesAsync(EcrDbContext db, CancellationToken ct)
        => (await (
                    from import in db.MethodologyImports.AsNoTracking()
                    join version in db.MethodologyVersions.AsNoTracking() on import.MethodologyVersionId equals version.Id
                    where version.Status != TemplateVersionStatus.Draft
                    select new { From = version.MethodologyId, To = import.ImportedMethodologyId })
                .Union(db.MethodologyDependencies.AsNoTracking()
                    .Select(d => new { From = d.FromMethodologyId, To = d.ToMethodologyId }))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(x => x.From, x => x.To);

    /// <summary>The starts with everything the steps lead to, at any depth.</summary>
    private static HashSet<int> Reached(IEnumerable<int> starts, ILookup<int, int> edges)
    {
        var found = starts.ToHashSet();
        for (var frontier = found.ToList(); frontier.Count > 0;)
        {
            frontier = [.. frontier.SelectMany(id => edges[id]).Where(found.Add)];
        }

        return found;
    }

    /// <summary>Registries the documents of every scope read; <c>null</c> - not known.</summary>
    private static async Task<Dictionary<Scope, HashSet<int>?>> RegistriesAsync(
        EcrDbContext db, List<Scope> scopes, ILookup<int, Bound> bound, CancellationToken ct)
    {
        var methodologies = scopes.SelectMany(s => s.Methodologies).Distinct().ToList();
        var versionsOf = (await db.MethodologyVersions.AsNoTracking()
                .Where(v => EF.Parameter(methodologies).Contains(v.MethodologyId) && v.Status != TemplateVersionStatus.Draft)
                .Select(v => new { v.MethodologyId, v.Id }).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(v => v.MethodologyId, v => v.Id);
        var versions = versionsOf.SelectMany(v => v).ToList();
        var templateVersions = scopes.SelectMany(s => s.TemplateVersions).Distinct().ToList();

        var state = await RegistryUseCompletionState.ReadAsync(db, RegistryUseCompletionState.Key, ct).ConfigureAwait(false);
        var drafts = (await db.TemplateVersions.AsNoTracking()
            .Where(v => EF.Parameter(templateVersions).Contains(v.Id) && v.Status == TemplateVersionStatus.Draft)
            .Select(v => v.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();

        var ofFormulas = (await (
                    from use in db.RegistryUses.AsNoTracking()
                    join f in db.FormulaDefs.AsNoTracking() on use.SourceId equals f.Id
                    join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    where use.SourceKind == RegistryUse.TemplateFormulaSource && !f.IsDeleted
                          && EF.Parameter(templateVersions).Contains(s.TemplateVersionId)
                    select new { s.TemplateVersionId, use.RegistryDefId })
                .Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(x => x.TemplateVersionId, x => x.RegistryDefId);
        var ofMethodologies = (await db.RegistryUses.AsNoTracking()
                .Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource && EF.Parameter(versions).Contains(u.SourceId))
                .Select(u => new { u.SourceId, u.RegistryDefId }).Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(x => x.SourceId, x => x.RegistryDefId);
        var implied = (await db.Database
                .SqlQueryRaw<ImpliedUse>(
                    $"SELECT i.MethodologyVersionId, i.RegistryDefId FROM {MethodologyImplicitRegistryUses.PublishedVersionsSql}")
                .Where(i => EF.Parameter(versions).Contains(i.MethodologyVersionId))
                .Select(i => new { i.MethodologyVersionId, i.RegistryDefId }).Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(i => i.MethodologyVersionId, i => i.RegistryDefId);
        var fieldReaders = await FieldReadersAsync(db, versions, ct).ConfigureAwait(false);
        var lookups = await LookupColumnsAsync(db, templateVersions, ct).ConfigureAwait(false);
        var references = await ReferencesAsync(db, ct).ConfigureAwait(false);

        return scopes.ToDictionary(scope => scope, scope =>
        {
            var used = scope.Methodologies.SelectMany(m => versionsOf[m]).ToHashSet();
            return IsKnown(state, scope, used, drafts)
                ? Reached(
                    scope.TemplateVersions.SelectMany(v => ofFormulas[v])
                        .Concat(used.SelectMany(v => ofMethodologies[v].Concat(implied[v])))
                        .Concat(LookupRegistries(scope, bound, lookups, used.Overlaps(fieldReaders))),
                    references)
                : null;
        });
    }

    /// <summary>The uses of every version of the scope are worked out.</summary>
    private static bool IsKnown(RegistryUseCompletionState? state, Scope scope, HashSet<int> methodologyVersions, HashSet<int> drafts)
    {
        static IEnumerable<int> Unread(RegistryUseCompletionPart part) => part.Failed.Concat(part.GivenUp.Keys);

        return state is { Done: true, Revision: RegistryUseCompletionBackfill.CurrentRevision }
               && !Unread(state.Templates).Intersect(scope.TemplateVersions).Any()
               && !methodologyVersions.Overlaps(Unread(state.Methodologies).Concat(Unread(state.Libraries)))
               && !drafts.Overlaps(scope.TemplateVersions);
    }

    /// <summary>Methodology versions with a text that can read a field of an entry the value of a cell names.</summary>
    private static async Task<HashSet<int>> FieldReadersAsync(EcrDbContext db, List<int> versions, CancellationToken ct)
    {
        const string field = "%REGFIELD%";
        const string binary = MethodologyRegistryEdges.BinaryCollation;
        return [.. await db.MethodologyVersions.AsNoTracking()
            .Where(v => EF.Parameter(versions).Contains(v.Id) && v.ScriptText != null
                        && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), binary), field))
            .Select(v => v.Id)
            .Union(db.MethodologyFormulas.AsNoTracking()
                .Where(f => EF.Parameter(versions).Contains(f.MethodologyVersionId)
                            && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(f.Expression), binary), field))
                .Select(f => f.MethodologyVersionId))
            .Union(db.MethodologyCategoryRules.AsNoTracking()
                .Where(r => EF.Parameter(versions).Contains(r.MethodologyVersionId)
                            && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(r.Expression), binary), field))
                .Select(r => r.MethodologyVersionId))
            .ToListAsync(ct).ConfigureAwait(false)];
    }

    /// <summary>The lookup columns of the template versions; a default value of the column or of a row is an entry code.</summary>
    private static async Task<ILookup<int, LookupColumn>> LookupColumnsAsync(EcrDbContext db, List<int> templateVersions, CancellationToken ct)
        => (await (
                    from column in db.ColumnDefs.AsNoTracking()
                    join t in db.TableDefs.AsNoTracking() on column.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    where EF.Parameter(templateVersions).Contains(s.TemplateVersionId) && !column.IsDeleted && column.LookupRegistryDefId != null
                    select new
                    {
                        column.TableDefId,
                        RegistryDefId = column.LookupRegistryDefId!.Value,
                        HasDefault = (column.DefaultValue != null && column.DefaultValue != "")
                                     || db.RowDefs.Any(r => r.TableDefId == column.TableDefId && r.CellDefaultsJson != null),
                    })
                .Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(x => x.TableDefId, x => new LookupColumn(x.RegistryDefId, x.HasDefault));

    /// <summary>
    /// Registries of the lookup columns of the bound tables: a table can be bound after the publication, and then the record does not have its
    /// columns until the job after the change has run. Only if a text can read a field of an entry; a default value counts always.
    /// </summary>
    private static IEnumerable<int> LookupRegistries(
        Scope scope, ILookup<int, Bound> bound, ILookup<int, LookupColumn> lookups, bool readsFields)
        => scope.TemplateVersions.SelectMany(v => bound[v])
            .Where(b => scope.Methodologies.Contains(b.MethodologyId))
            .Select(b => b.TableDefId).Distinct()
            .SelectMany(table => lookups[table])
            .Where(column => readsFields || column.HasDefault)
            .Select(column => column.RegistryDefId);

    /// <summary>
    /// From a registry to the ones its fields refer to, as the run loads them: a field can get its target, and a registry its owner, after the
    /// publication that recorded the uses.
    /// </summary>
    private static async Task<ILookup<int, int>> ReferencesAsync(EcrDbContext db, CancellationToken ct)
        => (await db.RegistryFieldDefs.AsNoTracking()
                .Where(f => f.RefRegistryDefId != null)
                .Select(f => new { f.RegistryDefId, Target = f.RefRegistryDefId!.Value })
                .Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(e => e.RegistryDefId, e => e.Target);

    /// <summary>Template versions of a document and of its sources, and every methodology that calculates it, with their libraries.</summary>
    private sealed class Scope(List<int> templateVersions, HashSet<int> methodologies)
    {
        public List<int> TemplateVersions { get; } = templateVersions;

        public HashSet<int> Methodologies { get; } = methodologies;
    }

    /// <summary>A table and a methodology bound to it.</summary>
    private readonly record struct Bound(int TableDefId, int MethodologyId);

    /// <summary>The registry of a lookup column.</summary>
    private readonly record struct LookupColumn(int RegistryDefId, bool HasDefault);

    /// <summary>A row of <see cref="MethodologyImplicitRegistryUses.PublishedVersionsSql"/>.</summary>
    private sealed record ImpliedUse(int MethodologyVersionId, int RegistryDefId);
}

/// <summary>What a document depends on.</summary>
/// <param name="Methodologies">Methodologies that calculate it, with their libraries and the ones whose results they read.</param>
/// <param name="Registries">Registries it reads; <c>null</c> - not known.</param>
internal sealed record NightlyDependence(HashSet<int> Methodologies, HashSet<int>? Registries);

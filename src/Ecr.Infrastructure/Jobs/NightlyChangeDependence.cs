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
/// Three things are read as they are now, not from the record made at the publication, because they change without one: the substances
/// and the row filter (<see cref="MethodologyImplicitRegistryUses"/>), and the lookup columns of the bound tables with everything their
/// registries refer to, if a text of the methodologies has <c>REGFIELD</c>. The last one can name a registry nobody reads.
/// </para>
/// <para>
/// ⛔ Not known means "depends": the uses of published versions are not worked out (<see cref="RegistryUseCompletionState"/> absent, of an
/// older rule or not finished), a version of the document failed there or is a draft, a journal record names no registry. Rules of a
/// registry (<c>SourceKind = 2</c>) are not followed: they only check an entry when it is saved and give no value to a calculation.
/// </para>
/// </remarks>
internal static class NightlyChangeDependence
{
    /// <summary>The first change since the moment that concerns the document; <c>null</c> - none of them does.</summary>
    /// <param name="db">Context.</param>
    /// <param name="probe">Document and moment.</param>
    /// <param name="since">Moment, UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<NightlyReason?> ReasonAsync(
        EcrDbContext db, NightlyInputProbe probe, DateTime since, CancellationToken ct)
    {
        var data = await db.RegistryDefs.AsNoTracking()
            .Where(r => r.DataChangedAt >= since).Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
        var journal = await JournalRegistriesAsync(db, since, ct).ConfigureAwait(false);
        var published = await PublishedMethodologiesAsync(db, since, ct).ConfigureAwait(false);
        if (data.Count + journal.Count + published.Count == 0)
        {
            return null;
        }

        var versions = await TemplateVersionsAsync(db, probe, ct).ConfigureAwait(false);
        var tables = await db.TableDefs.AsNoTracking()
            .Where(t => db.SheetDefs.Any(s => s.Id == t.SheetDefId && versions.Contains(s.TemplateVersionId)))
            .Select(t => t.Id).ToListAsync(ct).ConfigureAwait(false);
        var methodologies = await MethodologiesAsync(db, [probe.DocumentId, .. probe.SourceDocumentIds], tables, ct).ConfigureAwait(false);

        var registries = data.Count + journal.Count == 0
            ? []
            : await RegistriesAsync(db, versions, tables, methodologies, ct).ConfigureAwait(false);
        bool Reads(int? registry) => registries is null || registry is not { } id || registries.Contains(id);

        return data.Exists(id => Reads(id)) ? NightlyReason.Registry
            : published.Exists(m => m is not { } id || methodologies.Contains(id)) ? NightlyReason.Publication
            : journal.Exists(Reads) ? NightlyReason.Configuration
            : null;
    }

    /// <summary>
    /// Registries of the journal records; <c>null</c> - the record names none that can be found (an entry that was purged). An import is one
    /// record without an entry, an unlinked key is gone: there the registry code is in the text of the record.
    /// </summary>
    private static async Task<List<int?>> JournalRegistriesAsync(EcrDbContext db, DateTime since, CancellationToken ct)
    {
        var (definition, entry, key) = (
            NightlyInputChangeQuery.RegistryStructureEntityTypes[0], NightlyInputChangeQuery.RegistryStructureEntityTypes[1],
            NightlyInputChangeQuery.RegistryStructureEntityTypes[2]);
        return await db.Database
            .SqlQuery<int?>($"""
                SELECT DISTINCT COALESCE(
                         CASE WHEN sc.EntityType = {definition} THEN NULLIF(sc.EntityId, 0) END,
                         CASE WHEN sc.EntityType = {entry}
                              THEN (SELECT e.RegistryDefId FROM dic.RegistryEntry AS e WHERE e.Id = sc.EntityId) END,
                         CASE WHEN sc.EntityType = {key}
                              THEN (SELECT e.RegistryDefId FROM dic.RegistryExternalKey AS k
                                      JOIN dic.RegistryEntry AS e ON e.Id = k.RegistryEntryId WHERE k.Id = sc.EntityId) END,
                         (SELECT rd.Id FROM cfg.RegistryDef AS rd WHERE rd.Code = named.Code)) AS Value
                  FROM aud.StructureChange AS sc
                 CROSS APPLY (SELECT CASE WHEN ISJSON(sc.NewJson) = 1 THEN sc.NewJson WHEN ISJSON(sc.OldJson) = 1 THEN sc.OldJson END AS Text) AS j
                 CROSS APPLY (SELECT COALESCE(JSON_VALUE(j.Text, '$.registryCode'), JSON_VALUE(j.Text, '$.registry')) COLLATE DATABASE_DEFAULT AS Code) AS named
                 WHERE sc.ChangedAt >= {since} AND sc.TemplateVersionId = 0 AND sc.EntityType IN ({definition}, {entry}, {key})
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Methodologies with a published or rewritten version; <c>null</c> - there is no such version.</summary>
    private static async Task<List<int?>> PublishedMethodologiesAsync(EcrDbContext db, DateTime since, CancellationToken ct)
    {
        var type = NightlyInputChangeQuery.PublicationEntityTypes[1];
        return await db.Database
            .SqlQuery<int?>($"""
                SELECT DISTINCT v.MethodologyId AS Value
                  FROM aud.PublicationEvent AS pe
                  LEFT JOIN calc.MethodologyVersion AS v ON v.Id = pe.EntityId
                 WHERE pe.ChangedAt >= {since} AND pe.EntityType = {type}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Template versions of the document and of the documents it reads. A source that itself reads another document is not followed: when it
    /// is recalculated, its new run wakes this document.
    /// </summary>
    private static async Task<List<int>> TemplateVersionsAsync(EcrDbContext db, NightlyInputProbe probe, CancellationToken ct)
    {
        var sources = probe.SourceDocumentIds;
        if (sources.Length == 0)
        {
            return [.. probe.TemplateVersionIds];
        }

        var ofSources = await (
                from d in db.Documents.AsNoTracking()
                where sources.Contains(d.Id)
                from p in db.Periods.AsNoTracking().Where(p => p.ProjectId == d.ProjectId)
                from i in db.TableInstances.AsNoTracking().Where(i => i.PeriodKeyValue == p.PeriodKeyValue && i.DocumentId == d.Id)
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                select s.TemplateVersionId)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        return [.. ofSources.Union(probe.TemplateVersionIds)];
    }

    /// <summary>Methodologies whose text or results decide a number of the documents.</summary>
    private static async Task<HashSet<int>> MethodologiesAsync(EcrDbContext db, long[] documents, List<int> tables, CancellationToken ct)
    {
        // An inactive binding counts too: it may have been switched off after the last run.
        var bound = await db.CalculationBindings.AsNoTracking()
            .Where(b => tables.Contains(b.TableDefId)).Select(b => b.MethodologyId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var calculated = await (
                from d in db.Documents.AsNoTracking()
                where documents.Contains(d.Id)
                join run in db.CalculationRuns.AsNoTracking() on d.ProjectId equals run.ProjectId
                where run.Status == CalculationRun.CurrentStatus && (run.DocumentId == d.Id || run.DocumentId == null)
                from result in db.CalculationResults.AsNoTracking()
                    .Where(r => r.PeriodKey == run.PeriodKey && r.DocumentId == d.Id && r.CalculationRunId == run.Id)
                join version in db.MethodologyVersions.AsNoTracking() on result.MethodologyVersionId equals version.Id
                select version.MethodologyId)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);

        var found = bound.Union(calculated).ToHashSet();
        for (var frontier = found.ToList(); frontier.Count > 0;)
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
        EcrDbContext db, List<int> templateVersions, List<int> tables, HashSet<int> methodologies, CancellationToken ct)
    {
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

        var result = recorded.Union(implied).ToHashSet();
        result.UnionWith(await LookupRegistriesAsync(db, tables, ids, versions, ct).ConfigureAwait(false));
        return result;
    }

    /// <summary>The uses of every one of these versions are worked out.</summary>
    private static async Task<bool> AreKnownAsync(
        EcrDbContext db, List<int> templateVersions, List<int> methodologyVersions, CancellationToken ct)
    {
        var state = await RegistryUseCompletionState.ReadAsync(db, RegistryUseCompletionState.Key, ct).ConfigureAwait(false);
        return state is { Done: true, Revision: RegistryUseCompletionBackfill.CurrentRevision }
               && !state.Templates.Failed.Intersect(templateVersions).Any()
               && !state.Methodologies.Failed.Concat(state.Libraries.Failed).Intersect(methodologyVersions).Any()
               && !await db.TemplateVersions.AsNoTracking()
                   .AnyAsync(v => templateVersions.Contains(v.Id) && v.Status == TemplateVersionStatus.Draft, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Registries of the lookup columns of the bound tables, with everything they refer to: a table can be bound after the publication, and
    /// then the record does not have its columns. Only if a text can read a field of an entry; a default value is an entry code and counts always.
    /// </summary>
    private static async Task<HashSet<int>> LookupRegistriesAsync(
        EcrDbContext db, List<int> tables, List<int> methodologies, List<int> versions, CancellationToken ct)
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
        var columns = await (
                from column in db.ColumnDefs.AsNoTracking()
                where tables.Contains(column.TableDefId) && !column.IsDeleted && column.LookupRegistryDefId != null
                      && db.CalculationBindings.Any(b => b.TableDefId == column.TableDefId && methodologies.Contains(b.MethodologyId))
                      && (reads || (column.DefaultValue != null && column.DefaultValue != "")
                          || db.RowDefs.Any(r => r.TableDefId == column.TableDefId && r.CellDefaultsJson != null))
                select column.LookupRegistryDefId!.Value)
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        var found = columns.ToHashSet();
        for (var frontier = reads ? columns : []; frontier.Count > 0;)
        {
            var step = frontier;
            var next = await db.RegistryFieldDefs.AsNoTracking()
                .Where(f => step.Contains(f.RegistryDefId) && f.RefRegistryDefId != null)
                .Select(f => f.RefRegistryDefId!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false);
            frontier = [.. next.Where(found.Add)];
        }

        return found;
    }

    /// <summary>A row of <see cref="MethodologyImplicitRegistryUses.PublishedVersionsSql"/>.</summary>
    private sealed record ImpliedUse(int MethodologyVersionId, int RegistryDefId);
}

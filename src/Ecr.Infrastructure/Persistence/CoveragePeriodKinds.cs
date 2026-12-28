// src/Ecr.Infrastructure/Persistence/CoveragePeriodKinds.cs
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The kinds of the periods that the coverage journal names. An event has the source entity and the key of a period, and 202602 is February in
/// one project and the second quarter in another: the kinds are those of the projects the entity gives values to.
/// </summary>
/// <remarks>One command for a page of events; another one only when an entity gives values to no project any more.</remarks>
public static class CoveragePeriodKinds
{
    /// <summary>Kinds for each entity and period, in the order of the enumeration; a pair whose period no project has is not in the answer.</summary>
    /// <param name="db">Context.</param>
    /// <param name="events">Source entity and period of each event; an event without a period is passed over.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<(int SourceEntityId, int PeriodKey), IReadOnlyList<PeriodKind>>> ReadAsync(
        EcrDbContext db, IEnumerable<(int SourceEntityId, int? PeriodKey)> events, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(events);

        var asked = events.Where(e => e.PeriodKey is not null).Select(e => (e.SourceEntityId, PeriodKey: e.PeriodKey!.Value)).Distinct().ToList();
        if (asked.Count == 0)
        {
            return new Dictionary<(int, int), IReadOnlyList<PeriodKind>>();
        }

        var entities = asked.Select(a => a.SourceEntityId).Distinct().ToList();
        var keys = asked.Select(a => a.PeriodKey).Distinct().ToList();

        var ofFields =
            from map in db.EntityFieldMaps.AsNoTracking()
            where entities.Contains(map.SourceEntityId) && map.TargetColumnDefId != null
            join column in db.ColumnDefs.AsNoTracking() on map.TargetColumnDefId equals column.Id
            select new { map.SourceEntityId, column.TableDefId };
        var ofCells =
            from binding in db.CellSourceBindings.AsNoTracking()
            join map in db.EntityFieldMaps.AsNoTracking() on binding.EntityFieldMapId equals map.Id
            where entities.Contains(map.SourceEntityId)
            select new { map.SourceEntityId, binding.TableDefId };
        var ofRows =
            from source in db.RowWindowSources.AsNoTracking()
            where entities.Contains(source.SourceEntityId)
            join map in db.RowWindowMaps.AsNoTracking() on source.RowWindowMapId equals map.Id
            select new { source.SourceEntityId, map.TableDefId };
        var projectsOfTables =
            from target in ofFields.Union(ofCells).Union(ofRows)
            join table in db.TableDefs.AsNoTracking() on target.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
            join own in db.ProjectTemplates.AsNoTracking() on version.TemplateId equals own.TemplateId
            select new { target.SourceEntityId, own.ProjectId };
        var projectsOfEvents =
            from map in db.SourceEventMaps.AsNoTracking()
            where entities.Contains(map.SourceEntityId)
            join document in db.Documents.AsNoTracking() on map.DocumentId equals document.Id
            select new { map.SourceEntityId, document.ProjectId };

        var found = await (
                from target in projectsOfTables.Union(projectsOfEvents)
                join project in db.Projects.AsNoTracking() on target.ProjectId equals project.Id
                join period in db.Periods.AsNoTracking() on project.Id equals period.ProjectId
                where keys.Contains(period.PeriodKeyValue)
                select new { target.SourceEntityId, period.PeriodKeyValue, project.PeriodKind })
            .Distinct().ToListAsync(ct).ConfigureAwait(false);
        var result = found
            .GroupBy(f => (f.SourceEntityId, f.PeriodKeyValue))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PeriodKind>)[.. g.Select(f => f.PeriodKind).Order()]);

        // The mapping was removed since: the kinds of every project that has the period.
        var left = asked.Where(a => !result.ContainsKey(a)).ToList();
        if (left.Count > 0)
        {
            var leftKeys = left.Select(a => a.PeriodKey).Distinct().ToList();
            var any = (await (
                        from period in db.Periods.AsNoTracking()
                        where leftKeys.Contains(period.PeriodKeyValue)
                        join project in db.Projects.AsNoTracking() on period.ProjectId equals project.Id
                        select new { period.PeriodKeyValue, project.PeriodKind })
                    .Distinct().ToListAsync(ct).ConfigureAwait(false))
                .ToLookup(p => p.PeriodKeyValue, p => p.PeriodKind);
            foreach (var pair in left.Where(a => any.Contains(a.PeriodKey)))
            {
                result[pair] = [.. any[pair.PeriodKey].Order()];
            }
        }

        return result;
    }
}

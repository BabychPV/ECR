using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Which sources feed a document in a month, and where their values go.</summary>
/// <param name="Targets">Tables written from collected points: field mappings and cell bindings.</param>
/// <param name="EventSources">Sources whose events are rows of the document.</param>
/// <param name="WindowTables">Tables whose rows ask the source for a value of their own time window.</param>
internal sealed record SourceFeeds(
    IReadOnlyList<MaterializationTarget> Targets, IReadOnlyList<int> EventSources, IReadOnlyList<long> WindowTables)
{
    /// <summary>Whether anything feeds the month.</summary>
    public bool Any => Targets.Count + EventSources.Count + WindowTables.Count > 0;

    /// <summary>Sources whose points are collected.</summary>
    public IReadOnlyList<int> PointSources { get; } = [.. Targets.Select(t => t.SourceEntityId).Distinct().Order()];

    /// <summary>Reads the feeds by the rule of the collection itself (<see cref="MaterializationTargets"/>); switched off sources are left out.</summary>
    /// <param name="db">Context.</param>
    /// <param name="projectId">Project of the document.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<SourceFeeds> OfAsync(EcrDbContext db, int projectId, long documentId, int periodKey, CancellationToken ct)
    {
        var targets = await MaterializationTargets
            .FindAsync(db, sourceEntityId: null, projectId, [periodKey], null, null, int.MaxValue, ct, documentId).ConfigureAwait(false);
        var events = await db.SourceEventMaps.AsNoTracking()
            .Where(m => m.DocumentId == documentId && m.IsActive && db.SourceEntities.Any(e => e.Id == m.SourceEntityId && e.IsActive))
            .Select(m => m.SourceEntityId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var windows = await db.TableInstances.AsNoTracking()
            .OriginalOnly()
            .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == periodKey
                        && db.RowWindowMaps.Any(m => m.IsActive && m.TableDefId == i.TableDefId))
            .Select(i => i.Id)
            .OrderBy(id => id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (targets.Count > 0)
        {
            var sources = targets.Select(t => t.SourceEntityId).Distinct().ToList();
            var active = await db.SourceEntities.AsNoTracking()
                .Where(e => sources.Contains(e.Id) && e.IsActive).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
            targets = [.. targets.Where(t => active.Contains(t.SourceEntityId))];
        }

        return new SourceFeeds(targets, events, windows);
    }
}

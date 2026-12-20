using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Implementation of <see cref="IColumnRenameMap"/> over <c>cfg.ColumnRename</c>: read once per scope and project.
/// ✎ B127: for a document only the pairs of its project (<c>cfg.ColumnRenameProject</c>) and obsolete global ones.
/// </summary>
public sealed class ColumnRenameMap(EcrDbContext db) : IColumnRenameMap
{
    /// <summary>Maps by project; the key <c>-1</c> means all pairs (without a document).</summary>
    private readonly Dictionary<int, (IReadOnlyDictionary<int, int>, IReadOnlyDictionary<int, int>)> _loaded = [];

    /// <summary>The document's project (a document does not change its project): one query per document per scope.</summary>
    private readonly Dictionary<long, int> _projects = [];

    /// <inheritdoc />
    public async Task<(IReadOnlyDictionary<int, int> Forward, IReadOnlyDictionary<int, int> Backward)> GetAsync(
        long? documentId, CancellationToken ct)
    {
        // An unknown document is project 0: only obsolete global pairs (the boundary is not widened by a caller's error).
        var projectId = -1;
        if (documentId is { } id && !_projects.TryGetValue(id, out projectId))
        {
            projectId = await db.Documents.AsNoTracking().Where(d => d.Id == id).Select(d => (int?)d.ProjectId)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? 0;
            _projects[id] = projectId;
        }

        if (_loaded.TryGetValue(projectId, out var cached))
        {
            return cached;
        }

        var query = db.ColumnRenames.AsNoTracking();
        if (projectId >= 0)
        {
            query = query.Where(r => r.IsLegacyGlobal
                                     || db.ColumnRenameProjects.Any(p => p.FromColumnDefId == r.FromColumnDefId
                                                                         && p.ToColumnDefId == r.ToColumnDefId
                                                                         && p.ProjectId == projectId));
        }

        var rows = await query.OrderBy(r => r.FromColumnDefId).ThenBy(r => r.ToColumnDefId).Take(100_000)
            .ToListAsync(ct).ConfigureAwait(false);
        var forward = new Dictionary<int, int>();
        var backward = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            forward[row.FromColumnDefId] = row.ToColumnDefId;
            backward[row.ToColumnDefId] = row.FromColumnDefId;
        }

        var loaded = ((IReadOnlyDictionary<int, int>)forward, (IReadOnlyDictionary<int, int>)backward);
        _loaded[projectId] = loaded;
        return loaded;
    }
}

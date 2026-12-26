using System.Text.Json;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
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

        var rows = await query.OrderBy(r => r.FromColumnDefId).ThenBy(r => r.ToColumnDefId)
            .ToListAsync(ct).ConfigureAwait(false);
        var forward = new Dictionary<int, int>();
        var backward = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            forward[row.FromColumnDefId] = row.ToColumnDefId;
            backward[row.ToColumnDefId] = row.FromColumnDefId;
        }

        if (rows.Count > 0)
        {
            await LinkSameCodesAsync(forward, backward, ct).ConfigureAwait(false);
        }

        var loaded = ((IReadOnlyDictionary<int, int>)forward, (IReadOnlyDictionary<int, int>)backward);
        _loaded[projectId] = loaded;
        return loaded;
    }

    /// <summary>
    /// A move keeps only the columns it renamed, so between two renames of one column, and before and after them, there are versions where it has kept
    /// its code. They are linked here, from each version to the next one, and the way from any version to any other can be followed.
    /// </summary>
    /// <remarks>⛔ Not where a move has renamed the older column or has given the newer one its code: a new column under an old code is another one.</remarks>
    private async Task LinkSameCodesAsync(Dictionary<int, int> forward, Dictionary<int, int> backward, CancellationToken ct)
    {
        var ids = JsonSerializer.Serialize(forward.Keys.Union(backward.Keys).Order());
        var same = await db.Database.SqlQueryRaw<SameCode>(SameCodesSql, new SqlParameter("@ids", ids)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var column in same.GroupBy(s => s.SourceId))
        {
            var path = column.OrderBy(s => s.VersionId).Select(s => s.LinkedId).ToList();
            foreach (var (older, newer) in path.Zip(path.Skip(1)))
            {
                if (!forward.ContainsKey(older) && !backward.ContainsKey(newer))
                {
                    forward[older] = newer;
                    backward[newer] = older;
                }
            }
        }
    }

    /// <summary>The columns under the same codes of sheet, table and column in all versions of the template: lookups by the unique indexes of the codes.</summary>
    private const string SameCodesSql = """
        SELECT c.Id AS SourceId, c2.Id AS LinkedId, v2.Id AS VersionId
          FROM OPENJSON(@ids) AS j
          JOIN cfg.ColumnDef AS c ON c.Id = CAST(j.[value] AS int)
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
          JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code AND c2.IsDeleted = 0
        """;

    private sealed record SameCode(int SourceId, int LinkedId, int VersionId);
}

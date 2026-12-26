// src/Ecr.Infrastructure/Persistence/ColumnPathMapper.cs
using System.Data;
using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="IColumnPathMapper"/> (C1): the "sheet → table → column" path by codes.</summary>
/// <remarks>
/// Two queries: the paths of the source columns and the columns of the target version with the same codes. If all source columns already
/// belong to the target version (the document is on the same version as the rules), the second query is not needed: this is the most frequent
/// case, and it adds no load to the hot slice read.
/// </remarks>
public sealed class ColumnPathMapper(EcrDbContext db) : IColumnPathMapper
{
    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> GetTemplateVersionsOfTablesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);

        if (tableDefIds.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        var wanted = tableDefIds.Distinct().ToList();
        return await (
                from table in db.TableDefs.AsNoTracking()
                where wanted.Contains(table.Id)
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                select new { table.Id, sheet.TemplateVersionId })
            .ToDictionaryAsync(t => t.Id, t => t.TemplateVersionId, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> MapToVersionAsync(
        IReadOnlyCollection<int> sourceColumnIds, int targetTemplateVersionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sourceColumnIds);

        if (sourceColumnIds.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        var wanted = sourceColumnIds.Distinct().ToList();
        var sources = await (
                from column in db.ColumnDefs.AsNoTracking()
                where wanted.Contains(column.Id)
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                select new { column.Id, sheet.TemplateVersionId, SheetCode = sheet.Code, TableCode = table.Code, ColumnCode = column.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new Dictionary<int, int>();

        // A column of the target version maps to itself (even a removed one: a rule that mentions it is its own).
        foreach (var own in sources.Where(s => s.TemplateVersionId == targetTemplateVersionId))
        {
            result[own.Id] = own.Id;
        }

        var foreign = sources.Where(s => s.TemplateVersionId != targetTemplateVersionId).ToList();
        if (foreign.Count == 0)
        {
            return result;
        }

        var columnCodes = foreign.Select(s => s.ColumnCode).Distinct().ToList();
        var targets = await (
                from column in db.ColumnDefs.AsNoTracking()
                where !column.IsDeleted && columnCodes.Contains(column.Code)
                join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == targetTemplateVersionId && !table.IsDeleted && !sheet.IsDeleted
                select new { column.Id, SheetCode = sheet.Code, TableCode = table.Code, ColumnCode = column.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var byPath = targets
            .GroupBy(t => (t.SheetCode, t.TableCode, t.ColumnCode))
            .ToDictionary(g => g.Key, g => g.First().Id);

        foreach (var source in foreign)
        {
            if (byPath.TryGetValue((source.SheetCode, source.TableCode, source.ColumnCode), out var local))
            {
                result[source.Id] = local;
            }
        }

        return result;
    }

    /// <summary>
    /// ✎ B127: a <c>cfg.ColumnRename</c> pair <c>r</c> applies to a document only if it was applied by the transfer of the document's PROJECT
    /// (<c>cfg.ColumnRenameProject</c>, a lookup by PK) or it is an obsolete global one (written before B127, the project is unknown).
    /// <c>@projectId</c> = NULL means all pairs (a lineage without a document).
    /// </summary>
    private const string RenameInScope =
        "(@projectId IS NULL OR r.IsLegacyGlobal = 1 OR EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS rp "
        + "WHERE rp.FromColumnDefId = r.FromColumnDefId AND rp.ToColumnDefId = r.ToColumnDefId AND rp.ProjectId = @projectId))";

    /// <summary>
    /// V-4: ONE query per round: the path of each named column and the Ids of the same path in all versions of its template,
    /// together with the rename source (<c>cfg.ColumnRename</c>) leading to any of them.
    /// </summary>
    /// <remarks>
    /// ⚠ The list of Ids is ONE JSON parameter (<c>OPENJSON</c>), like <c>@visibleColumns</c> in <c>AuditReader</c>: a Land document has thousands
    /// of visible columns, and a separate parameter for each Id hits the SQL Server ceiling of 2100 parameters.
    /// All joins are lookups on unique indexes: <c>UQ_SheetDef (TemplateVersionId, Code)</c>,
    /// <c>UQ_TableDef (SheetDefId, Code)</c>, <c>UQ_ColumnDef (TableDefId, Code)</c>, <c>IX_ColumnRename_To</c>,
    /// template versions by <c>(TemplateId, Version)</c>. The output size is columns × template versions.
    /// </remarks>
    // ✎ audit-filters-live D1: the Ids are parsed ONCE into a table variable with a PK; the OPENJSON cardinality estimate (50 rows)
    // gave a plan that on the Land document (15 147 visible columns × 8+ template versions = 125 263 output rows) took 1.7 s
    // on a live copy; with a variable it takes 0.8–1.0 s. ⚠ SqlQueryRaw without further LINQ composition: the batch goes as is.
    internal const string LineageSql = $"""
        DECLARE @src TABLE (Id int NOT NULL PRIMARY KEY);
        INSERT INTO @src (Id) SELECT DISTINCT CAST([value] AS int) FROM OPENJSON(@ids);
        SELECT c.Id AS SourceId, c2.Id AS LinkedId, r.FromColumnDefId AS RenamedFromId
          FROM @src AS j
          JOIN cfg.ColumnDef AS c ON c.Id = j.Id
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
          JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code
          LEFT JOIN cfg.ColumnRename AS r ON r.ToColumnDefId = c2.Id
               AND {RenameInScope}
        """;

    /// <summary>From how many Ids the lineage is computed with hash joins (the Land document) rather than index lookups.</summary>
    internal const int HashJoinThreshold = 1_000;

    /// <summary>
    /// ✎ audit-filters-live D1: the lineage query text for <paramref name="count"/> Ids. Above <see cref="HashJoinThreshold"/> it is
    /// <c>OPTION (HASH JOIN)</c>: a live copy, document 96 (15 147 Ids → 125 263 rows) takes 0.52 s versus 1.03 s with nested loops.
    /// A small list (a single cell inspector) stays with lookups: a hash would read the catalogs in full.
    /// </summary>
    /// <param name="count">How many Ids.</param>
    /// <param name="ofSources">The Ids are the sources of renames: <see cref="UpToTheSource"/>.</param>
    internal static string LineageSqlFor(int count, bool ofSources = false)
        => LineageSql + (ofSources ? UpToTheSource : string.Empty) + (count > HashJoinThreshold ? "\nOPTION (HASH JOIN)" : string.Empty);

    /// <summary>
    /// ⛔ F175: the source of a rename has left its code with the move, so its path counts only up to its own version. A later version may have a NEW
    /// column (or table) under that code, and the entries of that one are not entries of the renamed.
    /// </summary>
    private const string UpToTheSource = "\n WHERE v2.Id <= v.Id";

    private const string TableLineageOfSourcesSql = TableLineageSql + UpToTheSource;

    /// <inheritdoc />
    /// <remarks>
    /// The ordinary case (no renames) is one query. Each rename pair adds a round for the pair's source:
    /// its own path in other versions and the renames leading into it.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> LineageAsync(
        IReadOnlyCollection<int> columnIds, long? documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnIds);
        var projectId = await ProjectOfAsync(documentId, ct).ConfigureAwait(false);

        var result = new Dictionary<int, HashSet<int>>();
        foreach (var id in columnIds)
        {
            result.TryAdd(id, [id]);
        }

        // The expansion boundary: the Ids still to be expanded → the requesting columns whose lineages they belong to.
        var frontier = result.Keys.ToDictionary(id => id, id => new HashSet<int> { id });
        // Ends by itself: a source goes on to the next round only when it is new to its owner, so a loop in the renames does not
        // repeat. A limit on the rounds cut a long chain, and the oldest versions of a column were not found.
        for (var ofSources = false; frontier.Count > 0; ofSources = true)
        {
            var json = "[" + string.Join(",", frontier.Keys.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]";
            var rows = await db.Database
                .SqlQueryRaw<LineageRow>(LineageSqlFor(frontier.Count, ofSources), IdsParameter(json), ProjectParameter(projectId))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var next = new Dictionary<int, HashSet<int>>();
            foreach (var row in rows)
            {
                foreach (var owner in frontier[row.SourceId])
                {
                    result[owner].Add(row.LinkedId);
                    if (row.RenamedFromId is { } from && result[owner].Add(from))
                    {
                        if (!next.TryGetValue(from, out var owners))
                        {
                            next[from] = owners = [];
                        }

                        owners.Add(owner);
                    }
                }
            }

            frontier = next;
        }

        return result.ToDictionary(p => p.Key, p => (IReadOnlyList<int>)[.. p.Value.Order()]);
    }

    /// <summary>
    /// ✎ B102: ONE query per round: the "sheet → table" path of each named table and the Ids of the same path in all versions
    /// of its template, together with the source tables of the <c>cfg.ColumnRename</c> pairs leading into the columns of any of them.
    /// </summary>
    /// <remarks>
    /// The same identity source as <see cref="LineageSql"/>: the sheet code + the table code within the template, while
    /// a table rename during a transfer is stored only as column pairs (<c>VersionMigrationRenames</c> → <c>ColumnRename</c>),
    /// so the source is the table of the <c>FromColumnDefId</c> column. Lookups on <c>UQ_SheetDef</c>, <c>UQ_TableDef</c>,
    /// <c>UQ_ColumnDef</c> (by <c>TableDefId</c>) and <c>IX_ColumnRename_To</c>.
    /// </remarks>
    private const string TableLineageSql = $"""
        SELECT t.Id AS SourceId, t2.Id AS LinkedId, rf.FromTableId AS RenamedFromId
          FROM OPENJSON(@ids) AS j
          JOIN cfg.TableDef AS t ON t.Id = CAST(j.[value] AS int)
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
          OUTER APPLY (SELECT DISTINCT cf.TableDefId AS FromTableId
                         FROM cfg.ColumnDef AS c2
                         JOIN cfg.ColumnRename AS r ON r.ToColumnDefId = c2.Id
                         JOIN cfg.ColumnDef AS cf ON cf.Id = r.FromColumnDefId
                        WHERE c2.TableDefId = t2.Id AND cf.TableDefId <> t2.Id
                          AND {RenameInScope}) AS rf
        """;

    /// <inheritdoc />
    /// <remarks>
    /// Like <see cref="LineageAsync"/>: without renames it is one query; each rename source table adds a round
    /// (its own path in other versions and the renames leading into it).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> TableLineageAsync(
        IReadOnlyCollection<int> tableIds, long? documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableIds);
        var projectId = await ProjectOfAsync(documentId, ct).ConfigureAwait(false);

        var result = new Dictionary<int, HashSet<int>>();
        foreach (var id in tableIds)
        {
            result.TryAdd(id, [id]);
        }

        var frontier = result.Keys.ToDictionary(id => id, id => new HashSet<int> { id });
        // Ends by itself: a source goes on to the next round only when it is new to its owner, so a loop in the renames does not
        // repeat. A limit on the rounds cut a long chain, and the oldest versions of a column were not found.
        for (var ofSources = false; frontier.Count > 0; ofSources = true)
        {
            var json = "[" + string.Join(",", frontier.Keys.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]";
            var rows = await db.Database
                .SqlQueryRaw<LineageRow>(ofSources ? TableLineageOfSourcesSql : TableLineageSql, IdsParameter(json), ProjectParameter(projectId))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var next = new Dictionary<int, HashSet<int>>();
            foreach (var row in rows)
            {
                foreach (var owner in frontier[row.SourceId])
                {
                    result[owner].Add(row.LinkedId);
                    if (row.RenamedFromId is { } from && result[owner].Add(from))
                    {
                        if (!next.TryGetValue(from, out var owners))
                        {
                            next[from] = owners = [];
                        }

                        owners.Add(owner);
                    }
                }
            }

            frontier = next;
        }

        return result.ToDictionary(p => p.Key, p => (IReadOnlyList<int>)[.. p.Value.Order()]);
    }

    /// <summary>
    /// ✎ B127: the document's project for <see cref="RenameInScope"/>; <c>null</c> means without a document (all pairs). An unknown document is
    /// <c>0</c> (only obsolete global pairs), not "all": the boundary is not widened by a caller's error.
    /// </summary>
    private async Task<int?> ProjectOfAsync(long? documentId, CancellationToken ct)
    {
        if (documentId is not { } id)
        {
            return null;
        }

        var project = await db.Documents.AsNoTracking()
            .Where(d => d.Id == id)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return project ?? 0;
    }

    private static SqlParameter IdsParameter(string json) => new("@ids", SqlDbType.NVarChar, -1) { Value = json };

    private static SqlParameter ProjectParameter(int? projectId)
        => new("@projectId", SqlDbType.Int) { Value = projectId is { } p ? p : DBNull.Value };

    /// <summary>A row of <see cref="LineageSql"/>; the column names are the property names.</summary>
    /// <param name="SourceId">The named (or expanded) column.</param>
    /// <param name="LinkedId">The column of the same path in one of the template versions (including itself).</param>
    /// <param name="RenamedFromId">The rename source leading into <paramref name="LinkedId"/>; <c>null</c> means none.</param>
    public sealed record LineageRow(int SourceId, int LinkedId, int? RenamedFromId);
}

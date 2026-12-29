// src/Ecr.Infrastructure/Persistence/ColumnPathMapper.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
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
    /// <remarks>
    /// ✎ D17: the project is found by the same command (<see cref="ProjectOfDocument"/>), not by one of its own before every lineage. An
    /// unknown document is <c>0</c> (only obsolete global pairs), not "all": the boundary is not widened by a caller's error.
    /// </remarks>
    private const string RenameInScope =
        "(@projectId IS NULL OR r.IsLegacyGlobal = 1 OR EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS rp "
        + "WHERE rp.FromColumnDefId = r.FromColumnDefId AND rp.ToColumnDefId = r.ToColumnDefId AND rp.ProjectId = @projectId))";

    /// <summary>The start of both lineage commands: the project of <c>@documentId</c>.</summary>
    private const string ProjectOfDocument =
        "DECLARE @projectId int = CASE WHEN @documentId IS NULL THEN NULL "
        + "ELSE ISNULL((SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @documentId), 0) END;";

    /// <summary>
    /// F183: whether any rename concerns the document at all, asked beside the ids of the same paths: without one the paths are the whole answer.
    /// </summary>
    /// <remarks>Each question is a seek in an index of its own: one with <c>OR</c> goes through the pairs of all projects where there is no global one.</remarks>
    internal const string AnyRename = """
        DECLARE @renamed bit = CASE WHEN EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS rp WHERE rp.ProjectId = @projectId) THEN 1
                                    WHEN EXISTS (SELECT 1 FROM cfg.ColumnRename AS r WHERE r.IsLegacyGlobal = 1) THEN 1
                                    WHEN @projectId IS NULL AND EXISTS (SELECT 1 FROM cfg.ColumnRename) THEN 1 ELSE 0 END;
        """;

    /// <summary>
    /// V-4: the path of each named column and the Ids of the same path in all versions of its template. A line of zeros says that there are renames
    /// (<see cref="AnyRename"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ The list of Ids is ONE JSON parameter (<c>OPENJSON</c>), like <c>@visibleColumns</c> in <c>AuditReader</c>: a Land document has thousands
    /// of visible columns, and a separate parameter for each Id hits the SQL Server ceiling of 2100 parameters.
    /// All joins are lookups on unique indexes: <c>UQ_SheetDef (TemplateVersionId, Code)</c>,
    /// <c>UQ_TableDef (SheetDefId, Code)</c>, <c>UQ_ColumnDef (TableDefId, Code)</c>,
    /// template versions by <c>(TemplateId, Version)</c>. The output size is columns × template versions.
    /// </remarks>
    // ✎ audit-filters-live D1: the Ids are parsed ONCE into a table variable with a PK; the OPENJSON cardinality estimate (50 rows)
    // gave a plan that on the Land document (15 147 visible columns × 8+ template versions = 125 263 output rows) took 1.7 s
    // on a live copy; with a variable it takes 0.8–1.0 s. ⚠ SqlQueryRaw without further LINQ composition: the batch goes as is.
    internal const string LineageSql = $"""
        {ProjectOfDocument}
        {AnyRename}
        DECLARE @src TABLE (Id int NOT NULL PRIMARY KEY);
        INSERT INTO @src (Id) SELECT DISTINCT CAST([value] AS int) FROM OPENJSON(@ids);
        SELECT c.Id AS SourceId, c2.Id AS LinkedId
          FROM @src AS j
          JOIN cfg.ColumnDef AS c ON c.Id = j.Id
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
          JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code
        UNION ALL
        SELECT 0, 0 WHERE @renamed = 1
        """;

    /// <summary>
    /// <see cref="LineageSql"/> for a few Ids, the page of one cell above all: the line of zeros stands only when a rename concerns one of these paths,
    /// in whichever version. Otherwise nobody reads the renames of the whole project.
    /// </summary>
    private const string LineageOfFewSql = $"""
        {ProjectOfDocument}
        {AnyRename}
        DECLARE @same TABLE (SourceId int NOT NULL, LinkedId int NOT NULL, PRIMARY KEY (SourceId, LinkedId));
        INSERT INTO @same (SourceId, LinkedId)
        SELECT c.Id, c2.Id
          FROM (SELECT DISTINCT CAST([value] AS int) AS Id FROM OPENJSON(@ids)) AS j
          JOIN cfg.ColumnDef AS c ON c.Id = j.Id
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
          JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code;
        IF @renamed = 1
           AND NOT EXISTS (SELECT 1 FROM @same AS p JOIN cfg.ColumnRename AS r ON r.FromColumnDefId = p.LinkedId WHERE {RenameInScope})
           AND NOT EXISTS (SELECT 1 FROM @same AS p JOIN cfg.ColumnRename AS r ON r.ToColumnDefId = p.LinkedId WHERE {RenameInScope})
            SET @renamed = 0;
        SELECT SourceId, LinkedId FROM @same
        UNION ALL
        SELECT 0, 0 WHERE @renamed = 1
        """;

    /// <summary>Up to how many Ids it is cheaper to look each of them up among the renames than to read all of these.</summary>
    private const int FewIds = 50;

    /// <summary>From how many Ids the lineage is computed with hash joins (the Land document) rather than index lookups.</summary>
    internal const int HashJoinThreshold = 1_000;

    /// <summary>
    /// ✎ audit-filters-live D1: the lineage query text for <paramref name="count"/> Ids. Above <see cref="HashJoinThreshold"/> it is
    /// <c>OPTION (HASH JOIN)</c>: a live copy, document 96 (15 147 Ids → 125 263 rows) takes 0.52 s versus 1.03 s with nested loops.
    /// A small list (a single cell inspector) stays with lookups: a hash would read the catalogs in full.
    /// </summary>
    /// <param name="count">How many Ids.</param>
    internal static string LineageSqlFor(int count)
        => (count <= FewIds ? LineageOfFewSql : LineageSql) + (count > HashJoinThreshold ? "\nOPTION (HASH JOIN)" : string.Empty);

    /// <summary>The pairs that apply to the document; <c>IsGlobal</c>: only an obsolete global one, no move of its project is known to have made it.</summary>
    /// <remarks>
    /// Those of the project, then the global ones it has not made itself: each a range of its own index (<c>IX_ColumnRenameProject_Project</c>,
    /// <c>IX_ColumnRename_LegacyGlobal</c>), whatever other projects have. Only without a document (<c>@projectId</c> = NULL) all pairs are read.
    /// ⚠ <c>IsLegacyGlobal = 1</c> stays a literal; the join goes by key, for how many pairs a project has is not known when the plan is made.
    /// </remarks>
    internal const string PairsOfDocument = """
        DECLARE @pair TABLE (FromId int NOT NULL, ToId int NOT NULL, IsGlobal bit NOT NULL, PRIMARY KEY (FromId, ToId));
        IF @projectId IS NULL
            INSERT INTO @pair (FromId, ToId, IsGlobal) SELECT r.FromColumnDefId, r.ToColumnDefId, 0 FROM cfg.ColumnRename AS r;
        ELSE
        BEGIN
            INSERT INTO @pair (FromId, ToId, IsGlobal)
            SELECT rp.FromColumnDefId, rp.ToColumnDefId, 0
              FROM cfg.ColumnRenameProject AS rp
             INNER LOOP JOIN cfg.ColumnRename AS r ON r.FromColumnDefId = rp.FromColumnDefId AND r.ToColumnDefId = rp.ToColumnDefId
             WHERE rp.ProjectId = @projectId;
            INSERT INTO @pair (FromId, ToId, IsGlobal)
            SELECT r.FromColumnDefId, r.ToColumnDefId, 1
              FROM cfg.ColumnRename AS r
             WHERE r.IsLegacyGlobal = 1
               AND NOT EXISTS (SELECT 1 FROM @pair AS own WHERE own.FromId = r.FromColumnDefId AND own.ToId = r.ToColumnDefId);
        END;
        """;

    /// <summary>
    /// F183: the pairs of the document and every column, in all versions of the template, that stands under a path one of them mentions:
    /// what <see cref="LineageByMoves"/> needs, in one command however many moves there were.
    /// </summary>
    /// <remarks>
    /// The renamed columns stand in a few tables. So the versions of these tables are looked up first, and the columns of each are read at one go from
    /// <c>UQ_ColumnDef (TableDefId, Code)</c>; path by path it was four times as many pages.
    /// </remarks>
    private const string RenamedColumnsSql = $"""
        {ProjectOfDocument}
        {RenamedColumnsOfProjectSql}
        """;

    /// <summary><see cref="RenamedColumnsSql"/> of a project that is known already: <c>@projectId</c> is a parameter.</summary>
    private const string RenamedColumnsOfProjectSql = $"""
        {PairsOfDocument}
        DECLARE @end TABLE (TableId int NOT NULL, ColumnCode nvarchar(128) NOT NULL, PRIMARY KEY (TableId, ColumnCode));
        INSERT INTO @end (TableId, ColumnCode)
        SELECT c.TableDefId, c.Code
          FROM (SELECT FromId AS Id FROM @pair UNION SELECT ToId FROM @pair) AS e
          JOIN cfg.ColumnDef AS c ON c.Id = e.Id;
        DECLARE @known TABLE (TableId int NOT NULL PRIMARY KEY, TemplateId int NOT NULL, SheetCode nvarchar(128) NOT NULL, TableCode nvarchar(128) NOT NULL);
        INSERT INTO @known (TableId, TemplateId, SheetCode, TableCode)
        SELECT t.Id, v.TemplateId, s.Code, t.Code
          FROM (SELECT DISTINCT TableId FROM @end) AS e
          JOIN cfg.TableDef AS t ON t.Id = e.TableId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId;
        DECLARE @table TABLE (TableId int NOT NULL PRIMARY KEY, VersionId int NOT NULL, TemplateId int NOT NULL,
                              SheetCode nvarchar(128) NOT NULL, TableCode nvarchar(128) NOT NULL);
        INSERT INTO @table (TableId, VersionId, TemplateId, SheetCode, TableCode)
        SELECT t.Id, v.Id, v.TemplateId, s.Code, t.Code
          FROM (SELECT DISTINCT TemplateId, SheetCode, TableCode FROM @known) AS k
          JOIN cfg.TemplateVersion AS v ON v.TemplateId = k.TemplateId
          JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id AND s.Code = k.SheetCode
          JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = k.TableCode;
        SELECT c.Id AS Id, t.VersionId AS VersionId, t.TemplateId AS TemplateId, CONCAT(t.SheetCode, N'/', t.TableCode, N'/', c.Code) AS Path,
               c.Code AS Code, 0 AS RenamedToId, CAST(0 AS bit) AS IsGlobal
          FROM @table AS t
         INNER LOOP JOIN cfg.ColumnDef AS c ON c.TableDefId = t.TableId
         INNER HASH JOIN (SELECT DISTINCT k.TemplateId, k.SheetCode, k.TableCode, e.ColumnCode FROM @end AS e JOIN @known AS k ON k.TableId = e.TableId) AS p
               ON p.TemplateId = t.TemplateId AND p.SheetCode = t.SheetCode AND p.TableCode = t.TableCode AND p.ColumnCode = c.Code
        UNION ALL
        SELECT FromId, 0, 0, N'', N'', ToId, IsGlobal FROM @pair;
        """;

    /// <inheritdoc />
    /// <remarks>
    /// One command without renames. With them one more, however long the chain of moves is: what the ids of a column are is then decided in memory
    /// (<see cref="LineageByMoves"/>), and only for the columns a rename concerns.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> LineageAsync(
        IReadOnlyCollection<int> columnIds, long? documentId, CancellationToken ct)
        => (await LineageInDoubtAsync(columnIds, documentId, ct).ConfigureAwait(false)).ByColumn.ToDictionary(p => p.Key, p => p.Value.Linked);

    /// <inheritdoc />
    public async Task<(IReadOnlyDictionary<int, IReadOnlyList<int>> Certain, IReadOnlyDictionary<int, IReadOnlyList<int>> InDoubt)> LineageWithDoubtAsync(
        IReadOnlyCollection<int> columnIds, long? documentId, CancellationToken ct)
    {
        var found = (await LineageInDoubtAsync(columnIds, documentId, ct).ConfigureAwait(false)).ByColumn;
        return (found.ToDictionary(p => p.Key, p => p.Value.Linked), found.ToDictionary(p => p.Key, p => p.Value.Doubtful));
    }

    /// <summary><see cref="LineageAsync"/> that says which ids are not certain, for those who decide by them whether a number may be replaced.</summary>
    /// <param name="columnIds">Columns.</param>
    /// <param name="documentId">Document; <c>null</c> - the renames of all projects.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<ColumnLineages> LineageInDoubtAsync(IReadOnlyCollection<int> columnIds, long? documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnIds);
        var asked = columnIds.Distinct().ToList();
        var rows = asked.Count == 0
            ? []
            : await db.Database
                .SqlQueryRaw<LineageRow>(LineageSqlFor(asked.Count), IdsParameter(asked), DocumentParameter(documentId))
                .ToListAsync(ct)
                .ConfigureAwait(false);
        var renamed = rows.Exists(r => r.SourceId == 0)
            ? await db.Database.SqlQueryRaw<RenamedRow>(RenamedColumnsSql, DocumentParameter(documentId)).ToListAsync(ct).ConfigureAwait(false)
            : [];
        var moves = Moves(renamed);
        var result = Lineages(asked, rows, moves);

        // What stands in another version under a code of one of these columns and is none of them: a column that was dropped or came later.
        var linked = result.Values.SelectMany(l => l.Linked.Concat(l.Doubtful)).ToHashSet();
        var codes = renamed.Where(r => r.RenamedToId == 0).ToDictionary(r => r.Id, r => r.Code);
        return new ColumnLineages(result, codes, [.. moves.UnderTheSamePaths(linked).Where(id => !linked.Contains(id)).Order()]);
    }

    /// <summary>All the renames that apply to a document, in one command.</summary>
    /// <param name="documentId">Document; <c>null</c> - of all projects.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<LineageByMoves> MovesAsync(long? documentId, CancellationToken ct)
        => Moves(await db.Database.SqlQueryRaw<RenamedRow>(RenamedColumnsSql, DocumentParameter(documentId)).ToListAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// The renames of a project in a few numbers: other ones - other renames. <c>null</c> - it has none, and there is no obsolete global one. A version that no
    /// month of the project stands on changes no link between those it does, so the versions are not in it.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<string?> MarkOfRenamesAsync(int projectId, CancellationToken ct)
    {
        var mark = await db.Database
            .SqlQueryRaw<RenamesMark>(MarkOfRenamesSql, new SqlParameter("@projectId", SqlDbType.Int) { Value = projectId })
            .SingleAsync(ct)
            .ConfigureAwait(false);
        return mark.Own + mark.Global == 0
            ? null
            : FormattableString.Invariant($"{projectId}/{mark.Own}/{mark.OwnSum}/{mark.OwnFrom}/{mark.Global}/{mark.GlobalSum}/{mark.GlobalFrom}");
    }

    /// <summary>
    /// The numbers of <see cref="MarkOfRenamesAsync"/>: each side a range of its own index (<c>IX_ColumnRenameProject_Project</c>,
    /// <c>IX_ColumnRename_LegacyGlobal</c>), whatever other projects have.
    /// </summary>
    /// <remarks>
    /// Two sums for each side: other pairs may have the same number and the same sum of products (2 and 6, 3 and 4), but hardly the same sum of the first ones too.
    /// ⚠ <c>IsLegacyGlobal = 1</c> stays a literal: with a parameter the filtered index is not used.
    /// </remarks>
    internal const string MarkOfRenamesSql = """
        SELECT o.Own, o.OwnSum, o.OwnFrom, g.[Global], g.GlobalSum, g.GlobalFrom
          FROM (SELECT COUNT(*) AS Own, ISNULL(SUM(CAST(rp.FromColumnDefId AS bigint) * rp.ToColumnDefId), 0) AS OwnSum,
                       ISNULL(SUM(CAST(rp.FromColumnDefId AS bigint)), 0) AS OwnFrom
                  FROM cfg.ColumnRenameProject AS rp WHERE rp.ProjectId = @projectId) AS o
         CROSS JOIN (SELECT COUNT(*) AS [Global], ISNULL(SUM(CAST(r.FromColumnDefId AS bigint) * r.ToColumnDefId), 0) AS GlobalSum,
                            ISNULL(SUM(CAST(r.FromColumnDefId AS bigint)), 0) AS GlobalFrom
                       FROM cfg.ColumnRename AS r WHERE r.IsLegacyGlobal = 1) AS g
        """;

    /// <summary>The line of <see cref="MarkOfRenamesSql"/>.</summary>
    internal sealed record RenamesMark(int Own, long OwnSum, long OwnFrom, int Global, long GlobalSum, long GlobalFrom);

    /// <summary>What the moves of a project renamed, for tables: the pairs and every table under a path of theirs. One command.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<IReadOnlyList<RenamedRow>> RenamesOfTablesAsync(int projectId, CancellationToken ct)
        => await db.Database
            .SqlQueryRaw<RenamedRow>(RenamedTablesOfProjectSql, new SqlParameter("@projectId", SqlDbType.Int) { Value = projectId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>The same for columns.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<IReadOnlyList<RenamedRow>> RenamesOfColumnsAsync(int projectId, CancellationToken ct)
        => await db.Database
            .SqlQueryRaw<RenamedRow>(RenamedColumnsOfProjectSql, new SqlParameter("@projectId", SqlDbType.Int) { Value = projectId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>The renames as they are asked for a column or a table.</summary>
    /// <param name="renamed">The rows of a command about renames.</param>
    internal static LineageByMoves Moves(IReadOnlyList<RenamedRow> renamed)
        => new(
            renamed.Where(r => r.RenamedToId == 0).Select(r => new LineageNode(r.Id, r.VersionId, r.TemplateId, r.Path)),
            renamed.Where(r => r.RenamedToId != 0).Select(r => (r.Id, r.RenamedToId, r.IsGlobal)));

    /// <summary>By the moves where a rename concerns the path, else the same path in all versions; an unknown id is only itself.</summary>
    private static Dictionary<int, Lineage> Lineages(List<int> asked, List<LineageRow> rows, LineageByMoves moves)
    {
        var samePath = rows.ToLookup(r => r.SourceId, r => r.LinkedId);
        return asked.ToDictionary(
            id => id,
            id => moves.Knows(id) ? moves.Of(id) : new Lineage([.. samePath[id].Append(id).Distinct().Order()], []));
    }

    /// <summary>
    /// ✎ B102: the "sheet → table" path of each named table and the Ids of the same path in all versions of its template; a line of zeros as in
    /// <see cref="LineageSql"/>.
    /// </summary>
    /// <remarks>
    /// The same identity source as <see cref="LineageSql"/>: the sheet code + the table code within the template, while
    /// a table rename during a transfer is stored only as column pairs (<c>VersionMigrationRenames</c> → <c>ColumnRename</c>),
    /// so the source is the table of the <c>FromColumnDefId</c> column. Lookups on <c>UQ_SheetDef</c>, <c>UQ_TableDef</c>.
    /// </remarks>
    private const string TableLineageSql = $"""
        {ProjectOfDocument}
        {AnyRename}
        SELECT t.Id AS SourceId, t2.Id AS LinkedId
          FROM OPENJSON(@ids) AS j
          JOIN cfg.TableDef AS t ON t.Id = CAST(j.[value] AS int)
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
        UNION ALL
        SELECT 0, 0 WHERE @renamed = 1
        """;

    /// <summary>F183: <see cref="RenamedColumnsSql"/> for tables: a pair of columns says that their tables are one.</summary>
    private const string RenamedTablesSql = TablesOfPairs + RenamedTablesSelect;

    /// <summary><see cref="RenamedTablesSql"/> of a project that is known already: <c>@projectId</c> is a parameter.</summary>
    private const string RenamedTablesOfProjectSql = TablesOfPairsOfProject + RenamedTablesSelect;

    private const string TablesOfPairs = $"""
        {ProjectOfDocument}
        {TablesOfPairsOfProject}
        """;

    private const string TablesOfPairsOfProject = $"""
        {PairsOfDocument}
        DECLARE @tables TABLE (FromId int NOT NULL, ToId int NOT NULL, IsGlobal bit NOT NULL, PRIMARY KEY (FromId, ToId));
        INSERT INTO @tables (FromId, ToId, IsGlobal)
        SELECT cf.TableDefId, ct.TableDefId, MIN(CAST(p.IsGlobal AS int))
          FROM @pair AS p
          JOIN cfg.ColumnDef AS cf ON cf.Id = p.FromId
          JOIN cfg.ColumnDef AS ct ON ct.Id = p.ToId
         GROUP BY cf.TableDefId, ct.TableDefId;
        DECLARE @path TABLE (TemplateId int NOT NULL, SheetCode nvarchar(128) NOT NULL, TableCode nvarchar(128) NOT NULL,
                             PRIMARY KEY (TemplateId, SheetCode, TableCode));
        INSERT INTO @path (TemplateId, SheetCode, TableCode)
        SELECT DISTINCT v.TemplateId, s.Code, t.Code
          FROM (SELECT FromId AS Id FROM @tables UNION SELECT ToId FROM @tables) AS e
          JOIN cfg.TableDef AS t ON t.Id = e.Id
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId;

        """;

    private const string RenamedTablesSelect = """
        SELECT t.Id AS Id, v.Id AS VersionId, v.TemplateId AS TemplateId, CONCAT(s.Code, N'/', t.Code) AS Path, t.Code AS Code,
               0 AS RenamedToId, CAST(0 AS bit) AS IsGlobal
          FROM @path AS p
          JOIN cfg.TemplateVersion AS v ON v.TemplateId = p.TemplateId
          JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id AND s.Code = p.SheetCode
          JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = p.TableCode
        UNION ALL
        SELECT FromId, 0, 0, N'', N'', ToId, IsGlobal FROM @tables
        """;

    /// <summary>
    /// F175: the last input change in each table of a document and month, whatever version the table is of, beside the tables asked for (month <c>-1</c>)
    /// and what <see cref="LineageByMoves"/> needs to know them again. The journal keeps the ids of the version the entry was written on.
    /// </summary>
    private const string InputsBeforeMoveSql = $"""
        {TablesOfPairs}
        SELECT x.*, 0 AS PeriodKey, CAST(NULL AS datetime2) AS ChangedAt FROM ({RenamedTablesSelect}) AS x
        UNION ALL
        SELECT t.Id, s.TemplateVersionId, v.TemplateId, CONCAT(s.Code, N'/', t.Code), t.Code, 0, CAST(0 AS bit), e.PeriodKey, e.ChangedAt
          FROM (SELECT CAST(j.[value] AS int) AS TableDefId, -1 AS PeriodKey, CAST(NULL AS datetime2) AS ChangedAt FROM OPENJSON(@asked) AS j
                UNION ALL
                SELECT i.TableDefId, m.PeriodKey, MAX(i.ChangedAt)
                  FROM OPENJSON(@months) WITH (PeriodKey int '$.p', Since datetime2 '$.s') AS m
                 CROSS APPLY (SELECT cd.TableDefId, c.ChangedAt
                                FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
                               WHERE c.DocumentId = @documentId AND c.PeriodKey = m.PeriodKey AND c.ChangedAt > m.Since
                                 AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                              UNION ALL
                              SELECT rc.TableDefId, rc.ChangedAt
                                FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                               WHERE rc.DocumentId = @documentId AND rc.PeriodKey = m.PeriodKey AND rc.ChangedAt > m.Since
                                 AND rc.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')) AS i
                 GROUP BY i.TableDefId, m.PeriodKey) AS e
          JOIN cfg.TableDef AS t ON t.Id = e.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId;
        """;

    /// <summary>The last input changes of tables that were written before the months moved to the version of these tables. One command.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="months">Months, and since when changes count.</param>
    /// <param name="tableIds">Tables of the version of today.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Month, the table of today and the moment; a doubtful table counts, for a month is rather said to be out of date once too often.</returns>
    internal async Task<List<(int PeriodKey, int TableDefId, DateTime At)>> InputsBeforeMoveAsync(
        long documentId, IEnumerable<(int PeriodKey, DateTime Since)> months, IReadOnlyCollection<int> tableIds, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<MovedInputRow>(
                InputsBeforeMoveSql,
                DocumentParameter(documentId),
                new SqlParameter("@asked", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(tableIds.Distinct()) },
                new SqlParameter("@months", SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(months.Select(
                        m => new { p = m.PeriodKey, s = m.Since.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) })),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var moves = Moves([.. rows.Where(r => r.PeriodKey == 0)
            .Select(r => new RenamedRow(r.Id, r.VersionId, r.TemplateId, r.Path, r.Code, r.RenamedToId, r.IsGlobal))]);
        var entries = rows.Where(r => r.PeriodKey > 0 && r.ChangedAt is not null).ToList();
        var result = new List<(int, int, DateTime)>();
        foreach (var table in rows.Where(r => r.PeriodKey == -1))
        {
            var lineage = moves.Knows(table.Id) ? moves.Of(table.Id) : null;
            var ids = lineage?.Linked.Concat(lineage.Doubtful).ToHashSet();
            result.AddRange(entries
                .Where(e => e.TemplateId == table.TemplateId && e.VersionId != table.VersionId
                            && (ids?.Contains(e.Id) ?? string.Equals(e.Path, table.Path, StringComparison.OrdinalIgnoreCase)))
                .Select(e => (e.PeriodKey, table.Id, DateTime.SpecifyKind(e.ChangedAt!.Value, DateTimeKind.Utc))));
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>Like <see cref="LineageAsync"/>: one command without renames, one more with them.</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> TableLineageAsync(
        IReadOnlyCollection<int> tableIds, long? documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableIds);
        var asked = tableIds.Distinct().ToList();
        if (asked.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<int>>();
        }

        var rows = await db.Database
            .SqlQueryRaw<LineageRow>(TableLineageSql, IdsParameter(asked), DocumentParameter(documentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var renamed = rows.Exists(r => r.SourceId == 0)
            ? await db.Database.SqlQueryRaw<RenamedRow>(RenamedTablesSql, DocumentParameter(documentId)).ToListAsync(ct).ConfigureAwait(false)
            : [];
        return Lineages(asked, rows, Moves(renamed)).ToDictionary(p => p.Key, p => p.Value.Linked);
    }

    private static SqlParameter IdsParameter(IEnumerable<int> ids)
        => new("@ids", SqlDbType.NVarChar, -1) { Value = "[" + string.Join(",", ids.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]" };

    private static SqlParameter DocumentParameter(long? documentId)
        => new("@documentId", SqlDbType.BigInt) { Value = documentId is { } id ? id : DBNull.Value };

    /// <summary>A row of <see cref="LineageSql"/>; the column names are the property names.</summary>
    /// <param name="SourceId">The named column; <c>0</c> - the document has renames.</param>
    /// <param name="LinkedId">The column of the same path in one of the template versions (including itself).</param>
    public sealed record LineageRow(int SourceId, int LinkedId);

    /// <summary>A row of <see cref="RenamedColumnsSql"/>: a column under a path of a pair, or a pair.</summary>
    /// <param name="Id">The column; in a pair the old one.</param>
    /// <param name="VersionId">Its version.</param>
    /// <param name="TemplateId">Template of the version.</param>
    /// <param name="Path">The codes of the sheet, the table and the column.</param>
    /// <param name="Code">Its own code.</param>
    /// <param name="RenamedToId">In a pair the new column; <c>0</c> - this is no pair.</param>
    /// <param name="IsGlobal">An obsolete global pair.</param>
    public sealed record RenamedRow(int Id, int VersionId, int TemplateId, string Path, string Code, int RenamedToId, bool IsGlobal);

    /// <summary>A row of <see cref="InputsBeforeMoveSql"/>: as <see cref="RenamedRow"/>, a table asked for, or the last change in a table.</summary>
    /// <param name="Id">Table.</param>
    /// <param name="VersionId">Its version.</param>
    /// <param name="TemplateId">Template of the version.</param>
    /// <param name="Path">The codes of the sheet and the table.</param>
    /// <param name="Code">Its own code.</param>
    /// <param name="RenamedToId">In a pair the new table.</param>
    /// <param name="IsGlobal">An obsolete global pair.</param>
    /// <param name="PeriodKey">The month of a change; <c>0</c> - a row about renames, <c>-1</c> - a table asked for.</param>
    /// <param name="ChangedAt">The last change.</param>
    public sealed record MovedInputRow(
        int Id, int VersionId, int TemplateId, string Path, string Code, int RenamedToId, bool IsGlobal, int PeriodKey, DateTime? ChangedAt);

    /// <summary>The lineages of columns, and what stands under their codes without being one of them.</summary>
    /// <param name="ByColumn">By the column asked for.</param>
    /// <param name="Codes">The codes of the columns a rename concerns, in all versions.</param>
    /// <param name="Others">Columns of other versions under a code of these, which are not these.</param>
    internal sealed record ColumnLineages(
        IReadOnlyDictionary<int, Lineage> ByColumn, IReadOnlyDictionary<int, string> Codes, IReadOnlyList<int> Others);
}

// src/Ecr.Infrastructure/Persistence/SharedReadChangesReader.Renames.cs
namespace Ecr.Infrastructure.Persistence;

/// <content>
/// F344: what the renames of a project (<c>cfg.ColumnRename</c>) say about a record of an earlier version. A code that a rename names proves nothing: the
/// column may have another code now, and its old one may belong to another column. So such a record follows the pair that leads from its column straight into
/// the version of the question. Where there is none - more than one move, or an old pair that doesn't name its project - nobody can tell, and the answer is
/// unknown. A project without renames pays two looks at the pairs, and only if a record of another version is there.
/// </content>
public sealed partial class SharedReadChangesReader
{
    private const string AnyRename = """
        (EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS rp WHERE rp.ProjectId = @project) OR EXISTS (SELECT 1 FROM cfg.ColumnRename AS rg WHERE rg.IsLegacyGlobal = 1))
        """;

    /// <summary>The pairs that may concern the document, with the paths of both ends.</summary>
    private const string PairPaths = $"""
        (SELECT rp.FromColumnDefId AS F, rp.ToColumnDefId AS T FROM cfg.ColumnRenameProject AS rp WHERE rp.ProjectId = @project
                 UNION ALL
                 SELECT rg.FromColumnDefId, rg.ToColumnDefId FROM cfg.ColumnRename AS rg WHERE rg.IsLegacyGlobal = 1) AS r
         INNER LOOP JOIN cfg.ColumnDef AS fc {ColumnById} ON fc.Id = r.F
         INNER LOOP JOIN cfg.TableDef AS ft {TableById} ON ft.Id = fc.TableDefId
         INNER LOOP JOIN cfg.SheetDef AS fs {SheetById} ON fs.Id = ft.SheetDefId
         INNER LOOP JOIN cfg.ColumnDef AS tc {ColumnById} ON tc.Id = r.T
         INNER LOOP JOIN cfg.TableDef AS tt {TableById} ON tt.Id = tc.TableDefId
         INNER LOOP JOIN cfg.SheetDef AS ts {SheetById} ON ts.Id = tt.SheetDefId
        """;

    /// <summary>The paths of columns that a rename names. HASH where it is joined: worked out once, however many columns are asked.</summary>
    private const string NamedColumns = $"""
        (SELECT DISTINCT e.SheetPath, e.TablePath, e.ColumnPath
                  FROM {PairPaths}
                 CROSS APPLY (VALUES (fs.Code, ft.Code, fc.Code), (ts.Code, tt.Code, tc.Code)) AS e(SheetPath, TablePath, ColumnPath))
        """;

    /// <summary>The paths of tables that a move gave another code, or that took one over.</summary>
    private const string NamedTables = $"""
        (SELECT DISTINCT e.SheetPath, e.TablePath
                  FROM {PairPaths}
                 CROSS APPLY (VALUES (fs.Code, ft.Code), (ts.Code, tt.Code)) AS e(SheetPath, TablePath)
                 WHERE ft.Code <> tt.Code OR fs.Code <> ts.Code)
        """;

    /// <summary>After the columns of <c>@m</c> were found by their codes: those that a rename names follow the pair or become unknown.</summary>
    /// <param name="kind">Kind of the lines.</param>
    private static string FollowRenamesOfColumns(int kind) => $"""
        IF EXISTS (SELECT 1 FROM @m WHERE Kind = {kind} AND ISNULL(IsNow, 0) <> Was) AND {AnyRename}
            BEGIN
                UPDATE m
                   SET IsNow = NULL
                  FROM {NamedColumns} AS x
                 INNER HASH JOIN (SELECT o.Was, d.Code AS ColumnPath, t.Code AS TablePath, s.Code AS SheetPath
                                    FROM @m AS o
                                   INNER LOOP JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = o.Was
                                   INNER LOOP JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
                                   INNER LOOP JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId
                                   WHERE o.Kind = {kind} AND s.TemplateVersionId <> @version) AS c
                       ON c.SheetPath = x.SheetPath AND c.TablePath = x.TablePath AND c.ColumnPath = x.ColumnPath
                 INNER LOOP JOIN @m AS m ON m.Kind = {kind} AND m.Was = c.Was;
                UPDATE m
                   SET IsNow = own.Id
                  FROM @m AS m
                 CROSS APPLY (SELECT CASE WHEN MIN(d.Id) = MAX(d.Id) THEN MIN(d.Id) END AS Id
                                FROM cfg.ColumnRenameProject AS rp
                                JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = rp.ToColumnDefId AND d.IsDeleted = 0
                                JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
                                JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId AND s.TemplateVersionId = @version
                               WHERE rp.FromColumnDefId = m.Was AND rp.ProjectId = @project) AS own
                 WHERE m.Kind = {kind} AND m.IsNow IS NULL AND own.Id IS NOT NULL
                OPTION (LOOP JOIN);
            END
        """;

    /// <summary>The same for the tables of rows (kind 1): a move that renames a table writes a pair for each of its columns.</summary>
    private const string FollowRenamesOfTables = $"""
        IF EXISTS (SELECT 1 FROM @m WHERE Kind = 1 AND ISNULL(IsNow, 0) <> Was) AND {AnyRename}
            BEGIN
                UPDATE m
                   SET IsNow = NULL
                  FROM {NamedTables} AS x
                 INNER HASH JOIN (SELECT o.Was, t.Code AS TablePath, s.Code AS SheetPath
                                    FROM @m AS o
                                   INNER LOOP JOIN cfg.TableDef AS t {TableById} ON t.Id = o.Was
                                   INNER LOOP JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId
                                   WHERE o.Kind = 1 AND s.TemplateVersionId <> @version) AS c
                       ON c.SheetPath = x.SheetPath AND c.TablePath = x.TablePath
                 INNER LOOP JOIN @m AS m ON m.Kind = 1 AND m.Was = c.Was;
                UPDATE m
                   SET IsNow = own.Id
                  FROM @m AS m
                 CROSS APPLY (SELECT CASE WHEN MIN(t.Id) = MAX(t.Id) THEN MIN(t.Id) END AS Id
                                FROM cfg.ColumnDef AS f {ColumnOfTable}
                                JOIN cfg.ColumnRenameProject AS rp ON rp.FromColumnDefId = f.Id AND rp.ProjectId = @project
                                JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = rp.ToColumnDefId
                                JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
                                JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId AND s.TemplateVersionId = @version
                               WHERE f.TableDefId = m.Was) AS own
                 WHERE m.Kind = 1 AND m.IsNow IS NULL AND own.Id IS NOT NULL
                OPTION (LOOP JOIN);
            END
        """;

    /// <summary>
    /// The older columns of the rows of the totals (<c>@older</c>): one that a rename names has the code the pair gives it in the present table of the row,
    /// or is lost, and then its record may be of any total of the row.
    /// </summary>
    private const string FollowRenamesOfTotals = $"""
        IF EXISTS (SELECT 1 FROM @older) AND {AnyRename}
        BEGIN
            UPDATE q
               SET Lost = 1
              FROM {NamedColumns} AS x
             INNER HASH JOIN (SELECT o.TableRowId, o.ColumnDefId, d.Code AS ColumnPath, t.Code AS TablePath, s.Code AS SheetPath
                                FROM @older AS o
                               INNER LOOP JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = o.ColumnDefId
                               INNER LOOP JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
                               INNER LOOP JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId
                               WHERE NOT EXISTS (SELECT 1 FROM @total AS w JOIN cfg.ColumnDef AS n {ColumnById} ON n.Id = w.ColumnDefId
                                                  WHERE w.TableRowId = o.TableRowId AND n.TableDefId = d.TableDefId)) AS c
                   ON c.SheetPath = x.SheetPath AND c.TablePath = x.TablePath AND c.ColumnPath = x.ColumnPath
             INNER LOOP JOIN @older AS q ON q.TableRowId = c.TableRowId AND q.ColumnDefId = c.ColumnDefId;
            UPDATE q
               SET Code = own.Code, Lost = 0
              FROM @older AS q
             CROSS APPLY (SELECT CASE WHEN MIN(d.Id) = MAX(d.Id) THEN MIN(d.Code) END AS Code
                            FROM cfg.ColumnRenameProject AS rp
                            JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = rp.ToColumnDefId AND d.IsDeleted = 0
                           WHERE rp.FromColumnDefId = q.ColumnDefId AND rp.ProjectId = @project
                             AND EXISTS (SELECT 1 FROM @total AS w JOIN cfg.ColumnDef AS n {ColumnById} ON n.Id = w.ColumnDefId
                                          WHERE w.TableRowId = q.TableRowId AND n.TableDefId = d.TableDefId)) AS own
             WHERE q.Lost = 1 AND own.Code IS NOT NULL
            OPTION (LOOP JOIN);
        END
        """;
}

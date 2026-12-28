// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.MonthCopies.cs
using Ecr.Domain.Enums;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The part of a source fingerprint that covers the numbers of a month kept outside the instance of that month. In a yearly layout with
/// a column per month the source reader (<see cref="SourceDocumentCompositionReader.OwnerFirst"/>) takes March from the instance of March
/// and, where that has no number, from another one: a year that was moved as one document has all its months in the first instance. The
/// fingerprint of March covered only the instance of March, so a change of such a number woke nobody (H04). With a page for each month the
/// pages have all month columns too: March is read from its own page and, where that has no number, from the first other one that has
/// (F104, F217). The same goes for the results of the calculation of January for March.
/// </summary>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>Marker of this part; it is always the last one.</summary>
    internal const string MonthCopiesMarker = "|N:";

    /// <summary>The part as it was before F104: only the first instance of the year, another hash.</summary>
    private const string FormerMonthCopiesMarker = "|M:";

    /// <summary>
    /// The pages of the year whose numbers count, by table: every page, of a yearly layout only the first instance of the table. One seek for a
    /// page of a document, not one for each of its tables.
    /// </summary>
    private static readonly string Pages = string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"""
        SELECT f.D, f.Y, f.T, f.Routed, f.PeriodKey, f.Id
          FROM (SELECT y.D, y.Y, mt.T, mt.Routed, a.PeriodKey, a.Id, MIN(a.PeriodKey) OVER (PARTITION BY y.D, y.Y, mt.T) AS FirstKey
                  FROM ({AskedYears}) AS y
                 INNER LOOP JOIN doc.Document AS d ON d.Id = y.D
                 INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                 CROSS JOIN {MonthNumbers} AS every (N)
                 INNER LOOP JOIN doc.TableInstance AS a WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                       ON a.PeriodKey = y.Y * 100 + every.N AND a.DocumentId = y.D AND a.SheetCopyId IS NULL
                 INNER HASH JOIN
                       (SELECT t.D, t.T, CASE WHEN EXISTS ({YearLayoutTable}) THEN 1 ELSE 0 END AS Routed FROM t WHERE EXISTS ({MonthColumnsTable})) AS mt
                       ON mt.D = a.DocumentId AND mt.T = a.TableDefId) AS f
         WHERE f.Routed = 0 OR f.PeriodKey = f.FirstKey
        """);

    /// <summary>
    /// Follows <see cref="SourceFingerprintSql"/> as one more part of the same statement: one row for each asked period of a source with
    /// month columns in a monthly project, without such numbers too, so that a state without the part is known to be an older one.
    /// </summary>
    /// <remarks>
    /// With a page for each month every page of the year is read, and only its numbers of other months count. In a yearly layout only the first
    /// instance is: that is where the numbers of a moved year are, and the grid writes each month to its own instance. There a number counts only
    /// while the month itself has none for the same row and column, and the results are left out: each month calculates its own.
    /// One hash for each number and one sum: the sum of a month does not depend on the order, and its text says the page (a result: with a
    /// minus), the row and the column, so numbers that change places show.
    /// The price (F244, F253): the rows and the numbers of a page are two ranges of their keys, merged as they are read, so nothing of them is kept in
    /// memory; a page whose rows are scattered (as in <see cref="SourceTokenSql"/>) is read row by row. The results come last in every hash join of their part.
    /// The <c>TOP</c> of the page's numbers cuts nothing: without it the server may join the month columns to the pages first and read each page once for
    /// every asked month (twelve pages of 100 rows: 132 reads of a page, 2,675 pages in all, instead of 12 and some 500).
    /// <c>ISNULL</c> has each hash calculated once: SUM of a value that may be null counts its nulls too and calculated it twice.
    /// The hints: <c>HASH GROUP</c>, since the server expects a few numbers and would sort all of them; <c>NO_PERFORMANCE_SPOOL</c>, or it writes all
    /// numbers to a work table; <c>DISABLE_OPTIMIZED_NESTED_LOOP</c>: no sort of the results before they are looked up; <c>MAX_GRANT_PERCENT</c>:
    /// an estimate far too high asked for up to 625 MB on a full edition, the joins need 10. <c>MAXDOP 1</c>: each thread takes that least again;
    /// <see cref="RecalcQueryHintInterceptor"/> leaves alone a statement that has hints of its own. All of them exist from SQL Server 2016 SP1 on.
    /// </remarks>
    internal static readonly string MonthCopiesSql = string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"""
        UNION ALL
        SELECT s.D, s.P, CONCAT(N'{MonthCopiesMarker}', ISNULL(m.Cnt, 0), N':', m.H)
          FROM s
          JOIN (SELECT DISTINCT y.D, y.Y
                  FROM ({AskedYears}) AS y
                  JOIN doc.Document AS d ON d.Id = y.D
                  JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                 WHERE EXISTS (SELECT 1 FROM t WHERE t.D = y.D AND EXISTS ({MonthColumnsTable}))) AS routed
               ON routed.D = s.D AND routed.Y = s.P / 100
          LEFT HASH JOIN
               (SELECT x.D, x.Y, x.MonthNumber, COUNT_BIG(*) AS Cnt,
                       SUM(ISNULL(CAST(CAST(SUBSTRING(HASHBYTES('SHA2_256', CAST(x.Page AS binary(4)) + CAST(x.ColumnDefId AS binary(4))
                                                                     + CAST(x.Number AS binary(20)) + CAST(x.RowKey AS varbinary(400))), 1, 8)
                                     AS bigint) AS decimal(38, 0)), 0)) AS H
                  FROM (SELECT v.D, v.Y, v.PeriodKey AS Page, v.RowKey, v.ColumnDefId, v.MonthNumber, v.ValueNumeric AS Number
                          FROM (SELECT o.D, o.Y, o.T, o.Routed, o.PeriodKey, o.RowKey, o.ColumnDefId, o.ValueNumeric, cd.MonthNumber
                                  FROM ({AskedColumns}) AS cd
                                 INNER HASH JOIN
                                       (SELECT TOP (9223372036854775807) pg.D, pg.Y, pg.T, pg.Routed, pg.PeriodKey, n.RowKey, n.ColumnDefId, n.ValueNumeric
                                          FROM ({Pages}) AS pg
                                         CROSS APPLY (SELECT COUNT_BIG(*) AS N, MIN(l.Id) AS Lo, MAX(l.Id) AS Hi
                                                        FROM doc.TableRow AS l WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                                                       WHERE l.PeriodKey = pg.PeriodKey AND l.TableInstanceId = pg.Id AND l.IsDeleted = 0) AS b
                                         CROSS APPLY (SELECT r.RowKey, c.ColumnDefId, c.ValueNumeric
                                                        FROM doc.TableRow AS r WITH (FORCESEEK (PK_TableRow (PeriodKey, Id)))
                                                       INNER MERGE JOIN doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                                                             ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                                                       WHERE r.PeriodKey = pg.PeriodKey AND r.Id >= b.Lo AND r.Id <= b.Hi AND r.TableInstanceId = pg.Id AND r.IsDeleted = 0
                                                         AND c.PeriodKey = pg.PeriodKey AND c.TableRowId >= b.Lo AND c.TableRowId <= b.Hi
                                                         AND c.ValueNumeric IS NOT NULL AND c.IsEmpty = 0 AND b.Hi - b.Lo < b.N * 8
                                                      UNION ALL
                                                      SELECT r.RowKey, c.ColumnDefId, c.ValueNumeric
                                                        FROM doc.TableRow AS r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                                                       INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                                                             ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ValueNumeric IS NOT NULL AND c.IsEmpty = 0
                                                       WHERE r.PeriodKey = pg.PeriodKey AND r.TableInstanceId = pg.Id AND r.IsDeleted = 0 AND b.Hi - b.Lo >= b.N * 8) AS n) AS o
                                       ON o.ColumnDefId = cd.Id AND cd.MonthNumber <> o.PeriodKey % 100) AS v
                         -- CASE, not OR: the numbers of a page for each month pass by without a look at the rest.
                         WHERE 1 = CASE WHEN v.Routed = 0 THEN 1
                                        WHEN EXISTS (SELECT 1
                                             FROM doc.TableInstance AS oi WITH (FORCESEEK)
                                            INNER LOOP JOIN doc.TableRow AS o WITH (FORCESEEK)
                                                  ON o.PeriodKey = oi.PeriodKey AND o.TableInstanceId = oi.Id AND o.RowKey = v.RowKey AND o.IsDeleted = 0
                                            INNER LOOP JOIN doc.CellValue AS oc WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId, ColumnDefId)))
                                                  ON oc.PeriodKey = o.PeriodKey AND oc.TableRowId = o.Id AND oc.ColumnDefId = v.ColumnDefId
                                            WHERE oi.PeriodKey = v.Y * 100 + v.MonthNumber AND oi.DocumentId = v.D AND oi.TableDefId = v.T
                                              AND oi.SheetCopyId IS NULL AND oc.ValueNumeric IS NOT NULL AND oc.IsEmpty = 0) THEN 0
                                        ELSE 1 END
                        UNION ALL
                        SELECT res.D, res.Y, -res.PeriodKey, res.SourceRowKey, cd.Id, cd.MonthNumber, res.[Value]
                          FROM ({AskedColumns}) AS cd
                         INNER HASH JOIN
                               ((SELECT def.TableDefId, def.RowKey
                                  FROM ({AskedTables}) AS mt
                                 INNER LOOP JOIN cfg.RowDef AS def WITH (FORCESEEK) ON def.TableDefId = mt.T
                                 WHERE def.IsDeleted = 0 AND def.CalculationRole <> 0) AS rd
                         INNER HASH JOIN
                               (({Pages}) AS pg
                         INNER HASH JOIN
                               (SELECT y.D, y.Y, own.PeriodKey, own.TableInstanceId, own.SourceRowKey, own.OutputCode, own.[Value]
                                  FROM ({AskedYears}) AS y
                                 INNER LOOP JOIN doc.Document AS d ON d.Id = y.D
                                 INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                                 CROSS JOIN {MonthNumbers} AS n (N)
                                 CROSS APPLY (SELECT mine.PeriodKey, mine.Id
                                                FROM calc.CalculationRun AS mine WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                               WHERE mine.Status = N'Current' AND mine.ProjectId = d.ProjectId AND mine.PeriodKey = y.Y * 100 + n.N AND mine.DocumentId = y.D
                                              UNION ALL
                                              SELECT whole.PeriodKey, whole.Id
                                                FROM calc.CalculationRun AS whole WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                               WHERE whole.Status = N'Current' AND whole.ProjectId = d.ProjectId AND whole.PeriodKey = y.Y * 100 + n.N AND whole.DocumentId IS NULL
                                                 AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                                                  WHERE own.Status = N'Current' AND own.ProjectId = d.ProjectId AND own.PeriodKey = y.Y * 100 + n.N
                                                                    AND own.DocumentId = y.D)) AS cr
                                 INNER LOOP JOIN calc.CalculationResult AS own WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                                       ON own.PeriodKey = cr.PeriodKey AND own.DocumentId = y.D AND own.CalculationRunId = cr.Id) AS res
                               ON pg.PeriodKey = res.PeriodKey AND pg.Id = res.TableInstanceId AND pg.D = res.D AND pg.Routed = 0)
                               ON rd.TableDefId = pg.T AND rd.RowKey = res.SourceRowKey)
                               ON cd.TableDefId = pg.T AND cd.Code = res.OutputCode AND cd.MonthNumber <> res.PeriodKey % 100) AS x
                 GROUP BY x.D, x.Y, x.MonthNumber) AS m
               ON m.D = s.D AND m.Y = s.P / 100 AND m.MonthNumber = s.P % 100
        OPTION (HASH GROUP, MAXDOP 1, NO_PERFORMANCE_SPOOL, MAX_GRANT_PERCENT = 1, USE HINT ('DISABLE_OPTIMIZED_NESTED_LOOP'))
        """);

    /// <summary>The whole statement of the fingerprints. Stands after <see cref="MonthCopiesSql"/>: fields are set in the order of the file.</summary>
    private static readonly string FingerprintsSql = SourceFingerprintSql + "\n" + MonthCopiesSql;

    /// <summary>The sources with the years of their asked months, each once. A row number, not DISTINCT: under HASH GROUP that is one hash more, a megabyte.</summary>
    private const string AskedYears =
        "SELECT f.D, f.Y FROM (SELECT s.D, s.P / 100 AS Y, ROW_NUMBER() OVER (PARTITION BY s.D, s.P / 100 ORDER BY s.P) AS N FROM s) AS f WHERE f.N = 1";

    /// <summary>The asked tables, each once; the same way as <see cref="AskedYears"/>.</summary>
    private const string AskedTables =
        "SELECT f.T FROM (SELECT t.T, ROW_NUMBER() OVER (PARTITION BY t.T ORDER BY t.D) AS N FROM t) AS f WHERE f.N = 1";

    /// <summary>The month columns of the asked tables, of the asked months only: no other number is kept or hashed.</summary>
    private const string AskedColumns =
        $"""
        SELECT mc.Id, mc.TableDefId, mc.Code, mc.MonthNumber
          FROM ({AskedTables}) AS mt
         INNER LOOP JOIN cfg.ColumnDef AS mc WITH (FORCESEEK) ON mc.TableDefId = mt.T
         WHERE mc.IsMonthColumn = 1 AND mc.IsDeleted = 0 AND mc.MonthNumber IN (SELECT s.P % 100 FROM s)
        """;

    /// <summary>The months of a year.</summary>
    private const string MonthNumbers = "(VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12))";

    /// <summary>Whether table <c>t.T</c> has month columns.</summary>
    private const string MonthColumnsTable =
        """
        SELECT 1
          FROM cfg.ColumnDef AS mc WITH (FORCESEEK)
         WHERE mc.TableDefId = t.T AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0 AND mc.MonthNumber IS NOT NULL
        """;

    /// <summary>Whether table <c>t.T</c> belongs to a template version with a yearly layout.</summary>
    private const string YearLayoutTable =
        """
        SELECT 1
          FROM cfg.TableDef AS td WITH (FORCESEEK)
         INNER LOOP JOIN cfg.SheetDef AS sd WITH (FORCESEEK) ON sd.Id = td.SheetDefId
         INNER LOOP JOIN cfg.TemplateVersion AS tv WITH (FORCESEEK) ON tv.Id = sd.TemplateVersionId AND tv.Layout = 1 -- YearWithMonthColumns
         WHERE td.Id = t.T
        """;

    /// <summary>
    /// Whether a recorded state is the present one. A state recorded before the part of the month copies existed, or with the former one, is compared without
    /// it: nothing tells what those numbers were, and an approved month must not be marked because of an update of the program.
    /// </summary>
    /// <param name="was">The recorded state.</param>
    /// <param name="now">The state now.</param>
    internal static bool SameState(string was, string now)
    {
        ArgumentNullException.ThrowIfNull(was);
        ArgumentNullException.ThrowIfNull(now);

        return was.Contains(MonthCopiesMarker, StringComparison.Ordinal)
            ? string.Equals(was, now, StringComparison.Ordinal)
            : Without(was).SequenceEqual(Without(now));

        static ReadOnlySpan<char> Without(string state)
        {
            var part = state.IndexOf(MonthCopiesMarker, StringComparison.Ordinal);
            part = part < 0 ? state.IndexOf(FormerMonthCopiesMarker, StringComparison.Ordinal) : part;
            return part < 0 ? state : state.AsSpan(0, part);
        }
    }
}

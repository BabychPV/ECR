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
    /// Follows <see cref="SourceFingerprintSql"/> as one more part of the same statement: one row for each asked period of a source with
    /// month columns in a monthly project, without such numbers too, so that a state without the part is known to be an older one.
    /// </summary>
    /// <remarks>
    /// With a page for each month every page of the year is read, and only its numbers of other months count. In a yearly layout only the first
    /// instance is: that is where the numbers of a moved year are, and the grid writes each month to its own instance. There a number counts only
    /// while the month itself has none for the same row and column, and the results are left out: each month calculates its own.
    /// One hash for each number and one sum: the sum of a month does not depend on the order, and its text says the page (a result: with a
    /// minus), the row and the column, so numbers that change places show.
    /// </remarks>
    internal static readonly string MonthCopiesSql = string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"""
        UNION ALL
        SELECT s.D, s.P, CONCAT(N'{MonthCopiesMarker}', ISNULL(m.Cnt, 0), N':', m.H)
          FROM s
          JOIN (SELECT DISTINCT y.D, y.Y
                  FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                  JOIN doc.Document AS d ON d.Id = y.D
                  JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                 WHERE EXISTS (SELECT 1 FROM t WHERE t.D = y.D AND EXISTS ({MonthColumnsTable}))) AS routed
               ON routed.D = s.D AND routed.Y = s.P / 100
          LEFT HASH JOIN
               (SELECT x.D, x.Y, x.MonthNumber, COUNT_BIG(*) AS Cnt,
                       SUM(CAST(CAST(SUBSTRING(HASHBYTES('SHA2_256', CAST(x.Page AS binary(4)) + CAST(x.ColumnDefId AS binary(4))
                                                                     + CAST(x.Number AS binary(20)) + CAST(x.RowKey AS varbinary(400))), 1, 8)
                                     AS bigint) AS decimal(38, 0))) AS H
                  FROM (SELECT v.D, v.Y, v.PeriodKey AS Page, v.RowKey, v.ColumnDefId, cd.MonthNumber, v.ValueNumeric AS Number
                          FROM (SELECT mc.Id, mc.MonthNumber
                                  FROM (SELECT DISTINCT t.T FROM t) AS mt
                                 INNER LOOP JOIN cfg.ColumnDef AS mc WITH (FORCESEEK) ON mc.TableDefId = mt.T
                                 WHERE mc.IsMonthColumn = 1 AND mc.IsDeleted = 0 AND mc.MonthNumber IS NOT NULL) AS cd
                         INNER HASH JOIN
                               (SELECT y.D, y.Y, t.T, l.Routed, a.PeriodKey, r.RowKey, c.ColumnDefId, c.ValueNumeric
                                  FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                                 INNER LOOP JOIN doc.Document AS d ON d.Id = y.D
                                 INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                                 INNER LOOP JOIN t ON t.D = y.D AND EXISTS ({MonthColumnsTable})
                                 CROSS APPLY (SELECT CASE WHEN EXISTS ({YearLayoutTable}) THEN 1 ELSE 0 END AS Routed) AS l
                                 CROSS APPLY (SELECT every.N FROM {MonthNumbers} AS every (N) WHERE l.Routed = 0
                                              UNION ALL
                                              SELECT one.N
                                                FROM (SELECT TOP (1) e.PeriodKey % 100 AS N
                                                        FROM doc.TableInstance AS e WITH (FORCESEEK (UQ_TableInstance (PeriodKey)))
                                                       WHERE l.Routed = 1 AND e.PeriodKey BETWEEN y.Y * 100 + 1 AND y.Y * 100 + 12
                                                         AND e.DocumentId = y.D AND e.TableDefId = t.T AND e.SheetCopyId IS NULL
                                                       ORDER BY e.PeriodKey) AS one) AS n
                                 INNER LOOP JOIN doc.TableInstance AS a WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                                       ON a.PeriodKey = y.Y * 100 + n.N AND a.DocumentId = y.D AND a.TableDefId = t.T AND a.SheetCopyId IS NULL
                                 INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                                       ON r.PeriodKey = a.PeriodKey AND r.TableInstanceId = a.Id AND r.IsDeleted = 0
                                 INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                                       ON c.PeriodKey = a.PeriodKey AND c.TableRowId = r.Id AND c.ValueNumeric IS NOT NULL AND c.IsEmpty = 0) AS v
                               ON v.ColumnDefId = cd.Id AND cd.MonthNumber <> v.PeriodKey % 100
                         WHERE v.Routed = 0
                            OR NOT EXISTS (SELECT 1
                                             FROM doc.TableInstance AS oi WITH (FORCESEEK)
                                            INNER LOOP JOIN doc.TableRow AS o WITH (FORCESEEK)
                                                  ON o.PeriodKey = oi.PeriodKey AND o.TableInstanceId = oi.Id AND o.RowKey = v.RowKey AND o.IsDeleted = 0
                                            INNER LOOP JOIN doc.CellValue AS oc WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId, ColumnDefId)))
                                                  ON oc.PeriodKey = o.PeriodKey AND oc.TableRowId = o.Id AND oc.ColumnDefId = v.ColumnDefId
                                            WHERE oi.PeriodKey = v.Y * 100 + cd.MonthNumber AND oi.DocumentId = v.D AND oi.TableDefId = v.T
                                              AND oi.SheetCopyId IS NULL AND oc.ValueNumeric IS NOT NULL AND oc.IsEmpty = 0)
                        UNION ALL
                        SELECT y.D, y.Y, -res.PeriodKey, res.SourceRowKey, cd.Id, cd.MonthNumber, res.[Value]
                          FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                         INNER LOOP JOIN doc.Document AS d ON d.Id = y.D
                         INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                         CROSS JOIN {MonthNumbers} AS n (N)
                         INNER LOOP JOIN calc.CalculationRun AS cr WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                               ON cr.Status = N'Current' AND cr.ProjectId = d.ProjectId AND cr.PeriodKey = y.Y * 100 + n.N
                              AND (cr.DocumentId = y.D
                                   OR (cr.DocumentId IS NULL
                                       AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                                        WHERE own.Status = N'Current' AND own.ProjectId = d.ProjectId AND own.PeriodKey = y.Y * 100 + n.N
                                                          AND own.DocumentId = y.D)))
                         INNER LOOP JOIN calc.CalculationResult AS res WITH (FORCESEEK (IX_CalculationResult_DocRun (PeriodKey, DocumentId, CalculationRunId)))
                               ON res.PeriodKey = cr.PeriodKey AND res.DocumentId = y.D AND res.CalculationRunId = cr.Id
                         INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))
                               ON i.PeriodKey = res.PeriodKey AND i.Id = res.TableInstanceId AND i.DocumentId = y.D AND i.SheetCopyId IS NULL
                         INNER LOOP JOIN t ON t.D = y.D AND t.T = i.TableDefId AND NOT EXISTS ({YearLayoutTable})
                         INNER LOOP JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef (TableDefId, Code)))
                               ON cd.TableDefId = t.T AND cd.Code = res.OutputCode AND cd.IsMonthColumn = 1 AND cd.IsDeleted = 0 AND cd.MonthNumber <> n.N
                         INNER LOOP JOIN cfg.RowDef AS rd WITH (FORCESEEK (UQ_RowDef (TableDefId, RowKey)))
                               ON rd.TableDefId = t.T AND rd.RowKey = res.SourceRowKey AND rd.IsDeleted = 0 AND rd.CalculationRole <> 0) AS x
                 GROUP BY x.D, x.Y, x.MonthNumber) AS m
               ON m.D = s.D AND m.Y = s.P / 100 AND m.MonthNumber = s.P % 100
        """);

    /// <summary>The whole statement of the fingerprints. Stands after <see cref="MonthCopiesSql"/>: fields are set in the order of the file.</summary>
    private static readonly string FingerprintsSql = SourceFingerprintSql + "\n" + MonthCopiesSql;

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

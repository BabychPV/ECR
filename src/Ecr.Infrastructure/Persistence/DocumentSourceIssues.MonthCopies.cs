// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.MonthCopies.cs
using Ecr.Domain.Enums;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The part of a source fingerprint that covers the numbers of a month kept outside the instance of that month. In a yearly layout with
/// a column per month the source reader (<see cref="SourceDocumentCompositionReader.OwnerFirst"/>) takes March from the instance of March
/// and, where that has no number, from another one: a year that was moved as one document has all its months in the first instance. The
/// fingerprint of March covered only the instance of March, so a change of such a number woke nobody (H04). With a page for each month the
/// pages have all month columns too, and the reader takes the first number it finds, so January's may be the one of March as well (F104).
/// </summary>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>Marker of this part; it is always the last one.</summary>
    internal const string MonthCopiesMarker = "|M:";

    /// <summary>
    /// Follows <see cref="SourceFingerprintSql"/> as one more part of the same statement: one row for each asked period of a source with
    /// month columns in a monthly project, without such numbers too, so that a state without the part is known to be an older one.
    /// </summary>
    /// <remarks>
    /// Read are the cells of the first instance of the year only: that is where the numbers of a moved year are, and the grid writes
    /// each month to its own instance. In a yearly layout a number counts only while the month itself has none for the same row and column.
    /// </remarks>
    internal static readonly string MonthCopiesSql = string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"""
        UNION ALL
        SELECT s.D, s.P, CONCAT(N'{MonthCopiesMarker}', ISNULL(m.Cnt, 0), N':', m.A, N':', m.B)
          FROM s
          JOIN (SELECT DISTINCT y.D, y.Y
                  FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                  JOIN doc.Document AS d ON d.Id = y.D
                  JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                 WHERE EXISTS (SELECT 1 FROM t WHERE t.D = y.D AND EXISTS ({MonthColumnsTable}))) AS routed
               ON routed.D = s.D AND routed.Y = s.P / 100
          LEFT HASH JOIN
               (SELECT x.D, x.Y, x.MonthNumber, COUNT_BIG(*) AS Cnt,
                       SUM(CAST(CAST(SUBSTRING(h.H, 1, 8) AS bigint) AS decimal(38, 0))) AS A,
                       SUM(CAST(CAST(SUBSTRING(h.H, 9, 8) AS bigint) AS decimal(38, 0))) AS B
                  FROM (SELECT y.D, y.Y, t.T, r.RowKey, c.ColumnDefId, cd.MonthNumber, c.ValueNumeric
                          FROM (SELECT DISTINCT s.D, s.P / 100 AS Y FROM s) AS y
                         INNER LOOP JOIN doc.Document AS d ON d.Id = y.D
                         INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = {(byte)PeriodKind.Monthly}
                         INNER LOOP JOIN t ON t.D = y.D AND EXISTS ({MonthColumnsTable})
                         CROSS APPLY (SELECT CASE WHEN EXISTS ({YearLayoutTable}) THEN 1 ELSE 0 END AS Routed) AS l
                         CROSS APPLY (SELECT TOP (1) i.PeriodKey, i.Id
                                        FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS n (N)
                                       INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                                             ON i.PeriodKey = y.Y * 100 + n.N AND i.DocumentId = y.D AND i.TableDefId = t.T
                                       WHERE i.SheetCopyId IS NULL
                                       ORDER BY n.N) AS a
                         INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK, INDEX (IX_TableRow_Live))
                               ON r.PeriodKey = a.PeriodKey AND r.TableInstanceId = a.Id AND r.IsDeleted = 0
                         INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                               ON c.PeriodKey = a.PeriodKey AND c.TableRowId = r.Id AND c.ValueNumeric IS NOT NULL AND c.IsEmpty = 0
                         INNER LOOP JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId AND cd.IsMonthColumn = 1 AND cd.IsDeleted = 0
                                                            AND cd.MonthNumber <> a.PeriodKey % 100
                         WHERE NOT EXISTS (SELECT 1
                                             FROM doc.TableInstance AS oi WITH (FORCESEEK)
                                            INNER LOOP JOIN doc.TableRow AS o WITH (FORCESEEK)
                                                  ON o.PeriodKey = oi.PeriodKey AND o.TableInstanceId = oi.Id AND o.RowKey = r.RowKey AND o.IsDeleted = 0
                                            INNER LOOP JOIN doc.CellValue AS oc WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId, ColumnDefId)))
                                                  ON oc.PeriodKey = o.PeriodKey AND oc.TableRowId = o.Id AND oc.ColumnDefId = c.ColumnDefId
                                            WHERE oi.PeriodKey = y.Y * 100 + cd.MonthNumber AND oi.DocumentId = y.D AND oi.TableDefId = t.T
                                              AND l.Routed = 1 AND oi.SheetCopyId IS NULL AND oc.ValueNumeric IS NOT NULL AND oc.IsEmpty = 0)) AS x
                 CROSS APPLY (SELECT HASHBYTES('SHA2_256', CONCAT(x.T, N'|', x.RowKey, N'|', x.ColumnDefId, N'|',
                                                                  CONVERT(nvarchar(80), x.ValueNumeric))) AS H) AS h
                 GROUP BY x.D, x.Y, x.MonthNumber) AS m
               ON m.D = s.D AND m.Y = s.P / 100 AND m.MonthNumber = s.P % 100
        """);

    /// <summary>The whole statement of the fingerprints. Stands after <see cref="MonthCopiesSql"/>: fields are set in the order of the file.</summary>
    private static readonly string FingerprintsSql = SourceFingerprintSql + "\n" + MonthCopiesSql;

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
    /// Whether a recorded state is the present one. A state recorded before the part of the month copies existed is compared without
    /// it: nothing tells what those numbers were, and an approved month must not be marked because of an update of the program.
    /// </summary>
    /// <param name="was">The recorded state.</param>
    /// <param name="now">The state now.</param>
    internal static bool SameState(string was, string now)
    {
        ArgumentNullException.ThrowIfNull(was);
        ArgumentNullException.ThrowIfNull(now);

        var part = was.Contains(MonthCopiesMarker, StringComparison.Ordinal) ? -1 : now.IndexOf(MonthCopiesMarker, StringComparison.Ordinal);
        return part < 0 ? string.Equals(was, now, StringComparison.Ordinal) : was.AsSpan().SequenceEqual(now.AsSpan(0, part));
    }
}

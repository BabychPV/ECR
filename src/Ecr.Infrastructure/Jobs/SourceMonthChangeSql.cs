// src/Ecr.Infrastructure/Jobs/SourceMonthChangeSql.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The statement <c>ecr:source-month-change</c> of the year press: which months of a consumer have to be calculated because a source
/// document changed after the last run of the month.
/// </summary>
/// <remarks>
/// <para>
/// A row asks about month <c>P</c> of the consumer: did source document <c>D</c> change since <c>Since</c>. The kind is in <c>K</c>
/// (<c>Covering</c>): a period - changes, current runs and approvals of that period; <c>null</c> (-1) - of any period; 0 - only added or
/// deleted rows and the columns without a month of the year anchor <c>A</c>; -2 - as 0, numbers written by a recalculation included.
/// </para>
/// <para>
/// The kinds are separate parts, so each one seeks by its own key. The changes of the anchor are read once per document and kind, not once
/// per month: they are folded to the last change of each column, then of each table, and only then a table is asked for a month column. As
/// one condition with <c>OR</c> all columns of a table without months were read for every change and every month (160,000 pages for 66
/// changes). The rows go as one JSON parameter: the text, and so the plan, is the same for any number of them.
/// </para>
/// <para>
/// ⚠ Every table is asked by a seek and the journals by the index of the document. The server took a small table, or one that had grown since
/// its last statistics, for cheaper to read whole, and then did so for each asked month: the price followed the records of other documents.
/// </para>
/// <para>
/// The journal of rows is read once per document too. Asked for each month, it cost a seek in every partition of the journal for each of
/// them: 12 months read 356 pages with one record of another document, 828 with 100,000. The hash join keeps that order.
/// So it does for the changes of the anchor: with the older cardinality estimation the server put the question about the month columns
/// behind the join with the months, and the columns of the table were read for each of them (12 months: 1,403 pages, now 504).
/// </para>
/// </remarks>
internal static class SourceMonthChangeSql
{
    /// <summary>The statement for the given rows; its result is the months, each once.</summary>
    /// <param name="rows">What is asked.</param>
    internal static FormattableString For(IReadOnlyCollection<(int P, DateTime Since, long Document, int? Covering, int? Anchor)> rows)
    {
        // The time as text without a zone: all of them are UTC, as the columns are.
        var asked = JsonSerializer.Serialize(rows.Select(r => new
        {
            r.P,
            Since = r.Since.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
            D = r.Document,
            K = r.Covering ?? -1,
            A = r.Anchor ?? -1,
        }));
        const string Sql = """
            /* ecr:source-month-change */
            SELECT m.P AS Value
              FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
              JOIN doc.Document AS sd ON sd.Id = m.D
             WHERE m.K NOT IN (0, -1, -2)
               AND EXISTS (SELECT 1 FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                            WHERE c.DocumentId = m.D AND c.PeriodKey = m.K AND c.ChangedAt >= m.Since AND c.Origin NOT IN ({0}, {1}, {2})
                           UNION ALL
                           SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                            WHERE r.ProjectId = sd.ProjectId AND r.PeriodKey = m.K AND r.DocumentId = m.D
                              AND r.Status = N'Current' AND COALESCE(r.FinishedAt, r.StartedAt) >= m.Since
                           UNION ALL
                           SELECT 1 FROM wf.ApprovalEvent AS e WITH (FORCESEEK)
                            WHERE e.DocumentId = m.D AND e.PeriodKey = m.K AND e.At >= m.Since AND e.Action <> {4})
            UNION
            SELECT m.P
              FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
              JOIN doc.Document AS sd ON sd.Id = m.D
             WHERE m.K = -1
               AND EXISTS (SELECT 1 FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId)))
                            WHERE c.DocumentId = m.D AND c.ChangedAt >= m.Since AND c.Origin NOT IN ({0}, {1}, {2})
                           UNION ALL
                           SELECT 1 FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId)))
                            WHERE r.ProjectId = sd.ProjectId AND r.DocumentId = m.D
                              AND r.Status = N'Current' AND COALESCE(r.FinishedAt, r.StartedAt) >= m.Since
                           UNION ALL
                           SELECT 1 FROM wf.ApprovalEvent AS e WITH (FORCESEEK) WHERE e.DocumentId = m.D AND e.At >= m.Since AND e.Action <> {4})
            UNION
            SELECT m.P
              FROM (SELECT g.D, l.LastAt
                      FROM (SELECT v.D, MIN(v.Since) AS Since
                              FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS v
                              JOIN doc.Document AS sd ON sd.Id = v.D
                             WHERE v.K IN (0, -2)
                             GROUP BY v.D) AS g
                     CROSS APPLY (SELECT MAX(rc.ChangedAt) AS LastAt
                                    FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId)))
                                   WHERE rc.DocumentId = g.D AND rc.ChangedAt >= g.Since) AS l) AS x
             INNER HASH JOIN OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
                ON m.D = x.D AND m.K IN (0, -2) AND x.LastAt >= m.Since
            UNION
            SELECT m.P
              FROM (SELECT g.D, g.K, g.A, t.LastAt
                      FROM (SELECT v.D, v.K, v.A, MIN(v.Since) AS Since
                              FROM OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS v
                              JOIN doc.Document AS sd ON sd.Id = v.D
                             WHERE v.K IN (0, -2)
                             GROUP BY v.D, v.K, v.A) AS g
                     CROSS APPLY (SELECT cd.TableDefId, MAX(c.LastAt) AS LastAt
                                    FROM (SELECT a.ColumnDefId, MAX(a.ChangedAt) AS LastAt
                                            FROM aud.CellChange AS a WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                           WHERE a.DocumentId = g.D AND a.PeriodKey = g.A AND a.ChangedAt >= g.Since
                                             AND a.Origin NOT IN ({1}, {2}) AND (g.K = -2 OR a.Origin <> {0})
                                           GROUP BY a.ColumnDefId) AS c
                                    JOIN cfg.ColumnDef AS cd WITH (FORCESEEK) ON cd.Id = c.ColumnDefId
                                   WHERE cd.IsMonthColumn = 0
                                   GROUP BY cd.TableDefId) AS t
                     WHERE EXISTS (SELECT 1 FROM cfg.ColumnDef AS mc WITH (FORCESEEK)
                                    WHERE mc.TableDefId = t.TableDefId AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0)) AS x
             INNER HASH JOIN OPENJSON({3}) WITH (P int, Since datetime2(7), D bigint, K int, A int) AS m
                ON m.D = x.D AND m.K = x.K AND m.A = x.A AND x.LastAt >= m.Since
            """;
        return FormattableStringFactory.Create(
            Sql, CellChangeOrigins.Recalculation, CellChangeOrigins.CalcError, CellChangeOrigins.CalcErrorResolved, asked,
            (byte)Domain.Entities.Workflow.ApprovalEvent.ChangesNothing);
    }
}

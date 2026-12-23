// src/Ecr.Infrastructure/Jobs/SourceMonthChangeSql.cs
namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The statement <c>ecr:source-month-change</c> of the year press: which months of a consumer have to be calculated because a source
/// document changed after the last run of the month.
/// </summary>
/// <remarks>
/// A row asks about month <c>P</c> of the consumer: did source document <c>D</c> change since <c>Since</c>. The kind is in <c>K</c>
/// (<c>Covering</c>): a period - changes, current runs and approvals of that period; <c>null</c> (-1) - of any period; 0 - only added or
/// deleted rows and the columns without a month of the year anchor <c>A</c>; -2 - as 0, numbers written by a recalculation included.
/// </remarks>
internal static class SourceMonthChangeSql
{
    /// <summary>The statement for the given rows; its result is the months, each once.</summary>
    /// <param name="rows">What is asked.</param>
    internal static FormattableString For(IReadOnlyCollection<(int P, DateTime Since, long Document, int? Covering, int? Anchor)> rows)
    {
        var (recalc, calcError, calcResolved) =
            (Ecr.Application.Documents.CellChangeOrigins.Recalculation, Ecr.Application.Documents.CellChangeOrigins.CalcError, Ecr.Application.Documents.CellChangeOrigins.CalcErrorResolved);
        var args = new List<object?> { recalc, calcError, calcResolved };
        var values = new System.Text.StringBuilder();
        foreach (var row in rows)
        {
            var at = args.Count;
            args.Add(row.P);
            args.Add(DateTime.SpecifyKind(row.Since, DateTimeKind.Utc));
            args.Add(row.Document);
            args.Add(row.Covering ?? -1);
            args.Add(row.Anchor ?? -1);
            values.Append(values.Length == 0 ? "(" : ", (")
                .Append(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{{{at}}}, {{{at + 1}}}, {{{at + 2}}}, {{{at + 3}}}, {{{at + 4}}})");
        }

        var sql = $$"""
            /* ecr:source-month-change */
            SELECT DISTINCT m.P AS Value
              FROM (VALUES {{values}}) AS m (P, Since, D, K, A)
              JOIN doc.Document AS sd ON sd.Id = m.D
             WHERE (m.K NOT IN (0, -2)
                    AND (EXISTS (SELECT 1 FROM aud.CellChange AS c
                                  WHERE c.DocumentId = m.D AND (m.K = -1 OR c.PeriodKey = m.K) AND c.ChangedAt >= m.Since
                                    AND c.Origin NOT IN ({0}, {1}, {2}))
                         OR EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                                     WHERE r.ProjectId = sd.ProjectId AND r.DocumentId = m.D AND (m.K = -1 OR r.PeriodKey = m.K)
                                       AND r.Status = N'Current' AND COALESCE(r.FinishedAt, r.StartedAt) >= m.Since)
                         OR EXISTS (SELECT 1 FROM wf.ApprovalEvent AS e
                                     WHERE e.DocumentId = m.D AND (m.K = -1 OR e.PeriodKey = m.K) AND e.At >= m.Since)))
                OR (m.K IN (0, -2)
                    AND (EXISTS (SELECT 1 FROM aud.RowChange AS rc WHERE rc.DocumentId = m.D AND rc.ChangedAt >= m.Since)
                         OR EXISTS (SELECT 1 FROM aud.CellChange AS a
                                      JOIN cfg.ColumnDef AS cd ON cd.Id = a.ColumnDefId
                                     WHERE a.DocumentId = m.D AND a.PeriodKey = m.A AND a.ChangedAt >= m.Since
                                       AND a.Origin NOT IN ({1}, {2}) AND (m.K = -2 OR a.Origin <> {0})
                                       AND cd.IsMonthColumn = 0
                                       AND EXISTS (SELECT 1 FROM cfg.ColumnDef AS mc
                                                    WHERE mc.TableDefId = cd.TableDefId AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0))))
            """;
        return System.Runtime.CompilerServices.FormattableStringFactory.Create(sql, [.. args]);
    }
}

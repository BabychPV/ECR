using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// What the submission calendar of a sheet says about single months besides the project and the approval, in one command: the months
/// opened for this document only, and those in which the sheet was never calculated.
/// </summary>
/// <remarks>
/// Never calculated is the rule of the refusal of a submission (<c>CalculationFreshness.OfSheet</c>): an active methodology writes to the
/// sheet, and no current run covers the document in that month, or the last one, a partial run, has recorded that it left the sheet out.
/// The months of another template version are not marked: their sheet has another id, and the submission decides about it.
/// </remarks>
internal static class SubmissionMonthMarks
{
    /// <summary>Months opened for the document, and months in which the sheet was never calculated.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="utcNow">Now.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<(HashSet<int> Reopened, HashSet<int> NeverCalculated)> ReadAsync(
        EcrDbContext db, long documentId, int sheetDefId, DateTime utcNow, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<MonthMarkRow>(Sql, documentId, sheetDefId, utcNow)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byKind = rows.ToLookup(r => r.NeverCalculated, r => r.PeriodKey);
        return ([.. byKind[false]], [.. byKind[true]]);
    }

    private static readonly string Sql = $$"""
        SELECT o.PeriodKey AS PeriodKey, CAST(0 AS bit) AS NeverCalculated
          FROM doc.DocumentPeriodReopen AS o
         WHERE o.DocumentId = {0} AND o.ClosedAt IS NULL AND o.OpenUntil > {2}
        UNION ALL
        SELECT p.PeriodKey, CAST(1 AS bit)
          FROM doc.Document AS d
          JOIN cfg.SheetDef AS s ON s.Id = {1}
          JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
         OUTER APPLY (
               SELECT TOP (1) cur.Id AS Id,
                      CASE WHEN {{FullCalculation.IsKnownFull("cur")}} OR ISJSON(cur.ModulesProfileJson) = 0 THEN NULL
                           ELSE JSON_QUERY(cur.ModulesProfileJson, '$.sheets') END AS Sheets
                 FROM calc.CalculationRun AS cur WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey)))
                OUTER APPLY (SELECT TOP (1) 1 AS One
                               FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                              WHERE cr.PeriodKey = p.PeriodKey AND cr.DocumentId = d.Id AND cr.CalculationRunId = cur.Id) AS has
                WHERE cur.ProjectId = d.ProjectId AND cur.PeriodKey = p.PeriodKey AND cur.Status = N'Current'
                  AND (cur.DocumentId IS NULL OR cur.DocumentId = d.Id)   -- alone, for the seek: else every run of the month is read
                  AND (cur.DocumentId = d.Id OR (cur.DocumentId IS NULL AND (has.One = 1 OR d.CreatedAt <= cur.StartedAt)))
                ORDER BY has.One DESC, cur.Id DESC) AS run
         WHERE d.Id = {0}
           AND EXISTS (SELECT 1 FROM cfg.TableDef AS t
                         JOIN cfg.CalculationBinding AS b ON b.TableDefId = t.Id AND b.IsActive = 1
                        WHERE t.SheetDefId = s.Id AND t.IsDeleted = 0)
           AND (run.Id IS NULL
                OR (run.Sheets IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM OPENJSON(run.Sheets) AS e
                                     WHERE e.[key] = CONVERT(nvarchar(20), s.Id) COLLATE Latin1_General_BIN2 AND e.type <> 3)))   -- 3: false
           AND s.TemplateVersionId = CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, p.PeriodKey)
                                          ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, p.PeriodKey) END
        """;

    private sealed record MonthMarkRow(int PeriodKey, bool NeverCalculated);
}

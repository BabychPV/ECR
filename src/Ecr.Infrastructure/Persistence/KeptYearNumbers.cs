using System.Runtime.CompilerServices;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F419: a run that has kept a number all months share for an approved later month does not vouch for the month since its own start: a registry changed after
/// that approval is not in the number. It vouches since the approval, so the mark of the registry stays until the number is written.
/// </summary>
/// <remarks>
/// The formulas have just left the mark <see cref="FormulaError.YearApprovedCode"/> at each such cell, in the same transaction. ⛔ To be asked only after a pass
/// that kept one: any other run pays nothing. Who reads it: <see cref="StaleFormulaRegistries"/>.
/// Not told: a sheet approved in the month itself, its number was approved as it is; a number kept because of another change than one of a registry, the cell alone says that.
/// </remarks>
internal static class KeptYearNumbers
{
    /// <summary>Moves the moment of the run back to the earliest approval that keeps a number behind a registry.</summary>
    /// <param name="db">Context of the job, in the transaction of the switch.</param>
    /// <param name="runId">The run.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Since when the run vouched for the month before that; <c>null</c> - no number is behind a registry, nothing was moved.</returns>
    public static async Task<DateTime?> HoldBackAsync(EcrDbContext db, long runId, CancellationToken ct)
    {
        var before = await db.Database
            .SqlQuery<DateTime>(
                FormattableStringFactory.Create(
                    // The approvals are looked up once for each formula, not for each of its cells: HAVING keeps the grouping, which the server leaves out
                    // under the outer MIN. A table variable instead of it costs some 200 pages for every run.
                    $$"""
                    UPDATE r
                       SET FullAsOfUtc = CASE WHEN r.FullAsOfUtc < kept.Since THEN r.FullAsOfUtc ELSE kept.Since END
                    OUTPUT {{FullCalculation.SinceOrAssumed("deleted")}} AS [Value]
                      FROM calc.CalculationRun AS r
                     CROSS APPLY (SELECT MIN(later.ApprovedAt) AS Since
                                    FROM (SELECT fe.TableDefId, fe.SheetCopyId, fe.FormulaDefId
                                            FROM calc.FormulaError AS fe WITH (FORCESEEK (IX_FormulaError_Document (DocumentId, PeriodKey)))
                                           WHERE fe.DocumentId = r.DocumentId AND fe.PeriodKey = r.PeriodKey AND fe.ErrorCode = {1}
                                           GROUP BY fe.TableDefId, fe.SheetCopyId, fe.FormulaDefId
                                          HAVING MIN(fe.Since) IS NOT NULL) AS e
                                    JOIN cfg.TableDef AS td ON td.Id = e.TableDefId
                                    JOIN wf.ApprovalState AS later WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))
                                      ON later.DocumentId = r.DocumentId AND later.PeriodKey > r.PeriodKey AND later.PeriodKey < (r.PeriodKey / 100 + 1) * 100
                                     AND later.SheetDefId = td.SheetDefId AND later.Status = {0}
                                     AND (later.SheetCopyId = e.SheetCopyId OR (later.SheetCopyId IS NULL AND e.SheetCopyId IS NULL))
                                    JOIN cfg.RegistryUse AS u ON u.SourceKind = 0 AND u.SourceId = e.FormulaDefId
                                    JOIN cfg.RegistryDef AS rd ON rd.Id = u.RegistryDefId AND rd.DataChangedAt > later.ApprovedAt
                                   WHERE NOT EXISTS (SELECT 1
                                                       FROM wf.ApprovalState AS own WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))
                                                      WHERE own.DocumentId = r.DocumentId AND own.PeriodKey = r.PeriodKey AND own.SheetDefId = td.SheetDefId
                                                        AND own.Status = {0}
                                                        AND (own.SheetCopyId = e.SheetCopyId OR (own.SheetCopyId IS NULL AND e.SheetCopyId IS NULL)))) AS kept
                     WHERE r.Id = {2} AND kept.Since IS NOT NULL
                    """,
                    (byte)DocumentStatus.Approved, FormulaError.YearApprovedCode, runId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return before.Count == 0 ? null : DateTime.SpecifyKind(before[0], DateTimeKind.Utc);
    }
}

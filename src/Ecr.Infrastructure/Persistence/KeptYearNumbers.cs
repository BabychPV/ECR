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
    /// <returns>Whether a number is behind a registry.</returns>
    public static async Task<bool> HoldBackAsync(EcrDbContext db, long runId, CancellationToken ct)
        => await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE r
                   SET FullAsOfUtc = CASE WHEN r.FullAsOfUtc < kept.Since THEN r.FullAsOfUtc ELSE kept.Since END
                  FROM calc.CalculationRun AS r
                 CROSS APPLY (SELECT MIN(later.ApprovedAt) AS Since
                                FROM calc.FormulaError AS e WITH (FORCESEEK (IX_FormulaError_Document (DocumentId, PeriodKey)))
                                JOIN cfg.TableDef AS td ON td.Id = e.TableDefId
                                JOIN wf.ApprovalState AS later WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))
                                  ON later.DocumentId = e.DocumentId AND later.PeriodKey > r.PeriodKey AND later.PeriodKey < (r.PeriodKey / 100 + 1) * 100
                                 AND later.SheetDefId = td.SheetDefId AND later.Status = {(byte)DocumentStatus.Approved}
                                 AND (later.SheetCopyId = e.SheetCopyId OR (later.SheetCopyId IS NULL AND e.SheetCopyId IS NULL))
                                JOIN cfg.RegistryUse AS u ON u.SourceKind = 0 AND u.SourceId = e.FormulaDefId
                                JOIN cfg.RegistryDef AS rd ON rd.Id = u.RegistryDefId AND rd.DataChangedAt > later.ApprovedAt
                               WHERE e.DocumentId = r.DocumentId AND e.PeriodKey = r.PeriodKey AND e.ErrorCode = {FormulaError.YearApprovedCode}
                                 AND NOT EXISTS (SELECT 1
                                                   FROM wf.ApprovalState AS own WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))
                                                  WHERE own.DocumentId = e.DocumentId AND own.PeriodKey = e.PeriodKey AND own.SheetDefId = td.SheetDefId
                                                    AND own.Status = {(byte)DocumentStatus.Approved}
                                                    AND (own.SheetCopyId = e.SheetCopyId OR (own.SheetCopyId IS NULL AND e.SheetCopyId IS NULL)))) AS kept
                 WHERE r.Id = {runId} AND kept.Since IS NOT NULL
                """,
                ct)
            .ConfigureAwait(false) > 0;
}

// src/Ecr.Infrastructure/Jobs/MaterializationScheduler.PermitRows.cs
using Ecr.Application.Permits.Bindings;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-permit-rows-approved-month: the rows of a permit that a submitted or approved month did not get when its table was created.
/// </summary>
public sealed partial class MaterializationScheduler
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The rows of the permit were not created after the return of sheet {SheetDefId} of document {DocumentId}, period {PeriodKey}: «Refresh from permit» on the sheet creates them.")]
    private static partial void LogPermitRowsFailed(ILogger logger, Exception exception, long documentId, int sheetDefId, int periodKey);

    /// <inheritdoc />
    /// <remarks>
    /// Only tables that have never had a row of the permit in this month: a row a person removed keeps its key, so such a table is
    /// not filled again. The transaction is its own, after the return is committed: the structure of the document is locked before
    /// the sheet, as in all writers. A failure does not undo the return: the button on the sheet does the same.
    /// </remarks>
    public async Task CreatePermitRowsAfterSheetReturnAsync(long documentId, int sheetDefId, int periodKey, CancellationToken ct)
    {
        if (permits is null)
        {
            return;
        }

        var key = new PeriodKey(periodKey);
        PermitMaterialization? created = null;
        Application.Ports.RecalcHold? hold = null;
        try
        {
            if ((await WithoutPermitRowsAsync(documentId, sheetDefId, periodKey, ct).ConfigureAwait(false)).Count == 0)
            {
                return;
            }

            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async token =>
                {
                    created = null;
                    await new SheetEditGate(db).EnterStructureAsync(documentId, exclusive: false, token).ConfigureAwait(false);

                    // Read again under the lock: the tables may have been filled or moved to another version meanwhile.
                    var tables = await WithoutPermitRowsAsync(documentId, sheetDefId, periodKey, token).ConfigureAwait(false);
                    created = await permits.MaterializeAsync(documentId, key, tables, token).ConfigureAwait(false);
                    hold = await PermitMaterializationRecalculation
                        .HoldAsync(db, jobs, _clock.UtcNow, documentId, key, created, token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPermitRowsFailed(_logger, ex, documentId, sheetDefId, periodKey);
            return;
        }

        await PermitMaterializationRecalculation.EnqueueAsync(jobs, _logger, documentId, key, created, db, hold, ct).ConfigureAwait(false);
    }

    /// <summary>Bound tables of the original sheet in the month that have no row of a permit, removed ones included.</summary>
    private Task<List<int>> WithoutPermitRowsAsync(long documentId, int sheetDefId, int periodKey, CancellationToken ct)
        => db.TableInstances
            .AsNoTracking()
            .OriginalOnly()
            .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == periodKey
                        && db.TableDefs.Any(t => t.Id == i.TableDefId && t.SheetDefId == sheetDefId && !t.IsDeleted)
                        && db.PermitSheetBindings.Any(b => b.SheetTableDefId == i.TableDefId && b.IsActive)
                        && !db.TableRows.Any(r => r.PeriodKeyValue == periodKey && r.TableInstanceId == i.Id
                                                  && EF.Functions.Like(r.RowKeyValue, "P[0-9]%")))
            .OrderBy(i => i.TableDefId)
            .Select(i => i.TableDefId)
            .ToListAsync(ct);
}

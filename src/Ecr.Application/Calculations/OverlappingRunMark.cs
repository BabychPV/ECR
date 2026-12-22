using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: a calculation that ran while a change of a binding or of a row filter was being saved may have read the
/// old settings and still look newer than the change. Its months get a second record, later than the run.
/// </summary>
/// <remarks>
/// ⚠ Limits. The second record is written after the commit of the change: it is lost if the process stops in between. The run may also have
/// read the new settings: then the month is calculated once more. One change can then have two records in the history.
/// </remarks>
internal static class OverlappingRunMark
{
    /// <summary>Looks for such a calculation after the commit and writes the second record.</summary>
    /// <param name="months">Runs and months of the tables.</param>
    /// <param name="tables">Tables whose numbers the change can alter.</param>
    /// <param name="change">The record of the change.</param>
    /// <param name="relistAsync">The calculated months the change reaches now.</param>
    /// <param name="uow">Transaction of the second record: the cached marks are dropped after its commit.</param>
    /// <param name="audit">Journal.</param>
    /// <param name="clock">Clock.</param>
    /// <returns>The months listed again when a second record was written; <c>null</c> - there was no such calculation.</returns>
    public static async Task<IReadOnlyList<CalculatedTableMonth>?> WriteAsync(
        IBindingMonthStore months, IReadOnlyCollection<int> tables, StructureChangeRecord change,
        Func<CancellationToken, Task<IReadOnlyList<CalculatedTableMonth>>> relistAsync, IUnitOfWork uow, IAuditWriter audit, IClock clock)
    {
        var marked = CalculationBindingChange.MarksMonths(change.EntityType, change.Operation);
        var overlaps = false;
        foreach (var table in tables)
        {
            // Without a mark any run counts that has not finished: it may have read the settings before the commit.
            if (await months.RunOverlapsAsync(table, change.ChangedAt, alsoRunning: !marked, CancellationToken.None).ConfigureAwait(false))
            {
                overlaps = true;
                break;
            }
        }

        if (marked && !overlaps)
        {
            return null;
        }

        // Without a mark a run that began before the change may have finished since the months were listed.
        var reached = await relistAsync(CancellationToken.None).ConfigureAwait(false);
        if (!overlaps && reached.Count == 0)
        {
            return null;
        }

        var second = change with { ChangedAt = clock.UtcNow, Operation = CalculationBindingChange.UpdatePublished };
        await uow.ExecuteInTransactionAsync(token => audit.WriteStructureChangeAsync(second, token), CancellationToken.None).ConfigureAwait(false);
        return reached;
    }
}

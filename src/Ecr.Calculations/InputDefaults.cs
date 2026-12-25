using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.ValueObjects;

namespace Ecr.Calculations;

/// <summary>The defaults of the columns in what a calculation reads, one place for the choice of the rows and for their inputs.</summary>
internal static class InputDefaults
{
    /// <summary>
    /// The cells of a table with the defaults of the cells nobody filled. A column added after the month was approved takes none: the month
    /// shows it empty (<see cref="Application.Security.LateColumnRule"/>). One that serves the whole year keeps its default, as the open
    /// months use it.
    /// </summary>
    /// <param name="defaults">Defaults of the versions.</param>
    /// <param name="rows">Rows.</param>
    /// <param name="reads">What this call has read; the late columns are asked for once in it. <c>null</c> - each time.</param>
    /// <param name="instance">Table.</param>
    /// <param name="cells">Its cells.</param>
    /// <param name="rowIds">Its rows.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<CellRecord>> CompleteAsync(
        ColumnDefaultValues defaults, IRowStore rows, MethodologyPhaseReadCache? reads, TableInstanceRef instance,
        IReadOnlyList<CellRecord> cells, IReadOnlyDictionary<string, long> rowIds, CancellationToken ct)
    {
        var set = await defaults.ForVersionAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        if (set.Of(instance.TableDefId).Count == 0 && set.RowKeysOf(instance.TableDefId).Count == 0)
        {
            return cells;
        }

        var period = new PeriodKey(instance.PeriodKey);
        var late = reads is null
            ? await LoadAsync().ConfigureAwait(false)
            : await reads.LateColumnsAsync(instance.DocumentId, period, LoadAsync).ConfigureAwait(false);
        return set.Complete(
            cells, instance.TableDefId, rowIds, period,
            late.Where(c => !c.IsOncePerYear && c.TableDefId == instance.TableDefId && c.SheetCopyId == instance.SheetCopyId)
                .Select(c => c.ColumnDefId).ToHashSet());

        Task<IReadOnlyList<Application.Security.LateColumnOfMonth>> LoadAsync()
            => rows.GetLateColumnsOfMonthsAsync(instance.DocumentId, [period.Value], ct);
    }
}

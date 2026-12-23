using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <content>fx-missed-month-looks-current: the run of a month marks the months whose scripts read its changed numbers.</content>
public sealed partial class RecalculationJob
{
    /// <summary>
    /// Marks the reader months of <paramref name="period"/> as out of date, in the transaction that makes its numbers current. Their passes are
    /// queued after it: a pass that runs takes the mark away, a lost one or an approved month keeps it.
    /// </summary>
    /// <remarks>
    /// Only readers of a column that really changed: nothing takes a mark away from an approved month, so it must not be there by mistake.
    /// The metadata of the readers is the one the passes use, read once per execution.
    /// ⚠ The same document only, and only scripts; months of a run of a whole project are not marked.
    /// </remarks>
    /// <param name="request">The job.</param>
    /// <param name="period">Month whose run is being switched.</param>
    /// <param name="formulaColumns">Changed formula columns.</param>
    /// <param name="resultChanges">Changed methodology numbers of the run, read at most once.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task MarkReaderMonthsAsync(
        RecalculationRequest request, int period, IReadOnlyCollection<(int TableDefId, int ColumnDefId)>? formulaColumns,
        Func<CancellationToken, Task<IReadOnlyList<ChangedResultScope>>> resultChanges, CancellationToken ct)
    {
        if (request.DocumentId <= 0
            || monthRouter is not { Enabled: true }
            || await ComputedRoutingOfYearAsync(request.DocumentId, period, ct).ConfigureAwait(false) is not { } routing
            || await OwnerReaderMetadataAsync(routing.TemplateVersionId, ct).ConfigureAwait(false) is not { } meta)
        {
            return;
        }

        var changed = (formulaColumns ?? []).Select(c => c.ColumnDefId).ToHashSet();
        foreach (var change in await resultChanges(ct).ConfigureAwait(false))
        {
            bool Has(string code) => change.Outputs?.Contains(code, StringComparer.OrdinalIgnoreCase) ?? true;

            changed.UnionWith(meta.Bound.Where(b => b.MethodologyId == change.MethodologyId && Has(b.OutputCode)).Select(b => b.ColumnDefId));

            // A month column of a calculated row is shown by its own code, for any methodology bound to the table.
            var tables = meta.Bound.Where(b => b.MethodologyId == change.MethodologyId).Select(b => b.TableDefId).ToHashSet();
            changed.UnionWith(meta.Tables
                .Where(t => tables.Contains(t.Id))
                .SelectMany(t => t.Columns)
                .Where(c => !c.IsDeleted && c.IsMonthColumn && c.DataType == CellDataType.Calculated && Has(c.Code))
                .Select(c => c.Id));
        }

        if (changed.Count == 0)
        {
            return;
        }

        var readers = await ReaderSheetsOfOwnersAsync(routing, [period], changed, ct).ConfigureAwait(false);
        await ReaderMonthMarks.MarkAsync(db, request.DocumentId, readers, clock.UtcNow, ct).ConfigureAwait(false);
    }
}

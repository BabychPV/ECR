using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Paging;

/// <summary>
/// doc-server-paging: values of a FEW columns of a table exactly as the slice shows them - stored cells, the owner period's
/// cells of month-routed columns (Q-17), methodology numbers of <c>Calculated</c> columns and of calculation rows - by one
/// projected read, without the slice pipeline.
/// </summary>
/// <remarks>
/// ⛔ The projected reader knows no rights: it is asked only for columns the user may see, never for a denied, hidden or
/// owner-blocked one.
/// <para>
/// ⚠ A binding may choose the rows of a <c>Calculated</c> column by a predicate on OTHER columns (<c>MatchJson</c>); without
/// their values the predicate fails and the number disappears. Visible ones are added to the projected read. If the
/// predicate looks at a column the user may NOT see, the read goes through the slice's own store, as the slice does: it
/// decides the predicate before masking. Such a column only decides the predicate; its cells are not returned.
/// </para>
/// </remarks>
/// <param name="columnReader">Projected read of stored cells.</param>
/// <param name="cellStore">Whole-slice read: only for an archived instance or a predicate on a column the user may not see.</param>
/// <param name="methodologies">Methodology bindings.</param>
/// <param name="results">Methodology results; <c>null</c> - only tests.</param>
/// <param name="monthRouter">Month routing; <c>null</c> - only tests.</param>
/// <param name="archivedCalculations">Archived calculation snapshot; <c>null</c> - only tests.</param>
public sealed class LogicalColumnReader(
    ITableQueryCellReader columnReader,
    ICellStore cellStore,
    IMethodologyStore methodologies,
    ICalculationResultStore? results = null,
    IMonthColumnRouter? monthRouter = null,
    IArchivedCalculationSnapshot? archivedCalculations = null)
{
    /// <summary>Reads the columns.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="instance">Table instance.</param>
    /// <param name="table">Its structure.</param>
    /// <param name="rowIds">Live rows: row key to row id.</param>
    /// <param name="columns">Columns wanted.</param>
    /// <param name="mayRead">Whether the user sees the column (not denied, not hidden, not owner-blocked).</param>
    /// <param name="foreignColumns">Columns of the table owned by another period (<see cref="ForeignColumnsAsync"/>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Logical cells of exactly these columns.</returns>
    public async Task<IReadOnlyList<CellRecord>> ReadAsync(
        long documentId, TableInstanceRef instance, TableDef table, IReadOnlyDictionary<string, long> rowIds,
        IReadOnlyCollection<ColumnDef> columns, Func<int, bool> mayRead, IReadOnlySet<int> foreignColumns, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(mayRead);
        ArgumentNullException.ThrowIfNull(foreignColumns);
        if (columns.Count == 0)
        {
            return [];
        }

        var period = new PeriodKey(instance.PeriodKey);
        var wanted = columns.Select(c => c.Id).ToHashSet();
        var calculated = results is null
            ? []
            : columns.Where(c => c.DataType == CellDataType.Calculated).Select(c => c.Id).ToHashSet();
        var read = calculated.Count == 0
            ? wanted
            : [.. wanted, .. await MatchColumnsAsync(table.Id, instance.PeriodKey, calculated, ct).ConfigureAwait(false)];

        var cells = read.All(mayRead)
            ? await columnReader.ReadColumnsAsync(instance.TableInstanceId, period, read, ct).ConfigureAwait(false)
            : null;
        if (cells is null)
        {
            cells = [.. (await cellStore.ReadSliceAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false))
                .Where(c => read.Contains(c.Address.ColumnDefId))];
        }
        else if (read.Overlaps(foreignColumns))
        {
            cells = await columnReader.OverlayOwnersAsync(instance.TableInstanceId, period, cells, read, ct).ConfigureAwait(false);
        }

        if (calculated.Count > 0)
        {
            var owners = await CalculatedOwnerRouting
                .OwnerPeriodsAsync(monthRouter, documentId, instance, table, calculated, ct).ConfigureAwait(false);
            cells = (await new CalculatedCellOverlay(methodologies, results!, log: null, archivedCalculations)
                .ApplyAsync(
                    documentId, instance.PeriodKey,
                    [new OverlayTable(instance.TableInstanceId, table.Id, rowIds, cells, calculated, owners)], ct)
                .ConfigureAwait(false))[instance.TableInstanceId];
        }

        var monthColumns = MonthRowResultOverlay.MonthColumns(table)
            .Where(m => wanted.Contains(m.Value))
            .ToDictionary(m => m.Key, m => m.Value, StringComparer.OrdinalIgnoreCase);
        if (results is not null && monthColumns.Count > 0)
        {
            cells = await new MonthRowResultOverlay(methodologies, results, monthRouter, archivedCalculations)
                .ApplyAsync(documentId, instance.PeriodKey, instance.TableInstanceId, table, rowIds, cells, monthColumns, ct)
                .ConfigureAwait(false);
        }

        return read.Count == wanted.Count ? cells : [.. cells.Where(c => wanted.Contains(c.Address.ColumnDefId))];
    }

    /// <summary>Columns of the table whose values live in another period's instance (Q-17); no command without routing.</summary>
    public async Task<IReadOnlySet<int>> ForeignColumnsAsync(
        long documentId, TableInstanceRef instance, TableDef table, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(table);
        if (monthRouter is not { Enabled: true } || instance.SheetCopyId is not null || !monthRouter.AppliesToTable(table))
        {
            return new HashSet<int>();
        }

        var period = new PeriodKey(instance.PeriodKey);
        var document = await monthRouter.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false);
        return document is null
            ? new HashSet<int>()
            : (await monthRouter.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false))
                .Select(f => f.Column.Id).ToHashSet();
    }

    /// <summary>Columns the row predicates of the bindings of these <c>Calculated</c> columns look at.</summary>
    private async Task<IEnumerable<int>> MatchColumnsAsync(
        int tableDefId, int periodKey, HashSet<int> calculated, CancellationToken ct)
    {
        var bindings = archivedCalculations is not null
                       && await archivedCalculations.IsSnapshotPeriodAsync(periodKey, ct).ConfigureAwait(false)
            ? await archivedCalculations.GetColumnResultBindingsAsync(periodKey, [tableDefId], ct).ConfigureAwait(false)
            : await methodologies.GetColumnResultBindingsAsync([tableDefId], ct).ConfigureAwait(false);
        return bindings
            .Where(b => b.TableDefId == tableDefId && calculated.Contains(b.ColumnDefId))
            .SelectMany(b => MethodologyRuleMatcher.ColumnIds(b.MatchJson));
    }
}

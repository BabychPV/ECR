// src/Ecr.Application/Calculations/ShownResults.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>One table instance whose stored cells get the methodology numbers a person sees.</summary>
/// <param name="Instance">Instance of the viewed month.</param>
/// <param name="Table">Table of the template version.</param>
/// <param name="RowIdsByKey">Rows: <c>RowKey</c> to <c>TableRowId</c>.</param>
/// <param name="Cells">Cells read from the store.</param>
public sealed record ShownTable(
    TableInstanceRef Instance, TableDef Table, IReadOnlyDictionary<string, long> RowIdsByKey, IReadOnlyList<CellRecord> Cells);

/// <summary>
/// The methodology numbers of a table as a person sees them: <c>Calculated</c> columns (one of another month - from the month
/// that owns it) and the month cells of calculation rows. ONE place for the grid, the exported files and the comparison of an
/// imported workbook: a file made another way would hold another number than the screen.
/// </summary>
/// <remarks>
/// Rights are not decided here: the caller leaves out what the reader may not see (the grid by <c>MonthOwnerReadScope</c>, a file by
/// <c>OwnerScopeMask</c> in <c>ExcelExportOptions.HiddenColumnDefIds</c>). The number of commands does not grow with the tables of
/// a call, only with the months that own their columns.
/// </remarks>
/// <param name="methodologies">Bindings.</param>
/// <param name="results">Results.</param>
/// <param name="router">Who owns the cells of a column; <c>null</c> - the viewed month owns all.</param>
/// <param name="snapshot">Results and bindings of archived months.</param>
/// <param name="log">Log of ambiguous results.</param>
public sealed class ShownResults(
    IMethodologyStore methodologies,
    ICalculationResultStore results,
    IMonthColumnRouter? router,
    IArchivedCalculationSnapshot? snapshot = null,
    ILogger<CalculatedCellOverlay>? log = null)
{
    /// <summary>The cells of every table with the numbers on them, by instance.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Viewed month.</param>
    /// <param name="tables">Tables of that month.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ApplyAsync(
        long documentId, int periodKey, IReadOnlyList<ShownTable> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);

        var wanted = new List<OverlayTable>(tables.Count);
        foreach (var t in tables)
        {
            var calculated = t.Table.Columns
                .Where(c => !c.IsDeleted && c.DataType == CellDataType.Calculated).Select(c => c.Id).ToHashSet();
            var owners = calculated.Count == 0
                ? null
                : await CalculatedOwnerRouting
                    .OwnerPeriodsAsync(router, documentId, t.Instance, t.Table, calculated, ct).ConfigureAwait(false);
            wanted.Add(new OverlayTable(
                t.Instance.TableInstanceId, t.Table.Id, t.RowIdsByKey, t.Cells, calculated, owners, t.Instance.SheetCopyId));
        }

        var cells = await new CalculatedCellOverlay(methodologies, results, log, snapshot)
            .ApplyAsync(documentId, periodKey, wanted, ct).ConfigureAwait(false);

        return await new MonthRowResultOverlay(methodologies, results, router, snapshot)
            .ApplyAsync(documentId, periodKey, [.. tables.Select(t => t with { Cells = cells[t.Instance.TableInstanceId] })], ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// F200: the numbers of the named columns alone, each with the result it is: what may be divided between the permits of its month. A number of
    /// the whole year is given only in the month it belongs to: in another one a part of it would stand under a month without a result. In a table kept
    /// once a year the row says which month that is (<c>YearNumbers</c>), so the caller asks for such a number only in the month of its row.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Viewed month.</param>
    /// <param name="tables">Tables with the rows asked for and their stored cells.</param>
    /// <param name="columnsOf">The columns asked for.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ResultNumbers> NumbersAsync(
        long documentId, int periodKey, IReadOnlyList<ShownTable> tables, Func<TableDef, IReadOnlySet<int>> columnsOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(columnsOf);

        var wanted = new List<OverlayTable>(tables.Count);
        foreach (var t in tables)
        {
            var asked = columnsOf(t.Table);
            var columns = t.Table.Columns
                .Where(c => !c.IsDeleted && c.DataType == CellDataType.Calculated && asked.Contains(c.Id)).ToList();
            if (columns.Count == 0 || t.RowIdsByKey.Count == 0)
            {
                continue;
            }

            var owners = await CalculatedOwnerRouting
                .OwnerPeriodsAsync(router, documentId, t.Instance, t.Table, columns.Select(c => c.Id).ToHashSet(), ct).ConfigureAwait(false);

            // F05: a table a year sheet keeps once gives the number of a row to the month of that row: which rows are of this month, the caller has asked.
            var keptOnce = t.Table.LayoutKind == TableLayoutKind.PerPeriodInstance;
            var own = columns.Where(c => keptOnce || c.MonthNumber is not null || owners?.ContainsKey(c.Id) != true).Select(c => c.Id).ToHashSet();
            if (own.Count > 0)
            {
                wanted.Add(new OverlayTable(
                    t.Instance.TableInstanceId, t.Table.Id, t.RowIdsByKey, t.Cells, own, owners, t.Instance.SheetCopyId));
            }
        }

        if (wanted.Count == 0)
        {
            return ResultNumbers.None;
        }

        var origins = new List<CellOrigin>();
        var shown = await new CalculatedCellOverlay(methodologies, results, log, snapshot) { Origins = origins }
            .ApplyAsync(documentId, periodKey, wanted, ct).ConfigureAwait(false);
        var originOf = origins.ToDictionary(o => (o.TableInstanceId, o.TableRowId, o.ColumnDefId), o => o.Origin);
        var numbers = new Dictionary<(long InstanceId, long RowId, int ColumnId), (CellValueData Value, ResultOrigin Origin)>();
        foreach (var (instanceId, cells) in shown)
        {
            foreach (var cell in cells)
            {
                var place = (instanceId, cell.Address.TableRowId, cell.Address.ColumnDefId);
                if (originOf.TryGetValue(place, out var origin))
                {
                    numbers[place] = (cell.Value, origin);   // the overlay adds its numbers behind the stored cells
                }
            }
        }

        return new ResultNumbers(numbers);
    }

    /// <summary>The same for the tables of a document, for a file.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the file.</param>
    /// <param name="version">Template version of the month.</param>
    /// <param name="instances">Table instances of the month.</param>
    /// <param name="rowIds">Rows by instance.</param>
    /// <param name="slices">Cells by instance.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Cells by instance; an instance whose table the version does not have keeps its own.</returns>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ApplyAsync(
        long documentId,
        int periodKey,
        TemplateVersionSnapshot version,
        IReadOnlyList<TableInstanceRef> instances,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> slices,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(rowIds);
        ArgumentNullException.ThrowIfNull(slices);

        var tables = version.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        IReadOnlyDictionary<string, long> noRows = new Dictionary<string, long>(StringComparer.Ordinal);
        var shown = await ApplyAsync(
            documentId,
            periodKey,
            [.. instances
                .Where(i => tables.ContainsKey(i.TableDefId))
                .Select(i => new ShownTable(
                    i, tables[i.TableDefId], rowIds.GetValueOrDefault(i.TableInstanceId) ?? noRows, slices.GetValueOrDefault(i.TableInstanceId) ?? []))],
            ct).ConfigureAwait(false);

        var all = new Dictionary<long, IReadOnlyList<CellRecord>>(slices);
        foreach (var (instanceId, cells) in shown)
        {
            all[instanceId] = cells;
        }

        return all;
    }
}

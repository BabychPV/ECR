using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Documents.Paging;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.TableQuery;

/// <summary>
/// doc-server-paging §2 (owner decision 21.12): filter and sort of a table larger than one page run here, on «Apply» -
/// one request, the result fixed until «Refresh» - and the set filter list (<c>distinct</c>) comes from here.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ The same rights and the same per-cell view mask as the page and the slice (R3): the table must be readable
/// (otherwise the slice's 404), a column takes part only when the slice would return it (not deleted, not hidden, no
/// Deny for the period), and a cell of a column whose owner period is outside the reader's scope (Q-17,
/// <see cref="MonthOwnerReadScope"/>) is NOT READ - absent, exactly as on the page, so it takes no part in the predicate,
/// the sort, the distinct values or the counts. A condition on a column the reader cannot see is one 422 for any such
/// code, existing or not (no existence oracle).
/// </para>
/// <para>
/// ⚡ Cost per Apply does not grow in commands with the table (AC-P): row order is the instance's live row ids
/// (one read), the values are ONE projected read of the asked columns (<see cref="LogicalColumnReader"/>); the
/// methodology overlays run only for asked columns of their kind; lookup labels only for a sort on a lookup column.
/// </para>
/// <para>
/// <b>Totals</b> (§4): sum and count per summed visible column over the MATCHING data rows. The filter, the order and the sums
/// are read between one version mark and its check (<see cref="GetTableTotalsHandler.SettleAsync"/>), so the watermark is true
/// for all of them: <c>null</c> - not settled. If the table changed meanwhile, all are read again, at most
/// <see cref="GetTableTotalsHandler.Attempts"/> times.
/// </para>
/// <para>
/// ⚠ Anchor rows (HU-16, Q-17): rows of the year's anchor are mirrored into an instance when the document is OPENED
/// (<see cref="GetTableSliceHandler"/>), not by a query - a query never writes. That is safe because the grid always reads
/// the frame (<c>compact?rows=0</c>) first and the mirroring runs there before the row limit applies, so the rows exist by
/// the first Apply. A caller that skips the frame gets a correct view of the rows that exist, without the rows not mirrored yet.
/// </para>
/// </remarks>
/// <param name="slices">The slice's read checks (<see cref="GetTableSliceHandler.OpenAsync"/>).</param>
/// <param name="totals">Version mark and sums of <c>GET …/totals</c>, here over the matching rows.</param>
/// <param name="rowStore">Rows.</param>
/// <param name="columnReader">The asked columns as the slice shows them (projected read, owner periods, methodology numbers).</param>
/// <param name="registries">Lookup entry labels.</param>
/// <param name="manualCells">Manual cells of the table (<c>manualOnly</c>).</param>
/// <param name="monthRouter">Q-17 month routing; <c>null</c> only in tests.</param>
public sealed class TableQueryHandler(
    GetTableSliceHandler slices,
    GetTableTotalsHandler totals,
    IRowStore rowStore,
    LogicalColumnReader columnReader,
    IRegistryStore registries,
    ManualCellsHandler manualCells,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>Runs one «Apply» over the whole table.</summary>
    /// <param name="documentId">Document of the route.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="query">Filters and sort.</param>
    /// <param name="limits">Upper bounds of the request.</param>
    /// <param name="profile">Reader.</param>
    /// <param name="language">UI language (collation, lookup labels).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Row keys of the view in display order with the counts.</returns>
    public async Task<TableQueryResultDto> QueryAsync(
        long documentId, long tableInstanceId, TableViewQuery query, TableQueryLimits limits, AccessProfile profile,
        string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        TableQueryValidator.CheckShape(query, limits);
        var codes = query.Filters.Select(f => f.Col).Concat(query.Sort.Select(s => s.Col)).ToList();
        var open = await slices.OpenAsync(documentId, tableInstanceId, profile, ct).ConfigureAwait(false);
        var ((outcome, sums, manualToken), watermark) = await totals.SettleAsync(
            tableInstanceId, new PeriodKey(open.Instance.PeriodKey),
            async token =>
            {
                var view = await LoadAsync(documentId, open, codes, token, query.ManualOnly).ConfigureAwait(false);
                var shown = await ApplyAsync(view, query, codes, language, token).ConfigureAwait(false);
                var inOrder = shown.Order.ToHashSet(StringComparer.Ordinal);
                var matching = view.Rows.Where(r => TableQueryEngine.IsDataRow(r) && inOrder.Contains(r.RowKey))
                    .ToDictionary(r => r.RowKey, r => view.Page.Shown[r.RowKey], StringComparer.Ordinal);
                var columns = await totals.SumAsync(documentId, open, view.Page, matching, token).ConfigureAwait(false);
                return ((shown, columns, view.ManualToken), view.Page.Live);
            },
            ct).ConfigureAwait(false);
        return new TableQueryResultDto(
            ViewToken(outcome.Order),
            outcome.Matched,
            outcome.Total,
            outcome.Order,
            [.. outcome.Groups.Select(g => new GroupCountDto(g.Key, g.Value.Shown, g.Value.Total))],
            sums,
            watermark,
            manualToken);
    }

    /// <summary>The engine over one reading of the table.</summary>
    private async Task<QueryOutcome> ApplyAsync(
        View view, TableViewQuery query, List<string> codes, string language, CancellationToken ct)
    {
        var kinds = TableQueryEngine.KindsOf([.. view.Columns.Where(c => codes.Contains(c.Code, StringComparer.Ordinal))], view.Rows);
        TableQueryValidator.CheckOperators(query, f => TableQueryEngine.KindForOp(kinds[f.Col].Column, f.Op, kinds[f.Col].Kind));
        var sortLookups = query.Sort.Select(s => view.Columns.First(c => c.Code == s.Col)).ToList();
        var labelOf = await LabelsAsync(sortLookups, language, ct).ConfigureAwait(false);
        return TableQueryEngine.Apply(view.Columns, view.Rows, query, language, labelOf);
    }

    /// <summary>Values of one column for the set filter list: the first <paramref name="cap"/> by count.</summary>
    /// <param name="documentId">Document of the route.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="columnCode">Column code.</param>
    /// <param name="cap">How many values at most (<c>Documents:Paging:DistinctCap</c>).</param>
    /// <param name="search">Only values whose label (a lookup) or text contains this; <c>null</c> or blank - all.</param>
    /// <param name="maxSearchLength">Longest search text (<c>Documents:Paging:MaxSearchLength</c>).</param>
    /// <param name="profile">Reader.</param>
    /// <param name="language">UI language (lookup labels).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// Values with labels and counts, <c>truncated</c> and the number of distinct values in all - with a search, of all that match it.
    /// </returns>
    public async Task<ColumnDistinctDto> DistinctAsync(
        long documentId, long tableInstanceId, string columnCode, int cap, string? search, int maxSearchLength, AccessProfile profile,
        string language, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cap, 1);
        TableQueryValidator.CheckSearch(search, maxSearchLength);
        var open = await slices.OpenAsync(documentId, tableInstanceId, profile, ct).ConfigureAwait(false);
        var view = await LoadAsync(documentId, open, [columnCode], ct).ConfigureAwait(false);
        var column = view.Columns.First(c => c.Code == columnCode);
        var labelOf = await LabelsAsync([column], language, ct).ConfigureAwait(false);
        var all = TableQueryEngine.Search(
            TableQueryEngine.Distinct(view.Rows, column), search, language, labelOf is null ? null : value => labelOf(column, value));
        return new ColumnDistinctDto(
            [.. all.Take(cap).Select(d => new DistinctValueDto(
                d.Value, d.Value.Length == 0 || labelOf is null ? null : labelOf(column, d.Value), d.Count))],
            all.Count > cap,
            all.Count,
            cap);
    }

    /// <summary>Opaque id of one result: the same order gives the same token (page cache key of the view).</summary>
    private static string ViewToken(IReadOnlyList<string> order)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', order)));
        return "v1:" + Convert.ToBase64String(hash, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>One reading: visible columns, rows in grid order, the rows of the page by key.</summary>
    private sealed record View(
        List<QueryColumn> Columns, List<QueryRow> Rows, PageRows Page, string? ManualToken);

    private async Task<View> LoadAsync(
        long documentId, GetTableSliceHandler.OpenedTable open, IReadOnlyCollection<string> codes, CancellationToken ct,
        bool manualOnly = false)
    {
        var (instance, table) = (open.Instance, open.Table);

        // Columns the slice returns: not deleted, not hidden, readable in the instance's period (S6, V-14).
        var defs = ManualCellsHandler.VisibleColumns(open);
        var columns = defs
            .Select(c => new QueryColumn(c.Code, c.DataType.ToString(), c.Scale, c.DefaultValue, c.LookupRegistryDefId))
            .ToList();
        var visibleCodes = columns.Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
        if (codes.FirstOrDefault(code => !visibleCodes.Contains(code)) is not null)
        {
            // One answer for a denied, hidden, deleted or unknown code: the reply must not tell which.
            throw new Errors.BusinessRuleException(
                Domain.Errors.ErrorCodes.RequestInvalid,
                "A filter or sort names a column that is not in the reader's view of the table.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.tableQueryColumn" });
        }

        var asked = defs.Where(c => codes.Contains(c.Code, StringComparer.Ordinal)).ToList();

        // Q-17: cells of a column whose owner period is outside the reader's scope are masked on the page - not read here.
        var ownerBlocked = await MonthOwnerReadScope
            .BlockedColumnsAsync(monthRouter, documentId, table, instance.PeriodKey, open.AnyPeriod, ct)
            .ConfigureAwait(false);
        var read = asked.Where(c => !ownerBlocked.Contains(c.Id)).ToList();

        var page = await LateRows.OfPageAsync(rowStore, monthRouter, table, instance, open.Snapshot.YearLayout, ct).ConfigureAwait(false);
        var rowIds = page.Shown;
        var foreign = await columnReader.ForeignColumnsAsync(documentId, instance, table, ct).ConfigureAwait(false);
        var visible = defs.Where(c => !ownerBlocked.Contains(c.Id)).Select(c => c.Id).ToHashSet();
        var cells = await columnReader
            .ReadAsync(documentId, instance, table, rowIds, read, visible.Contains, foreign, ct).ConfigureAwait(false);

        // The cells the page shows empty because of an approval are empty for the filter, the sort and the list of values too.
        cells = page.Columns.Empty(cells, rowIds);

        var codeById = read.ToDictionary(c => c.Id, c => c.Code);
        var cellsByRow = new Dictionary<long, Dictionary<string, object?>>();
        foreach (var cell in cells)
        {
            if (!codeById.TryGetValue(cell.Address.ColumnDefId, out var code))
            {
                continue;
            }

            if (!cellsByRow.TryGetValue(cell.Address.TableRowId, out var own))
            {
                cellsByRow[cell.Address.TableRowId] = own = new Dictionary<string, object?>(StringComparer.Ordinal);
            }

            own[code] = JsValues.FromCell(Ecr.Expressions.Evaluation.CellValueMapping.ToRuleValue(cell.Value));
        }

        // Row kinds and template parents from the metadata snapshot (no query).
        var rowDefs = table.Rows.Where(r => !r.IsDeleted)
            .GroupBy(r => r.RowKeyValue, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var rowKeyByDefId = new Dictionary<int, string>();
        foreach (var def in rowDefs.Values)
        {
            rowKeyByDefId.TryAdd(def.Id, def.RowKeyValue);
        }

        // Natural order of the grid - the page's own order builder (RowDef ordinal, then row id).
        IReadOnlyDictionary<string, object?> none = new Dictionary<string, object?>();
        var rows = TableRowOrder.Of(rowIds, table)
            .Select(e => (Key: e.RowKey, e.Id, Def: rowDefs.GetValueOrDefault(e.RowKey)))
            .Select(r => new QueryRow(
                r.Key,
                r.Def is null ? table.RowMode.ToString() : r.Def.RowKind.ToString(),
                r.Def?.ParentRowDefId is { } parent ? rowKeyByDefId.GetValueOrDefault(parent) : null,
                cellsByRow.TryGetValue(r.Id, out var own) ? own : none,
                GetTableSliceHandler.RowDefaults(r.Def, visibleCodes)))
            .ToList();

        if (!manualOnly)
        {
            return new View(columns, rows, page, ManualToken: null);
        }

        // First the rows with a manual value, then the conditions over them - the order of a table of one page.
        var manual = await manualCells.ReadAsync(open, defs, ownerBlocked, page, ct).ConfigureAwait(false);
        var withManual = manual.Cells.Select(c => c.RowKey).ToHashSet(StringComparer.Ordinal);
        return new View(columns, [.. rows.Where(r => withManual.Contains(r.RowKey))], page, manual.Token);
    }

    /// <summary>
    /// Display label of a lookup value, as the grid shows it (<c>display || code</c> in the reader's language); one read
    /// per lookup registry among <paramref name="columns"/>, none without one.
    /// </summary>
    private async Task<Func<QueryColumn, string, string?>?> LabelsAsync(
        IEnumerable<QueryColumn> columns, string language, CancellationToken ct)
    {
        var registryIds = columns
            .Where(c => c.LookupRegistryDefId is not null)
            .Select(c => c.LookupRegistryDefId!.Value)
            .Distinct()
            .ToList();
        if (registryIds.Count == 0)
        {
            return null;
        }

        var labels = new Dictionary<int, Dictionary<string, string>>();
        foreach (var registryId in registryIds)
        {
            var entries = await registries.ListEntriesAsync(registryId, ct).ConfigureAwait(false);
            labels[registryId] = entries.ToDictionary(
                e => e.Id.ToString(CultureInfo.InvariantCulture),
                e => e.DisplayL10n.Get(language) is { Length: > 0 } display ? display : e.Code,
                StringComparer.Ordinal);
        }

        return (column, value) => column.LookupRegistryDefId is { } id
                                  && labels.TryGetValue(id, out var byId)
                                  && byId.TryGetValue(value, out var label)
            ? label
            : value;
    }
}

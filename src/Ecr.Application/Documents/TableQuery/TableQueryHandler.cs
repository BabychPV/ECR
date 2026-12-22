using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Calculations;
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
/// (one read), the values are ONE projected read of the asked columns (<see cref="ITableQueryCellReader"/>); the
/// methodology overlays run only for asked columns of their kind; lookup labels only for a sort on a lookup column.
/// </para>
/// <para>
/// ⚠ Anchor rows (HU-16, Q-17): rows of the year's anchor are mirrored into an instance when the document is OPENED
/// (<see cref="GetTableSliceHandler"/>), not by a query - a query never writes. That is safe because the grid always reads
/// the frame (<c>compact?rows=0</c>) first and the mirroring runs there before the row limit applies, so the rows exist by
/// the first Apply. A caller that skips the frame gets a correct view of the rows that exist, without the rows not mirrored yet.
/// </para>
/// </remarks>
/// <param name="rowStore">Rows.</param>
/// <param name="cellStore">Logical cell reads (archive, month routing) - the fallback of the projected read.</param>
/// <param name="columnReader">Projected cell read.</param>
/// <param name="metadata">Template snapshot.</param>
/// <param name="access">Access decisions.</param>
/// <param name="methodologies">Methodologies (overlay of <c>Calculated</c> columns).</param>
/// <param name="registries">Lookup entry labels.</param>
/// <param name="results">Methodology results; <c>null</c> only in tests.</param>
/// <param name="monthRouter">Q-17 month routing; <c>null</c> only in tests.</param>
/// <param name="archivedCalculations">Archived calculation snapshot; <c>null</c> only in tests.</param>
public sealed class TableQueryHandler(
    IRowStore rowStore,
    ICellStore cellStore,
    ITableQueryCellReader columnReader,
    IMetadataCache metadata,
    IAccessDecisionService access,
    IMethodologyStore methodologies,
    IRegistryStore registries,
    ICalculationResultStore? results = null,
    IMonthColumnRouter? monthRouter = null,
    IArchivedCalculationSnapshot? archivedCalculations = null)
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
        var view = await LoadAsync(documentId, tableInstanceId, codes, profile, ct).ConfigureAwait(false);
        var kinds = TableQueryEngine.KindsOf([.. view.Columns.Where(c => codes.Contains(c.Code, StringComparer.Ordinal))], view.Rows);
        TableQueryValidator.CheckOperators(query, code => kinds[code].Kind);
        var sortLookups = query.Sort.Select(s => view.Columns.First(c => c.Code == s.Col)).ToList();
        var labelOf = await LabelsAsync(sortLookups, language, ct).ConfigureAwait(false);

        var outcome = TableQueryEngine.Apply(view.Columns, view.Rows, query, language, labelOf);
        return new TableQueryResultDto(
            ViewToken(outcome.Order),
            outcome.Matched,
            outcome.Total,
            outcome.Order,
            [.. outcome.Groups.Select(g => new GroupCountDto(g.Key, g.Value.Shown, g.Value.Total))]);
    }

    /// <summary>Values of one column for the set filter list: the first <paramref name="cap"/> by count.</summary>
    /// <param name="documentId">Document of the route.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="columnCode">Column code.</param>
    /// <param name="cap">How many values at most (<c>Documents:Paging:DistinctCap</c>).</param>
    /// <param name="profile">Reader.</param>
    /// <param name="language">UI language (lookup labels).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Values with labels and counts, <c>truncated</c> and the number of distinct values in all.</returns>
    public async Task<ColumnDistinctDto> DistinctAsync(
        long documentId, long tableInstanceId, string columnCode, int cap, AccessProfile profile, string language,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cap, 1);
        var view = await LoadAsync(documentId, tableInstanceId, [columnCode], profile, ct).ConfigureAwait(false);
        var column = view.Columns.First(c => c.Code == columnCode);
        var labelOf = await LabelsAsync([column], language, ct).ConfigureAwait(false);
        var all = TableQueryEngine.Distinct(view.Rows, column);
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

    private sealed record View(List<QueryColumn> Columns, List<QueryRow> Rows);

    private async Task<View> LoadAsync(
        long documentId, long tableInstanceId, IReadOnlyCollection<string> codes, AccessProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ⛔ The slice's checks, in the slice's order and with its answers (GetTableSliceHandler.HandleCoreAsync).
        if (!profile.HasInAnyProject("Document.View"))
        {
            throw new Errors.AccessDeniedException(
                "ECR-AUTH-0403", "Permission Document.View required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.permission",
                    ["permission"] = "Document.View",
                });
        }

        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);
        var instance = await DocumentVisibility.ResolveInDocumentAsync(rowStore, documentId, tableInstanceId, ct).ConfigureAwait(false);
        var period = new PeriodKey(instance.PeriodKey);
        var anyPeriodScope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyPeriodScope.InPeriod(period);
        if (!readable.CanReadTable(instance.TableDefId))
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId)
                    ?? throw DocumentVisibility.DocumentNotFound(documentId);

        // Columns the slice returns: not deleted, not hidden, readable in the instance's period (S6, V-14).
        var defs = table.Columns
            .Where(c => !c.IsDeleted && !c.IsHidden && readable.CanReadColumn(c.Id))
            .OrderBy(c => c.Ordinal)
            .ToList();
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
            .BlockedColumnsAsync(monthRouter, documentId, table, instance.PeriodKey, anyPeriodScope, ct)
            .ConfigureAwait(false);
        var read = asked.Where(c => !ownerBlocked.Contains(c.Id)).ToList();

        var rowIds = await rowStore.GetRowIdsAsync(tableInstanceId, period, ct).ConfigureAwait(false);
        var cells = await CellsAsync(documentId, instance, table, rowIds, read, ct).ConfigureAwait(false);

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
        var rows = Paging.TableRowOrder.Of(rowIds, table)
            .Select(e => (Key: e.RowKey, e.Id, Def: rowDefs.GetValueOrDefault(e.RowKey)))
            .Select(r => new QueryRow(
                r.Key,
                r.Def is null ? table.RowMode.ToString() : r.Def.RowKind.ToString(),
                r.Def?.ParentRowDefId is { } parent ? rowKeyByDefId.GetValueOrDefault(parent) : null,
                cellsByRow.TryGetValue(r.Id, out var own) ? own : none,
                GetTableSliceHandler.RowDefaults(r.Def, visibleCodes)))
            .ToList();

        return new View(columns, rows);
    }

    /// <summary>
    /// Values of the asked columns as the slice shows them: stored cells, then the methodology numbers of
    /// <c>Calculated</c> columns and of calculation rows in month columns (the slice's overlays, asked columns only).
    /// </summary>
    private async Task<IReadOnlyList<CellRecord>> CellsAsync(
        long documentId, TableInstanceRef instance, TableDef table, IReadOnlyDictionary<string, long> rowIds,
        List<ColumnDef> read, CancellationToken ct)
    {
        if (read.Count == 0)
        {
            return [];
        }

        var period = new PeriodKey(instance.PeriodKey);
        var ids = read.Select(c => c.Id).ToHashSet();
        var cells = await columnReader.ReadColumnsAsync(instance.TableInstanceId, period, ids, ct).ConfigureAwait(false);
        if (cells is not null && await OwnedElsewhereAsync(documentId, instance, table, ids, ct).ConfigureAwait(false))
        {
            cells = await columnReader.OverlayOwnersAsync(instance.TableInstanceId, period, cells, ids, ct).ConfigureAwait(false);
        }

        cells ??= [.. (await cellStore.ReadSliceAsync(instance.TableInstanceId, period, ct).ConfigureAwait(false))
            .Where(c => ids.Contains(c.Address.ColumnDefId))];

        var calculated = read.Where(c => c.DataType == Domain.Enums.CellDataType.Calculated).Select(c => c.Id).ToHashSet();
        if (results is not null && calculated.Count > 0)
        {
            var owners = await CalculatedOwnerRouting
                .OwnerPeriodsAsync(monthRouter, documentId, instance, table, calculated, ct).ConfigureAwait(false);
            var overlaid = await new CalculatedCellOverlay(methodologies, results, null, archivedCalculations)
                .ApplyAsync(
                    documentId,
                    instance.PeriodKey,
                    [new OverlayTable(instance.TableInstanceId, table.Id, rowIds, cells, calculated, owners)],
                    ct)
                .ConfigureAwait(false);
            cells = overlaid[instance.TableInstanceId];
        }

        var monthColumns = MonthRowResultOverlay.MonthColumns(table)
            .Where(m => ids.Contains(m.Value))
            .ToDictionary(m => m.Key, m => m.Value, StringComparer.OrdinalIgnoreCase);
        if (results is not null && monthColumns.Count > 0)
        {
            cells = await new MonthRowResultOverlay(methodologies, results, monthRouter, archivedCalculations)
                .ApplyAsync(documentId, instance.PeriodKey, instance.TableInstanceId, table, rowIds, cells, monthColumns, ct)
                .ConfigureAwait(false);
        }

        return cells;
    }

    /// <summary>
    /// Q-17: whether an asked column is owned by another period (the calendar is already in the router's scope cache after
    /// <see cref="MonthOwnerReadScope"/>). A year-layout table whose asked columns are its own reads like any other.
    /// </summary>
    private async Task<bool> OwnedElsewhereAsync(
        long documentId, TableInstanceRef instance, TableDef table, HashSet<int> columnDefIds, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true } || instance.SheetCopyId is not null || !monthRouter.AppliesToTable(table))
        {
            return false;
        }

        var period = new PeriodKey(instance.PeriodKey);
        var document = await monthRouter.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false);
        return document is not null
               && (await monthRouter.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false))
               .Any(f => columnDefIds.Contains(f.Column.Id));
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

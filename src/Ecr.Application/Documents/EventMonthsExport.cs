using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>One month of a table of source events in a file.</summary>
/// <param name="TableDefId">The table in the version of the file.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="Instance">Its instance.</param>
/// <param name="Snapshot">Version of the month.</param>
/// <param name="Sheet">Sheet in that version.</param>
/// <param name="Table">Table in that version.</param>
/// <param name="HiddenColumns">Columns of that version the file leaves out.</param>
/// <param name="RowIds">Rows.</param>
/// <param name="Cells">Values as on the page.</param>
/// <param name="Marks">What the page says about them.</param>
public sealed record EventTableMonthContent(
    int TableDefId, int PeriodKey, TableInstanceRef Instance, TemplateVersionSnapshot Snapshot, SheetDef Sheet, TableDef Table,
    IReadOnlyCollection<int> HiddenColumns, IReadOnlyDictionary<string, long> RowIds, IReadOnlyList<CellRecord> Cells, ExportMarks Marks);

/// <summary>What a file with the months of the event tables needs to know.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period of the file.</param>
/// <param name="Snapshot">Version of that period.</param>
/// <param name="HiddenTables">Tables the reader does not see, those of every version of the project.</param>
/// <param name="HiddenColumns">Columns the reader does not see, those of every version of the project.</param>
/// <param name="Months">Months the reader may see a table in.</param>
/// <param name="TellsOutOfDate"><see cref="ExcelExportOptions.TellsOutOfDate"/>.</param>
/// <param name="Language">Language of the marks.</param>
public sealed record EventMonthsRequest(
    long DocumentId, int PeriodKey, TemplateVersionSnapshot Snapshot, IReadOnlyCollection<int> HiddenTables,
    IReadOnlyCollection<int> HiddenColumns, Security.NamedMonths Months, bool TellsOutOfDate, string? Language);

/// <summary>
/// The rows of the tables of source events in every month of the year. The page shows such a table a month at a time and a file is made for one
/// period, so without this the file would hold the events of that month and say nothing about the others.
/// </summary>
/// <param name="events">Which tables these are.</param>
/// <param name="metadata">Structure of the versions.</param>
/// <param name="rowStore">Rows.</param>
/// <param name="cellStore">Values.</param>
/// <param name="registries">Registries of the default values.</param>
/// <param name="results">Numbers of the methodologies; <c>null</c> - not shown.</param>
/// <param name="marks">Marks of the numbers; <c>null</c> - none.</param>
public sealed class EventMonthsExport(
    IMonthlyEventTables? events, IMetadataCache metadata, IRowStore rowStore, ICellStore cellStore, IRegistryStore registries,
    Calculations.ShownResults? results, ExportMarksReader? marks)
{
    /// <summary>The event tables of the file and their months that have rows, in the order of the months.</summary>
    /// <remarks>The number of commands grows with the months that have events, not with tables and rows; a document without them costs one.</remarks>
    public async Task<(IReadOnlySet<int> Tables, IReadOnlyList<EventTableMonthContent> Months)> ReadAsync(EventMonthsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var found = events is null
            ? MonthlyEventTables.None
            : await events.ReadAsync(request.DocumentId, request.Snapshot, new PeriodKey(request.PeriodKey).Year, ct).ConfigureAwait(false);
        var tables = found.TableDefIds.Where(t => !request.HiddenTables.Contains(t)).ToHashSet();
        var result = new List<EventTableMonthContent>();
        var months = found.Months
            .Where(m => tables.Contains(m.TableDefId) && MaySee(request, m))
            .GroupBy(m => m.PeriodKey)
            .OrderBy(g => g.Key);
        foreach (var month in months)
        {
            await ReadMonthAsync(request, month.Key, [.. month], result, ct).ConfigureAwait(false);
        }

        return (tables, result);
    }

    /// <summary>The limits belong to one version, so a month goes by its own table as well as by that of the file.</summary>
    private static bool MaySee(EventMonthsRequest request, EventTableMonth month)
        => !request.HiddenTables.Contains(month.InstanceTableDefId)
           && (month.PeriodKey == request.PeriodKey
               || (request.Months.MayName(month.TableDefId, month.PeriodKey) && request.Months.MayName(month.InstanceTableDefId, month.PeriodKey)));

    private async Task ReadMonthAsync(
        EventMonthsRequest request, int month, IReadOnlyList<EventTableMonth> tables, List<EventTableMonthContent> result, CancellationToken ct)
    {
        var key = new PeriodKey(month);
        var ids = tables.Select(t => t.TableInstanceId).ToList();
        var rowIds = await rowStore.GetRowIdsBatchAsync(ids, key, ct).ConfigureAwait(false);
        var filled = tables.Where(t => rowIds.GetValueOrDefault(t.TableInstanceId) is { Count: > 0 }).ToList();
        if (filled.Count == 0)
        {
            return;
        }

        // All tables of a month stand on the version of that month.
        var snapshot = filled[0].TemplateVersionId == request.Snapshot.TemplateVersionId
            ? request.Snapshot
            : await metadata.GetAsync(filled[0].TemplateVersionId, ct).ConfigureAwait(false);
        var instances = filled
            .Select(t => new TableInstanceRef(t.TableInstanceId, request.DocumentId, t.InstanceTableDefId, t.TemplateVersionId, month))
            .ToList();
        var cells = await cellStore.ReadSlicesAsync(ids, key, ct).ConfigureAwait(false);
        var content = await LateRows.ContentAsync(rowStore, LateRowsOf.Page, key, rowIds, cells, ct, snapshot).ConfigureAwait(false);
        (rowIds, cells) = (content.RowIds, content.Cells);

        var hidden = filled.ToDictionary(t => t.TableInstanceId, t => HiddenIn(request, snapshot, t));
        var said = marks is null
            ? ExportMarks.None
            : await marks.ReadAsync(
                new ExportContent(request.DocumentId, key, snapshot, instances, rowIds, cells)
                {
                    HiddenColumns = [.. hidden.Values.SelectMany(h => h)], TellsOutOfDate = request.TellsOutOfDate, Language = request.Language,
                },
                ct).ConfigureAwait(false);
        if (results is not null)
        {
            cells = await results.ApplyAsync(request.DocumentId, month, snapshot, instances, rowIds, cells, ct).ConfigureAwait(false);
        }

        cells = (await new Recalculation.ColumnDefaultValues(metadata, registries).ForSnapshotAsync(snapshot, ct).ConfigureAwait(false))
            .Complete(cells, instances, rowIds, key);
        foreach (var (table, instance) in filled.Zip(instances))
        {
            var sheet = snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => t.Id == table.InstanceTableDefId));
            var rows = rowIds.GetValueOrDefault(table.TableInstanceId);
            if (sheet is not null && rows is { Count: > 0 })
            {
                result.Add(new EventTableMonthContent(
                    table.TableDefId, month, instance, snapshot, sheet, sheet.Tables.First(t => t.Id == table.InstanceTableDefId),
                    hidden[table.TableInstanceId], rows, cells.GetValueOrDefault(table.TableInstanceId) ?? [], said));
            }
        }
    }

    /// <summary>
    /// The limits of the reader name the columns of every version. In a month on another version a column is left out when it is closed itself,
    /// and also when the table of the file has none with this code that the reader sees; without limits nothing is left out.
    /// </summary>
    private static IReadOnlyCollection<int> HiddenIn(EventMonthsRequest request, TemplateVersionSnapshot snapshot, EventTableMonth table)
    {
        if (request.HiddenColumns.Count == 0 || snapshot.TemplateVersionId == request.Snapshot.TemplateVersionId)
        {
            return request.HiddenColumns;
        }

        var seen = ColumnsOf(request.Snapshot, table.TableDefId)
            .Where(c => !request.HiddenColumns.Contains(c.Id)).Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. ColumnsOf(snapshot, table.InstanceTableDefId).Where(c => !seen.Contains(c.Code)).Select(c => c.Id).Union(request.HiddenColumns)];
    }

    private static IEnumerable<ColumnDef> ColumnsOf(TemplateVersionSnapshot snapshot, int tableDefId)
        => snapshot.Sheets.SelectMany(s => s.Tables).Where(t => t.Id == tableDefId).SelectMany(t => t.Columns);
}

/// <summary>What a workbook says about the sheet with all months of the event tables.</summary>
/// <param name="Sheet">Name of the sheet.</param>
/// <param name="Note">Its first line.</param>
public sealed record EventMonthsLabels(string Sheet, string Note)
{
    /// <summary>Key of the name of the sheet.</summary>
    public const string SheetKey = "export.eventMonths.sheet";

    /// <summary>Key of the first line.</summary>
    public const string NoteKey = "export.eventMonths.note";

    /// <summary>The texts without a catalog.</summary>
    public static EventMonthsLabels Default { get; } = new(
        "Events by month",
        "This sheet shows the events of all months of the year. A month without events, or one you cannot open, is not listed. "
        + "Changes on this sheet are not imported.");

    /// <summary>The texts in the language of the file.</summary>
    /// <param name="catalog">Catalog; <c>null</c> - the default texts.</param>
    /// <param name="language">Language.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<EventMonthsLabels> ResolveAsync(IUiStringCatalog? catalog, string? language, CancellationToken ct)
    {
        if (catalog is null)
        {
            return Default;
        }

        var strings = (await catalog.GetAsync(string.IsNullOrWhiteSpace(language) ? "en" : language, ct).ConfigureAwait(false)).Strings;
        string Of(string key, string fallback)
            => strings.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) && text != key ? text : fallback;
        return new EventMonthsLabels(Of(SheetKey, Default.Sheet), Of(NoteKey, Default.Note));
    }
}
